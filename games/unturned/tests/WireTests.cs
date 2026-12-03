using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TakaroUnturned.Game;
using TakaroUnturned.Protocol;

/// <summary>The real TakaroClient against an in-memory Takaro, with requests answered by Actions.Answer as the module does.</summary>
public static partial class ContractTests
{
    sealed class FakeSocket : IWsConnection
    {
        public readonly BlockingCollection<string> ToConnector = new BlockingCollection<string>();
        public readonly BlockingCollection<string> FromConnector = new BlockingCollection<string>();
        public volatile bool Aborted;
        public volatile bool AutoPong;
        public void Connect(Uri uri, TimeSpan timeout) { }
        public void Send(string text)
        {
            if (Aborted) throw new IOException("closed");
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

    static TakaroClient NewClient(Factory f, Rig rig, bool manifest, TimeSpan? maxBackoff = null)
    {
        TakaroClient client = null;
        client = new TakaroClient(f.Create, new ClientOptions
        {
            Url = "wss://fake/", IdentityToken = "id", RegistrationToken = "reg", ServerName = "Dev",
            PingInterval = TimeSpan.FromMilliseconds(200), InboundTimeout = TimeSpan.FromSeconds(30),
            StableAfter = TimeSpan.Zero, MaxBackoff = maxBackoff ?? TimeSpan.FromSeconds(60),
            Manifest = manifest ? () => Capabilities.Build(Actions.Declared, null) : (Func<JArray>)null,
            Profile = new GameProfile("0.1.0", "3.24.0.0", null),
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
        Check(f.Count == 0 && !client.Identified, "nothing connects or goes out before Start() (the module starts the client once the level loaded)");

        client.Start();
        Check(f.Sockets.TryTake(out FakeSocket s, 4000), "Start() opens the socket");
        if (s == null) { client.Stop(); return; }
        string first = s.FromConnector.TryTake(out string fr, 4000) ? fr : null;
        JObject id = first == null ? null : JObject.Parse(first);
        Check(id != null && (string)id["type"] == "identify", "the first frame is identify", first ?? "nothing");
        Check(id != null && (string)id["payload"]["identityToken"] == "id" && (string)id["payload"]["registrationToken"] == "reg" && (string)id["payload"]["game"] == "unturned"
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
        Check(slow != null && fast != null && slow["payload"] is JArray si && si.Count == 2 && (string)si[0]["code"] == "363"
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
        s.ToConnector.Add(Request("a-str", "giveItem", new JValue("{\"player\":{\"gameId\":\"" + P1 + "\"},\"item\":\"363\",\"amount\":null,\"quality\":null}")));
        JObject strAns = Response(s, "a-str");
        Check(strAns != null && strAns["error"] == null && rig.Game.Gives.Contains(P1 + ":363x1"), "WIRE-3 JSON-string args with explicit nulls", strAns?.ToString() ?? "");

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
        s.ToConnector.Add(Request("sd2", "shutdown", new JObject()));
        JObject sd2 = Response(s, "sd2");
        Check(sd2 != null && sd2["error"] == null && sd2["payload"].Type == JTokenType.Null && rig.ShutdownCalls == 1, "shutdown enabled -> null response and the after-reply callback");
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
        Check(tile != null && (string)tile["type"] == "error", "getMapTile on v0 is refused");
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
}
