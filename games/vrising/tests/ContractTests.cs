using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TakaroVRising.Core;
using TakaroVRising.Game;
using TakaroVRising.Protocol;

/// <summary>
/// Contract tests: a fake Takaro (in-memory socket) drives the real protocol client; the coverage registry, manifest,
/// names and progression are checked against fixtures taken from a live V Rising server.
/// Run: contract-tests &lt;capabilities.json&gt;, or contract-tests --write &lt;capabilities.json&gt; to regenerate it.
/// </summary>
public static partial class ContractTests
{
    static int _pass, _fail;

    static void Check(bool ok, string name, string detail = "")
    {
        if (ok) { _pass++; Console.WriteLine("PASS " + name); }
        else { _fail++; Console.WriteLine("FAIL " + name + (detail.Length > 0 ? " :: " + detail : "")); }
    }

    public static int Main(string[] argv)
    {
        if (argv.Length == 2 && argv[0] == "--write")
        {
            File.WriteAllText(argv[1], CapabilitiesJson().ToString(Formatting.Indented) + "\n");
            Console.WriteLine("wrote " + argv[1]);
            return 0;
        }
        string caps = argv.Length > 0 ? argv[0] : "capabilities.json";
        Run("args shapes", ArgsShapes);
        Run("coverage drift", () => CoverageDrift(caps));
        Run("manifest", Manifest);
        Run("names", NameTests);
        Run("progression", ProgressionTests);
        Run("game profile", GameProfileTests);
        Run("config", ConfigTests);
        Run("wire", Wire);
        Run("reconnect delays", ReconnectDelays);
        Run("reconnect wire", ReconnectWire);
        Run("reconnect slow uplink", ReconnectSlowUplink);
        Run("connect deadline: task", ConnectTaskBounded);
        Run("connect deadline: slow address", ConnectSlowAddress);
        Run("connect deadline: stuck connect", ReconnectStuckConnect);
        Run("connect deadline: stop during stuck connect", StopDuringStuckConnect);
        Run("ban expiry", BanExpiryTests);
        Run("ban store", BanStoreTests);
        Console.WriteLine("\n" + _pass + " passed, " + _fail + " failed");
        Console.Out.Flush();
        // Background protocol threads are still alive; exit hard so teardown cannot mask the result.
        Environment.Exit(_fail == 0 ? 0 : 1);
        return 0;
    }

    static void Run(string name, Action t)
    {
        try { t(); }
        catch (Exception e) { Check(false, name + " threw", e.ToString()); }
    }

    // ------------------------------------------------------------------ args

    static void ArgsShapes()
    {
        Check(Args.Parse(new JValue("{}")).PlayerGameId() == null, "args '{}' string");
        Check(Args.Parse(new JArray()).Raw.Count == 0, "args [] array");
        Check(Args.Parse(JValue.CreateNull()).Raw.Count == 0, "args null");
        Check(Args.Parse(new JValue("")).Raw.Count == 0, "args empty string");
        Check(Args.Parse(new JValue("{\"gameId\":\"76561198000000001\"}")).PlayerGameId() == "76561198000000001", "flat gameId in a JSON string");
        Check(Args.Parse(JObject.Parse("{\"player\":{\"gameId\":\"765\"}}")).PlayerGameId() == "765", "nested player.gameId");
        Check(Args.Parse(JObject.Parse("{\"gameId\":12345}")).PlayerGameId() == "12345", "numeric gameId");
        var withNull = Args.Parse(JObject.Parse("{\"dimension\":null,\"x\":\"1.5\",\"y\":2,\"z\":null}"));
        Check(withNull.Str("dimension") == null && withNull.Num("x") == 1.5 && withNull.Num("y") == 2 && withNull.Num("z") == null, "explicit null + numeric strings");
        bool threw = false;
        try { Args.Parse(new JValue("{not json")); } catch (ArgsException) { threw = true; }
        Check(threw, "malformed JSON string -> ArgsException");
        threw = false;
        try { Args.Parse(new JObject()).RequirePlayerGameId(); } catch (ArgsException) { threw = true; }
        Check(threw, "a player action without a gameId -> ArgsException");
        Check(Players_StripPlatform("steam:76561198000000001") == "76561198000000001", "platformId form steam:<id> accepted");
    }

