using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Takaro.Config;
using Takaro.Services;
using WebSocketSharp;

namespace Takaro.WebSocket
{
    /// <summary>
    /// Owns the WebSocket connection to Takaro: connect/identify, heartbeat,
    /// reconnect (ReconnectPolicy), and an outbound send queue drained by a
    /// dedicated sender thread so callers (including the game main thread) never
    /// block on socket I/O. Incoming messages are handed to RequestRouter.
    ///
    /// Connection lifecycle:
    ///   open -> identify written directly (under the send lock): protocol
    ///           versions offered, Capability Manifest, game identifier
    ///        -> "unconfirmed": nothing else may be written
    ///        -> confirmed only by a successful identifyResponse, which also
    ///           names the negotiated protocol version (absent means 0)
    ///        -> backlog is drained and the heartbeat starts
    ///        -> the failure streak is reset only once the connection has
    ///           stayed up for CONNECTION_STABLE_SECONDS; a drop after that is
    ///           retried within about a second, consecutive failures back off
    /// Takaro's connector sends `{"type":"connected"}` the instant the socket is
    /// accepted, before it has processed identify, and the edge answers an
    /// unidentified `gameEvent` with a bare TCP terminate (the 1006 bounce), so
    /// no other inbound frame counts as an acknowledgement.
    ///
    /// The connect itself runs on its own thread and never under the connect
    /// lock: websocket-sharp's Connect() has no timeout for the TLS handshake
    /// or the upgrade, so a peer that accepts TCP and then says nothing would
    /// block it for good. TCP connect, TLS, upgrade and identify answer share
    /// one deadline (CONNECT_DEADLINE_SECONDS); an attempt not confirmed by
    /// then is abandoned, its TCP connection shut down, and retried with
    /// backoff. Config reloads and Shutdown therefore never wait on the network.
    ///
    /// A blackholed link stays "open" and swallows every event written into
    /// it, so the last inbound frame is tracked and a socket silent for
    /// INBOUND_TIMEOUT_SECONDS is closed.
    ///
    /// An identifyResponse that carries an error is a rejection, not an
    /// acknowledgement: the code and reason are logged, the socket is closed and
    /// the normal backoff retries it. Until then the socket is never confirmed.
    ///
    /// Game events stay in flight until Takaro proves it received them and are
    /// resent on the next socket otherwise. Protocol v0 proves it with a pong
    /// that follows them; protocol v1 numbers the events into a stream and
    /// proves it with an explicit eventAck (OutboundLedger).
    ///
    /// The connection state machine itself lives in TransportSession; this class
    /// owns the socket, the timers and the logging.
    /// </summary>
    public class WebSocketTransport
    {
        private static WebSocketTransport _instance;
        private static readonly object _lock = new object();

        private WebSocketSharp.WebSocket _webSocket;
        private Timer _heartbeatTimer;
        private Timer _reconnectTimer;
        private Timer _connectDeadlineTimer;

        private readonly TransportSession _session;

        private volatile bool _shuttingDown;

        // Attempts that failed since the last stable connection
        // (ReconnectPolicy). Only the connect lock's holders touch it.
        private int _reconnectAttempts;

        private readonly Random _jitter = new Random();

        // From starting a connection attempt to Takaro accepting identify: the
        // TCP connect, the TLS handshake, the WebSocket upgrade and the identify
        // round trip together take one to two seconds, so an attempt still
        // unconfirmed after this is stalled and is given up on.
        private const int CONNECT_DEADLINE_SECONDS = 15;

        // Shutdown runs on the game thread: the closing handshake of a
        // healthy socket gets this long, a dead link is not waited for.
        private const int SHUTDOWN_CLOSE_WAIT_MILLISECONDS = 2000;

        // How long a confirmed connection must stay up before the failure streak
        // is reset and its drop gets the fast retry. See ResetBackoffIfStable().
        private const int CONNECTION_STABLE_SECONDS = 10;

        // Every ping we send is answered with a pong. On protocol v0 each pong
        // confirms the game events written before it (see OutboundLedger), so the
        // interval also bounds how long an event waits to be confirmed.
        private const int HEARTBEAT_INTERVAL_SECONDS = 15;

        // No inbound frame for this long means the socket is dead even though
        // the TLS layer still reports it open: three missed pongs.
        private const int INBOUND_TIMEOUT_SECONDS = HEARTBEAT_INTERVAL_SECONDS * 3;

        // At most one acknowledgement ping per second, however busy the events.
        private const int ACK_PING_MIN_INTERVAL_MILLISECONDS = 1000;
        private long _lastAckPingTicks;

        // Serialises every write on the socket. websocket-sharp as shipped with
        // 7D2D does not lock its send path (the `_forSend` field is assigned in
        // the constructor and never used), so two threads writing at once would
        // interleave frames on the SslStream.
        private readonly object _sendLock = new object();

        // Serialises connection attempts: the reconnect timer and a config
        // change can both start one. Never held across a blocking network
        // call; Shutdown and a config reload take it too.
        private readonly object _connectLock = new object();

        private BlockingCollection<OutboundLedger.Entry> _outbound;

        // Bumped when the URL, registration token or identity changes, so frames
        // made for one Takaro account never reach another. The sender thread
        // empties the ledger when it sees a new value; a plain reconnect keeps it.
        private volatile int _account;
        private int _ledgerAccount;
        private string _accountKey;
        private Thread _senderThread;

