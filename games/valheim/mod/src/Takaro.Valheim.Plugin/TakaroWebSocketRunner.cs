using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Takaro.Valheim.Core;

namespace Takaro.Valheim.Plugin;

public sealed class TakaroWebSocketRunner : IDisposable
{
    // Replaced by UpdateSettings from the config watcher's thread; read under settingsLock.
    private ConnectorConfig config;
    private readonly object settingsLock = new();
    private int settingsVersion;
    private CancellationTokenSource? attemptCancel;
    private bool disposed;
    private readonly string configPath;
    private readonly Action<string> warn;
    private readonly TimeSpan backoffUnit;
    private readonly IValheimTakaroAdapter adapter;
    private readonly TakaroRequestDispatcher dispatcher;
    private readonly IMainThreadActionScheduler mainThreadActions;
    private readonly Action<string> log;
    private readonly GameProfile? profile;
    // Declared as the version 1 map when present; version 0 keeps getMapInfo/getMapTile.
    private readonly WorldMapService? worldMap;
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    // Replaced, like the event queue's contents and the stream, when the Takaro account changes.
    private PlayerLifecyclePollCoordinator lifecycleCoordinator = new();
    private readonly SuppressedResponseLogLimiter suppressedResponseLogs = new(TimeSpan.FromMinutes(1));
    private static readonly TimeSpan PlayerLifecyclePollInterval = TimeSpan.FromSeconds(5);
    private readonly PendingEventQueue pendingEvents = new(capacity: 1000);
    private readonly SemaphoreSlim flushLock = new(1, 1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdentifyTimeout = TimeSpan.FromSeconds(30);
    private readonly Random jitter = new();
    // When Takaro accepted this connection's identify; null until it does.
    private DateTimeOffset? identifiedAt;
    private static readonly TimeSpan GameReadyPollInterval = TimeSpan.FromSeconds(1);
    private DateTimeOffset connectedAt = DateTimeOffset.MaxValue;
    private static readonly string PingFrame = """{"type":"ping"}""";
    private DateTimeOffset oldestUnansweredPingAt = DateTimeOffset.MaxValue;
    private DateTimeOffset lastPingAt = DateTimeOffset.MinValue;
    private readonly object heartbeatLock = new();
    private ClientWebSocket? socket;
    private volatile bool identified;
    // Negotiated per connection; 0 until Takaro picks a version.
    private volatile int protocolVersion;
    // One event stream per Takaro account: kept across reconnects so Takaro dedupes resent events.
    private volatile string streamId = Guid.NewGuid().ToString("N");
    private Task? runLoop;
    private readonly Func<bool> gameReady;
    private bool loggedWaitForGame;

    public TakaroWebSocketRunner(
        ConnectorConfig config,
        IValheimTakaroAdapter adapter,
        Action<string>? log = null,
        IMainThreadActionScheduler? mainThreadActions = null,
        Action<string>? warn = null,
        string configPath = "BepInEx/config/com.takaro.valheim.cfg",
        TimeSpan? backoffUnit = null,
        GameProfile? profile = null,
        WorldMapService? worldMap = null,
        Func<bool>? gameReady = null)
    {
        this.config = config;
        this.gameReady = gameReady ?? (() => true);
        this.profile = profile;
        this.worldMap = worldMap;
        this.backoffUnit = backoffUnit ?? ReconnectPolicy.DefaultBackoffUnit;
        this.configPath = configPath;
        this.adapter = adapter;
        this.mainThreadActions = mainThreadActions ?? InlineMainThreadActionScheduler.Instance;
        dispatcher = new TakaroRequestDispatcher(adapter, this.mainThreadActions);
        this.log = log ?? (_ => { });
        this.warn = warn ?? this.log;
    }

    /// <summary>
    /// Applies settings re-read from the config files. A changed URL, token, identity or server
    /// name drops the current connection and connects afresh at once, skipping any backoff a
    /// rejected token built up. Safe to call from any thread, also during or after Dispose.
    /// </summary>
    public void UpdateSettings(ConnectorConfig next)
    {
        CancellationTokenSource? cancel;
        ClientWebSocket? activeSocket;
        lock (settingsLock)
        {
            if (disposed)
            {
                return;
            }

            var reconnect = !SameConnection(config, next);
            var otherAccount = !SameAccount(config, next);
            config = next;
            if (!reconnect)
            {
                return;
            }

            if (otherAccount)
            {
                // Nothing collected for the old account may reach the new one: drop the queued
                // events and the known online players, and start a new event stream.
                int dropped;
                lock (heartbeatLock)
                {
                    dropped = pendingEvents.Clear();
                    streamId = Guid.NewGuid().ToString("N");
                    lifecycleCoordinator = new PlayerLifecyclePollCoordinator();
                }

                if (dropped > 0)
                {
                    log($"Takaro Valheim dropped {dropped} queued event(s) of the previous Takaro account.");
                }
            }

            settingsVersion++;
            cancel = attemptCancel;
            activeSocket = socket;
        }

        log("Takaro Valheim config changed; reconnecting with the new settings.");
        // Outside the lock: cancelling runs the run loop's continuations inline.
        try
        {
            cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Mono's ClientWebSocket may ignore cancellation; aborting ends a pending receive.
        try
        {
            activeSocket?.Abort();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static bool SameConnection(ConnectorConfig a, ConnectorConfig b) =>
        a.TakaroWsUrl == b.TakaroWsUrl
        && a.RegistrationToken == b.RegistrationToken
        && a.IdentityToken == b.IdentityToken
        && a.ServerName == b.ServerName;

    /// <summary>Events and player state belong to one registration token, identity and Takaro.</summary>
    public static bool SameAccount(ConnectorConfig a, ConnectorConfig b) =>
        a.TakaroWsUrl == b.TakaroWsUrl
        && a.RegistrationToken == b.RegistrationToken
        && a.IdentityToken == b.IdentityToken;

    public bool IsRunning => runLoop is { IsCompleted: false };

    public Task StartAsync()
    {
        runLoop ??= Task.Run(() => RunAsync(shutdown.Token));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Queues a game event and delivers it once the socket is open and identified. Called from
    /// game hooks: serialisation and sending run on a pool thread, never on the game thread.
    /// Without a registration token there is no account to deliver to, so nothing is queued.
    /// </summary>
    public Task SendGameEventAsync(string eventType, object data, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            if (!HasRegistrationToken)
            {
                return;
            }

            pendingEvents.Enqueue(TakaroProtocol.CreateGameEvent(eventType, data));
            await FlushPendingEventsAsync(cancellationToken);
        }, cancellationToken);

    private bool HasRegistrationToken
    {
        get
        {
            lock (settingsLock)
            {
                return config.HasRegistrationToken;
            }
        }
    }

    // Writes every not-yet-written event, then a ping. Takaro answers pings in order, so the
    // pong for that ping confirms delivery of everything written before it.
    private async Task FlushPendingEventsAsync(CancellationToken cancellationToken)
    {
        await flushLock.WaitAsync(cancellationToken);
        try
        {
            var wrote = false;
            while (identified && pendingEvents.TryPeekUnsent(out var frame, out var streamSeq))
            {
                var activeSocket = socket;
                if (activeSocket is null || activeSocket.State != WebSocketState.Open)
                {
                    return;
                }

                await SendOpenAsync(
                    activeSocket,
                    protocolVersion >= 1 ? ProtocolHandshake.WithStreamPosition(frame, streamId, streamSeq) : frame,
                    cancellationToken);
                pendingEvents.MarkSent(frame);
                wrote = true;
            }

            if (wrote)
            {
                await SendCheckpointPingAsync(cancellationToken);
            }
        }
        finally
        {
            flushLock.Release();
        }
    }

    private async Task SendCheckpointPingAsync(CancellationToken cancellationToken)
    {
        var activeSocket = socket;
        if (activeSocket is null || activeSocket.State != WebSocketState.Open)
        {
            return;
        }

        lock (heartbeatLock)
        {
            pendingEvents.AddCheckpoint();
            var now = DateTimeOffset.UtcNow;
            lastPingAt = now;
            if (oldestUnansweredPingAt == DateTimeOffset.MaxValue)
            {
                oldestUnansweredPingAt = now;
            }
        }

        await SendOpenAsync(activeSocket, PingFrame, cancellationToken);
    }

    private void OnPong()
    {
        int confirmed;
        lock (heartbeatLock)
        {
            confirmed = pendingEvents.ConfirmOldestCheckpoint(releaseFrames: protocolVersion == 0);
            oldestUnansweredPingAt = pendingEvents.OutstandingCheckpoints == 0
                ? DateTimeOffset.MaxValue
                : DateTimeOffset.UtcNow;
        }

        if (confirmed > 0)
        {
            log($"Takaro Valheim confirmed delivery of {confirmed} event(s).");
        }
    }

    // Detects a dead link that still looks open (no FIN, packets silently dropped): a ping
    // goes out every 10 s and an unanswered one older than 15 s aborts the socket, so the
    // runner reconnects and re-sends unconfirmed events.
    private async Task HeartbeatAsync(ClientWebSocket activeSocket, CancellationToken cancellationToken)
    {
        if (activeSocket.State != WebSocketState.Open)
        {
            return;
        }

        if (!identified)
        {
            if (DateTimeOffset.UtcNow - connectedAt > IdentifyTimeout)
            {
                log($"Takaro Valheim got no identify answer within {IdentifyTimeout.TotalSeconds:0} s; reconnecting.");
                activeSocket.Abort();
            }

            return;
        }

        DateTimeOffset oldest;
        DateTimeOffset last;
        lock (heartbeatLock)
        {
            oldest = oldestUnansweredPingAt;
            last = lastPingAt;
        }

        var now = DateTimeOffset.UtcNow;
        if (oldest != DateTimeOffset.MaxValue && now - oldest > PongTimeout)
        {
            log($"Takaro Valheim WebSocket heartbeat lost (no pong for {(now - oldest).TotalSeconds:0} s); reconnecting and re-sending {pendingEvents.Count} unconfirmed event(s).");
            activeSocket.Abort();
            return;
        }

        if (now - last >= HeartbeatInterval)
        {
            await flushLock.WaitAsync(cancellationToken);
            try
            {
                await SendCheckpointPingAsync(cancellationToken);
            }
            finally
            {
                flushLock.Release();
            }
        }
    }

    public void Dispose()
    {
        lock (settingsLock)
        {
            disposed = true;
        }

        shutdown.Cancel();
        socket?.Dispose();
        sendLock.Dispose();
        flushLock.Dispose();
        shutdown.Dispose();
    }

    private async Task RunAsync(CancellationToken shutdownToken)
    {
        // Attempts that failed since the last stable connection (ReconnectPolicy).
        var failureStreak = 0;
        var rejections = 0;
        var tokenBannerVersion = -1;
        while (!shutdownToken.IsCancellationRequested)
        {
            ConnectorConfig current;
            int version;
            CancellationTokenSource attemptSource;
            lock (settingsLock)
            {
                if (disposed)
                {
                    return;
                }

                current = config;
                version = settingsVersion;
                attemptSource = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
                attemptCancel = attemptSource;
            }

            var cancellationToken = attemptSource.Token;
            try
            {
                // Connecting without a token only yields a socket Takaro never identifies; wait
                // for the config watcher instead.
                if (!current.HasRegistrationToken)
                {
                    if (tokenBannerVersion != version)
                    {
                        tokenBannerVersion = version;
                        Banner(
                            "registrationToken not set, the server is not connected to Takaro.",
                            $"Paste the registration token from Takaro into {configPath}",
                            "and save it. The connector connects within a few seconds, no restart needed.");
                    }

                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    continue;
                }

                // Takaro starts its sync jobs on identify, and every one that finds the server
                // not ready counts as a failed probe: enough of them and it stops polling for up
                // to half an hour. So a booting server stays away until its world has loaded.
                if (!gameReady())
                {
                    if (!loggedWaitForGame)
                    {
                        loggedWaitForGame = true;
                        log("Takaro Valheim connects once the world has loaded.");
                    }

                    await Task.Delay(GameReadyPollInterval, cancellationToken);
                    continue;
                }

                using var client = new ClientWebSocket();
                identified = false;
                identifiedAt = null;
                protocolVersion = 0;
                lock (heartbeatLock)
                {
                    var resend = pendingEvents.ResetForNewConnection();
                    if (resend > 0)
                    {
                        log($"Takaro Valheim will re-send {resend} event(s) Takaro did not confirm on the previous connection.");
                    }

                    oldestUnansweredPingAt = DateTimeOffset.MaxValue;
                    lastPingAt = DateTimeOffset.MinValue;
                }

                lock (settingsLock)
                {
                    if (version != settingsVersion)
                    {
                        continue;
                    }

                    socket = client;
                }

                // A connect into a black-holed route can hang for minutes on Mono; give up after
                // 15 s and let the backoff loop try again.
                if (failureStreak > 0)
                {
                    log($"Takaro Valheim WebSocket reconnect attempt {failureStreak}.");
                }

                await WithTimeout(
                    client.ConnectAsync(new Uri(current.TakaroWsUrl), cancellationToken),
                    ConnectTimeout,
                    "connect",
                    client,
                    cancellationToken);
                connectedAt = DateTimeOffset.UtcNow;
                log("Takaro Valheim WebSocket connected.");
                await SendAsync(client, TakaroProtocol.CreateIdentify(current, profile, worldMap is not null), cancellationToken);
                log("Takaro Valheim identify sent.");

                using var lifecycleShutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var positionStream = new PositionSnapshotStream();
                var lifecycleLoop = Task.Run(() => PollPlayerLifecycleAsync(client, lifecycleShutdown.Token), cancellationToken);
                var positionLoop = Task.Run(() => PollPlayerPositionsAsync(client, positionStream, lifecycleShutdown.Token), cancellationToken);
                try
                {
                    await ReceiveLoopAsync(client, current, positionStream, cancellationToken);
                }
                finally
                {
                    lifecycleShutdown.Cancel();
                    try
                    {
                        await Task.WhenAll(lifecycleLoop, positionLoop);
                    }
                    catch (OperationCanceledException) when (lifecycleShutdown.IsCancellationRequested)
                    {
                    }
                }

                // Takaro closed the socket cleanly; still a drop, so the same policy applies.
                await WaitForRetryAsync(RetryDelayAfterDrop(ref failureStreak, "closed by Takaro"), cancellationToken);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (SettingsChangedSince(version))
            {
                // A new token or URL: connect again at once, with a fresh backoff.
                failureStreak = 0;
                rejections = 0;
            }
            catch (IdentifyRejectedException rejected)
            {
                rejections++;
                // A rejection is a config problem, not a network cut: start two steps up.
                var delay = ReconnectPolicy.NextDelay(rejections + 2, backoffUnit, NextJitter());
                if (rejected.Message.IndexOf("409", StringComparison.Ordinal) >= 0)
                {
                    Banner(
                        $"Takaro refused the server name \"{current.ServerName}\": another game server in this",
                        $"Takaro domain already has it ({rejected.Message}). Set a different serverName in",
                        $"{configPath} and save it; no restart needed. Retrying in {delay.TotalSeconds:0} s.");
                }
                else
                {
                    Banner(
                        $"Takaro rejected this server: {rejected.Message}.",
                        $"Check registrationToken in {configPath}. Saving a corrected token",
                        $"reconnects within a few seconds, no restart needed. Retrying in {delay.TotalSeconds:0} s.");
                }
                await WaitForRetryAsync(delay, cancellationToken);
            }
            catch (Exception ex)
            {
                await WaitForRetryAsync(RetryDelayAfterDrop(ref failureStreak, ex.Message), cancellationToken);
            }
            finally
            {
                identified = false;
                lock (settingsLock)
                {
                    socket = null;
                    if (ReferenceEquals(attemptCancel, attemptSource))
                    {
                        attemptCancel = null;
                    }
                }

                attemptSource.Dispose();
            }

            if (SettingsChangedSince(version))
            {
                failureStreak = 0;
                rejections = 0;
            }
        }
    }

    private bool SettingsChangedSince(int version)
    {
        lock (settingsLock)
        {
            return version != settingsVersion;
        }
    }

    // A drop of an identified, stable connection retries within a second; anything else extends
    // the failure streak and backs off. Runs before the finally block clears identified.
    private TimeSpan RetryDelayAfterDrop(ref int failureStreak, string reason)
    {
        var now = DateTimeOffset.UtcNow;
        var wasIdentified = identifiedAt;
        failureStreak = ReconnectPolicy.WasStable(wasIdentified, now) ? 0 : failureStreak + 1;
        var delay = ReconnectPolicy.NextDelay(failureStreak, backoffUnit, NextJitter());
        var uptime = wasIdentified is { } at ? $"identified {(now - at).TotalSeconds:0.0} s" : "never identified";
        log($"Takaro Valheim WebSocket dropped ({reason}; {uptime}); reconnecting in {delay.TotalSeconds:0.00} s (failure streak {failureStreak}).");
        return delay;
    }

    private double NextJitter()
    {
        lock (jitter)
        {
            return jitter.NextDouble();
        }
    }

    // The wait ends early when the settings change, so a corrected token connects at once.
    private static async Task WaitForRetryAsync(TimeSpan delay, CancellationToken attemptToken)
    {
        try
        {
            await Task.Delay(delay, attemptToken);
        }
        catch (OperationCanceledException)
        {
            // A settings change or shutdown; the run loop decides which.
        }
    }

    // Config problems stop the connection outright, so they must stand out in a busy server log.
    private void Banner(params string[] lines)
    {
        const string rule = "*************************************************************************";
        var text = new StringBuilder().Append('\n').Append(rule).Append('\n');
        foreach (var line in lines)
        {
            text.Append("  ").Append(line).Append('\n');
        }

        text.Append(rule);
        warn(text.ToString());
    }

    private sealed class IdentifyRejectedException : Exception
    {
        public IdentifyRejectedException(string reason)
            : base(reason)
        {
        }
    }

    private async Task PollPlayerPositionsAsync(ClientWebSocket client, PositionSnapshotStream stream, CancellationToken cancellationToken)
    {
        if (adapter is not IValheimPositionSnapshotAdapter positionAdapter) return;
        try
        {
            while (client.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                if (stream.HasTimedOut)
                {
                    log("Takaro Valheim position acknowledgement timed out; reconnecting for a fresh snapshot.");
                    client.Abort();
                    return;
                }

                if (identified && protocolVersion >= 1 && ReferenceEquals(client, socket) && stream.TryReserve(out var seq))
                {
                    var positions = await mainThreadActions.ScheduleAsync(positionAdapter.CaptureOnlinePositions, cancellationToken);
                    if (positions is null || !identified || !ReferenceEquals(client, socket)
                        || client.State != WebSocketState.Open || !await sendLock.WaitAsync(0, cancellationToken))
                    {
                        stream.Cancel(seq);
                    }
                    else
                    {
                        try
                        {
                            var frame = TakaroProtocol.CreateGameEvent(GameEventTypes.PlayerPositions,
                                EventFactory.PlayerPositions(DateTimeOffset.UtcNow, positions));
                            var bytes = Encoding.UTF8.GetBytes(ProtocolHandshake.WithStreamPosition(frame, stream.StreamId, seq));
                            await WithTimeout(client.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken),
                                SendTimeout, "position send", client, cancellationToken);
                            log($"Takaro Valheim sent position snapshot {stream.StreamId}#{seq} with {positions.Count} player(s).");
                        }
                        finally
                        {
                            sendLock.Release();
                        }
                    }
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log($"Takaro Valheim position stream failed: {ex.Message}; reconnecting.");
            client.Abort();
        }
    }

    private async Task PollPlayerLifecycleAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                var playersResult = await RunAdapterActionAsync(
                    () => adapter.GetPlayersAsync(cancellationToken),
                    cancellationToken);
                if (!playersResult.Success
                    || playersResult.Payload is not IEnumerable<TakaroPlayer> players)
                {
                    log($"Takaro Valheim lifecycle polling skipped because the server player list is unavailable ({playersResult.ErrorCode ?? "runtime_unavailable"}); existing lifecycle state is preserved.");
                    await Task.Delay(PlayerLifecyclePollInterval, cancellationToken);
                    continue;
                }

                // Events of this poll belong to the account that was current when it began.
                var stream = streamId;
                var coordinator = lifecycleCoordinator;
                var onlinePlayers = players.ToArray();
                var playersWithObservedPositions = new List<string>();
                IReadOnlyList<PlayerPositionSample>? positions = null;
                if (protocolVersion >= 1 && adapter is IValheimPositionSnapshotAdapter positionAdapter)
                {
                    positions = await mainThreadActions.ScheduleAsync(
                        positionAdapter.CaptureOnlinePositions,
                        cancellationToken);
                }

                if (positions is not null)
                {
                    var positioned = new HashSet<string>(positions.Select(position => position.GameId), StringComparer.Ordinal);
                    playersWithObservedPositions.AddRange(onlinePlayers
                        .Where(player => PlayerLifecyclePresenceFilter.IsObserved(player, positioned.Contains(player.GameId)))
                        .Select(player => player.GameId));
                }
                else
                {
                    foreach (var player in onlinePlayers)
                    {
                        var location = await RunAdapterActionAsync(
                            () => adapter.GetPlayerLocationAsync(player.GameId, cancellationToken),
                            cancellationToken);
                        if (PlayerLifecyclePresenceFilter.IsObserved(player, location.Success))
                        {
                            playersWithObservedPositions.Add(player.GameId);
                        }
                    }
                }

                var events = coordinator.Update(
                    onlinePlayers,
                    playersWithObservedPositions,
                    DateTimeOffset.UtcNow);
                foreach (var evt in events)
                {
                    if (!ValheimEventAcceptancePolicy.CanEmit(
                            evt.Type,
                            ValheimEventObservationSource.ServerPlayerSnapshot))
                    {
                        continue;
                    }

                    lock (heartbeatLock)
                    {
                        if (!ReferenceEquals(stream, streamId))
                        {
                            break;
                        }

                        pendingEvents.Enqueue(TakaroProtocol.CreateGameEvent(evt.Type, evt.Data));
                    }

                    log($"Takaro Valheim {evt.Type} lifecycle event queued for {evt.Player.Name} ({evt.Player.GameId}).");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log($"Takaro Valheim player lifecycle polling failed: {ex.Message}");
            }

            try
            {
                await FlushPendingEventsAsync(cancellationToken);
                await HeartbeatAsync(socket, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log($"Takaro Valheim pending event flush failed: {ex.Message}");
            }

            await Task.Delay(PlayerLifecyclePollInterval, cancellationToken);
        }
    }

    private TakaroActionResult GetFrameTile(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("dimension", out var dimension) || dimension.ValueKind != JsonValueKind.String
            || !args.TryGetProperty("zoom", out var zoom) || zoom.ValueKind != JsonValueKind.Number || !zoom.TryGetInt32(out var z)
            || !args.TryGetProperty("x", out var x) || x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out var tileX)
            || !args.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number || !y.TryGetInt32(out var tileY))
        {
            return TakaroActionResult.Error(ProtocolErrorCodes.InvalidArgs, "getMapTile needs { dimension, zoom, x, y }.");
        }

        return worldMap!.GetFrameTile(dimension.GetString()!, z, tileX, tileY);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, ConnectorConfig current, PositionSnapshotStream positionStream, CancellationToken cancellationToken)
    {
        var buffer = new byte[32 * 1024];
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return;
            }

            var message = Encoding.UTF8.GetString(buffer, 0, result.Count);
            if (ContainsIgnoreCase(message, "\"type\":\"ping\"")
                || ContainsIgnoreCase(message, "\"type\": \"ping\""))
            {
                await SendAsync(socket, """{"type":"pong"}""", cancellationToken);
                continue;
            }

            if (ContainsIgnoreCase(message, "\"type\":\"pong\"")
                || ContainsIgnoreCase(message, "\"type\": \"pong\""))
            {
                OnPong();
                continue;
            }

            if (ContainsIgnoreCase(message, "\"type\":\"connected\"")
                || ContainsIgnoreCase(message, "\"type\": \"connected\""))
            {
                // Informational: identify already went out when the socket opened. A second one
                // would race the first create of a new server into a 409, which on protocol
                // version 1 closes the socket.
                log("Takaro Valheim WebSocket acknowledged by Takaro.");
                continue;
            }

            if (ContainsIgnoreCase(message, "\"type\":\"identifyResponse\"")
                || ContainsIgnoreCase(message, "\"type\": \"identifyResponse\""))
            {
                if (LogIdentifyResponse(message, out var rejection))
                {
                    identifiedAt ??= DateTimeOffset.UtcNow;
                    identified = true;
                    var waiting = pendingEvents.Count;
                    if (waiting > 0)
                    {
                        log($"Takaro Valheim delivering {waiting} event(s) queued before identify.");
                    }

                    _ = Task.Run(() => FlushPendingEventsAsync(cancellationToken), cancellationToken);
                }
                else if (rejection is not null && !identified)
                {
                    // Thrown before Takaro's close arrives, so a rejection always backs off.
                    throw new IdentifyRejectedException(rejection);
                }

                continue;
            }

            if (ContainsIgnoreCase(message, "\"type\":\"eventAck\"")
                || ContainsIgnoreCase(message, "\"type\": \"eventAck\""))
            {
                if (ProtocolHandshake.TryParseEventAck(message, out var ackedStream, out var upTo)
                    && positionStream.Acknowledge(ackedStream, upTo))
                {
                    log($"Takaro Valheim confirmed position snapshot {positionStream.StreamId}#{upTo}.");
                }
                else if (ackedStream == streamId)
                {
                    int acknowledged;
                    lock (heartbeatLock)
                    {
                        acknowledged = pendingEvents.AcknowledgeUpTo(upTo);
                    }

                    if (acknowledged > 0)
                    {
                        log($"Takaro Valheim confirmed delivery of {acknowledged} event(s) up to seq {upTo}.");
                    }
                }

                continue;
            }

            if (ContainsIgnoreCase(message, "\"type\":\"eventError\"")
                || ContainsIgnoreCase(message, "\"type\": \"eventError\""))
            {
                // Takaro acknowledges rejected events too, so they are never resent.
                log($"Takaro Valheim game event rejected by Takaro: {ProtocolHandshake.DescribeEventError(message)}");
                continue;
            }

            if (ContainsIgnoreCase(message, "\"type\":\"error\"")
                || ContainsIgnoreCase(message, "\"type\": \"error\""))
            {
                LogTakaroError(message);
                continue;
            }

            if (!ContainsIgnoreCase(message, "\"type\":\"request\"")
                && !ContainsIgnoreCase(message, "\"type\": \"request\""))
            {
                continue;
            }

            var request = TakaroProtocol.ParseRequest(message);
            log($"Takaro Valheim request received: action={request.Action}, requestId={request.RequestId}.");
            var version = protocolVersion;
            TakaroActionResult response;
            if (version >= 1 && !ProtocolHandshake.IsDeclared(request.Action, profile, worldMap is not null))
            {
                response = TakaroActionResult.Error(ProtocolErrorCodes.Unsupported, $"Valheim connector did not declare action '{request.Action}'.");
            }
            else if (version >= 1 && request.Action == TakaroActionNames.GetGameIcon)
            {
                // The icon is bytes shipped with the plugin; it never needs the game thread.
                response = profile!.GetGameIcon();
            }
            else if (version >= 1 && request.Action == TakaroActionNames.GetMapTile)
            {
                // The version 1 shape { dimension, zoom, x, y }; rendering stays off the game loop.
                response = GetFrameTile(request.Args);
            }
            else
            {
                response = await dispatcher.DispatchAsync(request, cancellationToken);
            }
            if (!TakaroProtocol.TryCreateActionResponse(
                    request.RequestId,
                    request.Action,
                    response,
                    out var responseFrame,
                    version))
            {
                if (suppressedResponseLogs.ShouldLog(request.Action, response.ErrorCode, DateTimeOffset.UtcNow))
                {
                    log($"Takaro Valheim suppressed unsupported failure response: action={request.Action}, error={response.ErrorCode ?? "action_failed"}. The Generic Connector has no compatible failure payload for this action; Takaro will expire the pending request instead of accepting fabricated state.");
                }

                continue;
            }

            await SendAsync(socket, responseFrame!, cancellationToken);
            log($"Takaro Valheim response frame written: action={request.Action}, success={response.Success}.");
        }
    }

    private Task<TakaroActionResult> RunAdapterActionAsync(
        Func<Task<TakaroActionResult>> action,
        CancellationToken cancellationToken) =>
        mainThreadActions.ScheduleAsync(
            () => action().GetAwaiter().GetResult(),
            cancellationToken);

    private async Task SendAsync(ClientWebSocket socket, string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await sendLock.WaitAsync(cancellationToken);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await WithTimeout(
                    socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken),
                    SendTimeout,
                    "send",
                    socket,
                    cancellationToken);
            }
        }
        finally
        {
            sendLock.Release();
        }
    }

    private async Task SendOpenAsync(ClientWebSocket socket, string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await sendLock.WaitAsync(cancellationToken);
        try
        {
            if (socket.State != WebSocketState.Open)
            {
                throw new WebSocketException("Takaro WebSocket closed before a queued event could be sent.");
            }

            await WithTimeout(
                socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken),
                SendTimeout,
                "send",
                socket,
                cancellationToken);
        }
        finally
        {
            sendLock.Release();
        }
    }

    // Mono's ClientWebSocket can ignore cancellation while the route black-holes packets, so
    // connect and send are bounded by a timer; on expiry the socket is aborted and the runner
    // reconnects. The abandoned task's exception is observed so it cannot surface later.
    private static async Task WithTimeout(Task operation, TimeSpan timeout, string what, ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(timeout, timer.Token);
        var finished = await Task.WhenAny(operation, delay).ConfigureAwait(false);
        if (finished == operation)
        {
            timer.Cancel();
            await operation.ConfigureAwait(false);
            return;
        }

        _ = operation.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        cancellationToken.ThrowIfCancellationRequested();
        socket.Abort();
        throw new TimeoutException($"Takaro WebSocket {what} timed out after {timeout.TotalSeconds:0} s.");
    }

    private static bool ContainsIgnoreCase(string text, string value) =>
        text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    private bool LogIdentifyResponse(string message, out string? rejection)
    {
        rejection = null;
        try
        {
            var reply = ProtocolHandshake.ParseIdentifyResponse(message);
            if (reply.Accepted)
            {
                protocolVersion = reply.ProtocolVersion;
                log($"Takaro Valheim identified as gameServerId={reply.GameServerId} (protocol version {reply.ProtocolVersion}).");
                return true;
            }

            rejection = reply.ErrorCode is null ? reply.Reason : $"{reply.Reason} ({reply.ErrorCode})";
            log($"Takaro Valheim identification failed: {rejection}");
            return false;
        }
        catch (Exception ex)
        {
            log($"Takaro Valheim could not parse identifyResponse: {ex.Message}");
            return false;
        }
    }

    private void LogTakaroError(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            var payload = root.TryGetProperty("payload", out var payloadElement)
                ? payloadElement
                : root;

            log($"Takaro Valheim WebSocket error message received: {TakaroProtocol.DescribeError(payload)}");
        }
        catch (Exception ex)
        {
            log($"Takaro Valheim WebSocket error message received but could not parse payload: {ex.Message}");
        }
    }
}