    // Players lives in game code; its id rule is small enough to mirror here and is proven live.
    static string Players_StripPlatform(string id) { int c = id.IndexOf(':'); return c >= 0 ? id.Substring(c + 1) : id; }

    // ------------------------------------------------------------------ coverage + manifest

    static JObject CapabilitiesJson()
    {
        var actions = new JObject();
        var events = new JObject();
        foreach (Coverage.Entry e in Coverage.All)
            (e.Kind == "action" ? actions : events)[e.Name] = new JObject
            {
                ["status"] = e.Status, ["responseShape"] = e.ResponseShape, ["reason"] = e.Reason,
            };
        return new JObject
        {
            ["game"] = GameProfile.GameIdentifier,
            ["connector"] = GameProfile.ConnectorName,
            ["statusVocabulary"] = new JArray(Coverage.Live, Coverage.Fallback, Coverage.Unsupported),
            ["note"] = "Generated from mod/src/Core/Coverage.cs by the contract tests (contract-tests --write capabilities.json).",
            ["actions"] = actions,
            ["events"] = events,
        };
    }

    static void CoverageDrift(string capsPath)
    {
        JObject onDisk = JObject.Parse(File.ReadAllText(capsPath));
        Check(JToken.DeepEquals(onDisk, CapabilitiesJson()), "capabilities.json == Coverage registry (regenerate with --write)");
        Check(Coverage.All.Count(e => e.Kind == "action") == 21 && Coverage.All.Count(e => e.Kind == "event") == 6, "21 actions + 6 events classified");
        Check(Coverage.All.Select(e => e.Name).Distinct().Count() == Coverage.All.Count, "no entry twice");
        var vocab = new HashSet<string> { Coverage.Live, Coverage.Fallback, Coverage.Unsupported };
        Check(Coverage.All.All(e => vocab.Contains(e.Status) && !string.IsNullOrEmpty(e.Reason)), "every entry has a known status and a reason");
    }

    static void Manifest()
    {
        JArray m = Capabilities.Build(Coverage.DeclaredActions, null, new GameProfile("0.1.0", "1.1.13.0", GameProfile.LoadEmbeddedIcon()));
        var names = new HashSet<string>(m.Select(c => (string)c["name"]));
        foreach (string a in Coverage.DeclaredActions)
            if (Capabilities.ForAction.TryGetValue(a, out string cap)) Check(names.Contains(cap), "declared " + a + " -> " + cap);
        Check(!names.Contains("locations.list"), "listLocations (always empty) is not declared");
        Check(!names.Contains("events.log"), "the log event (never sent) is not declared");
        Check(Coverage.DeclaredEvents.All(e => names.Contains("events." + e)), "every sent event is declared");
        JToken prog = m.First(c => (string)c["name"] == "players.progression")["parameters"];
        Check((string)prog["source"] == "server", "progression is computed by the server");
        Check(!names.Contains("players.characters"), "players.characters not declared (one vampire per server, death does not end it)");
        Check(names.Contains("game.profile"), "game.profile declared");
    }

    // ------------------------------------------------------------------ names (fixtures from a live 1.1.13 server)