        // Frames not yet written, plus game events written but not yet confirmed
        // by a pong. Only the sender thread touches it.
        private const int MAX_PENDING_MESSAGES = 500;
        private readonly OutboundLedger _ledger = new OutboundLedger(
            MAX_PENDING_MESSAGES,
            MAX_PENDING_MESSAGES
        );

        private const int SENDER_POLL_MILLISECONDS = 1000;
        private const int MAX_SEND_FAILURES_PER_MESSAGE = 3;
        private bool _pendingOverflowLogged;
        private int _headFailureCount;

        private WebSocketTransport()
        {
            _session = new TransportSession(_ledger, () => DateTime.UtcNow.Ticks);
        }

        public static WebSocketTransport Instance
        {
            get
            {
                if (_instance != null)
                    return _instance;
                lock (_lock)
                {
                    if (_instance == null)
                        _instance = new WebSocketTransport();
                }
                return _instance;
            }
        }

        public void Initialize()
        {
            var config = ConfigManager.Instance;
            LogService.Instance.Info($"Initializing WebSocket client to {config.WebSocketUrl}");

            _outbound = new BlockingCollection<OutboundLedger.Entry>();
            _senderThread = new Thread(DrainOutbound)
            {
                IsBackground = true,
                Name = "Takaro-WsSender",
            };
            _senderThread.Start();

            _accountKey = AccountKey(config);
            config.ConnectionSettingsChanged += OnConnectionSettingsChanged;
            config.StartWatching();
            lock (_connectLock)
            {
                ConnectToServer();
            }
        }

        /// <summary>
        /// A token pasted into Config.xml, or a corrected one, takes effect
        /// without a server restart: drop the current socket and connect afresh,
        /// skipping whatever backoff a rejected token had built up.
        /// </summary>
        private void OnConnectionSettingsChanged()
        {
            lock (_connectLock)
            {
                if (_shuttingDown)
                    return;
                LogService.Instance.Info("Config.xml changed; reconnecting with the new settings");
                string accountKey = AccountKey(ConfigManager.Instance);
                if (accountKey != _accountKey)
                {
                    // Before the new socket exists, so nothing queued for the old
                    // account can be written to it.
                    _accountKey = accountKey;
                    _account++;
                }
                StopTimers();
                _reconnectAttempts = 0;
                DiscardSocket();
                ConnectToServer();
            }
        }

        private static string AccountKey(ConfigManager config)
        {
            return config.WebSocketUrl
                + "\n"
                + config.RegistrationToken
                + "\n"
                + config.IdentityToken;
        }

        /// <summary>On the sender thread: empties the ledger once the account changed.</summary>
        private void SyncAccount()
        {
            int account = _account;
            if (account == _ledgerAccount)
                return;
            int dropped = _ledger.Reset();
            _ledgerAccount = account;
            _headFailureCount = 0;
            _pendingOverflowLogged = false;
            LogService.Instance.Info(
                $"Takaro connection settings changed; dropped {dropped} buffered message(s) "
                    + "meant for the previous game server"
            );
        }

        public void Shutdown()
        {
            WebSocketSharp.WebSocket last;
            lock (_connectLock)
            {
                _shuttingDown = true;
                StopTimers();
                last = _webSocket;
                _webSocket = null;
                _session.MarkDetached();
            }
            CloseForShutdown(last);
            _outbound?.CompleteAdding();
            _senderThread?.Join(TimeSpan.FromSeconds(5));
            _senderThread = null;
        }

        public void Send(WebSocketMessage message)
        {
            if (_outbound == null || _outbound.IsAddingCompleted)
                return;

            // Without a registration token no game server owns these events; one
            // queued now would go to whichever account the token later names.
            if (
                message.Type == WebSocketMessage.MessageTypes.GameEvent
                && string.IsNullOrEmpty(ConfigManager.Instance.RegistrationToken)
            )
                return;

            string json = Newtonsoft.Json.JsonConvert.SerializeObject(message);
            LogService.Instance.Debug(
                $"Queueing WebSocket message '{message.Type}' ({message.RequestId ?? "no-request-id"})"
            );
            // Only game events are worth resending on a new socket: a response
            // belongs to a request Takaro has already timed out.
            _outbound.Add(
                new OutboundLedger.Entry
                {
                    Json = json,
                    Replayable = message.Type == WebSocketMessage.MessageTypes.GameEvent,
                    IsPing = message.Type == WebSocketMessage.MessageTypes.Ping,
                    IsLog = message.IsLogEvent(),
                    Account = _account,
                }
            );
        }

        public void SendPosition(WebSocketMessage message)
        {
            if (!CanPushPositions || _outbound == null || _outbound.IsAddingCompleted)
                return;

            _outbound.Add(
                new OutboundLedger.Entry
                {
                    Message = message,
                    Replayable = true,
                    IsPosition = true,
                    Generation = _session.Generation,
                    CreatedAtTicks = _ledger.CurrentTicks,
                    Account = _account,
                }
            );
        }

        /// <summary>The protocol version Takaro selected; 0 before identify.</summary>
        public int ProtocolVersion => Math.Max(0, _session.ProtocolVersion);

        public bool CanPushPositions => _session.IsConfirmed && _session.ProtocolVersion == 1;

