using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TakaroSpaceEngineers.Protocol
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
        /// <summary>
        /// Events kept while the link is down, and events waiting for the socket while it is up. Beyond it the oldest
        /// offline event, or the newest event for a slow socket, is dropped and counted in DroppedEvents.
        /// </summary>
        public int OutboxCapacity = 500;
        /// <summary>When set, identify offers protocol versions [0, 1] with this Capability Manifest.</summary>
        public Func<JArray> Manifest;
        /// <summary>When set, identify names the game and the connector.</summary>
        public GameProfile Profile;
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

        readonly BlockingCollection<OutFrame> _sendQueue;
        // Event frames in _sendQueue not yet taken by the sender, bounded by OutboxCapacity.
        int _queuedEvents;
        int _dropStreak;
        // Bumped when a connection is identified and when it ends: a frame queued for an older connection is not sent.
        int _generation;
        readonly Queue<PendingEvent> _outbox = new Queue<PendingEvent>();
        readonly LinkedList<PendingEvent> _unacked = new LinkedList<PendingEvent>();
        readonly object _outboxLock = new object();
        readonly string _streamId = Guid.NewGuid().ToString();
        long _seq;
        volatile int _protocolVersion;

        sealed class PendingEvent
        {
            public long Seq;
            public string Type;
            public JObject Data;
        }

        /// <summary>One frame for the sender, bound to the connection generation it was queued for.</summary>
        sealed class OutFrame
        {
            public string Text;
            public int Generation;
            public bool IsEvent;
            /// <summary>True once the frame was written to the socket, false when it was dropped.</summary>
            public TaskCompletionSource<bool> Written;

            public void Done(bool written) { Written?.TrySetResult(written); }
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
            // Room for a full outbox resent plus as many new events, and the responses and pings around them.
            _sendQueue = new BlockingCollection<OutFrame>(2 * Math.Max(1, opt.OutboxCapacity) + 256);
        }

        public void Start()
        {
            _loop = new Thread(RunLoop) { IsBackground = true, Name = "takaro-ws" };
            _sender = new Thread(RunSender) { IsBackground = true, Name = "takaro-send" };
            _heart = new Thread(RunHeartbeat) { IsBackground = true, Name = "takaro-heartbeat" };
            _loop.Start(); _sender.Start(); _heart.Start();
        }

        /// <summary>Waits until every queued event has been acknowledged by Takaro, or the timeout passes.</summary>
        public bool Drain(TimeSpan timeout)
        {
            DateTime until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                lock (_outboxLock) if (_outbox.Count == 0 && _unacked.Count == 0) return true;
                Thread.Sleep(50);
            }
            return false;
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

        /// <summary>The task is true once the response was written to the socket, false when it could not be sent.</summary>
        public Task<bool> SendResponse(string requestId, JToken payload)
        {
            return Enqueue(new JObject { ["type"] = "response", ["requestId"] = requestId, ["payload"] = payload ?? JValue.CreateNull() });
        }

        /// <summary>v0: an error frame. v1: a response carrying error {code, message}.</summary>
        public Task<bool> SendError(string requestId, string message, string code = ErrorCodes.GameError)
        {
            if (_protocolVersion >= 1)
            {
                return Enqueue(new JObject
                {
                    ["type"] = "response", ["requestId"] = requestId, ["payload"] = JValue.CreateNull(),
                    ["error"] = new JObject { ["code"] = code ?? ErrorCodes.Internal, ["message"] = message },
                });
            }
            return Enqueue(new JObject { ["type"] = "error", ["requestId"] = requestId, ["payload"] = new JObject { ["error"] = message } });
        }

        /// <summary>Replaces the Capability Manifest on a v1 connection (something it declares changed). False on v0.</summary>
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

        /// <summary>
        /// Queues one event for the socket; on v1 numbers it and keeps it until acked. A new event that finds
        /// OutboxCapacity event frames still waiting for a slow socket is dropped before it gets a seq, so the stream
        /// has no gap. Resent events are bounded by _unacked and always queued. Caller holds _outboxLock.
        /// </summary>
        void Dispatch(PendingEvent ev)
        {
            if (ev.Seq == 0 && Volatile.Read(ref _queuedEvents) >= _opt.OutboxCapacity)
            {
                DroppedEvents++;
                if (++_dropStreak == 1 || _dropStreak % 100 == 0)
                    _log.Warn("Takaro is not taking events fast enough (" + _opt.OutboxCapacity + " waiting): dropped a " + ev.Type + " event, "
                              + DroppedEvents + " dropped in total");
                return;
            }
            _dropStreak = 0;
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
            var frame = new OutFrame { Text = Serialize(new JObject { ["type"] = "gameEvent", ["payload"] = payload }), Generation = _generation, IsEvent = true };
            Interlocked.Increment(ref _queuedEvents);
            if (!TryQueue(frame)) { Interlocked.Decrement(ref _queuedEvents); DroppedEvents++; _log.Warn("send queue full: dropped a " + ev.Type + " event"); }
        }

        bool TryQueue(OutFrame frame)
        {
            try { if (_sendQueue.TryAdd(frame)) return true; }
            catch (InvalidOperationException) { }
            frame.Done(false);
            return false;
        }

        void Acknowledge(JToken payload)
        {
            if (!(payload is JObject p) || (string)p["streamId"] != _streamId || p["upTo"]?.Type != JTokenType.Integer) return;
            long upTo = (long)p["upTo"];
            lock (_outboxLock)
                while (_unacked.First != null && _unacked.First.Value.Seq <= upTo) _unacked.RemoveFirst();
        }

        Task<bool> Enqueue(JObject msg)
        {
            var frame = new OutFrame { Text = Serialize(msg), Generation = Volatile.Read(ref _generation), Written = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
            if (!_identified) { frame.Done(false); return frame.Written.Task; } // a reply for a dead socket's request has nowhere to go
            if (!TryQueue(frame)) _log.Error("send queue full: dropped " + (string)msg["type"] + " " + (string)msg["requestId"]);
            return frame.Written.Task;
        }

        /// <summary>A control frame (ping, pong) for the current connection; dropped silently when the queue is full.</summary>
        void QueueControl(string text) { TryQueue(new OutFrame { Text = text, Generation = Volatile.Read(ref _generation) }); }

        static string Serialize(JObject o) { return o.ToString(Formatting.None); }

        void RunSender()
        {
            foreach (OutFrame frame in _sendQueue.GetConsumingEnumerable())
            {
                if (frame.IsEvent) Interlocked.Decrement(ref _queuedEvents);
                IWsConnection c = _conn;
                // Before identifyResponse Takaro drops the socket on anything but identify. A frame queued for an earlier
                // connection is stale: v1 events come back from _unacked in order after the identify.
                if (c == null || !_identified || frame.Generation != Volatile.Read(ref _generation)) { frame.Done(false); continue; }
                try
                {
                    c.Send(frame.Text);
                    if (frame.Text == PingFrame) Interlocked.CompareExchange(ref _unansweredPingSince, DateTime.UtcNow.Ticks, 0);
                    _log.Debug("SEND " + LogText.Clip(frame.Text));
                    frame.Done(true);
                }
                catch (Exception e)
                {
                    frame.Done(false);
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
                QueueControl(PingFrame);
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
                    _conn = c;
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
                    _identified = false;
                    Interlocked.Increment(ref _generation);
                    _protocolVersion = 0;
                    _rejected = false;
                    _conn = null;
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

        /// <summary>Returns true when this frame confirmed the identify. A frame it cannot read is logged, never fatal to the link.</summary>
        bool HandleFrame(string text)
        {
            JObject msg;
            try { msg = JObject.Parse(text); }
            catch (Exception) { _log.Warn("unparseable frame: " + LogText.Clip(text)); return false; }
            try { return HandleMessage(msg, text); }
            catch (Exception e) { _log.Error("could not handle frame (" + e.GetType().Name + ": " + e.Message + "): " + LogText.Clip(text)); return false; }
        }

        bool HandleMessage(JObject msg, string text)
        {
            string type = msg["type"]?.Type == JTokenType.String ? (string)msg["type"] : null;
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
                    _protocolVersion = ChosenVersion(payload?["protocolVersion"]);
                    lock (_outboxLock)
                    {
                        Interlocked.Increment(ref _generation);
                        _identified = true;
                        FlushOutbox();
                    }
                    _log.Info("identified as game server " + GameServerId + ", protocol version " + _protocolVersion);
                    return true;
                case "request":
                    string requestId = msg["requestId"]?.Type == JTokenType.String ? (string)msg["requestId"] : null;
                    JObject body = msg["payload"] as JObject;
                    if (body == null || body["action"]?.Type != JTokenType.String)
                    {
                        _log.Warn("malformed request" + (requestId == null ? " without a requestId, ignored: " : ", answered with an error: ") + LogText.Clip(text));
                        if (requestId != null) SendError(requestId, "malformed request: payload must be an object with a string action", ErrorCodes.InvalidArgs);
                        return false;
                    }
                    var req = new InboundRequest { RequestId = requestId, Action = (string)body["action"], RawArgs = body["args"] };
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
                    // Takaro refused one numbered event (validation); it is acknowledged too, so it is not resent.
                    _log.Warn("Takaro rejected an event: " + LogText.Clip(text));
                    return false;
                case "capabilitiesResponse":
                    if (msg["error"] != null && msg["error"].Type != JTokenType.Null) _log.Error("Takaro rejected the capability manifest: " + LogText.Clip(msg["error"].ToString(Formatting.None)));
                    else _log.Info("Takaro accepted the updated capability manifest");
                    return false;
                case "ping":
                    QueueControl("{\"type\":\"pong\"}");
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The version in identifyResponse. Absent or 0 is v0 (Takaro without protocol negotiation, or v0 chosen); 1 is
        /// v1 when it was offered. Anything else is not a version this connector offered: logged, and the link runs as v0.
        /// </summary>
        int ChosenVersion(JToken version)
        {
            if (version == null || version.Type == JTokenType.Null) return 0;
            if (version.Type == JTokenType.Integer && (long)version == 0) return 0;
            if (version.Type == JTokenType.Integer && (long)version == 1 && _opt.Manifest != null) return 1;
            _log.Error("Takaro chose protocol version " + version.ToString(Formatting.None) + ", which this connector did not offer (offered: "
                       + (_opt.Manifest != null ? string.Join(", ", Capabilities.OfferedVersions) : "0") + "); continuing with protocol version 0");
            return 0;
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
            // Also inside a JSON-encoded string (args), where the quotes arrive escaped: \"identityToken\":\"...\"
            s = System.Text.RegularExpressions.Regex.Replace(s, "(\\\\*\"(?:registrationToken|identityToken)\\\\*\"\\s*:\\s*\\\\*\")[^\"\\\\]*", "$1<redacted>");
            return s.Length > max ? s.Substring(0, max) + "…(" + s.Length + ")" : s;
        }
    }
}
