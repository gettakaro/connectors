using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TakaroSpaceEngineers.Game;
using TakaroSpaceEngineers.Protocol;

/// <summary>The real TakaroClient against an in-memory Takaro, with requests answered by Actions.Answer as the plugin does.</summary>
public static partial class ContractTests
{
    sealed class FakeSocket : IWsConnection
    {
        public readonly BlockingCollection<string> ToConnector = new BlockingCollection<string>();
        public readonly BlockingCollection<string> FromConnector = new BlockingCollection<string>();
        public volatile bool Aborted;
        public volatile bool AutoPong;
        /// <summary>Every frame written, in order; FromConnector is consumed by the test.</summary>
        public readonly List<string> Written = new List<string>();
        /// <summary>When set, Send waits for it (a slow link); an Abort does not release it.</summary>
        public volatile ManualResetEventSlim Gate;
        public void Connect(Uri uri, TimeSpan timeout) { }
        public void Send(string text)
        {
            Gate?.Wait();
            if (Aborted) throw new IOException("closed");
            lock (Written) Written.Add(text);
            FromConnector.Add(text);
            if (AutoPong && text == "{\"type\":\"ping\"}") ToConnector.Add("{\"type\":\"pong\"}");
        }
        public string Receive()
        {
            while (!Aborted) { if (ToConnector.TryTake(out string s, 50)) return s == "<close>" ? null : s; }
            return null;
        }
        public void Abort() { Aborted = true; }
        public void Dispose() { }
    }

    sealed class RefusingSocket : IWsConnection
    {
        public void Connect(Uri uri, TimeSpan timeout) { throw new IOException("Connection refused"); }
        public void Send(string text) { throw new IOException("closed"); }
        public string Receive() { return null; }
        public void Abort() { }
        public void Dispose() { }
    }

    sealed class Factory
    {
        public readonly BlockingCollection<FakeSocket> Sockets = new BlockingCollection<FakeSocket>();
        public readonly List<DateTime> Attempts = new List<DateTime>();
        public volatile int Refuse;
        public IWsConnection Create()
        {
            lock (Attempts) Attempts.Add(DateTime.UtcNow);
            if (Refuse > 0) { Refuse--; return new RefusingSocket(); }
            var s = new FakeSocket { AutoPong = true };
            Sockets.Add(s);
            return s;
        }
        public int Count { get { lock (Attempts) return Attempts.Count; } }
    }