        public void SendErrorResponse(
            string requestId,
            string errorMessage,
            string code = ProtocolErrorCodes.GameError
        )
        {
            Send(
                WebSocketMessage.CreateErrorResponse(
                    requestId,
                    errorMessage,
                    code,
                    Math.Max(0, _session.ProtocolVersion)
                )
            );
        }

        private void DrainOutbound()
        {
            while (true)
            {
                OutboundLedger.Entry entry = null;
                bool took;
                try
                {
                    // Parked log lines go out as soon as the log budget allows.
                    int logWait = _ledger.MillisecondsUntilLogBudget();
                    took = _outbound.TryTake(
                        out entry,
                        logWait >= 0 && _session.IsConfirmed
                            ? Math.Min(SENDER_POLL_MILLISECONDS, Math.Max(logWait, 10))
                            : SENDER_POLL_MILLISECONDS
                    );
                }
                catch (Exception)
                {
                    // Collection completed/disposed during shutdown.
                    break;
                }

                SyncAccount();
                if (took)
                    Buffer(entry);
                else if (_outbound.IsCompleted)
                    break;

                // Checked every poll, not only on the heartbeat tick, so a dead
                // link is noticed within a second of the timeout.
                _session.ApplyAcknowledgements();
                CheckInboundLiveness(_session.PositionReceiptOverdue);
                ResetBackoffIfStable();
                FlushPending();
            }
        }

        private void Buffer(OutboundLedger.Entry entry)
        {
            if (entry == null || entry.Account != _ledgerAccount)
                return;

            if (
                entry.IsPosition
                && (
                    !CanPushPositions
                    || entry.Generation != _session.Generation
                    || _ledger.CurrentTicks - entry.CreatedAtTicks >= TimeSpan.FromSeconds(5).Ticks
                )
            )
                return;

            if (entry.Json == null && entry.Message != null)
            {
                entry.Json = Newtonsoft.Json.JsonConvert.SerializeObject(entry.Message);
                entry.Message = null;
            }

            if (
                _ledger.Enqueue(
                    entry.Json,
                    entry.Replayable,
                    entry.IsPing,
                    entry.IsLog,
                    entry.IsPosition,
                    entry.Generation,
                    entry.CreatedAtTicks
                ) > 0
            )
            {
                _headFailureCount = 0;
                if (!_pendingOverflowLogged)
                {
                    _pendingOverflowLogged = true;
                    LogService.Instance.Warn(
                        $"Outbound buffer exceeded {MAX_PENDING_MESSAGES} messages while "
                            + "disconnected - dropping oldest messages"
                    );
                }
            }
        }

        /// <summary>
        /// The failure streak is reset only once a confirmed connection has
        /// *stayed up* for CONNECTION_STABLE_SECONDS. Resetting it merely because
        /// a socket opened (0.1.4) meant a peer that accepted and then instantly
        /// dropped every connection was retried forever without backing off.
        /// </summary>
        private void ResetBackoffIfStable()
        {
            if (!_session.IsConnected || !_session.IsConfirmed || _reconnectAttempts == 0)
                return;

            int uptimeSeconds = _session.SecondsSinceOpened();
            if (uptimeSeconds < CONNECTION_STABLE_SECONDS)
                return;

            LogService.Instance.Info(
                $"WebSocket connection stable for {uptimeSeconds}s - "
                    + "resetting reconnect backoff"
            );
            _reconnectAttempts = 0;
        }

        /// <summary>
        /// Marks the current connection as good: resets the reconnect backoff and
        /// unblocks the outbound backlog.
        /// </summary>
        private void ConfirmConnection(string reason)
        {
            if (!_session.TryConfirm())
                return;

            LogService.Instance.Info(
                $"WebSocket connection confirmed ({reason}); releasing {_ledger.PendingCount} "
                    + "buffered outbound message(s)"
            );
            StartHeartbeat();
        }