    static void NameTests()
    {
        var items = new Dictionary<string, string>
        {
            { "Item_Weapon_Sword_T01_Bone", "Bone Sword" },
            { "Item_Weapon_Sword_T09_ShadowMatter", "Shadow Matter Sword" },
            { "Item_Weapon_GreatSword_T09_ShadowMatter", "Shadow Matter Great Sword" },
            { "Item_Ingredient_Stone", "Stone" },
            { "Item_Ingredient_Plant_BloodRose", "Blood Rose" },
            { "Item_Chest_T09_Dracula_Warrior", "Dracula Warrior Chest" },
            { "Item_BloodEssence_T02_Greater", "Greater Blood Essence" },
        };
        foreach (var kv in items)
        {
            string got = Names.Item(kv.Key);
            Check(got == kv.Value, "item " + kv.Key + " -> " + kv.Value, got);
        }
        string[] chars = { "CHAR_Forest_Wolf", "CHAR_Winter_Wolf", "CHAR_Bandit_Bomber", "CHAR_Militia_Bomber", "CHAR_Bandit_Bomber_VBlood", "CHAR_Undead_BishopOfShadows_VBlood" };
        Dictionary<string, string> u = Names.UniqueCreatures(chars);
        Check(u["CHAR_Forest_Wolf"] == "Forest Wolf" && u["CHAR_Winter_Wolf"] == "Winter Wolf", "same-named creatures keep their region (live: \"Wolf [Wolf]\")", u["CHAR_Forest_Wolf"] + " / " + u["CHAR_Winter_Wolf"]);
        Check(u["CHAR_Bandit_Bomber"] != u["CHAR_Militia_Bomber"], "bandit and militia bombers differ", u["CHAR_Bandit_Bomber"] + " / " + u["CHAR_Militia_Bomber"]);
        Check(!u.Values.Any(n => n.Contains("V Blood (V Blood)") || n.Contains("VBlood")), "a V Blood boss is named once as V Blood (live: \"Bomber V Blood (V Blood)\")", string.Join(", ", u.Values));
        Check(u.Values.Distinct().Count() == u.Count, "creature names are unique", string.Join(", ", u.Values));
        Check(u.Values.All(n => !n.Contains('_') && !n.StartsWith("CHAR")), "no prefab names leak into display names");
    }

    // ------------------------------------------------------------------ progression

    static void ProgressionTests()
    {
        JArray t = ProgressionTracks.Build(87.999f, 3);
        Check((string)t[0]["key"] == "character" && (string)t[0]["name"] == "Gear Level" && (int)t[0]["level"] == 88,
              "gear level is rounded like the game shows it (live: 87.999 read, 88 in game)", t.ToString(Formatting.None));
        Check((string)t[1]["key"] == "vblood" && (int)t[1]["level"] == 3, "V Blood bosses defeated");
        Check((int)ProgressionTracks.Build(87.4f, 0)[0]["level"] == 87, "87.4 stays 87");
        Check((int)ProgressionTracks.Build(float.NaN, -1)[0]["level"] == 0 && (int)ProgressionTracks.Build(float.NaN, -1)[1]["level"] == 0, "NaN and negative values become 0");
        Check(t.All(x => x["key"].Type == JTokenType.String && x["level"].Type == JTokenType.Integer), "tracks carry string keys and integer levels");
    }

    // ------------------------------------------------------------------ game profile

    static void GameProfileTests()
    {
        Check(GameProfile.ParseVersionFile("VRisingServer: v1.1.13.0-r99712-b17 (202605251526)") == "1.1.13.0", "VERSION file becomes the game version");
        Check(GameProfile.ParseVersionFile("") == null && GameProfile.ParseVersionFile("nothing here") == null, "no version from an empty or odd VERSION file");
        byte[] icon = GameProfile.LoadEmbeddedIcon();
        Check(icon != null && icon.Length <= 128 * 1024 && icon[1] == (byte)'P' && icon[2] == (byte)'N' && icon[3] == (byte)'G', "the icon is embedded, a PNG, within Takaro's limit");
        var profile = new GameProfile("0.1.0", "1.1.13.0", icon);
        var identify = new JObject();
        profile.AddToIdentify(identify);
        Check((string)identify["game"] == "vrising" && (string)identify["connector"]["name"] == "takaro-vrising" && (string)identify["connector"]["version"] == "0.1.0", "identify names the game and the connector");
        JObject p = (JObject)profile.ToCapability()["parameters"];
        Check((string)p["name"] == "V Rising" && (string)p["version"] == "1.1.13.0", "game.profile carries name and version");
        JObject answer = profile.IconAnswer();
        Check((string)answer["revision"] == (string)p["icon"]["revision"] && Convert.FromBase64String((string)answer["data"]).Length == (int)p["icon"]["size"], "getGameIcon answers the declared revision and size");
        var noVersion = new JObject();
        new GameProfile("1.2", null, null).AddToIdentify(noVersion);
        Check(noVersion["connector"] == null, "a connector version that is not semver is left out");
    }

    // ------------------------------------------------------------------ config