    static JObject Next(FakeSocket s, Func<JObject, bool> match, int ms = 4000)
    {
        DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            if (!s.FromConnector.TryTake(out string f, 50)) continue;
            JObject o = JObject.Parse(f);
            if (match(o)) return o;
        }
        return null;
    }

    /// <summary>Takes the next socket, waits for its identify and confirms it (protocol v1 when asked).</summary>
    static FakeSocket Identify(Factory f, bool v1, out JObject identify, int timeoutMs = 4000)
    {
        identify = null;
        if (!f.Sockets.TryTake(out FakeSocket s, timeoutMs)) return null;
        identify = Next(s, o => (string)o["type"] == "identify");
        if (identify == null) return null;
        s.ToConnector.Add("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs1\"" + (v1 ? ",\"protocolVersion\":1" : "") + "}}");
        return s;
    }

    static TakaroClient NewClient(Factory f, Rig rig, bool manifest, TimeSpan? maxBackoff = null, int outboxCapacity = 500)
    {
        TakaroClient client = null;
        client = new TakaroClient(f.Create, new ClientOptions
        {
            Url = "wss://fake/", IdentityToken = "id", RegistrationToken = "reg", ServerName = "Dev",
            PingInterval = TimeSpan.FromMilliseconds(200), InboundTimeout = TimeSpan.FromSeconds(30),
            StableAfter = TimeSpan.Zero, MaxBackoff = maxBackoff ?? TimeSpan.FromSeconds(60),
            Manifest = manifest ? () => Capabilities.Build(Actions.Supported) : (Func<JArray>)null,
            Profile = new GameProfile("0.1.0", "1.209.024", null),
            OutboxCapacity = outboxCapacity,
        }, rig.Log, req => Task.Run(() => rig.Actions.Answer(client, req)));
        return client;
    }

    static string Request(string id, string action, JToken args)
    {
        return new JObject { ["type"] = "request", ["requestId"] = id, ["payload"] = new JObject { ["action"] = action, ["args"] = args } }.ToString(Newtonsoft.Json.Formatting.None);
    }

    static JObject Response(FakeSocket s, string id, int ms = 4000)
    {
        return Next(s, o => (string)o["requestId"] == id && ((string)o["type"] == "response" || (string)o["type"] == "error"), ms);
    }

    /// <summary>Answers to several requests in flight, in whatever order they arrive.</summary>
    static Dictionary<string, JObject> Responses(FakeSocket s, params string[] ids)
    {
        var got = ids.ToDictionary(i => i, i => (JObject)null);
        DateTime end = DateTime.UtcNow.AddSeconds(4);
        while (got.Values.Any(v => v == null) && DateTime.UtcNow < end)
        {
            JObject r = Next(s, o => got.ContainsKey((string)o["requestId"] ?? ""), 200);
            if (r != null) got[(string)r["requestId"]] = r;
        }
        return got;
    }

    // ------------------------------------------------------------------ identify ordering

    static void IdentifyWaitsForStart()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: true);
        client.SendGameEvent("log", new JObject { ["msg"] = "raised before start" });
        Thread.Sleep(300);
        Check(f.Count == 0 && !client.Identified, "nothing connects or goes out before Start() (the plugin starts the client once the world runs)");

        client.Start();
        Check(f.Sockets.TryTake(out FakeSocket s, 4000), "Start() opens the socket");
        if (s == null) { client.Stop(); return; }
        string first = s.FromConnector.TryTake(out string fr, 4000) ? fr : null;
        JObject id = first == null ? null : JObject.Parse(first);
        Check(id != null && (string)id["type"] == "identify", "the first frame is identify", first ?? "nothing");
        Check(id != null && (string)id["payload"]["identityToken"] == "id" && (string)id["payload"]["registrationToken"] == "reg" && (string)id["payload"]["game"] == "space-engineers"
              && id["payload"]["protocolVersions"].Select(v => (int)v).SequenceEqual(new[] { 0, 1 }) && id["payload"]["capabilities"] is JArray,
            "identify carries tokens, game, protocol versions and the manifest");
        Thread.Sleep(300);
        Check(!s.FromConnector.Any(x => x.Contains("gameEvent")), "no event goes out before identifyResponse");
        s.ToConnector.Add("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs1\",\"protocolVersion\":1}}");
        JObject ev = Next(s, o => (string)o["type"] == "gameEvent");
        Check(ev != null && (string)ev["payload"]["data"]["msg"] == "raised before start" && (long)ev["payload"]["seq"] == 1 && ev["payload"]["streamId"] != null,
            "the queued event is flushed after identify (v1: streamId + seq)");
        client.Stop();
    }

    // ------------------------------------------------------------------ wire v1

    static void Wire()
    {
        var f = new Factory();
        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        TakaroClient client = NewClient(f, rig, manifest: true);
        client.Start();
        FakeSocket s = Identify(f, true, out JObject _);
        Check(s != null, "identified (protocol v1)");
        if (s == null) { client.Stop(); return; }
        Thread.Sleep(100);
        Check(client.ProtocolVersion == 1, "protocol v1 negotiated");

        // WIRE-1
        s.ToConnector.Add("{\"type\":\"ping\"}");
        Check(Next(s, o => (string)o["type"] == "pong") != null, "WIRE-1 ping answered with pong");

        // WIRE-2: a slow request does not hold up a fast one, and each answer carries its own requestId.
        rig.Game.ItemsDelayMs = 600;
        s.ToConnector.Add(Request("slow", "listItems", new JValue("{}")));
        s.ToConnector.Add(Request("fast", "getPlayers", new JArray()));
        var answers = new List<JObject>();
        DateTime end = DateTime.UtcNow.AddSeconds(5);
        while (answers.Count < 2 && DateTime.UtcNow < end)
        {
            JObject r = Next(s, o => (string)o["type"] == "response", 500);
            if (r != null) answers.Add(r);
        }
        rig.Game.ItemsDelayMs = 0;
        JObject slow = answers.FirstOrDefault(a => (string)a["requestId"] == "slow"), fast = answers.FirstOrDefault(a => (string)a["requestId"] == "fast");
        Check(slow != null && fast != null && answers.IndexOf(fast) < answers.IndexOf(slow), "WIRE-2 concurrent requests answered independently (fast before slow)",
            string.Join(" | ", answers.Select(a => (string)a["requestId"])));
        Check(slow != null && fast != null && slow["payload"] is JArray si && si.Count == 2 && (string)si[0]["code"] == Plate
              && fast["payload"] is JArray fp && fp.Count == 1 && (string)fp[0]["gameId"] == P1, "WIRE-2 each payload belongs to its own request");

        // WIRE-3: every args shape over the wire.
        var shapes = new Dictionary<string, JToken>
        {
            { "array", new JArray() }, { "empty", new JObject() }, { "string", new JValue("{}") }, { "null", JValue.CreateNull() },
        };
        foreach (var kv in shapes)
        {
            s.ToConnector.Add(Request("a-" + kv.Key, "getPlayers", kv.Value));
            JObject r = Response(s, "a-" + kv.Key);
            Check(r != null && r["error"] == null && r["payload"] is JArray, "WIRE-3 args as " + kv.Key + " accepted", r?.ToString() ?? "no answer");
        }
        s.ToConnector.Add(Request("a-obj", "sendMessage", new JObject { ["message"] = "hi", ["opts"] = JValue.CreateNull() }));
        JObject objAns = Response(s, "a-obj");
        Check(objAns != null && objAns["error"] == null && objAns["payload"].Type == JTokenType.Null, "WIRE-3 object args with explicit null optional (opts: null)", objAns?.ToString() ?? "");
        s.ToConnector.Add(Request("a-str", "giveItem", new JValue("{\"player\":{\"gameId\":\"" + P1 + "\"},\"item\":\"" + Plate + "\",\"amount\":null,\"quality\":null}")));
        JObject strAns = Response(s, "a-str");
        Check(strAns != null && strAns["error"] == null && rig.Game.Gives.Contains(P1 + ":" + Plate + "x1"), "WIRE-3 JSON-string args with explicit nulls", strAns?.ToString() ?? "");

        // WIRE-4 over the wire.
        s.ToConnector.Add(Request("p-flat", "getPlayer", new JObject { ["gameId"] = P1 }));
        s.ToConnector.Add(Request("p-nest", "getPlayer", new JObject { ["player"] = new JObject { ["gameId"] = P1 } }));
        Dictionary<string, JObject> both = Responses(s, "p-flat", "p-nest");
        JObject flat = both["p-flat"], nest = both["p-nest"];
        Check(flat != null && nest != null && (string)flat["payload"]["gameId"] == P1 && (string)nest["payload"]["gameId"] == P1, "WIRE-4 { gameId } and { player: { gameId } } over the wire");

        // WIRE-6 + structured failures on the original requestId.
        s.ToConnector.Add(Request("u-1", "doTheThing", new JObject()));
        JObject unk = Response(s, "u-1");
        Check(unk != null && (string)unk["type"] == "response" && unk["payload"].Type == JTokenType.Null && (string)unk["error"]["code"] == ErrorCodes.Unsupported
              && ((string)unk["error"]["message"]).Contains("doTheThing"), "WIRE-6 unknown action -> structured failure on its requestId", unk?.ToString() ?? "no answer");
        s.ToConnector.Add(Request("bad-args", "getPlayers", new JValue("{oops")));
        JObject bad = Response(s, "bad-args");
        Check(bad != null && (string)bad["error"]["code"] == ErrorCodes.InvalidArgs, "malformed args -> invalid_args on its requestId");
        s.ToConnector.Add(Request("sd", "shutdown", new JObject()));
        JObject sd = Response(s, "sd");
        Check(sd != null && (string)sd["error"]["code"] == ErrorCodes.GameError && rig.ShutdownCalls == 0, "shutdown disabled -> game_error over the wire");
        rig.Cfg.EnableDestructiveCommands = true;
        bool repliedFirst = false;
        rig.OnShutdown = () => { lock (s.Written) repliedFirst = s.Written.Any(w => w.Contains("\"sd2\"")); };
        s.ToConnector.Add(Request("sd2", "shutdown", new JObject()));
        JObject sd2 = Response(s, "sd2");
        for (int i = 0; i < 40 && rig.ShutdownCalls == 0; i++) Thread.Sleep(50);
        Check(sd2 != null && sd2["error"] == null && sd2["payload"].Type == JTokenType.Null && rig.ShutdownCalls == 1, "shutdown enabled -> null response and the after-reply callback");
        Check(repliedFirst, "the shutdown is scheduled only after its response was written to the socket");
        s.ToConnector.Add(Request("bans", "listBans", "{}"));
        JObject bans = Response(s, "bans");
        Check(bans != null && bans["error"] == null && bans["payload"] is JArray, "listBans over the wire is a bare array, never an error");
        client.Stop();
    }

    /// <summary>Without a manifest (PROTOCOL_VERSION=0) a failure is a v0 error frame on the same requestId.</summary>
    static void WireV0Errors()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: false);
        client.Start();
        FakeSocket s = Identify(f, false, out JObject identify);
        if (s == null) { Check(false, "v0 identified"); client.Stop(); return; }
        Check(identify["payload"]["protocolVersions"] == null && identify["payload"]["capabilities"] == null, "v0 identify offers no protocol versions or manifest");
        s.ToConnector.Add(Request("u-0", "doTheThing", new JArray()));
        JObject r = Response(s, "u-0");
        Check(r != null && (string)r["type"] == "error" && ((string)r["payload"]["error"]).Contains("doTheThing"), "WIRE-6 v0: unknown action -> error frame on its requestId", r?.ToString() ?? "no answer");
        s.ToConnector.Add(Request("t-0", "getMapTile", new JObject { ["zoom"] = 0, ["x"] = 0, ["y"] = 0 }));
        JObject tile = Response(s, "t-0");
        Check(tile != null && (string)tile["type"] == "error", "getMapTile (no map) is refused");
        client.Stop();
    }

    // ------------------------------------------------------------------ reconnect

    static void ReconnectDelays()
    {
        TimeSpan cap = TimeSpan.FromSeconds(60);
        TimeSpan lo = ReconnectPolicy.Delay(0, 0, cap), hi = ReconnectPolicy.Delay(0, 0.999999, cap);
        Check(lo.TotalMilliseconds >= 50 && hi.TotalMilliseconds <= 350, "WIRE-5 first retry after a stable session is 0.05-0.35 s", lo + " .. " + hi);
        bool doubling = true;
        for (int n = 1; n <= 5; n++)
        {
            double ceil = Math.Pow(2, n);
            double a = ReconnectPolicy.Delay(n, 0, cap).TotalSeconds, b = ReconnectPolicy.Delay(n, 0.999999, cap).TotalSeconds;
            if (Math.Abs(a - ceil / 2) > 0.001 || b > ceil || b < ceil * 0.99) doubling = false;
        }
        Check(doubling, "WIRE-5 consecutive failures back off exponentially");
        Check(new[] { 6, 10, 50, int.MaxValue }.All(n => ReconnectPolicy.Delay(n, 0.999999, cap) <= cap && ReconnectPolicy.Delay(n, 0, cap) >= TimeSpan.FromSeconds(30)),
            "WIRE-5 backoff is bounded by MaxBackoff (60 s)");
        var p = new ReconnectPolicy(TimeSpan.FromSeconds(10), cap);
        TimeSpan w1 = p.OnConnectionEnded(TimeSpan.FromMinutes(5), 0.5), w2 = p.OnConnectionEnded(null, 0.5), w3 = p.OnConnectionEnded(null, 0.5);
        TimeSpan w4 = p.OnConnectionEnded(TimeSpan.FromSeconds(10), 0.5);
        Check(w1 < TimeSpan.FromSeconds(1) && w2 >= TimeSpan.FromSeconds(1) && w3 > w2 && w4 < TimeSpan.FromSeconds(1), "WIRE-5 streak grows on failures and resets after a stable connection");
    }

    static void ReconnectWire()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: true, maxBackoff: TimeSpan.FromSeconds(1));
        client.Start();
        FakeSocket s1 = Identify(f, true, out JObject _);
        if (s1 == null) { Check(false, "WIRE-5 first connection identified"); client.Stop(); return; }
        Thread.Sleep(200);

        int before = f.Count;
        f.Refuse = 3;
        s1.ToConnector.Add("<close>");
        Thread.Sleep(20);
        client.SendGameEvent("log", new JObject { ["msg"] = "during the drop" });
        FakeSocket s2 = Identify(f, true, out JObject again, 8000);
        List<DateTime> at; lock (f.Attempts) at = f.Attempts.Skip(before).ToList();
        var gaps = at.Zip(at.Skip(1), (a, b) => (b - a).TotalMilliseconds).ToList();
        Check(s2 != null && again != null && (string)again["payload"]["identityToken"] == "id", "WIRE-5 re-identifies on a new socket after the drop");
        Check(at.Count == 4 && gaps.All(g => g >= 450 && g <= 1300), "WIRE-5 refused attempts wait the bounded backoff (0.5-1 s at MaxBackoff 1 s), no tight loop",
            at.Count + " attempts, gaps " + string.Join(",", gaps.Select(g => g.ToString("0"))));
        Check(s2 != null && Next(s2, o => (string)o["type"] == "gameEvent" && (string)o["payload"]["data"]["msg"] == "during the drop") != null,
            "WIRE-5 an event raised while down is delivered after the reconnect");
        Check(client.Reconnects == 4, "WIRE-5 reconnect counter", client.Reconnects.ToString());
        DateTime stopAt = DateTime.UtcNow;
        client.Stop();
        Thread.Sleep(300);
        int afterStop = f.Count;
        Thread.Sleep(1500);
        List<DateTime> all; lock (f.Attempts) all = f.Attempts.ToList();
        Check(f.Count == afterStop, "no attempts after Stop()", string.Join(",", all.Select(t => t.ToString("HH:mm:ss.fff"))) + " stop at " + stopAt.ToString("HH:mm:ss.fff"));
    }

    // ------------------------------------------------------------------ robustness and the v1 event stream

    static List<JObject> GameEvents(FakeSocket s, int count, int ms = 3000)
    {
        var got = new List<JObject>();
        DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
        while (got.Count < count && DateTime.UtcNow < end)
        {
            JObject e = Next(s, o => (string)o["type"] == "gameEvent", 200);
            if (e != null) got.Add(e);
        }
        return got;
    }

    static string Seqs(IEnumerable<JObject> events) { return string.Join(",", events.Select(e => (string)e["payload"]["data"]["msg"] + "#" + (string)e["payload"]["seq"])); }

    static bool WaitFor(Func<bool> condition, int ms = 3000)
    {
        DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition()) { if (DateTime.UtcNow > end) return false; Thread.Sleep(20); }
        return true;
    }

    static void MalformedRequests()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: true);
        client.Start();
        FakeSocket s = Identify(f, true, out JObject _);
        if (s == null) { Check(false, "identified"); client.Stop(); return; }
        s.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"m1\",\"payload\":\"oops\"}");
        s.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"m2\",\"payload\":{\"action\":5,\"args\":{}}}");
        s.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"m3\",\"payload\":null}");
        Dictionary<string, JObject> errs = Responses(s, "m1", "m2", "m3");
        Check(errs.Values.All(r => r != null && (string)r["error"]["code"] == ErrorCodes.InvalidArgs), "a request without an object payload or a string action -> invalid_args on its requestId",
            string.Join(" | ", errs.Select(kv => kv.Key + "=" + (kv.Value?.ToString(Newtonsoft.Json.Formatting.None) ?? "none"))));
        s.ToConnector.Add("{\"type\":\"request\",\"payload\":7}");
        s.ToConnector.Add("{\"type\":\"request\",\"requestId\":{\"x\":1},\"payload\":[]}");
        s.ToConnector.Add("{\"type\":7}");
        s.ToConnector.Add(Request("ok", "getPlayers", new JArray()));
        JObject ok = Response(s, "ok");
        Check(ok != null && ok["error"] == null && client.Reconnects == 0 && f.Count == 1 && !s.Aborted,
            "malformed frames without a usable requestId are logged and ignored; the connection stays up");
        Check(rig.Log.Lines.Count(l => l.Contains("malformed request")) >= 5, "each malformed request is logged");
        client.Stop();
    }

    static void ProtocolVersionChoice()
    {
        foreach (string chosen in new[] { "2", "\"1\"" })
        {
            var f = new Factory();
            var rig = new Rig();
            TakaroClient client = NewClient(f, rig, manifest: true);
            client.Start();
            if (!f.Sockets.TryTake(out FakeSocket s, 4000) || Next(s, o => (string)o["type"] == "identify") == null) { Check(false, "identify sent"); client.Stop(); continue; }
            s.ToConnector.Add("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs1\",\"protocolVersion\":" + chosen + "}}");
            WaitFor(() => client.Identified);
            s.ToConnector.Add(Request("u", "doTheThing", new JObject()));
            JObject r = Response(s, "u");
            Check(client.Identified && client.ProtocolVersion == 0 && r != null && (string)r["type"] == "error"
                  && rig.Log.Lines.Any(l => l.StartsWith("ERROR") && l.Contains("protocol version " + chosen) && l.Contains("did not offer")),
                "protocolVersion " + chosen + " (not offered) is logged as an error and the link runs as v0", string.Join(" | ", rig.Log.Lines.Where(l => l.StartsWith("ERROR"))));
            client.Stop();
        }
        var f0 = new Factory();
        var rig0 = new Rig();
        TakaroClient c0 = NewClient(f0, rig0, manifest: true);
        c0.Start();
        FakeSocket s0 = Identify(f0, false, out JObject _);
        Check(s0 != null && WaitFor(() => c0.Identified) && c0.ProtocolVersion == 0 && !rig0.Log.Lines.Any(l => l.StartsWith("ERROR")),
            "no protocolVersion in identifyResponse is v0, without an error");
        c0.Stop();
    }

    static void EventAckAndResend()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: true, maxBackoff: TimeSpan.FromSeconds(1));
        client.Start();
        FakeSocket s1 = Identify(f, true, out JObject _);
        if (s1 == null || !WaitFor(() => client.Identified)) { Check(false, "identified"); client.Stop(); return; }
        for (int i = 1; i <= 3; i++) client.SendGameEvent("log", new JObject { ["msg"] = "e" + i });
        List<JObject> first = GameEvents(s1, 3);
        Check(Seqs(first) == "e1#1,e2#2,e3#3" && client.UnackedEvents == 3, "v1 events are numbered and kept until acknowledged", Seqs(first));
        string stream = first.Count > 0 ? (string)first[0]["payload"]["streamId"] : "";

        s1.ToConnector.Add(new JObject { ["type"] = "eventAck", ["payload"] = new JObject { ["streamId"] = "another-stream", ["upTo"] = 3 } }.ToString());
        s1.ToConnector.Add(new JObject { ["type"] = "eventAck", ["payload"] = new JObject { ["streamId"] = stream, ["upTo"] = 2 } }.ToString());
        Check(WaitFor(() => client.UnackedEvents == 1) && client.UnackedEvents == 1, "eventAck clears the events it covers, an ack for another stream clears nothing", client.UnackedEvents.ToString());

        s1.ToConnector.Add(new JObject { ["type"] = "eventError", ["payload"] = new JObject { ["streamId"] = stream, ["seq"] = 3, ["error"] = new JObject { ["code"] = "validation", ["message"] = "bad" } } }.ToString());
        s1.ToConnector.Add(Request("after-error", "getPlayers", new JArray()));
        Check(Response(s1, "after-error") != null && client.Reconnects == 0 && rig.Log.Lines.Any(l => l.StartsWith("WARN") && l.Contains("rejected an event")),
            "eventError is logged and the link stays up");

        s1.ToConnector.Add("<close>");
        WaitFor(() => !client.Identified);
        client.SendGameEvent("log", new JObject { ["msg"] = "e4" });
        FakeSocket s2 = Identify(f, true, out JObject _, 8000);
        List<JObject> again = s2 == null ? new List<JObject>() : GameEvents(s2, 2);
        Thread.Sleep(300);
        Check(Seqs(again) == "e3#3,e4#4" && (string)again[0]["payload"]["streamId"] == stream && (s2 == null || !s2.FromConnector.Any(x => x.Contains("gameEvent"))),
            "after a reconnect only the unacknowledged event is resent (same stream and seq), then the one raised while down", Seqs(again));
        client.Stop();
    }

    static void OfflineOutboxFull()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: true, outboxCapacity: 3);
        for (int i = 1; i <= 5; i++) client.SendGameEvent("log", new JObject { ["msg"] = "e" + i });
        Check(client.DroppedEvents == 2, "a full offline outbox drops the oldest events and counts them", client.DroppedEvents.ToString());
        client.Start();
        FakeSocket s = Identify(f, true, out JObject _);
        List<JObject> sent = s == null ? new List<JObject>() : GameEvents(s, 3);
        Check(Seqs(sent) == "e3#1,e4#2,e5#3", "the newest events are flushed in order after identify", Seqs(sent));
        client.Stop();
    }

    static void SlowSocketDropsEvents()
    {
        var f = new Factory();
        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        TakaroClient client = NewClient(f, rig, manifest: true, outboxCapacity: 3);
        client.Start();
        FakeSocket s = Identify(f, true, out JObject _);
        if (s == null || !WaitFor(() => client.Identified)) { Check(false, "identified"); client.Stop(); return; }
        var gate = new ManualResetEventSlim(false);
        s.Gate = gate;
        client.SendGameEvent("log", new JObject { ["msg"] = "e1" }); // taken by the sender, stuck in Send
        Thread.Sleep(200);
        for (int i = 2; i <= 6; i++) client.SendGameEvent("log", new JObject { ["msg"] = "e" + i });
        // e5 and e6 find three events waiting and are dropped; e1 also ages out of the unacknowledged buffer (OutboxCapacity 3).
        Check(client.DroppedEvents == 3 && rig.Log.Lines.Count(l => l.StartsWith("WARN") && l.Contains("not taking events fast enough")) == 1,
            "events beyond OutboxCapacity waiting for a slow socket are dropped with a counted warning (once per streak)", client.DroppedEvents.ToString());
        s.ToConnector.Add(Request("slow-link", "getPlayers", new JArray()));
        Thread.Sleep(200);
        gate.Set();
        JObject answer = Response(s, "slow-link");
        List<string> events;
        lock (s.Written) events = s.Written.Where(w => w.Contains("gameEvent")).Select(w => JObject.Parse(w)).Select(e => (string)e["payload"]["data"]["msg"] + "#" + (string)e["payload"]["seq"]).ToList();
        Check(answer != null && answer["error"] == null, "a response still goes out behind a full event queue");
        Check(string.Join(",", events) == "e1#1,e2#2,e3#3,e4#4" && client.UnackedEvents == 3, "dropped events take no seq, so the stream has no gap", string.Join(",", events));
        client.Stop();
    }

    static void StaleFramesAfterReconnect()
    {
        var f = new Factory();
        var rig = new Rig();
        TakaroClient client = NewClient(f, rig, manifest: true, maxBackoff: TimeSpan.FromSeconds(1));
        client.Start();
        FakeSocket s1 = Identify(f, true, out JObject _);
        if (s1 == null || !WaitFor(() => client.Identified)) { Check(false, "identified"); client.Stop(); return; }
        s1.AutoPong = false;
        var gate = new ManualResetEventSlim(false);
        s1.Gate = gate;
        for (int i = 1; i <= 3; i++) client.SendGameEvent("log", new JObject { ["msg"] = "e" + i }); // e1 stuck in Send, e2 and e3 queued
        Thread.Sleep(200);
        s1.ToConnector.Add("<close>");
        FakeSocket s2 = Identify(f, true, out JObject _, 8000);
        if (s2 == null || !WaitFor(() => client.Identified)) { Check(false, "re-identified"); gate.Set(); client.Stop(); return; }
        Thread.Sleep(200);
        gate.Set(); // the old connection's send returns; e2 and e3 were queued for it
        Thread.Sleep(500);
        List<string> onNew;
        lock (s2.Written) onNew = s2.Written.Where(w => w.Contains("gameEvent")).Select(w => JObject.Parse(w)).Select(e => (string)e["payload"]["data"]["msg"] + "#" + (string)e["payload"]["seq"]).ToList();
        Check(string.Join(",", onNew) == "e1#1,e2#2,e3#3", "frames queued for a dropped connection are not sent on the next one; the resend alone delivers each event once, in order",
            string.Join(",", onNew));
        client.Stop();
    }
}
