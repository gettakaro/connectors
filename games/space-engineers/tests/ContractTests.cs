using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using TakaroSpaceEngineers.Core;
using TakaroSpaceEngineers.Game;
using TakaroSpaceEngineers.Protocol;

/// <summary>
/// Contract tests: a fake Takaro and a fake Space Engineers (IGame) drive the real protocol client, actions and
/// events. Run: mono contract-tests.exe &lt;capabilities.json&gt;
/// </summary>
public static partial class ContractTests
{
    static int _pass, _fail;

    const string P1 = "76561198000000001", P2 = "76561198000000002", Offline = "76561198000000099", Xbox = "2535400000000001";
    const string Plate = "Component/SteelPlate";

    static void Check(bool ok, string name, string detail = "")
    {
        if (ok) { _pass++; Console.WriteLine("PASS " + name); }
        else { _fail++; Console.WriteLine("FAIL " + name + (detail.Length > 0 ? " :: " + detail : "")); }
    }

    public static int Main(string[] argv)
    {
        string caps = argv.Length > 0 ? argv[0] : "capabilities.json";
        Run("coverage drift", () => CoverageDrift(caps));
        Run("args shapes", ArgsShapes);
        Run("config", ConfigTests);
        Run("identity", IdentityTests);
        Run("bans", BanTests);
        Run("ban notes", BanNoteTests);
        Run("player registry", PlayerRegistryTests);
        Run("log redaction", RedactionTests);
        Run("inventory", InventoryTests);
        Run("progression", ProgressionTests);
        Run("console", ConsoleTests);
        Run("shutdown", ShutdownTests);
        Run("player actions", PlayerActionTests);
        Run("profile", ProfileTests);
        Run("events", EventTests);
        Run("log events", LogEventTests);
        Run("log tail", LogTailTests);
        Run("websocket", WebSocketTests);
        Run("identify waits for start", IdentifyWaitsForStart);
        Run("wire", Wire);
        Run("wire v0 errors", WireV0Errors);
        Run("reconnect delays", ReconnectDelays);
        Run("reconnect wire", ReconnectWire);
        Run("malformed requests", MalformedRequests);
        Run("protocol version", ProtocolVersionChoice);
        Run("event ack and resend", EventAckAndResend);
        Run("offline outbox full", OfflineOutboxFull);
        Run("slow socket", SlowSocketDropsEvents);
        Run("stale frames", StaleFramesAfterReconnect);
        Run("tls", TlsTests);
        Console.WriteLine("\n" + _pass + " passed, " + _fail + " failed");
        Console.Out.Flush();
        // Background protocol threads are still alive; exit hard so Mono's teardown cannot mask the result.
        Environment.Exit(_fail == 0 ? 0 : 1);
        return 0;
    }

    static void Run(string name, Action t)
    {
        try { t(); }
        catch (Exception e) { Check(false, name + " threw", e.ToString()); }
    }

    // ------------------------------------------------------------------ fakes

    sealed class TestLog : ILog
    {
        public readonly List<string> Lines = new List<string>();
        public void Debug(string s) { lock (Lines) Lines.Add("DEBUG " + s); }
        public void Info(string s) { lock (Lines) Lines.Add("INFO " + s); }
        public void Warn(string s) { lock (Lines) Lines.Add("WARN " + s); }
        public void Error(string s) { lock (Lines) Lines.Add("ERROR " + s); }
    }

    sealed class Chat { public string Text, Sender, To, Color; }

    sealed class FakeGame : IGame
    {
        public readonly Dictionary<string, OnlinePlayer> Players = new Dictionary<string, OnlinePlayer>();
        public readonly List<Chat> Chats = new List<Chat>();
        public readonly List<string> BanList = new List<string>();
        public readonly List<string> Gives = new List<string>();
        public readonly List<double[]> Teleports = new List<double[]>();
        public List<InventoryItem> Inv = new List<InventoryItem>();
        public List<BuffLevel> BuffList;
        public string NotReady;
        /// <summary>Runs inside NotReadyReason, to interleave work with an action that just started.</summary>
        public Action OnReadyCheck;
        public bool BanThrows, SaveRunning;
        public int ItemsDelayMs;
        public long Balance = 100;

        public OnlinePlayer Add(string id, string name, double x = 10, double y = 20, double z = 30)
        {
            var p = new OnlinePlayer { GameId = id, Name = name, X = x, Y = y, Z = z, PingMs = 40, Ip = "203.0.113.5" };
            lock (Players) Players[id] = p;
            return p;
        }

        OnlinePlayer Get(string id) { lock (Players) return id != null && Players.TryGetValue(id, out OnlinePlayer p) ? p : null; }

        public string NotReadyReason() { Action a = OnReadyCheck; OnReadyCheck = null; a?.Invoke(); return NotReady; }
        public List<OnlinePlayer> Online() { lock (Players) return Players.Values.ToList(); }
        public bool SendChat(string text, string sender, string to, string colorHex)
        {
            if (to != null && Get(to) == null) return false;
            lock (Chats) Chats.Add(new Chat { Text = text, Sender = sender, To = to, Color = colorHex });
            return true;
        }
        public bool Kick(string id) { lock (Players) return Players.Remove(id); }
        public void Ban(string id)
        {
            if (BanThrows) throw new InvalidOperationException("config is read-only");
            if (!BanList.Contains(id)) BanList.Add(id);
            Kick(id);
        }
        public bool Unban(string id) { return BanList.Remove(id); }
        public List<string> Bans() { return BanList.ToList(); }
        public bool Teleport(string id, double x, double y, double z)
        {
            OnlinePlayer p = Get(id);
            if (p == null || p.Dead) return false;
            lock (Teleports) Teleports.Add(new[] { x, y, z });
            return true;
        }
        public GiveResult Give(string id, string itemCode, int amount)
        {
            if (Get(id).Dead) return new GiveResult { Error = "player " + id + " has no body in the world; give the item after they spawn" };
            if (itemCode != Plate) return new GiveResult { Error = "unknown item '" + itemCode + "'" };
            lock (Gives) Gives.Add(id + ":" + itemCode + "x" + amount);
            return new GiveResult { Ok = true, Code = Plate, Name = "Steel Plate", Given = amount };
        }
        public List<InventoryItem> Inventory(string id) { return Inv; }
        public List<CatalogEntry> Items()
        {
            if (ItemsDelayMs > 0) Thread.Sleep(ItemsDelayMs);
            return new List<CatalogEntry> { new CatalogEntry { Code = Plate, Name = "Steel Plate" }, new CatalogEntry { Code = "Ore/Iron", Name = "Iron Ore", Description = "Rock" } };
        }
        public List<CatalogEntry> Entities() { return new List<CatalogEntry> { new CatalogEntry { Code = "Wolf", Name = "Wolf" } }; }
        public List<LocationEntry> Locations()
        {
            return new List<LocationEntry> { new LocationEntry { Code = "EarthLike-1d120000", Name = "Earth Like", X = 131072.5, Y = 131072.5, Z = 5731072.5, Radius = 60000 }, new LocationEntry { Code = "station-1", Name = "[ABC] Station" } };
        }
        public List<BuffLevel> Buffs(string id) { return BuffList; }
        public ServerStatus Status() { return new ServerStatus { WorldName = "Test", GameVersion = "1.209.024", SimSpeed = 1, Players = Players.Count, MaxPlayers = 8, UptimeMinutes = 5 }; }
        public bool Save() { return !SaveRunning; }
        public long? Credits(string id, long delta) { if (Balance + delta < 0) return null; Balance += delta; return Balance; }
    }