        private void FlushPending()
        {
            WebSocketSharp.WebSocket socket = _webSocket;
            if (
                socket == null
                || !_session.IsConnected
                || !_session.IsConfirmed
                || IsInboundStale()
            )
                return; // Keep the backlog; retry on the next poll.

            // Events written on a previous socket were never confirmed;
            // Takaro may not have them. Send them again before anything
            // newer so the order is preserved.
            int requeued = _session.ReplayUnconfirmedOnNewSocket();
            if (requeued > 0)
            {
                LogService.Instance.Info(
                    $"Resending {requeued} game event(s) that were not confirmed "
                        + "on the previous connection"
                );
            }

            while (true)
            {
                // Log lines over Takaro's rate limit wait here (OutboundLedger);
                // responses and other events go past them.
                OutboundLedger.Entry head = _ledger.NextToSend();
                if (head == null)
                {
                    // Confirm what was just written instead of waiting for the
                    // next heartbeat; a duplicate after a dead link is then only
                    // possible for events written within one round trip of it.
                    if (!_ledger.NeedsAckPing || !AckPingDue())
                        return;
                    _ledger.Enqueue(
                        Newtonsoft.Json.JsonConvert.SerializeObject(
                            WebSocketMessage.CreateHeartbeat()
                        ),
                        false,
                        true
                    );
                    head = _ledger.NextToSend();
                }

                if (
                    !_session.IsConnected
                    || !_session.IsConfirmed
                    || IsInboundStale()
                    || !IsSendable(socket)
                )
                    return;

                try
                {
                    lock (_sendLock)
                    {
                        if (
                            !ReferenceEquals(socket, _webSocket)
                            || !_session.IsConnected
                            || _account != _ledgerAccount
                        )
                            return;
                        string frame = _session.WireFrame(head);
                        socket.Send(frame);
                        if (head.IsPosition)
                            LogService.Instance.Debug("Position batch sent: " + frame);
                    }
                }
                catch (Exception ex)
                {
                    _headFailureCount++;
                    LogService.Instance.Info(
                        $"Error sending WebSocket message (attempt {_headFailureCount}): "
                            + $"{ex.GetType().FullName}: {ex.Message}"
                    );
                    if (head.IsPosition)
                    {
                        _ledger.DropFailedPosition(head);
                        _headFailureCount = 0;
                        return;
                    }
                    if (IsInboundStale() || !IsSendable(socket))
                    {
                        // The link is suspect or the socket is already
                        // closing. Send failures here say nothing about the
                        // payload, so keep the backlog intact for the next
                        // connection instead of counting them toward a drop.
                        return;
                    }

                    if (_headFailureCount >= MAX_SEND_FAILURES_PER_MESSAGE)
                    {
                        // Drop this message so one poison payload cannot wedge
                        // the queue; earlier versions dropped it on the first
                        // failure, which silently lost events on every flap.
                        LogService.Instance.Warn(
                            "Dropping outbound message after "
                                + $"{MAX_SEND_FAILURES_PER_MESSAGE} failed sends"
                        );
                        _ledger.Drop(head);
                        _headFailureCount = 0;
                    }
                    return; // Back off to the next poll rather than hammering.
                }

                _ledger.MarkWritten(head);
                _headFailureCount = 0;
                _pendingOverflowLogged = false;
            }
        }

        /// <summary>
        /// A socket the watchdog is closing, or one ws-sharp no longer holds
        /// Open, cannot take a write. A late inbound frame can make the link
        /// look live again during that window, so readiness is checked on the
        /// socket itself rather than inferred from inbound traffic.
        /// </summary>
        private bool IsSendable(WebSocketSharp.WebSocket socket)
        {
            return !_session.DeadSocketClosing && socket.ReadyState == WebSocketState.Open;
        }

        private bool AckPingDue()
        {
            long now = DateTime.UtcNow.Ticks;
            if (
                now - _lastAckPingTicks
                < TimeSpan.TicksPerMillisecond * ACK_PING_MIN_INTERVAL_MILLISECONDS
            )
                return false;
            _lastAckPingTicks = now;
            return true;
        }

