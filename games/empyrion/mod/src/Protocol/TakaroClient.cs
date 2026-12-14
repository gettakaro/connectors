using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TakaroEmpyrion.Protocol
{
    /// <summary>One WebSocket connection. Abstracted so tests can run against a fake Takaro.</summary>
    public interface IWsConnection : IDisposable
    {
        /// <summary>Should give up after timeout, but TakaroClient does not rely on it (see ConnectDeadline).</summary>
        void Connect(Uri uri, TimeSpan timeout);
        void Send(string text);
        /// <summary>Blocks for the next text frame; returns null when the socket closed.</summary>
        string Receive();
        void Abort();
    }

    public sealed class ClientWsConnection : IWsConnection
    {
        readonly ClientWebSocket _ws = new ClientWebSocket();
        readonly byte[] _buf = new byte[1 << 16];

        public void Connect(Uri uri, TimeSpan timeout)
        {
            _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            var cts = new CancellationTokenSource(timeout);
            Task t = _ws.ConnectAsync(uri, cts.Token);
            // Under the game's Mono on Wine a refused connect can leave this task pending forever with the token
            // ignored, so wait with a timeout instead of GetResult and abort the socket when it runs out.
            if (!WaitBounded(t, timeout)) { Abort(); throw new TimeoutException("connect did not finish within " + (int)timeout.TotalSeconds + "s"); }
            cts.Dispose();
        }

        /// <summary>True when the task finished within timeout (rethrowing its failure); false when it is still pending.</summary>
        public static bool WaitBounded(Task t, TimeSpan timeout)
        {
            bool finished;
            try { finished = t.Wait(timeout); }
            catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerException ?? e).Throw(); throw; }
            if (!finished) t.ContinueWith(x => { var ignored = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            return finished;
        }

        public void Send(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token).GetAwaiter().GetResult();
        }

        public string Receive()
        {
            var sb = new StringBuilder();
            while (true)
            {
                WebSocketReceiveResult r = _ws.ReceiveAsync(new ArraySegment<byte>(_buf), CancellationToken.None).GetAwaiter().GetResult();
                if (r.MessageType == WebSocketMessageType.Close) return null;
                sb.Append(Encoding.UTF8.GetString(_buf, 0, r.Count));
                if (r.EndOfMessage) return sb.ToString();
            }
        }

        public void Abort() { try { _ws.Abort(); } catch (Exception) { } }
        public void Dispose() { try { _ws.Dispose(); } catch (Exception) { } }
    }

    public sealed class ClientOptions
    {
        public string Url;
        public string IdentityToken;
        public string RegistrationToken;
        public string ServerName;
        /// <summary>Takaro answers every ping with a pong, so this also bounds the silence on a healthy link.</summary>
        public TimeSpan PingInterval = TimeSpan.FromSeconds(10);
        /// <summary>No inbound frame for this long (three missed pongs) means the socket is dead even if TCP says open.</summary>
        public TimeSpan InboundTimeout = TimeSpan.FromSeconds(30);
        public TimeSpan IdentifyDeadline = TimeSpan.FromSeconds(20);
        /// <summary>
        /// Hard limit for one connect attempt (TCP, TLS, WebSocket upgrade). The attempt runs on its own thread; when it
        /// has not returned by then it is aborted and abandoned, and the next attempt follows the normal backoff.
        /// </summary>
        public TimeSpan ConnectDeadline = TimeSpan.FromSeconds(20);
        /// <summary>Extra time the connection itself gets to honour ConnectDeadline before the client abandons it.</summary>
        public TimeSpan ConnectGrace = TimeSpan.FromSeconds(5);
        public TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
        /// <summary>How long a connection must stay identified before the failure streak resets (see ReconnectPolicy).</summary>
        public TimeSpan StableAfter = TimeSpan.FromSeconds(10);
        public int OutboxCapacity = 500;
        /// <summary>When set, identify offers protocol versions [0, 1] with this Capability Manifest.</summary>
        public Func<JArray> Manifest;
        /// <summary>When set, identify names the game and the connector.</summary>
        public GameProfile Profile;

        /// <summary>Monotonic time used for position receipt spacing and its acknowledgement deadline.</summary>
        public Func<TimeSpan> PositionClock = () => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    }

    public sealed class InboundRequest
    {
        public string RequestId;
        public string Action;
        public JToken RawArgs;
    }

    /// <summary>
    /// Owns the Takaro connection: connect, identify, heartbeat, reconnect (ReconnectPolicy), and one
    /// sender thread (ClientWebSocket allows one outstanding send). Game events raised while the link is
    /// down wait in a bounded outbox and are flushed after the next identify. Carries no game symbols.
    ///
    /// Protocol v1 (when a manifest is configured and Takaro picks it): events carry this process's streamId
    /// and a seq that only grows; each stays buffered until Takaro's eventAck covers it and is resent after a
    /// reconnect (Takaro dedupes on streamId+seq). Failed requests answer as a response with error {code, message}.
    /// </summary>
    public sealed class TakaroClient
    {
        readonly Func<IWsConnection> _factory;
        readonly ClientOptions _opt;
        readonly ILog _log;
        readonly Action<InboundRequest> _onRequest;
        readonly Random _rng = new Random();

        readonly BlockingCollection<string> _sendQueue = new BlockingCollection<string>();
        readonly Queue<PendingEvent> _outbox = new Queue<PendingEvent>();
        readonly LinkedList<PendingEvent> _unacked = new LinkedList<PendingEvent>();
        readonly object _outboxLock = new object();
        readonly string _streamId = Guid.NewGuid().ToString();
        long _seq;
        const string PositionMarker = "\0position";
        string _positionStreamId;
        long _positionSeq;
        string _latestPositionFrame;
        IWsConnection _positionConnection;
        string _positionMarker;
        long _connectionEpoch, _pendingPositionSeq, _positionReadTicket, _reservedPositionTicket, _reservedPositionEpoch;
        bool _positionSampling, _positionTimedOut;
        TimeSpan _nextPositionAt, _positionPendingAt;
        volatile int _protocolVersion;

        sealed class PendingEvent
        {
            public long Seq;
            public string Type;
            public JObject Data;
        }

        volatile IWsConnection _conn;
        volatile bool _identified;
        volatile bool _stopping;
        volatile bool _rejected;
        readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        int _abandonedConnects;
        DateTime _lastInbound = DateTime.UtcNow;
        volatile IWsConnection _deadLink;
        // UTC ticks when the oldest ping still without any inbound frame after it was written to the socket (0: none).
        long _unansweredPingSince;
        const string PingFrame = "{\"type\":\"ping\"}";
        Thread _loop, _sender, _heart;

        public string GameServerId { get; private set; }
        public bool Identified { get { return _identified; } }
        public int Reconnects { get; private set; }
        public int DroppedEvents { get; private set; }
        /// <summary>Connect attempts that overran ConnectDeadline and whose thread has not returned yet.</summary>
        public int AbandonedConnects { get { return Volatile.Read(ref _abandonedConnects); } }
        /// <summary>The version Takaro chose for the current connection (0 until identified).</summary>
        public int ProtocolVersion { get { return _protocolVersion; } }
        public string StreamId { get { return _streamId; } }
        public int UnackedEvents { get { lock (_outboxLock) return _unacked.Count; } }

        public TakaroClient(Func<IWsConnection> factory, ClientOptions opt, ILog log, Action<InboundRequest> onRequest)
        {
            _factory = factory; _opt = opt; _log = log; _onRequest = onRequest;
        }

        public void Start()
        {
            _loop = new Thread(RunLoop) { IsBackground = true, Name = "takaro-ws" };
            _sender = new Thread(RunSender) { IsBackground = true, Name = "takaro-send" };
            _heart = new Thread(RunHeartbeat) { IsBackground = true, Name = "takaro-heartbeat" };
            _loop.Start(); _sender.Start(); _heart.Start();
        }

        /// <summary>Returns at once: a connect in progress is left to the run loop, which wakes on the stop signal.</summary>
        public void Stop()
        {
            _stopping = true;
            _stopEvent.Set();
            IWsConnection c = _conn;
            if (c != null) c.Abort();
            _sendQueue.CompleteAdding();
        }

        public void SendResponse(string requestId, JToken payload)
        {
            Enqueue(new JObject { ["type"] = "response", ["requestId"] = requestId, ["payload"] = payload ?? JValue.CreateNull() });
        }

        /// <summary>v0: an error frame. v1: a response carrying error {code, message}.</summary>
        public void SendError(string requestId, string message, string code = ErrorCodes.GameError)
        {
            if (_protocolVersion >= 1)
            {
                Enqueue(new JObject
                {
                    ["type"] = "response", ["requestId"] = requestId, ["payload"] = JValue.CreateNull(),
                    ["error"] = new JObject { ["code"] = code ?? ErrorCodes.Internal, ["message"] = message },
                });
                return;
            }
            Enqueue(new JObject { ["type"] = "error", ["requestId"] = requestId, ["payload"] = new JObject { ["error"] = message } });
        }

        /// <summary>Replaces the Capability Manifest on a v1 connection (a new planet got terrain). False on v0.</summary>
        public bool SendCapabilities()
        {
            if (_opt.Manifest == null || !_identified || _protocolVersion < 1) return false;
            Enqueue(new JObject { ["type"] = "capabilities", ["requestId"] = Guid.NewGuid().ToString(), ["payload"] = new JObject { ["capabilities"] = _opt.Manifest() } });
            return true;
        }

        public void SendGameEvent(string type, JObject data)
        {
            var ev = new PendingEvent { Type = type, Data = data };
            lock (_outboxLock)
            {
                if (_identified && _conn != null) { Dispatch(ev); return; }
                if (_outbox.Count >= _opt.OutboxCapacity) { _outbox.Dequeue(); DroppedEvents++; }
                _outbox.Enqueue(ev);
            }
        }

        /// <summary>Reserves one fresh game read and captures the connection that requested it.</summary>
        public bool TryBeginPositionSnapshot(out long token)
        {
            lock (_outboxLock)
            {
                token = 0;
                if (_stopping || !_identified || _protocolVersion != 1 || _conn == null || _positionSampling
                    || _pendingPositionSeq != 0 || _positionTimedOut || _opt.PositionClock() < _nextPositionAt) return false;
                _positionSampling = true;
                token = _reservedPositionTicket = ++_positionReadTicket;
                _reservedPositionEpoch = _connectionEpoch;
                _nextPositionAt = _opt.PositionClock() + TimeSpan.FromSeconds(Capabilities.PositionIntervalSeconds);
                return true;
            }
        }

        public void CancelPositionSnapshot(long token)
        {
            lock (_outboxLock)
                if (token == _reservedPositionTicket) _positionSampling = false;
        }

        /// <summary>Queues a complete snapshot only on the connection that reserved its read.</summary>
        public bool SendPositionSnapshot(long token, JObject data)
        {
            lock (_outboxLock)
            {
                if (token != _reservedPositionTicket || _reservedPositionEpoch != _connectionEpoch) return false;
                if (!_positionSampling) return false;
                _positionSampling = false;
                if (_stopping || !_identified || _protocolVersion != 1 || _conn == null
                    || !(data?["positions"] is JArray positions) || positions.Count > 1000) return false;
                long seq = ++_positionSeq;
                var payload = new JObject
                {
                    ["type"] = "player-positions", ["data"] = data,
                    ["streamId"] = _positionStreamId, ["seq"] = seq
                };
                _latestPositionFrame = Serialize(new JObject { ["type"] = "gameEvent", ["payload"] = payload });
                _positionConnection = _conn;
                _pendingPositionSeq = seq;
                _positionPendingAt = _opt.PositionClock();
                _positionMarker = PositionMarker + _connectionEpoch + ":" + seq;
                try { _sendQueue.Add(_positionMarker); return true; }
                catch (InvalidOperationException) { ResetPositions(); return false; }
            }
        }

        void ResetPositions()
        {
            _latestPositionFrame = null;
            _positionConnection = null;
            _positionMarker = null;
            _pendingPositionSeq = 0;
            _positionSampling = false;
            _reservedPositionTicket = 0;
            _reservedPositionEpoch = 0;
            _positionTimedOut = false;
            _nextPositionAt = _opt.PositionClock() + TimeSpan.FromSeconds(Capabilities.PositionIntervalSeconds);
        }

        bool ConfirmPosition(JObject payload, string sequenceKey)
        {
            if (payload == null || payload[sequenceKey]?.Type != JTokenType.Integer) return false;
            lock (_outboxLock)
            {
                if (_protocolVersion != 1 || (string)payload["streamId"] != _positionStreamId
                    || _pendingPositionSeq == 0 || (long)payload[sequenceKey] != _pendingPositionSeq) return false;
                _pendingPositionSeq = 0;
                _positionConnection = null;
                _nextPositionAt = _opt.PositionClock() + TimeSpan.FromSeconds(Capabilities.PositionIntervalSeconds);
                return true;
            }
        }

        /// <summary>Queues one event for the socket; on v1 numbers it and keeps it until acked. Caller holds _outboxLock.</summary>
        void Dispatch(PendingEvent ev)
        {
            var payload = new JObject { ["type"] = ev.Type, ["data"] = ev.Data };
            if (_protocolVersion >= 1)
            {
                if (ev.Seq == 0)
                {
                    ev.Seq = ++_seq;
                    _unacked.AddLast(ev);
                    if (_unacked.Count > _opt.OutboxCapacity) { _unacked.RemoveFirst(); DroppedEvents++; }
                }
                payload["streamId"] = _streamId;
                payload["seq"] = ev.Seq;
            }
            try { _sendQueue.Add(Serialize(new JObject { ["type"] = "gameEvent", ["payload"] = payload })); }
            catch (InvalidOperationException) { }
        }

        void Acknowledge(JToken payload)
        {
            if (ConfirmPosition(payload as JObject, "upTo")) return;
            if (!(payload is JObject p) || (string)p["streamId"] != _streamId || p["upTo"]?.Type != JTokenType.Integer) return;
            long upTo = (long)p["upTo"];
            lock (_outboxLock)
                while (_unacked.First != null && _unacked.First.Value.Seq <= upTo) _unacked.RemoveFirst();
        }

        void Enqueue(JObject msg)
        {
            if (!_identified) return; // a reply for a dead socket's request has nowhere to go
            try { _sendQueue.Add(Serialize(msg)); } catch (InvalidOperationException) { }
        }

        static string Serialize(JObject o) { return o.ToString(Formatting.None); }

        void RunSender()
        {
            foreach (string queued in _sendQueue.GetConsumingEnumerable())
            {
                string frame = queued;
                IWsConnection positionConnection = null;
                if (queued.StartsWith(PositionMarker, StringComparison.Ordinal))
                {
                    lock (_outboxLock)
                    {
                        if (queued != _positionMarker) continue;
                        frame = _latestPositionFrame;
                        positionConnection = _positionConnection;
                        _latestPositionFrame = null;
                        _positionMarker = null;
                    }
                    if (frame == null || !_identified || _protocolVersion != 1 || positionConnection != _conn) continue;
                }
                IWsConnection c = _conn;
                // Before identifyResponse Takaro drops the socket on anything but identify; v1 events come back from _unacked.
                if (c == null || !_identified || (positionConnection != null && positionConnection != c)) continue;
                try
                {
                    c.Send(frame);
                    if (frame == PingFrame) Interlocked.CompareExchange(ref _unansweredPingSince, DateTime.UtcNow.Ticks, 0);
                    _log.Debug("SEND " + LogText.Clip(frame));
                }
                catch (Exception e)
                {
                    _log.Warn("send failed: " + e.GetType().Name + ": " + e.Message);
                    c.Abort();
                }
            }
        }

        /// <summary>
        /// Checks the link once a second (or every PingInterval when shorter). The link is dead when nothing came in
        /// for InboundTimeout and a ping that really left the socket has gone unanswered for InboundTimeout minus one
        /// PingInterval, so pings stuck behind a burst of queued frames never close a healthy socket. A dead socket is
        /// closed and reconnects like any other drop.
        /// </summary>
        void RunHeartbeat()
        {
            TimeSpan tick = _opt.PingInterval < TimeSpan.FromSeconds(1) ? _opt.PingInterval : TimeSpan.FromSeconds(1);
            DateTime lastPing = DateTime.MinValue;
            while (!_stopping)
            {
                Thread.Sleep(tick);
                IWsConnection c = _conn;
                if (c == null || !_identified) { lastPing = DateTime.MinValue; continue; }
                bool positionExpired;
                lock (_outboxLock)
                {
                    positionExpired = _pendingPositionSeq != 0 && !_positionTimedOut && _positionConnection == c
                        && _opt.PositionClock() - _positionPendingAt >= TimeSpan.FromSeconds(30);
                    if (positionExpired) _positionTimedOut = true;
                }
                if (positionExpired)
                {
                    _log.Warn("no player-positions eventAck for 30s, reconnecting for a fresh snapshot");
                    _deadLink = c;
                    c.Abort();
                    continue;
                }
                DateTime now = DateTime.UtcNow;
                long pingSince = Interlocked.Read(ref _unansweredPingSince);
                if (now - _lastInbound > _opt.InboundTimeout && pingSince != 0
                    && now - new DateTime(pingSince, DateTimeKind.Utc) >= _opt.InboundTimeout - _opt.PingInterval)
                {
                    _log.Warn("no frame from Takaro for " + (int)(now - _lastInbound).TotalSeconds + "s (inbound timeout " + (int)_opt.InboundTimeout.TotalSeconds + "s), closing the dead link");
                    _deadLink = c;
                    c.Abort();
                    continue;
                }
                if (lastPing == DateTime.MinValue) lastPing = now; // first ping one interval after identify
                if (now - lastPing < _opt.PingInterval) continue;
                lastPing = now;
                try { _sendQueue.Add(PingFrame); } catch (InvalidOperationException) { }
            }
        }

        void RunLoop()
        {
            var policy = new ReconnectPolicy(_opt.StableAfter, _opt.MaxBackoff);
            while (!_stopping)
            {
                DateTime connectedAt = DateTime.MinValue, endedAt = DateTime.MinValue;
                IWsConnection c = null;
                try
                {
                    c = _factory();
                    if (!ConnectBounded(c)) { c = null; throw new ConnectAbandonedException(); }
                    _lastInbound = DateTime.UtcNow;
                    Interlocked.Exchange(ref _unansweredPingSince, 0);
                    lock (_outboxLock) { _conn = c; ++_connectionEpoch; ResetPositions(); }
                    DateTime deadline = DateTime.UtcNow + _opt.IdentifyDeadline;
                    IWsConnection watched = c;
                    var watchdog = new Timer(_ => { if (!_identified && DateTime.UtcNow >= deadline) watched.Abort(); }, null, _opt.IdentifyDeadline, Timeout.InfiniteTimeSpan);
                    try
                    {
                        c.Send(Serialize(BuildIdentify()));
                        _log.Info("connected to " + _opt.Url + ", identify sent");
                        while (!_stopping)
                        {
                            string text = c.Receive();
                            if (text == null) { _log.Warn("Takaro closed the connection"); break; }
                            _lastInbound = DateTime.UtcNow;
                            Interlocked.Exchange(ref _unansweredPingSince, 0);
                            if (HandleFrame(text) && connectedAt == DateTime.MinValue) connectedAt = DateTime.UtcNow;
                        }
                    }
                    finally { watchdog.Dispose(); }
                }
                catch (Exception e)
                {
                    if (!_stopping && !_rejected && _deadLink != c && !(e is ConnectAbandonedException)) _log.Warn("connection error: " + e.GetType().Name + ": " + LogText.Clip(e.Message));
                }
                finally
                {
                    endedAt = DateTime.UtcNow; // before teardown, so a slow Abort/Dispose does not count as stable time
                    lock (_outboxLock)
                    {
                        _identified = false;
                        _protocolVersion = 0;
                        _rejected = false;
                        _conn = null;
                        ResetPositions();
                    }
                    if (c != null) { c.Abort(); c.Dispose(); }
                }
                _deadLink = null;
                if (_stopping) break;
                Reconnects++;
                TimeSpan? identifiedFor = connectedAt == DateTime.MinValue ? (TimeSpan?)null : endedAt - connectedAt;
                TimeSpan wait = policy.OnConnectionEnded(identifiedFor, _rng.NextDouble());
                _log.Info("reconnecting in " + wait.TotalSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "s (attempt " + policy.Failures
                          + (identifiedFor.HasValue ? ", previous connection identified for " + (int)identifiedFor.Value.TotalSeconds + "s" : ", previous attempt never identified") + ")");
                _stopEvent.WaitOne(wait);
            }
        }

        /// <summary>
        /// Runs c.Connect on its own thread and waits at most ConnectDeadline + ConnectGrace, or until Stop. True when
        /// connected; rethrows the connect failure. False when it overran (the attempt is abandoned: its socket is
        /// aborted and disposed off this thread, so a hung Abort cannot stall the loop either) or the client stopped.
        /// </summary>
        bool ConnectBounded(IWsConnection c)
        {
            var uri = new Uri(_opt.Url);
            var done = new ManualResetEvent(false);
            Exception failure = null;
            int state = 0; // 0 running, 1 finished in time, 2 abandoned
            var t = new Thread(() =>
            {
                try { c.Connect(uri, _opt.ConnectDeadline); }
                catch (Exception e) { failure = e; }
                if (Interlocked.CompareExchange(ref state, 1, 0) == 0) { done.Set(); return; }
                // Abandoned: whatever the connect did, this socket is no longer wanted.
                try { c.Abort(); c.Dispose(); } catch (Exception) { }
                int left = Interlocked.Decrement(ref _abandonedConnects);
                _log.Info("an abandoned connect attempt returned " + (failure == null ? "after all" : "with " + failure.GetType().Name) + " (" + left + " still pending)");
            }) { IsBackground = true, Name = "takaro-connect" };
            t.Start();
            int which = WaitHandle.WaitAny(new WaitHandle[] { done, _stopEvent }, _opt.ConnectDeadline + _opt.ConnectGrace);
            // Count before claiming the attempt, so the connect thread's decrement can never run first.
            int pending = which == 0 ? 0 : Interlocked.Increment(ref _abandonedConnects);
            if (which != 0 && Interlocked.CompareExchange(ref state, 2, 0) != 0) Interlocked.Decrement(ref _abandonedConnects);
            else if (which != 0)
            {
                if (!_stopping)
                    _log.Warn("connect to " + _opt.Url + " did not finish within " + (int)(_opt.ConnectDeadline + _opt.ConnectGrace).TotalSeconds
                              + "s, abandoning it (" + pending + " abandoned attempt" + (pending == 1 ? "" : "s") + " pending)");
                ThreadPool.QueueUserWorkItem(_ => { try { c.Abort(); } catch (Exception) { } });
                return false;
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            return true;
        }

        JObject BuildIdentify()
        {
            var p = new JObject { ["identityToken"] = _opt.IdentityToken, ["name"] = _opt.ServerName };
            if (!string.IsNullOrEmpty(_opt.RegistrationToken)) p["registrationToken"] = _opt.RegistrationToken;
            _opt.Profile?.AddToIdentify(p);
            if (_opt.Manifest != null)
            {
                p["protocolVersions"] = new JArray(Capabilities.OfferedVersions);
                p["capabilities"] = _opt.Manifest();
            }
            return new JObject { ["type"] = "identify", ["payload"] = p };
        }

        /// <summary>Returns true when this frame confirmed the identify.</summary>
        bool HandleFrame(string text)
        {
            JObject msg;
            try { msg = JObject.Parse(text); }
            catch (Exception) { _log.Warn("unparseable frame: " + LogText.Clip(text)); return false; }
            string type = (string)msg["type"];
            if (type != "pong") _log.Debug("RECV " + LogText.Clip(text));
            switch (type)
            {
                case "identifyResponse":
                    // v0 puts a refusal in payload.error, v1 in a top-level error (and then closes the socket).
                    JObject payload = msg["payload"] as JObject;
                    JToken err = payload?["error"];
                    if (err == null || err.Type == JTokenType.Null) err = msg["error"];
                    if (err != null && err.Type != JTokenType.Null)
                    {
                        string why = err is JObject eo ? ((string)eo["message"] ?? eo.ToString(Formatting.None)) : err.ToString();
                        string hint = why.Contains("409")
                            ? " - Takaro already has a game server with this SERVER_NAME under a different IDENTITY_TOKEN; restore the old IDENTITY_TOKEN or pick a new SERVER_NAME"
                            : why.Contains("401") || why.Contains("403") ? " - check REGISTRATION_TOKEN" : "";
                        _log.Error("Takaro rejected identify: " + LogText.Clip(why, 200) + hint);
                        _rejected = true;
                        _conn?.Abort();
                        return false;
                    }
                    GameServerId = (string)payload?["gameServerId"];
                    JToken version = payload?["protocolVersion"];
                    _protocolVersion = _opt.Manifest != null && version != null && version.Type == JTokenType.Integer && (int)version == 1 ? 1 : 0;
                    lock (_outboxLock)
                    {
                        _positionStreamId = Guid.NewGuid().ToString();
                        _positionSeq = 0;
                        ResetPositions();
                        _identified = true;
                        FlushOutbox();
                    }
                    _log.Info("identified as game server " + GameServerId + ", protocol version " + _protocolVersion);
                    return true;
                case "request":
                    var req = new InboundRequest
                    {
                        RequestId = (string)msg["requestId"],
                        Action = (string)msg["payload"]?["action"],
                        RawArgs = msg["payload"]?["args"],
                    };
                    try { _onRequest(req); }
                    catch (Exception e) { _log.Error("request dispatch threw: " + e); SendError(req.RequestId, "internal error"); }
                    return false;
                case "error":
                    _log.Warn("Takaro reported an error: " + LogText.Clip(text));
                    return false;
                case "eventAck":
                    Acknowledge(msg["payload"]);
                    return false;
                case "eventError":
                    ConfirmPosition(msg["payload"] as JObject, "seq");
                    // Takaro refused one numbered event (validation); it is acknowledged too, so it is not resent.
                    _log.Warn("Takaro rejected an event: " + LogText.Clip(text));
                    return false;
                case "capabilitiesResponse":
                    if (msg["error"] != null && msg["error"].Type != JTokenType.Null) _log.Error("Takaro rejected the capability manifest: " + LogText.Clip(msg["error"].ToString(Formatting.None)));
                    else _log.Info("Takaro accepted the updated capability manifest");
                    return false;
                case "ping":
                    try { _sendQueue.Add("{\"type\":\"pong\"}"); } catch (InvalidOperationException) { }
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>After identify: unacked v1 events first (same seq), then events raised while offline. Caller holds _outboxLock.</summary>
        void FlushOutbox()
        {
            int resend = _unacked.Count, queued = _outbox.Count;
            if (resend + queued > 0) _log.Info("flushing " + queued + " queued game events" + (resend > 0 ? ", resending " + resend + " unacknowledged" : ""));
            var again = new List<PendingEvent>(_unacked);
            if (_protocolVersion < 1) _unacked.Clear();
            foreach (PendingEvent ev in again) Dispatch(ev);
            while (_outbox.Count > 0) Dispatch(_outbox.Dequeue());
        }
    }

    /// <summary>The connect attempt overran its deadline and was abandoned (already logged).</summary>
    sealed class ConnectAbandonedException : Exception { }

    public interface ILog
    {
        void Debug(string s);
        void Info(string s);
        void Warn(string s);
        void Error(string s);
    }

    public static class LogText
    {
        public static string Clip(string s, int max = 600)
        {
            if (s == null) return "";
            s = System.Text.RegularExpressions.Regex.Replace(s, "(\"(?:registrationToken|identityToken)\"\\s*:\\s*\")[^\"]*", "$1<redacted>");
            return s.Length > max ? s.Substring(0, max) + "…(" + s.Length + ")" : s;
        }
    }
}