    sealed class Rig
    {
        public readonly FakeGame Game = new FakeGame();
        public readonly PlayerRegistry Players = new PlayerRegistry(null);
        public readonly TestLog Log = new TestLog();
        public readonly Config Cfg = Config.Parse(new[] { "SERVER_NAME=Dev" });
        public readonly BanStore Bans;
        public int ShutdownCalls;
        public Action OnShutdown;
        public Actions Actions;

        public Rig(string bansPath = null)
        {
            Bans = new BanStore(bansPath, Log);
            Actions = new Actions(Game, new InlineThread(), Players, Bans, Cfg, Log, () => { OnShutdown?.Invoke(); Interlocked.Increment(ref ShutdownCalls); }) { ReasonDelay = TimeSpan.Zero };
        }

        public JToken Run(string action, JToken args) { return Actions.Run(action, Args.Parse(args)).GetAwaiter().GetResult(); }
        public JObject Console(string command) { return (JObject)Run("executeConsoleCommand", new JObject { ["command"] = command }); }

        /// <summary>The exception the action fails with, or null when it succeeds.</summary>
        public Exception Fails(string action, JToken args)
        {
            try { Run(action, args); return null; }
            catch (Exception e) { return e; }
        }
    }

    static JObject J(string json) { return JObject.Parse(json); }
    static JObject For(string id) { return new JObject { ["player"] = new JObject { ["gameId"] = id } }; }
    static JObject With(JObject o, string key, JToken value) { o[key] = value; return o; }

    static string Code(Exception e)
    {
        if (e == null) return "none";
        Actions.Classify(e, out string code, out string _);
        return code;
    }

    static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "takaro-se-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    // ------------------------------------------------------------------ coverage

    static void CoverageDrift(string capsPath)
    {
        JObject caps = JObject.Parse(File.ReadAllText(capsPath));
        var fromJson = new Dictionary<string, JObject>();
        foreach (string kind in new[] { "actions", "events" })
            foreach (JProperty p in ((JObject)caps[kind]).Properties()) fromJson[kind.TrimEnd('s') + ":" + p.Name] = (JObject)p.Value;
        var drift = new List<string>();
        foreach (Coverage.Entry e in Coverage.All)
        {
            if (!fromJson.TryGetValue(e.Kind + ":" + e.Name, out JObject j)) { drift.Add(e.Name + " missing"); continue; }
            if ((string)j["status"] != e.Status) drift.Add(e.Name + " status");
            if ((string)j["responseShape"] != e.ResponseShape) drift.Add(e.Name + " responseShape");
            if ((string)j["reason"] != e.Reason) drift.Add(e.Name + " reason");
        }
        Check(drift.Count == 0 && fromJson.Count == Coverage.All.Count, "capabilities.json == Coverage registry (names, kinds, statuses, shapes, reasons)", string.Join(", ", drift));
        Check(new HashSet<string>(Coverage.All.Select(e => e.Status)).SetEquals(((JArray)caps["statusVocabulary"]).Select(t => (string)t)), "statusVocabulary lists exactly the statuses in use");
        Check(Coverage.All.Where(e => e.Kind == "action" && e.Status == Coverage.Live).Select(e => e.Name).OrderBy(n => n).SequenceEqual(Actions.Supported.OrderBy(n => n)),
            "live-supported actions == handled actions");
        Check(Coverage.All.Count(e => e.Kind == "action") == 21 && Coverage.All.Where(e => e.Kind == "event").Select(e => e.Name).SequenceEqual(Capabilities.EventTypes), "21 actions and the six events are classified");

        var rig = new Rig();
        foreach (string a in new[] { "getMapInfo", "getMapTile" }) Check(Code(rig.Fails(a, new JObject())) == ErrorCodes.Unsupported, a + " answers unsupported");
        JArray manifest = Capabilities.Build(Actions.Supported);
        Check(manifest.Count(c => ((string)c["name"]).StartsWith("events.")) == 6 && manifest.All(c => (string)c["name"] != "map"), "the manifest declares the six events and no map");
    }

    // ------------------------------------------------------------------ args