        private void ConnectToServer()
        {
            try
            {
                if (_shuttingDown)
                    return;

                var config = ConfigManager.Instance;
                if (!config.WebSocketEnabled)
                {
                    LogService.Instance.Info(
                        $"The Takaro connection is disabled (Enabled is false in {ConfigManager.ConfigPath})."
                    );
                    return;
                }

                // Connecting without a token only yields a socket Takaro never
                // identifies; wait for the config watcher instead.
                if (string.IsNullOrEmpty(config.RegistrationToken))
                {
                    LogBanner(
                        LogService.Instance.Warn,
                        "RegistrationToken not set, the server is not connected to Takaro.",
                        $"Paste the registration token from Takaro into {ConfigManager.ConfigPath}",
                        "and save it. The mod connects within a few seconds, no restart needed."
                    );
                    return;
                }

                // Drop any previous socket first: its receive thread can still
                // raise OnClose after we have moved on, which would otherwise
                // mark the *new* connection as dead.
                DiscardSocket();

                WebSocketSharp.WebSocket socket = new WebSocketSharp.WebSocket(config.WebSocketUrl);
                long generation = _session.BeginSocket();
                _webSocket = socket;

                // websocket-sharp swallows the real cause of a 1006: the receive
                // loop calls abort(reason, exception) which throws the exception
                // away and only reports code 1006 through OnClose, never through
                // OnError. Its own logger is the only place the exception text
                // exists, so route it into the mod log.
                AttachLibraryLogger(socket);

                socket.OnOpen += (sender, e) =>
                {
                    // An attempt abandoned at the deadline, by a config reload
                    // or by Shutdown can still finish its handshake later; the
                    // session refuses it by generation and it is never identified.
                    if (!ReferenceEquals(socket, _webSocket) || !_session.MarkOpened(generation))
                    {
                        RetireSocket(socket, "Connection attempt abandoned");
                        return;
                    }

                    LogService.Instance.Info(
                        $"WebSocket connection established ({_ledger.PendingCount} message(s) buffered)"
                    );

                    // Identify must be the first and, until it is accepted, the
                    // only frame on the wire.
                    try
                    {
                        lock (_sendLock)
                        {
                            socket.Send(
                                Newtonsoft.Json.JsonConvert.SerializeObject(
                                    WebSocketMessage.CreateIdentify(
                                        config.RegistrationToken,
                                        config.IdentityToken
                                    )
                                )
                            );
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.Error(
                            $"Failed to identify: {ex.GetType().FullName}: {ex.Message}"
                        );
                        return;
                    }

                    if (!_session.MarkIdentifySent(generation))
                        RetireSocket(socket, "Connection attempt abandoned");
                };

                socket.OnMessage += (sender, e) =>
                {
                    // Nothing may escape this handler. websocket-sharp's
                    // messagec() catches a handler exception and logs
                    // ex.ToString(); on the Mono shipped with 7D2D that walk
                    // hit an assertion in metadata.c and aborted the whole
                    // server process (signal 6) during the 0.1.6 X4d run.
                    try
                    {
                        HandleInboundFrame(socket, generation, e);
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.Info(
                            $"Error handling inbound frame: {ex.GetType().FullName}: {ex.Message}"
                        );
                    }
                };

                socket.OnError += (sender, e) =>
                {
                    LogService.Instance.Info($"WebSocket error: {e.Message}");
                    if (e.Exception != null)
                    {
                        LogService.Instance.Info(
                            $"WebSocket error detail: {Describe(e.Exception)}"
                        );
                    }
                };

                // Handled off the receive thread, under the connect lock: a
                // config change may be replacing this socket right now, and
                // a close that is already stale must not stop the new
                // connection's timers. Taking the lock on the receive thread
                // itself could deadlock against Close(), which waits for it.
                socket.OnClose += (sender, e) =>
                    ThreadPool.QueueUserWorkItem(_ => HandleClose(socket, e));

                StartConnectDeadline(socket, generation);
                var connectThread = new Thread(() => RunConnect(socket))
                {
                    IsBackground = true,
                    Name = "Takaro-WsConnect",
                };
                connectThread.Start();
            }
            catch (Exception ex)
            {
                LogService.Instance.Error($"Error connecting to WebSocket server: {ex.Message}");
                Log.Exception(ex);
                ScheduleReconnect();
            }
        }

        /// <summary>
        /// The blocking part of a connection attempt, on its own thread. A
        /// failed connect is reported through OnClose (HandleClose schedules
        /// the retry); a stalled one is ended by the connect deadline.
        /// </summary>
        private void RunConnect(WebSocketSharp.WebSocket socket)
        {
            try
            {
                socket.Connect();
            }
            catch (Exception ex)
            {
                lock (_connectLock)
                {
                    if (_shuttingDown || !ReferenceEquals(socket, _webSocket))
                        return;
                    LogService.Instance.Error(
                        $"Error connecting to WebSocket server: {ex.GetType().FullName}: {ex.Message}"
                    );
                    _webSocket = null;
                    _session.MarkDetached();
                    StopTimers();
                    ScheduleReconnect();
                }
                RetireSocket(socket, "Connect failed");
            }
        }

        private void StartConnectDeadline(WebSocketSharp.WebSocket socket, long generation)
        {
            StopConnectDeadlineTimer();
            Timer timer = null;
            timer = new Timer(
                state => OnConnectDeadline(socket, generation, timer),
                null,
                Timeout.Infinite,
                Timeout.Infinite
            );
            _connectDeadlineTimer = timer;
            // A little past the deadline, so the session agrees it has passed.
            timer.Change(
                TimeSpan.FromSeconds(CONNECT_DEADLINE_SECONDS) + TimeSpan.FromMilliseconds(250),
                Timeout.InfiniteTimeSpan
            );
        }

        /// <summary>
        /// The attempt is still not confirmed at the deadline: detach it, retry
        /// with backoff, and close its TCP connection so the thread blocked in
        /// websocket-sharp's handshake returns.
        /// </summary>
        private void OnConnectDeadline(
            WebSocketSharp.WebSocket socket,
            long generation,
            Timer timer
        )
        {
            try
            {
                lock (_connectLock)
                {
                    if (
                        _shuttingDown
                        || !ReferenceEquals(timer, _connectDeadlineTimer)
                        || !ReferenceEquals(socket, _webSocket)
                        || !_session.AttemptOverdue(generation, CONNECT_DEADLINE_SECONDS)
                    )
                        return;

                    string stage = StalledStage(socket);
                    _session.MarkClosed(out _);
                    _webSocket = null;
                    StopTimers();
                    LogService.Instance.Warn(
                        $"Connecting to Takaro stalled: {stage} did not finish within "
                            + $"{CONNECT_DEADLINE_SECONDS}s; abandoning the attempt and retrying "
                            + $"with backoff ({_ledger.PendingCount} message(s) buffered)"
                    );
                    ScheduleReconnect();
                }
                RetireSocket(socket, "Connect stalled");
            }
            catch (Exception ex)
            {
                LogService.Instance.Error(
                    $"Error abandoning a stalled connection attempt: {ex.GetType().FullName}: {ex.Message}"
                );
            }
        }

        private string StalledStage(WebSocketSharp.WebSocket socket)
        {
            if (_session.HasOpened)
                return "the identify answer";
            if (!StalledSocket.CanAbort)
                return "the connect";
            if (!StalledSocket.HasTcpConnection(socket))
                return "the TCP connect";
            return ConfigManager.Instance.WebSocketUrl.StartsWith(
                "wss:",
                StringComparison.OrdinalIgnoreCase
            )
                ? "the TLS handshake or WebSocket upgrade"
                : "the WebSocket upgrade";
        }

        /// <summary>
        /// Closes a socket that is no longer the current one, off the caller's
        /// thread and lock. An open socket gets a close frame; one still
        /// connecting has its TCP connection shut down, because websocket-sharp's
        /// own Close() waits for the connect to finish.
        /// </summary>
        private static void RetireSocket(WebSocketSharp.WebSocket socket, string reason)
        {
            if (socket == null)
                return;

            WebSocketState state = socket.ReadyState;
            if (state == WebSocketState.Closing || state == WebSocketState.Closed)
                return;

            var retire = new Thread(() => CloseWhenPossible(socket, reason))
            {
                IsBackground = true,
                Name = "Takaro-WsRetire",
            };
            retire.Start();
        }

        // A socket still New this long after it was retired never started
        // connecting (its connect thread failed first).
        private const int RETIRE_NEW_SOCKET_SECONDS = 30;

        private static void CloseWhenPossible(WebSocketSharp.WebSocket socket, string reason)
        {
            try
            {
                // While the name lookup or TCP connect is still running there is
                // no connection to shut down yet. Both end on their own (the
                // operating system's connect timeout), so this waits as long as
                // the socket is connecting and closes it the moment it can.
                for (int waited = 0; ; waited++)
                {
                    WebSocketState state = socket.ReadyState;
                    if (state == WebSocketState.Open)
                    {
                        socket.CloseAsync(CloseStatusCode.Away, reason);
                        return;
                    }
                    if (state == WebSocketState.Closing || state == WebSocketState.Closed)
                        return;
                    if (state == WebSocketState.New && waited >= RETIRE_NEW_SOCKET_SECONDS)
                        return;
                    if (StalledSocket.AbortTransport(socket))
                        return;
                    Thread.Sleep(1000);
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.Debug(
                    $"Error closing a replaced socket: {ex.GetType().FullName}: {ex.Message}"
                );
            }
        }

        /// <summary>
        /// Sends the closing handshake on a healthy socket, waiting at most
        /// SHUTDOWN_CLOSE_WAIT_MILLISECONDS, and abandons a connecting or dead
        /// one, so server exit never waits on the network.
        /// </summary>
        private static void CloseForShutdown(WebSocketSharp.WebSocket socket)
        {
            if (socket == null)
                return;

            try
            {
                if (socket.ReadyState != WebSocketState.Open)
                {
                    // Still resolving or in the TCP connect: close it once it connects.
                    if (!StalledSocket.AbortTransport(socket))
                        RetireSocket(socket, "Application shutting down");
                    LogService.Instance.Info(
                        "Shutting down while connecting to Takaro; connection attempt abandoned"
                    );
                    return;
                }

                var closer = new Thread(() =>
                {
                    try
                    {
                        socket.Close(CloseStatusCode.Normal, "Application shutting down");
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.Error(
                            $"Error closing WebSocket connection: {ex.Message}"
                        );
                    }
                })
                {
                    IsBackground = true,
                    Name = "Takaro-WsClose",
                };
                closer.Start();
                if (!closer.Join(SHUTDOWN_CLOSE_WAIT_MILLISECONDS))
                {
                    StalledSocket.AbortTransport(socket);
                    LogService.Instance.Info(
                        $"Takaro did not answer the close within {SHUTDOWN_CLOSE_WAIT_MILLISECONDS} ms; "
                            + "connection dropped"
                    );
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.Error($"Error closing WebSocket connection: {ex.Message}");
            }
        }

        private void HandleClose(WebSocketSharp.WebSocket socket, CloseEventArgs e)
        {
            try
            {
                lock (_connectLock)
                {
                    if (!ReferenceEquals(socket, _webSocket))
                        return;

                    int uptimeSeconds = _session.MarkClosed(out bool wasConfirmed);

                    LogService.Instance.Info(
                        $"WebSocket connection closed: {e.Code} - {e.Reason} "
                            + $"(clean={e.WasClean}, confirmed={wasConfirmed}, "
                            + $"uptime={uptimeSeconds}s, buffered={_ledger.PendingCount}, "
                            + $"unconfirmed={_ledger.InFlightCount})"
                    );

                    // Takaro closes a refused v1 identify with 1008 right behind the
                    // reply, and websocket-sharp can drop the reply once the close
                    // is in; the close reason is the machine-readable code.
                    if (!wasConfirmed && !_session.IdentifyRejected && e.Code == 1008)
                    {
                        LogService.Instance.Error(
                            $"Takaro closed the connection while identifying ({e.Reason}). "
                                + $"{TransportSession.RejectionAdvice(e.Reason)}; retrying with backoff"
                        );
                    }

                    StopTimers();

                    // Decided here as well as on the sender poll, which may not
                    // have run since the connection became stable.
                    if (
                        ReconnectPolicy.ClosedSessionWasStable(
                            wasConfirmed,
                            uptimeSeconds,
                            CONNECTION_STABLE_SECONDS
                        )
                    )
                        _reconnectAttempts = 0;

                    if (!_shuttingDown)
                    {
                        ScheduleReconnect();
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.Error(
                    $"Error handling a closed connection: {ex.GetType().FullName}: {ex.Message}"
                );
            }
        }

        /// <summary>
        /// The inbound-frame path, off the lambda so it can be wrapped in a
        /// catch-all (see OnMessage).
        /// </summary>
        private void HandleInboundFrame(
            WebSocketSharp.WebSocket socket,
            long generation,
            MessageEventArgs e
        )
        {
            if (!ReferenceEquals(socket, _webSocket))
                return;

            // Any frame at all - text, binary, or a pong - proves the link is
            // still carrying traffic. This is what the heartbeat watchdog
            // checks. Ping/pong and binary control traffic must never
            // reach the JSON request router.
            InboundResult result = _session.HandleInbound(generation, e.IsText, e.Data);
            switch (result.Kind)
            {
                case InboundKind.Welcome:
                    // Takaro sends {"type":"connected"} the instant it accepts the
                    // socket, *before* it has processed identify; it is not an answer.
                    LogService.Instance.Debug(
                        "Received Takaro welcome frame; waiting for the identify "
                            + "acknowledgement before releasing the backlog"
                    );
                    break;
                case InboundKind.IdentifyAccepted:
                    LogService.Instance.Info(
                        $"Takaro accepted identify: game server {result.Reply.GameServerId}, "
                            + $"protocol version {result.Reply.ProtocolVersion}"
                    );
                    ConfirmConnection("identify accepted");
                    break;
                case InboundKind.IdentifyRejected:
                    RejectIdentify(socket, result.Reply.ErrorCode, result.Reply.Reason);
                    break;
                case InboundKind.EventError:
                    LogEventError(e.Data);
                    break;
                case InboundKind.EventAck:
                    LogService.Instance.Debug("Event receipt: " + e.Data);
                    break;
                case InboundKind.Request:
                    RequestRouter.Route(e.Data);
                    break;
            }
        }

        // A rejected event is final for Takaro (the next ack covers it), except
        // "internal", where it closes the socket and the unconfirmed event is
        // resent; either way nothing is left to do here but make it visible.
        private void LogEventError(string json)
        {
            if (
                !ProtocolHandshake.TryParseEventError(
                    json,
                    out string streamId,
                    out long? seq,
                    out string code,
                    out string message
                )
            )
                return;

            LogService.Instance.Warn(
                $"Takaro rejected game event {streamId}#{seq} ({code ?? "error"}): {message}"
            );
        }

        // Config problems stop the connection outright, so they must stand out
        // in a busy server log.
        private static void LogBanner(Action<string, string> log, params string[] lines)
        {
            const string rule =
                "*************************************************************************";
            log(rule, "");
            foreach (string line in lines)
                log("  " + line, "");
            log(rule, "");
        }

        private void RejectIdentify(WebSocketSharp.WebSocket socket, string code, string reason)
        {
            LogBanner(
                LogService.Instance.Error,
                $"Takaro rejected identify ({code ?? "error"}): {reason?.TrimEnd('.')}.",
                $"{TransportSession.RejectionAdvice(code)}. Saving a corrected",
                "config reconnects within a few seconds; until then the mod retries with backoff."
            );

            try
            {
                socket.CloseAsync(CloseStatusCode.Normal, "Identify rejected");
            }
            catch (Exception ex)
            {
                LogService.Instance.Info(
                    $"Error closing a rejected socket: {ex.GetType().FullName}: {ex.Message}"
                );
            }
        }

        private static string Describe(Exception ex)
        {
            string text = $"{ex.GetType().FullName}: {ex.Message}";
            for (Exception inner = ex.InnerException; inner != null; inner = inner.InnerException)
                text += $" <- {inner.GetType().FullName}: {inner.Message}";
            return text;
        }

        private static void AttachLibraryLogger(WebSocketSharp.WebSocket socket)
        {
            try
            {
                socket.Log.Level = LogLevel.Debug;
                socket.Log.Output = (data, path) =>
                {
                    try
                    {
                        string message = data.Message ?? string.Empty;
                        if (message.Length > 2000)
                            message = message.Substring(0, 2000) + " ...(truncated)";

                        if (data.Level >= LogLevel.Warn || message.Contains("Exception"))
                            LogService.Instance.Info($"[ws-sharp {data.Level}] {message}");
                        else
                            LogService.Instance.Debug($"[ws-sharp {data.Level}] {message}");
                    }
                    catch (Exception)
                    {
                        // Never let logging kill the socket thread.
                    }
                };
            }
            catch (Exception ex)
            {
                LogService.Instance.Warn($"Could not attach websocket-sharp logger: {ex.Message}");
            }
        }

        private void StartHeartbeat()
        {
            StopHeartbeatTimer();

            _session.MarkInbound();

            _heartbeatTimer = new Timer(
                state =>
                {
                    if (!_session.IsConnected || !_session.IsConfirmed)
                        return;

                    Send(WebSocketMessage.CreateHeartbeat());
                    CheckInboundLiveness();
                },
                null,
                TimeSpan.FromSeconds(HEARTBEAT_INTERVAL_SECONDS),
                TimeSpan.FromSeconds(HEARTBEAT_INTERVAL_SECONDS)
            );
        }

        private bool IsInboundStale()
        {
            return _session.IsInboundStale(INBOUND_TIMEOUT_SECONDS);
        }

        /// <summary>
        /// A blackholed link leaves the TLS socket "open" indefinitely: writes
        /// disappear into the send buffer and websocket-sharp reports no error,
        /// so every event written into it is lost. Nothing inbound for
        /// more than INBOUND_TIMEOUT_SECONDS means the socket is dead; close it
        /// so the normal reconnect path runs and events go to the backlog
        /// instead of the void.
        /// </summary>
        private void CheckInboundLiveness(bool positionReceiptOverdue = false)
        {
            if (
                _shuttingDown
                || !_session.IsConnected
                || _session.DeadSocketClosing
                || (!positionReceiptOverdue && !IsInboundStale())
            )
                return;

            WebSocketSharp.WebSocket socket = _webSocket;
            if (socket == null)
                return;

            // Runs every sender poll; close a given socket only once.
            _session.DeadSocketClosing = true;

            LogService.Instance.Info(
                (
                    positionReceiptOverdue
                        ? "No position acknowledgement for 30s - treating socket as dead; "
                        : $"No inbound traffic for {_session.SecondsSinceInbound()}s - treating socket as dead; "
                ) + $"closing it ({_ledger.PendingCount} message(s) buffered)"
            );

            try
            {
                // Async: a close handshake on a blackholed link would block this
                // timer thread until the TCP send buffer drains.
                socket.CloseAsync(
                    CloseStatusCode.Away,
                    positionReceiptOverdue
                        ? "Position acknowledgement timeout"
                        : "No inbound traffic"
                );
            }
            catch (Exception ex)
            {
                LogService.Instance.Info(
                    $"Error closing a dead socket: {ex.GetType().FullName}: {ex.Message}"
                );
            }

            // websocket-sharp only raises OnClose once its close handshake times
            // out (5 s on a blackholed link), so the reconnect does not wait for it.
            ThreadPool.QueueUserWorkItem(_ => AbandonDeadSocket(socket));
        }

        /// <summary>
        /// Detaches a socket already found dead and reconnects at once; its own
        /// OnClose arrives later and is ignored as stale (HandleClose).
        /// </summary>
        private void AbandonDeadSocket(WebSocketSharp.WebSocket socket)
        {
            try
            {
                lock (_connectLock)
                {
                    if (_shuttingDown || !ReferenceEquals(socket, _webSocket))
                        return;

                    int uptimeSeconds = _session.MarkClosed(out bool wasConfirmed);
                    _webSocket = null;
                    LogService.Instance.Info(
                        "Dead WebSocket connection abandoned without waiting for its close "
                            + $"handshake (confirmed={wasConfirmed}, uptime={uptimeSeconds}s, "
                            + $"buffered={_ledger.PendingCount}, unconfirmed={_ledger.InFlightCount})"
                    );

                    StopTimers();
                    if (
                        ReconnectPolicy.ClosedSessionWasStable(
                            wasConfirmed,
                            uptimeSeconds,
                            CONNECTION_STABLE_SECONDS
                        )
                    )
                        _reconnectAttempts = 0;
                    ScheduleReconnect();
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.Error(
                    $"Error abandoning a dead connection: {ex.GetType().FullName}: {ex.Message}"
                );
            }
        }

        private void StopHeartbeatTimer()
        {
            if (_heartbeatTimer != null)
            {
                _heartbeatTimer.Dispose();
                _heartbeatTimer = null;
            }
        }

        private void ScheduleReconnect()
        {
            // The streak counts *consecutive* failures: it is reset only once a
            // confirmed connection has stayed up (ResetBackoffIfStable,
            // HandleClose), never merely because a socket opened, so a
            // connection that dies right after the handshake still backs off.
            int streak = _reconnectAttempts;
            _reconnectAttempts++;

            double random;
            lock (_jitter)
                random = _jitter.NextDouble();
            TimeSpan interval = ReconnectPolicy.NextDelay(
                streak,
                ConfigManager.Instance.ReconnectIntervalSeconds,
                random
            );

            LogService.Instance.Info(
                $"Scheduling reconnect attempt {_reconnectAttempts} in "
                    + $"{interval.TotalSeconds:0.000} seconds"
                    + (streak == 0 ? " (fast retry)" : $" (failure streak {streak})")
            );

            if (_reconnectTimer != null)
            {
                _reconnectTimer.Dispose();
                _reconnectTimer = null;
            }

            // A config change may replace this timer while its callback waits
            // for the lock; a replaced timer must not connect a second time.
            Timer timer = null;
            timer = new Timer(
                state =>
                {
                    lock (_connectLock)
                    {
                        if (!ReferenceEquals(_reconnectTimer, timer))
                            return;
                        ConnectToServer();
                    }
                },
                null,
                Timeout.Infinite,
                Timeout.Infinite
            );
            _reconnectTimer = timer;
            timer.Change(interval, Timeout.InfiniteTimeSpan);
        }

        private void StopConnectDeadlineTimer()
        {
            if (_connectDeadlineTimer != null)
            {
                _connectDeadlineTimer.Dispose();
                _connectDeadlineTimer = null;
            }
        }

        private void StopTimers()
        {
            StopHeartbeatTimer();
            StopConnectDeadlineTimer();

            if (_reconnectTimer != null)
            {
                _reconnectTimer.Dispose();
                _reconnectTimer = null;
            }
        }

        /// <summary>
        /// Detaches the current socket and closes it in the background, without
        /// touching the pending outbound backlog.
        /// </summary>
        private void DiscardSocket()
        {
            WebSocketSharp.WebSocket previous = _webSocket;
            if (previous == null)
                return;

            _webSocket = null;
            _session.MarkDetached();
            RetireSocket(previous, "Reconnecting");
        }
    }
}