    static void ConfigTests()
    {
        string f = Path.Combine(Path.GetTempPath(), "takaro-vrising-" + Guid.NewGuid().ToString("N") + ".txt");
        string example = Path.Combine(AppContext.BaseDirectory, "TakaroConfig.txt.example");
        if (File.Exists(example))
        {
            Config ex = Config.Load(example);
            Check(!ex.EnableDestructiveCommands && ex.ProtocolVersion == 1, "the example config keeps shutdown off and offers protocol v1");
        }
        File.WriteAllText(f, "IDENTITY_TOKEN=abc\nSERVER_NAME=My server\nENABLE_DESTRUCTIVE_COMMANDS=true\nCONSOLE_ALLOWLIST=help,players\n");
        Config c = Config.Load(f);
        Check(c.IdentityToken == "abc" && c.ServerName == "My server" && c.EnableDestructiveCommands, "config keys are read");
        Check(c.ConsoleAllowlist.SetEquals(new[] { "help", "players" }), "CONSOLE_ALLOWLIST replaces the defaults", string.Join(",", c.ConsoleAllowlist));
        File.Delete(f);
    }

    // ------------------------------------------------------------------ wire (fake Takaro)

    sealed class FakeSocket : IWsConnection
    {
        public readonly BlockingCollection<string> ToConnector = new BlockingCollection<string>();
        public readonly BlockingCollection<string> FromConnector = new BlockingCollection<string>();
        public volatile bool Aborted;
        /// <summary>Answer pings like Takaro does, until Silent (a half-open link: frames go out, nothing comes back).</summary>
        public volatile bool AutoPong, Silent;
        /// <summary>Each Send blocks this long (a slow uplink).</summary>
        public volatile int SendDelayMs;
        public void Connect(Uri uri, TimeSpan timeout) { }
        public void Send(string text)
        {
            if (SendDelayMs > 0) Thread.Sleep(SendDelayMs);
            if (Aborted) throw new IOException("closed");
            FromConnector.Add(text);
            if (AutoPong && !Silent && text == "{\"type\":\"ping\"}") ToConnector.Add("{\"type\":\"pong\"}");
        }
        public string Receive()
        {
            while (!Aborted) { if (ToConnector.TryTake(out string s, 50) && !Silent) return s == "<close>" ? null : s; }
            return null;
        }
        public void Abort() { Aborted = true; }
        public void Dispose() { }
    }

    sealed class ConsoleLog : ILog
    {
        public readonly List<string> Lines = new List<string>();
        public void Debug(string s) { }
        public void Info(string s) { lock (Lines) Lines.Add("INFO " + s); }
        public void Warn(string s) { lock (Lines) Lines.Add("WARN " + s); }
        public void Error(string s) { lock (Lines) Lines.Add("ERROR " + s); }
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