    static void ArgsShapes()
    {
        Check(Args.Parse(new JArray()).Raw.Count == 0, "WIRE-3 args [] -> empty");
        Check(Args.Parse(new JObject()).Raw.Count == 0, "WIRE-3 args {} -> empty");
        Check(Args.Parse(JValue.CreateNull()).Raw.Count == 0 && Args.Parse(null).Raw.Count == 0, "WIRE-3 args null -> empty");
        Check(Args.Parse(new JValue("{}")).Raw.Count == 0 && Args.Parse(new JValue("")).Raw.Count == 0, "WIRE-3 args \"{}\" and \"\" strings -> empty");
        Check(Args.Parse(new JValue("{\"gameId\":\"" + P1 + "\"}")).PlayerGameId() == P1, "WIRE-3 JSON-encoded string args");
        Check(Args.Parse(J("{\"gameId\":\"" + P1 + "\"}")).PlayerGameId() == P1, "WIRE-4 flat { gameId }");
        Check(Args.Parse(J("{\"player\":{\"gameId\":\"" + P1 + "\"}}")).PlayerGameId() == P1, "WIRE-4 nested { player: { gameId } }");
        Check(Args.Parse(J("{\"player\":{\"id\":\"pog\",\"player\":{\"gameId\":\"" + P1 + "\"}}}")).PlayerGameId() == P1, "WIRE-4 PlayerOnGameserver row");
        Check(Args.Parse(J("{\"gameId\":null,\"player\":{\"gameId\":\"" + P1 + "\"}}")).PlayerGameId() == P1, "WIRE-4 explicit null gameId falls back to player.gameId");
        var withNull = Args.Parse(J("{\"reason\":null,\"x\":\"1.5\",\"y\":2,\"z\":null}"));
        Check(withNull.Str("reason") == null && withNull.Num("x") == 1.5 && withNull.Num("y") == 2 && withNull.Num("z") == null, "WIRE-3 explicit JSON null + numeric strings");
        var ban = Args.Parse(new JValue("{\"expiresAt\":\"2026-11-04T09:00:00Z\"}"));
        Check(ban.Str("expiresAt") == "2026-11-04T09:00:00Z", "expiresAt in a JSON string stays a string");
        bool threw = false;
        try { Args.Parse(new JValue("{not json")); } catch (ArgsException) { threw = true; }
        Check(threw, "malformed JSON string -> ArgsException");
        threw = false;
        try { Args.Parse(new JValue(5)); } catch (ArgsException) { threw = true; }
        Check(threw, "number args -> ArgsException");
    }

    static void ConfigTests()
    {
        Config c = Config.Parse(new[] { "# x", "SERVER_NAME=My  Server!", "CHAT_COLOR=zz", "LOG_LINES_PER_MINUTE=-4", "PROTOCOL_VERSION=0", "UNKNOWN=1", "junk" });
        Check(c.IdentityToken == "space-engineers-my-server" && c.ChatColor == "#62C1FF" && c.LogLinesPerMinute == 0 && c.ProtocolVersion == 0, "config: derived identity, bad colour ignored, bounds", c.IdentityToken);
        Check(Config.Parse(new[] { "CHAT_COLOR=FF0000" }).ChatColor == "#FF0000", "config: a colour without # is accepted");

        string dir = TempDir(), kept = Path.Combine(dir, "Takaro", Config.IdentityFileName);
        Config first = Config.Parse(new[] { "SERVER_NAME=Server A" });
        first.UseStoredIdentity(kept);
        Check(first.IdentityToken == "space-engineers-server-a" && File.ReadAllText(kept).Trim() == "space-engineers-server-a",
            "config: a blank IDENTITY_TOKEN is derived as before on the first start and kept in identity.txt");
        Config renamed = Config.Parse(new[] { "SERVER_NAME=Renamed Server" });
        renamed.UseStoredIdentity(kept);
        Check(renamed.IdentityToken == "space-engineers-server-a", "config: after a rename the kept identity is used, so Takaro sees the same server", renamed.IdentityToken);
        Config twin = Config.Parse(new[] { "SERVER_NAME=Server-A" });
        twin.UseStoredIdentity(Path.Combine(dir, "other", Config.IdentityFileName));
        Check(twin.IdentityToken == "space-engineers-server-a", "config: a fresh install derives the same way as before (existing servers keep their identity)");
        Config explicitToken = Config.Parse(new[] { "SERVER_NAME=Renamed Server", "IDENTITY_TOKEN=my-own" });
        explicitToken.UseStoredIdentity(kept);
        Check(explicitToken.IdentityToken == "my-own" && File.ReadAllText(kept).Trim() == "space-engineers-server-a", "config: an explicit IDENTITY_TOKEN wins and leaves identity.txt alone");
        Directory.Delete(dir, true);
        var known = new HashSet<string>(new ConsoleCommands(null, null, null).Names, StringComparer.OrdinalIgnoreCase);
        Check(new Config().ConsoleAllowlist.SetEquals(known), "config: the default allowlist is exactly the commands that exist", string.Join(",", known));
    }

    static void IdentityTests()
    {
        JObject steam = PlayerRegistry.Identity(P1, "Alice");
        Check((string)steam["steamId"] == P1 && (string)steam["platformId"] == "steam:" + P1 && steam["xboxLiveId"] == null, "DATA-9 Steam: steamId + platformId");
        JObject xbox = PlayerRegistry.Identity(Xbox, "Bob", "xbox");
        Check((string)xbox["xboxLiveId"] == Xbox && (string)xbox["platformId"] == "xbox:" + Xbox && xbox["steamId"] == null, "DATA-9 Xbox: xboxLiveId + platformId, no steamId");
        JObject psn = PlayerRegistry.Identity("4000000000000001", "Cy", "psn");
        Check((string)psn["platformId"] == "psn:4000000000000001" && psn["steamId"] == null && psn["xboxLiveId"] == null, "DATA-9 PlayStation: platformId only");
        Check(PlayerRegistry.Identity(Xbox, null)["platformId"] == null, "an unknown platform is left out, not guessed");
        Check(PlayerRegistry.IsGameId("18446744073709551615") && !PlayerRegistry.IsGameId("18446744073709551616") && !PlayerRegistry.IsGameId("Alice") && !PlayerRegistry.IsGameId("0"), "account ids are unsigned 64 bit numbers");

        string dir = TempDir();
        var first = new PlayerRegistry(Path.Combine(dir, "players.json"));
        first.Touch(new OnlinePlayer { GameId = Xbox, Platform = "xbox", Name = "Bob", X = 1234567.891, Y = 2, Z = 3 });
        first.Save();
        PlayerRecord r = new PlayerRegistry(Path.Combine(dir, "players.json")).Get(Xbox);
        Check(r != null && r.Name == "Bob" && r.Platform == "xbox" && !r.Online && (double)PlayerRegistry.PositionOf(r)["x"] == 1234567.89, "DATA-5 players.json keeps id, platform, name and a precise position over a restart");
        Directory.Delete(dir, true);
    }

    // ------------------------------------------------------------------ bans