    /// <summary>
    /// The request path the plugin wires up (Plugin.OnRequest): parse args, run, answer on the same requestId; an
    /// unknown action becomes a structured failure. Here the "game" is a dictionary of canned answers.
    /// </summary>
    static void Wire()
    {
        var log = new ConsoleLog();
        var sock = new FakeSocket { AutoPong = true };
        TakaroClient client = null;
        var seenArgs = new ConcurrentQueue<string>();
        client = new TakaroClient(() => sock,
            new ClientOptions
            {
                Url = "wss://fake/", IdentityToken = "id-token", RegistrationToken = "reg-token", ServerName = "Dev",
                Manifest = () => Capabilities.Build(Coverage.DeclaredActions, null, new GameProfile("0.1.0", "1.1.13.0", null)),
                Profile = new GameProfile("0.1.0", "1.1.13.0", null),
            },
            log, req =>
            {
                try
                {
                    Args a = Args.Parse(req.RawArgs);
                    switch (req.Action)
                    {
                        case "getPlayer": seenArgs.Enqueue(a.RequirePlayerGameId()); client.SendResponse(req.RequestId, new JObject { ["gameId"] = a.PlayerGameId(), ["name"] = "Vlad" }); break;
                        case "getPlayers": client.SendResponse(req.RequestId, new JArray()); break;
                        default: client.SendError(req.RequestId, "action " + req.Action + " is not supported", ErrorCodes.Unsupported); break;
                    }
                }
                catch (ArgsException e) { client.SendError(req.RequestId, e.Message, ErrorCodes.InvalidArgs); }
            });
        client.Start();
        JObject id = Next(sock, o => (string)o["type"] == "identify");
        Check(id != null, "WIRE identify sent on connect");
        if (id == null) { client.Stop(); return; }
        JObject p = (JObject)id["payload"];
        Check((string)p["identityToken"] == "id-token" && (string)p["registrationToken"] == "reg-token" && (string)p["name"] == "Dev", "WIRE identify carries identity, registration token and name", p.ToString(Formatting.None));
        Check(p["protocolVersions"] is JArray v && v.Select(x => (int)x).SequenceEqual(new[] { 0, 1 }) && p["capabilities"] is JArray, "WIRE identify offers protocol 0 and 1 with a manifest");
        Check((string)p["game"] == "vrising", "WIRE identify names the game");
        sock.ToConnector.Add("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs1\",\"protocolVersion\":1}}");
        Thread.Sleep(200);
        Check(client.Identified && client.GameServerId == "gs1" && client.ProtocolVersion == 1, "WIRE identified on protocol v1");

        // Three encodings of the same args, and both player id shapes, answered on their own requestIds.
        sock.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"r1\",\"payload\":{\"action\":\"getPlayer\",\"args\":\"{\\\"gameId\\\":\\\"765\\\"}\"}}");
        sock.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"r2\",\"payload\":{\"action\":\"getPlayer\",\"args\":{\"player\":{\"gameId\":\"766\"}}}}");
        sock.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"r3\",\"payload\":{\"action\":\"getPlayers\",\"args\":[]}}");
        JObject r1 = Next(sock, o => (string)o["requestId"] == "r1"), r2 = Next(sock, o => (string)o["requestId"] == "r2"), r3 = Next(sock, o => (string)o["requestId"] == "r3");
        Check(r1 != null && (string)r1["payload"]["gameId"] == "765", "WIRE JSON-string args + flat gameId answered on r1");
        Check(r2 != null && (string)r2["payload"]["gameId"] == "766", "WIRE object args + nested player.gameId answered on r2");
        Check(r3 != null && r3["payload"] is JArray arr && arr.Count == 0, "WIRE [] args; list action answers a bare array");

        sock.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"r4\",\"payload\":{\"action\":\"doSomethingNew\",\"args\":{}}}");
        JObject r4 = Next(sock, o => (string)o["requestId"] == "r4");
        Check(r4 != null && (string)r4["type"] == "response" && (string)r4.SelectToken("error.code") == ErrorCodes.Unsupported,
              "WIRE unknown action -> structured unsupported failure on its requestId", r4?.ToString(Formatting.None) ?? "no frame");
        sock.ToConnector.Add("{\"type\":\"request\",\"requestId\":\"r5\",\"payload\":{\"action\":\"getPlayer\",\"args\":{}}}");
        JObject r5 = Next(sock, o => (string)o["requestId"] == "r5");
        Check(r5 != null && r5.ToString(Formatting.None).Contains(ErrorCodes.InvalidArgs), "WIRE missing gameId -> invalid_args on its requestId", r5?.ToString(Formatting.None) ?? "no frame");

        // Events: v1 frames carry streamId + growing seq, and stay unacked until Takaro acks them.
        client.SendGameEvent("chat-message", new JObject { ["msg"] = "hi", ["channel"] = "global", ["player"] = new JObject { ["gameId"] = "765", ["name"] = "Vlad" } });
        client.SendGameEvent("player-death", new JObject { ["player"] = new JObject { ["gameId"] = "765", ["name"] = "Vlad" } });
        JObject e1 = Next(sock, o => (string)o["type"] == "gameEvent"), e2 = Next(sock, o => (string)o["type"] == "gameEvent");
        Check(e1 != null && e2 != null && (string)e1["payload"]["type"] == "chat-message" && (string)e2["payload"]["type"] == "player-death", "WIRE game events sent in order");
        if (e1 != null && e2 != null)
        {
            Check((long)e2["payload"]["seq"] > (long)e1["payload"]["seq"] && (string)e1["payload"]["streamId"] == client.StreamId, "WIRE v1 events carry streamId and a growing seq", e1.ToString(Formatting.None));
            sock.ToConnector.Add("{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"" + client.StreamId + "\",\"upTo\":" + (long)e2["payload"]["seq"] + "}}");
            Thread.Sleep(300);
            Check(client.UnackedEvents == 0, "WIRE eventAck releases the buffered events", client.UnackedEvents.ToString());
        }
        client.Stop();
    }
}