    static void BanTests()
    {
        string dir = TempDir(), file = Path.Combine(dir, "bans.json");
        var rig = new Rig(file);
        rig.Game.Add(P1, "Alice");
        Check(rig.Run("listBans", new JArray()) is JArray none && none.Count == 0, "listBans with no bans -> []");

        DateTime end = DateTime.UtcNow.AddHours(1);
        rig.Run("banPlayer", new JValue(new JObject { ["player"] = new JObject { ["gameId"] = P1 }, ["reason"] = "grief", ["expiresAt"] = end.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") }.ToString()));
        Check(rig.Game.BanList.SequenceEqual(new[] { P1 }) && !rig.Game.Online().Any(), "banPlayer uses the server's own list and removes the player");
        Check(rig.Game.Chats.Count == 1 && rig.Game.Chats[0].To == P1 && rig.Game.Chats[0].Text.Contains("grief"), "an online player is told the reason first");
        rig.Run("banPlayer", With(For(P2), "expiresAt", JValue.CreateNull()));
        rig.Game.BanList.Add(Offline); // banned by an admin in game
        var rows = ((JArray)rig.Run("listBans", new JObject())).ToDictionary(b => (string)b["player"]["gameId"], b => (JObject)b);
        Check(rows.Count == 3 && (string)rows[P1]["reason"] == "grief" && (string)rows[P1]["expiresAt"] == end.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") && (string)rows[P1]["player"]["name"] == "Alice",
            "listBans: timed ban with reason, ISO expiry and known name", rows.ContainsKey(P1) ? rows[P1].ToString() : "");
        Check((string)rows[P2]["expiresAt"] == null && (string)rows[P2]["reason"] == null && (string)rows[P2]["player"]["name"] == P2, "listBans: permanent ban of an unknown offline player, name falls back to the id");
        Check((string)rows[Offline]["expiresAt"] == null, "listBans: a ban made in game is listed as permanent");

        // a restart keeps the expiry, and only a ban that ran out is lifted
        var later = new Rig(file);
        later.Game.BanList.AddRange(rig.Game.BanList);
        Check(later.Bans.Get(P1)?.ExpiresAt != null && Math.Abs((later.Bans.Get(P1).ExpiresAt.Value - end).TotalSeconds) < 1, "bans.json keeps the expiry over a restart");
        later.Actions.LiftExpiredBans().GetAwaiter().GetResult();
        Check(later.Game.BanList.Count == 3, "no ban is lifted early");
        later.Bans.Set(P1, "grief", DateTime.UtcNow.AddSeconds(-1));
        Check(((JArray)later.Run("listBans", new JObject())).Count == 2, "a ban that ran out is no longer listed");
        later.Game.NotReady = "loading";
        later.Actions.LiftExpiredBans().GetAwaiter().GetResult();
        Check(later.Game.BanList.Contains(P1) && later.Bans.Get(P1) != null, "nothing is lifted or forgotten while the world loads");
        later.Game.NotReady = null;
        later.Actions.LiftExpiredBans().GetAwaiter().GetResult();
        Check(!later.Game.BanList.Contains(P1) && later.Game.BanList.Contains(P2) && later.Bans.Get(P1) == null, "a ban that ran out is lifted, others stay");

        rig.Run("unbanPlayer", For(P2));
        rig.Run("unbanPlayer", For(P2));
        Check(!rig.Game.BanList.Contains(P2), "unbanPlayer works for an offline player and twice in a row");
        Check(Code(rig.Fails("banPlayer", For("Alice"))) == ErrorCodes.InvalidArgs, "banPlayer by name is refused");
        Check(Code(rig.Fails("banPlayer", With(For(P2), "expiresAt", "soon"))) == ErrorCodes.InvalidArgs && !rig.Game.BanList.Contains(P2), "an unreadable expiry never becomes a permanent ban");
        Check(Code(rig.Fails("banPlayer", With(For(P2), "expiresAt", "2020-01-01T00:00:00Z"))) == ErrorCodes.InvalidArgs, "an expiry in the past is refused");
        foreach (JToken shape in new JToken[] { new JObject { ["at"] = "2099-01-01T00:00:00Z" }, new JArray("2099-01-01T00:00:00Z"), new JValue(true), new JValue(5) })
            Check(Code(rig.Fails("banPlayer", With(For(P2), "expiresAt", shape))) == ErrorCodes.InvalidArgs && !rig.Game.BanList.Contains(P2) && rig.Bans.Get(P2) == null,
                "expiresAt as " + shape.Type.ToString().ToLowerInvariant() + " -> invalid_args, never a permanent ban");
        DateTime parsedEnd = DateTime.UtcNow.AddHours(2);
        rig.Run("banPlayer", With(For(P2), "expiresAt", new JValue(parsedEnd)));
        Check(rig.Game.BanList.Contains(P2) && rig.Bans.Get(P2)?.ExpiresAt != null && Math.Abs((rig.Bans.Get(P2).ExpiresAt.Value - parsedEnd).TotalSeconds) < 1,
            "expiresAt already parsed as a date (object args) is a timed ban");
        rig.Run("unbanPlayer", For(P2));
        rig.Game.BanThrows = true;
        Check(Code(rig.Fails("banPlayer", For(P2))) == ErrorCodes.Internal && rig.Bans.Get(P2) == null, "a ban the game refuses leaves no note behind");

        File.WriteAllText(file, "{ broken");
        var damaged = new Rig(file);
        Check(damaged.Log.Lines.Any(l => l.StartsWith("ERROR")) && File.Exists(file + ".broken"), "an unreadable bans.json is reported and kept aside");
        Directory.Delete(dir, true);
    }

    static void BanNoteTests()
    {
        string dir = TempDir();
        // bans.json cannot be written: its folder does not exist.
        var rig = new Rig(Path.Combine(dir, "missing", "bans.json"));
        rig.Game.Add(P1, "Alice");
        Exception e = rig.Fails("banPlayer", With(For(P1), "expiresAt", DateTime.UtcNow.AddHours(1).ToString("o")));
        Check(Code(e) == ErrorCodes.GameError && ((string)e.Message).Contains("bans.json") && !rig.Game.BanList.Contains(P1) && rig.Bans.Get(P1) == null,
            "a ban note that cannot be saved fails the ban: no timed ban without its end", e?.Message ?? "succeeded");
        Check(rig.Log.Lines.Any(l => l.StartsWith("ERROR") && l.Contains("bans.json")), "the write failure is logged");

        // A new, longer ban set after the expired list was taken but before the lift runs.
        var race = new Rig();
        race.Game.BanList.Add(P1);
        race.Bans.Set(P1, "old", DateTime.UtcNow.AddSeconds(-1));
        DateTime longer = DateTime.UtcNow.AddDays(1);
        race.Game.OnReadyCheck = () => race.Bans.Set(P1, "again", longer);
        race.Actions.LiftExpiredBans().GetAwaiter().GetResult();
        Check(race.Game.BanList.Contains(P1) && race.Bans.Get(P1)?.Reason == "again" && race.Bans.Get(P1).ExpiresAt == longer,
            "a ban renewed while expired bans are lifted stays, with its note");
        race.Bans.Set(P1, "old", DateTime.UtcNow.AddSeconds(-1));
        race.Game.OnReadyCheck = () => race.Bans.Set(P1, "forever", null);
        race.Actions.LiftExpiredBans().GetAwaiter().GetResult();
        Check(race.Game.BanList.Contains(P1) && race.Bans.Get(P1)?.Reason == "forever", "a ban made permanent meanwhile stays");
        race.Bans.Set(P1, "old", DateTime.UtcNow.AddSeconds(-1));
        race.Actions.LiftExpiredBans().GetAwaiter().GetResult();
        Check(!race.Game.BanList.Contains(P1) && race.Bans.Get(P1) == null, "an expired ban with no change in between is lifted");
        Directory.Delete(dir, true);
    }

    static void PlayerRegistryTests()
    {
        var reg = new PlayerRegistry(null);
        var alice = new OnlinePlayer { GameId = P1, Name = "Alice", X = 1, Y = 2, Z = 3, HasPosition = true };
        reg.Touch(alice);
        long takenAt = reg.Clock;                    // the game thread takes the snapshot...
        var snapshot = new List<OnlinePlayer> { new OnlinePlayer { GameId = P1, Name = "Alice", X = 9, Y = 9, Z = 9, HasPosition = true } };
        reg.SetOffline(P1);                          // ...Alice leaves before the worker applies it
        List<PlayerRecord> list = reg.Update(snapshot, takenAt);
        Check(list.Count == 0 && !reg.Get(P1).Online && reg.Get(P1).X == 1, "a snapshot taken before a disconnect does not bring the player back online or move them");

        long before = reg.Clock;
        reg.Touch(new OnlinePlayer { GameId = P2, Name = "Bob" }); // connects after the snapshot
        reg.Update(new List<OnlinePlayer>(), before);
        Check(reg.Get(P2).Online, "a snapshot taken before a connect does not mark that player offline");
        reg.Update(new List<OnlinePlayer>(), reg.Clock);
        Check(!reg.Get(P2).Online, "a newer snapshot without the player marks them offline");

        reg.Touch(alice);
        PlayerRecord copy = reg.Get(P1);
        copy.Name = "Mallory"; copy.Online = false;
        PlayerRecord touched = reg.Touch(alice);
        touched.X = 500;
        List<PlayerRecord> updated = reg.Update(new[] { alice });
        updated[0].Name = "Eve";
        Check(reg.Get(P1).Name == "Alice" && reg.Get(P1).Online && reg.Get(P1).X == 1, "Get, Touch and Update hand out copies; changing one does not change the registry");
    }

    static void RedactionTests()
    {
        string plain = "{\"type\":\"identify\",\"payload\":{\"identityToken\":\"secret-id\",\"registrationToken\":\"secret-reg\"}}";
        string encoded = new JObject { ["type"] = "request", ["payload"] = new JObject { ["args"] = "{\"identityToken\":\"secret-id\", \"registrationToken\" : \"secret-reg\"}" } }.ToString(Newtonsoft.Json.Formatting.None);
        foreach (string s in new[] { plain, encoded })
        {
            string clipped = LogText.Clip(s);
            Check(!clipped.Contains("secret") && clipped.Split(new[] { "<redacted>" }, StringSplitOptions.None).Length == 3,
                "tokens are redacted in the log, also inside JSON-encoded args", clipped);
        }
        Check(LogText.Clip("{\"name\":\"Dev\"}") == "{\"name\":\"Dev\"}", "other fields are kept");
    }

    // ------------------------------------------------------------------ inventory and progression

    static void InventoryTests()
    {
        JArray inv = Actions.InventoryJson(new[]
        {
            new InventoryItem { Code = "Ore/Iron", Name = "Iron Ore", Amount = 10.75 }, new InventoryItem { Code = "Ore/Iron", Name = "Iron Ore", Amount = 0.5 },
            new InventoryItem { Code = "Ingot/Iron", Name = "Iron Ingot", Amount = 0.2 }, new InventoryItem { Code = Plate, Name = "Steel Plate", Amount = 3 },
            new InventoryItem { Code = "Ore/Ice", Name = "Ice", Amount = 0 },
        });
        Check(string.Join(",", inv.Select(i => (string)i["code"] + "=" + (long)i["amount"])) == "Ore/Iron=11,Ingot/Iron=1," + Plate + "=3" && inv.All(i => i["amount"].Type == JTokenType.Integer),
            "stacks merge, fractions round down but never to zero, empty stacks are left out", inv.ToString());
        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        rig.Game.Inv = null;
        Check(rig.Run("getPlayerInventory", For(P1)) is JArray dead && dead.Count == 0, "getPlayerInventory of a dead player -> []");
        Check(Code(rig.Fails("getPlayerInventory", For(Offline))) == ErrorCodes.NotFound, "getPlayerInventory of an offline player -> not_found");
    }

    static void ProgressionTests()
    {
        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        Check(rig.Run("getPlayerProgression", For(P1)).Type == JTokenType.Null && rig.Run("getPlayerProgression", For(Offline)).Type == JTokenType.Null, "progression: buffs off or offline -> null");
        rig.Game.BuffList = new List<BuffLevel> { new BuffLevel { Key = "buff.welding-speed", Name = "Welding Speed", Level = 2 } };
        Check(rig.Run("getPlayerProgression", For(P1)).ToString(Newtonsoft.Json.Formatting.None) == "[{\"key\":\"buff.welding-speed\",\"name\":\"Welding Speed\",\"level\":2}]", "progression: one track per buff");
        rig.Game.BuffList = new List<BuffLevel> { new BuffLevel { Key = "welding-speed", Name = "Bad", Level = 1 }, new BuffLevel { Key = "character", Name = "Bad", Level = 1 }, new BuffLevel { Key = "buff.max-health", Name = "Maximum Health", Level = 0 } };
        Check(rig.Run("getPlayerProgression", For(P1)).ToString(Newtonsoft.Json.Formatting.None) == "[{\"key\":\"buff.max-health\",\"name\":\"Maximum Health\",\"level\":0}]", "progression: keys Takaro refuses are left out");
    }

    // ------------------------------------------------------------------ console + shutdown

    static void ConsoleTests()
    {
        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        JObject no = rig.Console("shutdown now");
        Check(!(bool)no["success"] && ((string)no["errorMessage"]).StartsWith("command_not_allowed"), "a command outside the allowlist is refused");
        Check(!(bool)rig.Console(null)["success"] && !(bool)rig.Console("  ")["success"], "a missing command fails");

        Check(((string)rig.Console("help")["rawResult"]).Split('\n').Length == 11, "help lists every other command", (string)rig.Console("help")["rawResult"]);
        Check((string)rig.Console("players")["rawResult"] == P1 + " Alice (40 ms)", "players");
        Check(((string)rig.Console("status")["rawResult"]).Contains("players: 1/8"), "status");
        Check((bool)rig.Console("SAY hello  there")["success"] && rig.Game.Chats.Last().Text == "hello  there" && rig.Game.Chats.Last().To == null, "say keeps the text as typed, commands ignore case");
        Check((bool)rig.Console("give alice " + Plate + " 5")["success"] && rig.Game.Gives.SequenceEqual(new[] { P1 + ":" + Plate + "x5" }), "give by player name");
        JObject bad = rig.Console("give alice nope");
        Check(!(bool)bad["success"] && (string)bad["errorMessage"] == "unknown item 'nope'" && (string)bad["rawResult"] == "", "a failing command -> success false with the reason", bad.ToString());
        Check((bool)rig.Console("teleport " + P1 + " 1 -2.5 3")["success"] && rig.Game.Teleports[0].SequenceEqual(new[] { 1, -2.5, 3 }), "teleport");
        Check(((string)rig.Console("teleport alice 1 2")["errorMessage"]).StartsWith("usage: teleport"), "wrong arguments -> usage");
        Check((string)rig.Console("credits alice")["rawResult"] == P1 + " has 100 Space Credits" && (string)rig.Console("credits alice +50")["rawResult"] == P1 + " has 150 Space Credits"
              && !(bool)rig.Console("credits alice -999")["success"], "credits shows, changes and refuses to overdraw");
        Check(!(bool)rig.Console("kick nobody")["success"], "an unknown player name fails");
        Check((bool)rig.Console("ban alice being rude")["success"] && ((string)rig.Console("bans")["rawResult"]).EndsWith("permanent: being rude"), "ban with a reason shows in bans", (string)rig.Console("bans")["rawResult"]);
        Check((bool)rig.Console("unban " + P1)["success"] && (string)rig.Console("bans")["rawResult"] == "nobody is banned", "unban");
        rig.Game.SaveRunning = true;
        Check(!(bool)rig.Console("save")["success"], "save while saving fails");

        rig.Cfg.ConsoleAllowlist = Config.Parse(new[] { "CONSOLE_ALLOWLIST=help, save" }).ConsoleAllowlist;
        Check(!(bool)rig.Console("players")["success"] && ((string)rig.Console("help")["rawResult"]).StartsWith("save"), "CONSOLE_ALLOWLIST replaces the default list, also in help");
    }

    static void ShutdownTests()
    {
        var rig = new Rig();
        Check(rig.Fails("shutdown", new JObject()) is ActionFailure && rig.ShutdownCalls == 0, "shutdown is off by default");
        rig.Cfg.EnableDestructiveCommands = true;
        Check(rig.Run("shutdown", new JObject()).Type == JTokenType.Null && rig.ShutdownCalls == 0, "shutdown enabled -> null reply; the exit waits for Answer to write the reply (see wire)");
    }

    // ------------------------------------------------------------------ player actions

    static void PlayerActionTests()
    {
        var rig = new Rig();
        OnlinePlayer alice = rig.Game.Add(P1, "Alice", 1234567.234, 5.678, 9.1);
        rig.Game.Add(P2, "Bob");

        Check(rig.Run("getPlayers", new JArray()) is JArray pa && pa.Count == 2 && pa.All(p => (string)p["platformId"] == "steam:" + (string)p["gameId"] && (int)p["ping"] == 40 && p["ip"] != null), "getPlayers -> bare array of IGamePlayer");
        JToken loc = rig.Run("getPlayerLocation", For(P1));
        Check((double)loc["x"] == 1234567.23 && (double)loc["z"] == 9.1, "getPlayerLocation keeps precision far from the origin", loc.ToString());
        alice.HasPosition = false;
        Check((double)rig.Run("getPlayerLocation", For(P1))["x"] == 1234567.23, "a player without a body keeps the last position");
        alice.HasPosition = true;
        Check(rig.Run("getPlayerLocation", For(Offline)).Type == JTokenType.Null, "getPlayerLocation of an unknown player -> null");
        JToken off = rig.Run("getPlayer", J("{\"gameId\":\"" + Offline + "\"}"));
        Check((string)off["gameId"] == Offline && (string)off["name"] == Offline && off["ping"] == null, "getPlayer of an unknown id -> identity, not an error");
        Check(rig.Run("getPlayer", For("nobody")).Type == JTokenType.Null, "getPlayer of something that is no id -> null");
        Check(Code(rig.Fails("getPlayer", new JObject())) == ErrorCodes.InvalidArgs, "getPlayer without a gameId -> invalid_args");

        foreach (string list in new[] { "listItems", "listEntities", "listLocations" })
        {
            rig.Game.NotReady = null;
            Check(rig.Run(list, new JValue("{}")) is JArray arr && arr.Count > 0, list + " returns a bare array");
            rig.Game.NotReady = "the world is still loading";
            Check(Code(rig.Fails(list, new JObject())) == ErrorCodes.GameError, list + " fails while the world loads instead of answering an empty list");
        }
        JToken reach = rig.Run("testReachability", new JArray());
        Check(!(bool)reach["connectable"] && (string)reach["reason"] == "the world is still loading", "testReachability says why not");
        rig.Game.NotReady = null;
        Check(rig.Run("testReachability", new JArray()).ToString(Newtonsoft.Json.Formatting.None) == "{\"connectable\":true,\"reason\":null}", "testReachability -> connectable");
        JArray places = (JArray)rig.Run("listLocations", new JObject());
        Check((double)places[0]["radius"] == 60000 && places[1]["radius"] == null, "a planet has a radius, a station none");

        // giveItem
        rig.Run("giveItem", With(With(With(For(P1), "item", Plate), "amount", 2), "quality", JValue.CreateNull()));
        rig.Run("giveItem", With(With(For(P1), "item", Plate), "amount", JValue.CreateNull()));
        Check(rig.Game.Gives.SequenceEqual(new[] { P1 + ":" + Plate + "x2", P1 + ":" + Plate + "x1" }), "giveItem gives; null amount -> 1", string.Join(",", rig.Game.Gives));
        alice.Dead = true;
        Check(Code(rig.Fails("giveItem", With(For(P1), "item", Plate))) == ErrorCodes.GameError && Code(rig.Fails("teleportPlayer", With(With(With(For(P1), "x", 1), "y", 2), "z", 3))) == ErrorCodes.GameError,
            "giveItem and teleportPlayer refuse a dead player");
        alice.Dead = false;
        Check(Code(rig.Fails("giveItem", With(For(Offline), "item", Plate))) == ErrorCodes.NotFound, "giveItem to an offline player -> not_found");
        Check(Code(rig.Fails("giveItem", With(For(P1), "item", "nope"))) == ErrorCodes.GameError, "giveItem of an unknown item -> game_error");
        Check(new[] { 0, -1, 100001 }.All(n => Code(rig.Fails("giveItem", With(With(For(P1), "item", Plate), "amount", n))) == ErrorCodes.InvalidArgs) && Code(rig.Fails("giveItem", For(P1))) == ErrorCodes.InvalidArgs,
            "giveItem amount bounds, and an item is required");

        // sendMessage
        rig.Run("sendMessage", J("{\"message\":\"hello all\",\"opts\":null}"));
        rig.Run("sendMessage", new JObject { ["message"] = "hi", ["opts"] = new JObject { ["recipient"] = new JObject { ["gameId"] = P2 } } });
        rig.Run("sendMessage", new JObject { ["message"] = "psst", ["opts"] = new JObject { ["recipient"] = For(P1), ["senderNameOverride"] = "Shop" } });
        List<Chat> chats = rig.Game.Chats;
        Check(chats.Count == 3 && chats[0].To == null && chats[0].Text == "hello all" && chats[0].Sender == "Dev" && chats[0].Color == "#62C1FF", "sendMessage without a recipient is global, from the server name");
        Check(chats[1].To == P2 && chats[2].To == P1 && chats[2].Sender == "Shop", "ACT-13 sendMessage to a recipient is directed, senderNameOverride used");
        Check(Code(rig.Fails("sendMessage", new JObject { ["message"] = "x", ["opts"] = new JObject { ["recipient"] = new JObject { ["gameId"] = Offline } } })) == ErrorCodes.NotFound, "sendMessage to an offline recipient -> not_found, never a broadcast");
        Check(Code(rig.Fails("sendMessage", J("{\"message\":null}"))) == ErrorCodes.InvalidArgs, "sendMessage without a message -> invalid_args");
        int before = rig.Game.Chats.Count;
        foreach (string recipient in new[] { "{}", "{\"gameId\":null}", "{\"player\":{}}", "\"\"", "[]" })
            Check(Code(rig.Fails("sendMessage", J("{\"message\":\"x\",\"opts\":{\"recipient\":" + recipient + "}}"))) == ErrorCodes.InvalidArgs && rig.Game.Chats.Count == before,
                "sendMessage with recipient " + recipient + " -> invalid_args, never a broadcast");
        rig.Run("sendMessage", J("{\"message\":\"all\",\"opts\":{\"recipient\":null}}"));
        Check(rig.Game.Chats.Count == before + 1 && rig.Game.Chats.Last().To == null, "sendMessage with recipient null stays global");

        // teleportPlayer
        rig.Run("teleportPlayer", With(With(With(With(For(P1), "x", 1000000.25), "y", "40.5"), "z", -20), "dimension", JValue.CreateNull()));
        Check(rig.Game.Teleports.Count == 1 && rig.Game.Teleports[0].SequenceEqual(new[] { 1000000.25, 40.5, -20 }), "teleportPlayer keeps double precision (numeric string accepted)");
        Check(Code(rig.Fails("teleportPlayer", With(With(For(P1), "x", 1), "y", 2))) == ErrorCodes.InvalidArgs && Code(rig.Fails("teleportPlayer", With(With(With(For(P1), "x", "abc"), "y", 2), "z", 3))) == ErrorCodes.InvalidArgs
              && rig.Game.Teleports.Count == 1, "teleportPlayer without numeric x, y, z -> invalid_args");

        // kick
        int said = rig.Game.Chats.Count;
        rig.Run("kickPlayer", With(For(P2), "reason", JValue.CreateNull()));
        Check(!rig.Game.Online().Any(p => p.GameId == P2) && rig.Game.Chats.Count == said, "kickPlayer removes the player; no reason, no message");
        rig.Run("kickPlayer", With(For(P1), "reason", "afk"));
        Check(rig.Game.Chats.Last().To == P1 && rig.Game.Chats.Last().Text.Contains("afk"), "the kick reason is shown to that player");
        Check(Code(rig.Fails("kickPlayer", For(P2))) == ErrorCodes.NotFound, "kickPlayer of an offline player -> not_found");
    }

    static void ProfileTests()
    {
        var rig = new Rig();
        Check(Code(rig.Fails("getGameIcon", new JObject())) == ErrorCodes.Unsupported, "getGameIcon without an icon -> unsupported");
        byte[] png = GameProfile.LoadEmbeddedIcon();
        Check(png != null && png.Length <= 128 * 1024 && png[0] == 0x89 && png[1] == (byte)'P', "the icon is embedded, a PNG, within Takaro's 128 KiB limit", png == null ? "null" : png.Length + " bytes");
        var profile = new GameProfile("0.1.0", "1.209.024", png);
        JObject parameters = (JObject)Capabilities.Build(Actions.Supported, profile).First(c => (string)c["name"] == "game.profile")["parameters"];
        Check((string)parameters["name"] == "Space Engineers" && (string)parameters["version"] == "1.209.024", "game.profile declares name and version", parameters.ToString());
        rig.Actions.Profile = profile;
        JToken served = rig.Run("getGameIcon", new JArray());
        Check((string)served["revision"] == (string)parameters["icon"]["revision"] && Convert.FromBase64String((string)served["data"]).SequenceEqual(png), "getGameIcon matches the declared icon");
        var identify = new JObject();
        profile.AddToIdentify(identify);
        Check((string)identify["game"] == "space-engineers" && (string)identify["connector"]["name"] == "takaro-space-engineers" && (string)identify["connector"]["version"] == "0.1.0", "identify names the game and the connector");
    }

    // ------------------------------------------------------------------ events

    sealed class Emitted { public string Type; public JObject Data; }

    static Events NewEvents(Config cfg, List<Emitted> sink)
    {
        return new Events(new PlayerRegistry(null), cfg, new TestLog(), (t, d) => { lock (sink) sink.Add(new Emitted { Type = t, Data = d }); });
    }

    static string Keys(JObject o) { return string.Join(",", o.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)); }

    static void EventTests()
    {
        var sink = new List<Emitted>();
        Events ev = NewEvents(new Config(), sink);
        var alice = new OnlinePlayer { GameId = P1, Name = "Alice", X = 1, Y = 2, Z = 3, PingMs = 12 };
        var bob = new OnlinePlayer { GameId = P2, Name = "Bob", HasPosition = false };

        ev.Connected(alice); ev.Connected(alice); ev.Disconnected(P1); ev.Disconnected(P1); ev.Connected(alice);
        Check(string.Join(",", sink.Select(e => e.Type)) == "player-connected,player-disconnected,player-connected", "EVT connected/disconnected emit once per session");
        Check(sink.All(e => Keys(e.Data) == "player,position" && (string)e.Data["player"]["gameId"] == P1 && (string)e.Data["player"]["name"] == "Alice"), "EVT-16 the same identity on connect and disconnect");
        ev.Connected(bob);
        Check(Keys(sink.Last().Data) == "player", "a player without a body has no position yet");
        sink.Clear();
        Check(ev.DisconnectAll() == 2 && sink.Count == 2 && ev.DisconnectAll() == 0, "a server stop closes every open session once");

        sink.Clear();
        ev.Death(alice, "Bullet", bob); ev.Death(alice, "Suicide", alice); ev.Death(alice, "Wolf", null);
        Check(sink.Count == 3 && Keys(sink[0].Data) == "attacker,player,position" && (string)sink[0].Data["attacker"]["gameId"] == P2, "player-death by another player names the attacker");
        Check(Keys(sink[1].Data) == "player,position" && Keys(sink[2].Data) == "player,position", "suicide and creature deaths have no attacker");

        sink.Clear();
        ev.Chat(alice, "Global", "g", null); ev.Chat(alice, "Faction", "f", null); ev.Chat(alice, "Private", "p", bob);
        foreach (string other in new[] { "GlobalScripted", "ChatBot", "BroadcastController" }) ev.Chat(alice, other, "x", null);
        ev.Chat(alice, "Global", "", null);
        Check(string.Join(",", sink.Select(e => (string)e.Data["msg"] + ":" + (string)e.Data["channel"])) == "g:global,f:team,p:whisper", "chat channels; scripted, bot, broadcast and empty text dropped");
        Check((string)sink[2].Data["recipient"]["gameId"] == P2 && sink[0].Data["recipient"] == null, "a whisper names the recipient");

        sink.Clear();
        ev.EntityKilled(alice, "Wolf", "MR-20 Rifle");
        Check(Keys(sink[0].Data) == "entity,player,position,weapon" && (string)sink[0].Data["weapon"] == "MR-20 Rifle" && (string)sink[0].Data["entity"] == "Wolf", "entity-killed payload");
    }

    static void LogEventTests()
    {
        const string pre = "2026-12-08 09:06:55.091 - Thread:   1 ->      ";
        Check(Events.CleanLogLine(pre + "World request received: Bob  ") == "World request received: Bob", "a log line loses its time and thread prefix");
        Check(new[] { pre + "GC Memory: 660 / 660 MB", pre + "STATISTICS,0,0", pre + "MEMORY VALUES,0", pre + "Loading voxel 'x'", pre + "[Takaro] WARN y", pre + "Saving world - END", pre + "Autosave", pre + "Optimizing physics step of 3 worlds", pre, "", "  " }.All(l => Events.CleanLogLine(l) == null),
            "statistics, our own lines and blank lines are dropped");
        Check(Events.CleanLogLine(pre + "Autosave initiated") == "Autosave initiated", "one line per autosave stays");
        Check(new[] { "hkFreeListMemorySystem memory overview:", "-------", "Peak usage:", "8650752 allocated by heap", "123 ( 12%) used in main heap", "5 (0%) unused in main heap", "77 ( 3%) peak solver used (versus available)", "900 reported total", "900 computed total", "64 allocated by solver" }.All(l => Events.CleanLogLine(pre + l) == null),
            "the physics memory report at unload is not forwarded");
        Check(Events.CleanLogLine(pre + "2 players online") == "2 players online", "an ordinary line starting with a number stays");
        Check(Events.CleanLogLine(new string('x', 5000)).Length == 2000, "a long line is cut at 2000 characters");
        var sink = new List<Emitted>();
        Events ev = NewEvents(Config.Parse(new[] { "LOG_LINES_PER_MINUTE=3" }), sink);
        for (int i = 0; i < 5; i++) ev.Log(pre + "line " + i);
        Check(sink.Count == 3 && sink.All(e => e.Type == "log" && Keys(e.Data) == "msg") && (string)sink[0].Data["msg"] == "line 0", "log is budgeted per minute");
        Events off = NewEvents(Config.Parse(new[] { "FORWARD_LOG=false" }), sink);
        off.Log("x");
        Check(sink.Count == 3, "FORWARD_LOG=false sends nothing");
    }

    static void LogTailTests()
    {
        string dir = TempDir(), a = Path.Combine(dir, "a.log"), b = Path.Combine(dir, "b.log"), current = a;
        var lines = new List<string>();
        File.WriteAllText(a, "old line\n");
        var tail = new LogTail(() => current, lines.Add);
        tail.Poll();
        using (var w = new FileStream(a, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            byte[] half = System.Text.Encoding.UTF8.GetBytes("één");
            w.Write(half, 0, 1); w.Flush(); tail.Poll();
            Check(lines.Count == 0, "log tail: old content is skipped and half a line waits");
            w.Write(half, 1, half.Length - 1); w.WriteByte((byte)'\r'); w.WriteByte((byte)'\n'); w.Flush(); tail.Poll();
        }
        Check(lines.SequenceEqual(new[] { "één" }), "log tail: a line split inside a character is joined", string.Join("|", lines));
        File.WriteAllText(b, "first\nsecond\n");
        current = b;
        tail.Poll();
        Check(lines.Skip(1).SequenceEqual(new[] { "first", "second" }), "RES-2 log tail: a new file is read from its start");
        File.WriteAllText(b, "new\n");
        tail.Poll();
        Check(lines.Last() == "new", "RES-2 log tail: a truncated file is read again");
        current = Path.Combine(dir, "missing.log");
        tail.Poll();
        Directory.Delete(dir, true);
    }
}
