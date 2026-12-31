using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using TakaroUnturned.Core;
using TakaroUnturned.Game;
using TakaroUnturned.Protocol;

/// <summary>
/// Contract tests: a fake Takaro (in-memory socket) and a fake Unturned (IGame) drive the real protocol client,
/// actions and events. Run: mono contract-tests.exe &lt;capabilities.json&gt;
/// </summary>
public static partial class ContractTests
{
    static int _pass, _fail;

    const string P1 = "76561198000000001", P2 = "76561198000000002", Offline = "76561198000000099";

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
        Run("ban duration", BanDurationTests);
        Run("list bans", ListBansTests);
        Run("inventory", InventoryTests);
        Run("console", ConsoleTests);
        Run("shutdown", ShutdownTests);
        Run("player actions", PlayerActionTests);
        Run("events", EventTests);
        Run("log events", LogEventTests);
        Run("identify waits for start", IdentifyWaitsForStart);
        Run("wire", Wire);
        Run("wire v0 errors", WireV0Errors);
        Run("reconnect delays", ReconnectDelays);
        Run("reconnect wire", ReconnectWire);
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

    sealed class Chat { public string Text, To, Color, Icon; }

    sealed class FakeGame : IGame
    {
        public readonly Dictionary<string, OnlinePlayer> Players = new Dictionary<string, OnlinePlayer>();
        public readonly List<Chat> Chats = new List<Chat>();
        public readonly List<BanRow> BanList = new List<BanRow>();
        public readonly List<string> Commands = new List<string>();
        public readonly List<string> Gives = new List<string>();
        public readonly List<float[]> Teleports = new List<float[]>();
        public readonly Dictionary<string, ConsoleOutput> ConsoleAnswers = new Dictionary<string, ConsoleOutput>(StringComparer.OrdinalIgnoreCase);
        public List<InventoryItem> Inv = new List<InventoryItem>();
        public uint GameNow = 1800000000;
        public int ItemsDelayMs;
        public string LastBanId, LastBanReason;
        public uint LastBanDuration;

        public OnlinePlayer Add(string id, string name, float x = 10, float y = 20, float z = 30)
        {
            var p = new OnlinePlayer { SteamId = id, CharacterName = name, SteamName = name + "_steam", X = x, Y = y, Z = z, PingMs = 40, Ip = "203.0.113.5" };
            lock (Players) Players[id] = p;
            return p;
        }

        OnlinePlayer Get(string id) { lock (Players) return Players.TryGetValue(id, out OnlinePlayer p) ? p : null; }

        public string NotReadyReason() { return null; }
        public List<OnlinePlayer> Online() { lock (Players) return Players.Values.ToList(); }
        public bool SendChat(string text, string toSteamId, string colorHex, string iconUrl)
        {
            if (toSteamId != null && Get(toSteamId) == null) return false;
            lock (Chats) Chats.Add(new Chat { Text = text, To = toSteamId, Color = colorHex, Icon = iconUrl });
            return true;
        }
        public bool Kick(string steamId, string reason) { lock (Players) return Players.Remove(steamId); }
        public void Ban(string steamId, string reason, uint durationSeconds) { LastBanId = steamId; LastBanReason = reason; LastBanDuration = durationSeconds; }
        public bool Unban(string steamId) { return false; }
        public List<BanRow> Bans() { return BanList.ToList(); }
        public uint Now() { return GameNow; }
        public ConsoleOutput RunCommand(string command)
        {
            lock (Commands) Commands.Add(command);
            return ConsoleAnswers.TryGetValue(command.Split(' ')[0], out ConsoleOutput o) ? o : null;
        }
        public bool Teleport(string steamId, float x, float y, float z)
        {
            OnlinePlayer p = Get(steamId);
            if (p == null || p.Dead) return false;
            lock (Teleports) Teleports.Add(new[] { x, y, z });
            return true;
        }
        public GiveResult Give(string steamId, string itemCode, int amount)
        {
            OnlinePlayer p = Get(steamId);
            if (p == null) return new GiveResult { Error = "player " + steamId + " is not in the world" };
            if (p.Dead) return new GiveResult { Error = "player " + steamId + " is dead; give the item after they respawn" };
            if (itemCode != "363") return new GiveResult { Error = "unknown item '" + itemCode + "'" };
            lock (Gives) Gives.Add(steamId + ":" + itemCode + "x" + amount);
            return new GiveResult { Ok = true, Code = "363", Name = "Maplestrike", Given = amount };
        }
        public List<InventoryItem> Inventory(string steamId) { return Inv; }
        public List<CatalogEntry> Items()
        {
            if (ItemsDelayMs > 0) Thread.Sleep(ItemsDelayMs);
            return new List<CatalogEntry> { new CatalogEntry { Code = "363", Name = "Maplestrike" }, new CatalogEntry { Code = "15", Name = "Medkit", Description = "Heals" } };
        }
        public List<CatalogEntry> Entities() { return new List<CatalogEntry> { new CatalogEntry { Code = "Zombie", Name = "Zombie" } }; }
        public List<LocationEntry> Locations() { return new List<LocationEntry> { new LocationEntry { Name = "Summerside", X = 1, Y = 2, Z = 3 } }; }
        public PlayerProgress Progress(string steamId) { return null; }
        public MapFrame Map() { return null; }
        public void Shutdown(int seconds, string reason) { }
    }

    sealed class Rig
    {
        public readonly FakeGame Game = new FakeGame();
        public readonly PlayerRegistry Players = new PlayerRegistry(null);
        public readonly TestLog Log = new TestLog();
        public readonly Config Cfg = Config.Parse(new[] { "SERVER_NAME=Dev" });
        public int ShutdownCalls;
        public Actions Actions;

        public Rig() { Actions = new Actions(Game, new InlineThread(), Players, Cfg, Log, null, () => Interlocked.Increment(ref ShutdownCalls)); }

        public JToken Run(string action, JToken args) { return Actions.Run(action, Args.Parse(args)).GetAwaiter().GetResult(); }

        /// <summary>The exception the action fails with, or null when it succeeds.</summary>
        public Exception Fails(string action, JToken args)
        {
            try { Run(action, args); return null; }
            catch (Exception e) { return e; }
        }
    }

    static JObject J(string json) { return JObject.Parse(json); }

    static string Code(Exception e)
    {
        if (e == null) return "none";
        Actions.Classify(e, out string code, out string _);
        return code;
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
        var statuses = new HashSet<string>(Coverage.All.Select(e => e.Status));
        Check(statuses.SetEquals(((JArray)caps["statusVocabulary"]).Select(t => (string)t)), "statusVocabulary lists exactly the statuses in use");
        Check(Coverage.All.Select(e => e.Name).Distinct().Count() == Coverage.All.Count, "no duplicate coverage entries");

        var actionNames = new HashSet<string>(Coverage.All.Where(e => e.Kind == "action").Select(e => e.Name));
        Check(Actions.Supported.All(actionNames.Contains), "every handled action has a coverage entry",
            string.Join(",", Actions.Supported.Where(a => !actionNames.Contains(a))));
        Check(Coverage.All.Where(e => e.Kind == "action" && e.Status == Coverage.Live).All(e => Actions.Supported.Contains(e.Name)),
            "every live-supported action is handled");
        Check(Coverage.All.Count(e => e.Kind == "action") == 21 && Coverage.All.Count(e => e.Kind == "event") == 6, "21 actions + 6 events classified");
        Check(Coverage.All.Where(e => e.Kind == "event").Select(e => e.Name).SequenceEqual(Capabilities.EventTypes), "coverage events == manifest event types");

        var rig = new Rig();
        Check(Code(rig.Fails("getMapInfo", new JObject())) == ErrorCodes.Unsupported, "getMapInfo (unsupported) answers unsupported");
        JArray manifest = Capabilities.Build(Actions.Declared, null);
        Check(manifest.Count(c => ((string)c["name"]).StartsWith("events.")) == 6, "manifest declares the six events");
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

    // ------------------------------------------------------------------ bans

    static void BanDurationTests()
    {
        DateTime now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (uint gameNow in new uint[] { 0, 1764547200, 1800000000, uint.MaxValue - 100000 })
        {
            uint d = Actions.BanDuration(null, now, gameNow);
            Check((ulong)d + gameNow < uint.MaxValue && d > 0, "permanent ban never wraps (gameNow " + gameNow + ")", d.ToString());
        }
        uint perm = Actions.BanDuration(null, now, 1800000000);
        Check(perm > Actions.PermanentAfterSeconds, "permanent ban at today's clock lasts past the 50-year mark", perm.ToString());
        Check(Actions.BanDuration(now.AddSeconds(5), now, 1800000000) == 60, "expiry 5 s ahead -> 60 s minimum");
        Check(Actions.BanDuration(now.AddHours(2), now, 1800000000) == 7200, "2 h ahead -> 7200 s");
        Check(Actions.BanDuration(now.AddSeconds(3600.4), now, 1800000000) == 3601, "fractional seconds round up");
        Check(Actions.BanDuration(new DateTime(2300, 1, 1, 0, 0, 0, DateTimeKind.Utc), now, 1800000000) == perm, "expiry past 2106 is clamped to the permanent maximum");

        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        rig.Run("banPlayer", new JValue("{\"player\":{\"gameId\":\"" + P1 + "\"},\"reason\":null,\"expiresAt\":\"" + DateTime.UtcNow.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ") + "\"}"));
        Check(rig.Game.LastBanId == P1 && rig.Game.LastBanReason == "Banned" && Math.Abs((long)rig.Game.LastBanDuration - 3600) <= 2,
            "banPlayer: timed ban through a JSON string, null reason -> \"Banned\"", rig.Game.LastBanDuration.ToString());
        rig.Run("banPlayer", J("{\"gameId\":\"" + P1 + "\",\"reason\":\"grief\",\"expiresAt\":null}"));
        Check(rig.Game.LastBanReason == "grief" && (ulong)rig.Game.LastBanDuration + rig.Game.GameNow < uint.MaxValue
              && rig.Game.LastBanDuration > Actions.PermanentAfterSeconds, "banPlayer: expiresAt null -> permanent without wrap");
        Check(Code(rig.Fails("banPlayer", J("{\"gameId\":\"Alice\"}"))) == ErrorCodes.InvalidArgs, "banPlayer: a non-SteamID64 gameId is refused");

        // Only an absent or null expiresAt is permanent: anything unreadable is refused and bans nobody.
        foreach (string bad in new[] { "\"garbage\"", "\"\"", "1767225600000", "\"10:00\"", "\"Jan 5\"", "true", "{}" })
        {
            var r = new Rig();
            r.Game.Add(P1, "Alice");
            string json = "{\"gameId\":\"" + P1 + "\",\"expiresAt\":" + bad + "}";
            Check(Code(r.Fails("banPlayer", J(json))) == ErrorCodes.InvalidArgs && r.Game.LastBanId == null,
                "banPlayer: expiresAt " + bad + " -> invalid_args, nobody banned", r.Game.LastBanDuration.ToString());
            Check(Code(r.Fails("banPlayer", new JValue(json))) == ErrorCodes.InvalidArgs && r.Game.LastBanId == null,
                "banPlayer: expiresAt " + bad + " in a JSON string -> invalid_args, nobody banned");
        }

        var past = new Rig();
        past.Game.Add(P1, "Alice");
        past.Run("banPlayer", J("{\"gameId\":\"" + P1 + "\",\"expiresAt\":\"" + DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:ssZ") + "\"}"));
        Check(past.Game.LastBanId == null, "banPlayer: expiry in the past -> success, nobody banned");

        // A UTC offset counts: 2 h ahead written as local time at +05:00 is still 2 h.
        var offset = new Rig();
        offset.Game.Add(P1, "Alice");
        string ahead = DateTimeOffset.UtcNow.AddHours(2).ToOffset(TimeSpan.FromHours(5)).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        offset.Run("banPlayer", J("{\"gameId\":\"" + P1 + "\",\"expiresAt\":\"" + ahead + "\"}"));
        Check(Math.Abs((long)offset.Game.LastBanDuration - 7200) <= 2, "banPlayer: +05:00 offset honoured", ahead + " -> " + offset.Game.LastBanDuration);
        offset.Run("banPlayer", new JValue("{\"gameId\":\"" + P1 + "\",\"expiresAt\":\"" + ahead + "\"}"));
        Check(Math.Abs((long)offset.Game.LastBanDuration - 7200) <= 2, "banPlayer: +05:00 offset honoured in a JSON string", offset.Game.LastBanDuration.ToString());

        // Takaro sends its permanent bans as year 3021.
        var far = new Rig();
        far.Game.Add(P1, "Alice");
        far.Run("banPlayer", J("{\"gameId\":\"" + P1 + "\",\"expiresAt\":\"3021-01-01T00:00:00.000Z\"}"));
        Check(far.Game.LastBanId == P1 && far.Game.LastBanDuration > Actions.PermanentAfterSeconds
              && (ulong)far.Game.LastBanDuration + far.Game.GameNow < uint.MaxValue, "banPlayer: year 3021 -> permanent without wrap");
    }

    static void ListBansTests()
    {
        var rig = new Rig();
        JToken empty = rig.Run("listBans", new JArray());
        Check(empty is JArray e0 && e0.Count == 0, "listBans with no bans -> []", empty.ToString());

        uint now = rig.Game.GameNow;
        rig.Players.Touch(new OnlinePlayer { SteamId = P2, CharacterName = "Bob" });
        rig.Game.BanList.Add(new BanRow { SteamId = P1, Reason = "perm", BannedAt = now - 100, DurationSeconds = Actions.BanDuration(null, DateTime.UtcNow, now - 100) });
        rig.Game.BanList.Add(new BanRow { SteamId = P2, Reason = "", BannedAt = now - 100, DurationSeconds = 3700 });
        rig.Game.BanList.Add(new BanRow { SteamId = "76561198000000003", Reason = "old", BannedAt = now - 1000, DurationSeconds = 10 });
        rig.Game.BanList.Add(new BanRow { SteamId = "76561198000000004", Reason = "wrapped", BannedAt = now, DurationSeconds = uint.MaxValue });
        rig.Game.BanList.Add(new BanRow { SteamId = "not-a-steam-id", Reason = "x", BannedAt = now, DurationSeconds = 3600 });
        rig.Game.BanList.Add(new BanRow { SteamId = "76561198000000005", Reason = "49y", BannedAt = now, DurationSeconds = 49u * 365 * 24 * 3600 });
        JToken t = rig.Run("listBans", new JObject());
        Check(t is JArray, "listBans returns a bare array", t.Type.ToString());
        var rows = ((JArray)t).ToDictionary(r => (string)r["player"]["gameId"], r => (JObject)r);
        Check(rows.Count == 3 && rows.ContainsKey(P1) && rows.ContainsKey(P2) && rows.ContainsKey("76561198000000005"),
            "expired, wrapped and non-Steam rows are left out", string.Join(",", rows.Keys));
        Check(rows.ContainsKey(P1) && (string)rows[P1]["expiresAt"] == null && (string)rows[P1]["reason"] == "perm", "more than 50 years left -> expiresAt null", rows.ContainsKey(P1) ? rows[P1].ToString() : "");
        string expect = DateTimeOffset.FromUnixTimeSeconds(now + 3600L).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        Check(rows.ContainsKey(P2) && (string)rows[P2]["expiresAt"] == expect && (string)rows[P2]["reason"] == null,
            "timed ban -> ISO expiresAt, empty reason -> null", expect + " vs " + (rows.ContainsKey(P2) ? rows[P2].ToString() : ""));
        Check(rows.ContainsKey("76561198000000005") && rows["76561198000000005"]["expiresAt"].Type == JTokenType.String, "49 years left stays a timed ban");
        Check(rows.ContainsKey(P2) && (string)rows[P2]["player"]["name"] == "Bob" && (string)rows[P2]["player"]["platformId"] == "steam:" + P2,
            "known player's name; platformId steam:<id>");
        Check(rows.ContainsKey(P1) && (string)rows[P1]["player"]["name"] == P1, "unknown player's name falls back to the id (never a placeholder)");
    }

    // ------------------------------------------------------------------ inventory

    static void InventoryTests()
    {
        JArray inv = Actions.InventoryJson(new[]
        {
            new InventoryItem { Code = "15", Name = "Medkit", Amount = 1, Quality = 100 },
            new InventoryItem { Code = "15", Name = "Medkit", Amount = 2, Quality = 100 },
            new InventoryItem { Code = "15", Name = "Medkit", Amount = 1, Quality = 50 },
            new InventoryItem { Code = "363", Name = "Maplestrike", Amount = 1, Quality = -1 },
        });
        Check(inv.Count == 3, "equal code+quality rows merge, distinct quality stays separate", inv.ToString());
        JToken full = inv.FirstOrDefault(i => (string)i["code"] == "15" && (string)i["quality"] == "100");
        JToken half = inv.FirstOrDefault(i => (string)i["code"] == "15" && (string)i["quality"] == "50");
        Check(full != null && (int)full["amount"] == 3 && half != null && (int)half["amount"] == 1, "merged row carries the summed amount");
        JToken gun = inv.FirstOrDefault(i => (string)i["code"] == "363");
        Check(gun != null && gun["quality"] == null && (string)gun["name"] == "Maplestrike", "no quality (-1) -> no quality field");

        var rig = new Rig();
        rig.Game.Add(P1, "Alice");
        rig.Game.Inv = new List<InventoryItem> { new InventoryItem { Code = "15", Name = "Medkit", Amount = 1, Quality = 100 }, new InventoryItem { Code = "15", Name = "Medkit", Amount = 1, Quality = 100 } };
        JToken got = rig.Run("getPlayerInventory", J("{\"player\":{\"gameId\":\"" + P1 + "\"}}"));
        Check(got is JArray a && a.Count == 1 && (int)a[0]["amount"] == 2, "getPlayerInventory returns the merged bare array");
        Check(Code(rig.Fails("getPlayerInventory", J("{\"gameId\":\"" + Offline + "\"}"))) == ErrorCodes.NotFound, "getPlayerInventory of an offline player -> not_found");
    }

    // ------------------------------------------------------------------ console + shutdown

    static void ConsoleTests()
    {
        var defaults = new Config();
        Check(!defaults.ConsoleAllowlist.Contains("slay") && !defaults.ConsoleAllowlist.Contains("shutdown"), "default allowlist excludes slay and shutdown");

        var rig = new Rig();
        rig.Game.ConsoleAnswers["players"] = new ConsoleOutput { Text = "1 player online" };
        rig.Game.ConsoleAnswers["give"] = new ConsoleOutput { Text = "Failed to find item", Failed = true };
        rig.Game.ConsoleAnswers["slay"] = new ConsoleOutput { Text = "slain" };

        foreach (string cmd in new[] { "slay Alice", "shutdown", "  SHUTDOWN 5" })
        {
            JObject r = (JObject)rig.Run("executeConsoleCommand", new JObject { ["command"] = cmd });
            Check(!(bool)r["success"] && ((string)r["errorMessage"]).StartsWith("command_not_allowed"), "'" + cmd.Trim() + "' is refused by the allowlist", r.ToString());
        }
        Check(!rig.Game.Commands.Any(), "refused commands never reach the game");

        JObject ok = (JObject)rig.Run("executeConsoleCommand", J("{\"command\":\"players\"}"));
        Check((bool)ok["success"] && (string)ok["rawResult"] == "1 player online" && (string)ok["errorMessage"] == null, "allowed command -> success with rawResult");
        JObject failed = (JObject)rig.Run("executeConsoleCommand", J("{\"command\":\"give Alice 99999\"}"));
        Check(!(bool)failed["success"] && (string)failed["errorMessage"] == "Failed to find item", "ConsoleOutput.Failed -> success false with errorMessage", failed.ToString());
        JObject unknown = (JObject)rig.Run("executeConsoleCommand", J("{\"command\":\"weather rain\"}"));
        Check(!(bool)unknown["success"] && ((string)unknown["errorMessage"]).Contains("unknown command"), "unknown command (null output) -> success false", unknown.ToString());
        JObject missing = (JObject)rig.Run("executeConsoleCommand", J("{\"command\":null}"));
        Check(!(bool)missing["success"], "missing command -> success false");

        var custom = new Rig();
        custom.Cfg.ConsoleAllowlist = Config.Parse(new[] { "CONSOLE_ALLOWLIST=slay, save" }).ConsoleAllowlist;
        custom.Game.ConsoleAnswers["slay"] = new ConsoleOutput { Text = "slain" };
        Check((bool)custom.Run("executeConsoleCommand", J("{\"command\":\"slay Alice\"}"))["success"]
              && !(bool)custom.Run("executeConsoleCommand", J("{\"command\":\"players\"}"))["success"], "CONSOLE_ALLOWLIST replaces the default list");
    }

    static void ShutdownTests()
    {
        var rig = new Rig();
        Exception e = rig.Fails("shutdown", new JObject());
        Check(e is ActionFailure && rig.ShutdownCalls == 0, "shutdown with ENABLE_DESTRUCTIVE_COMMANDS=false fails and does nothing", e?.Message ?? "no failure");
        Check(Config.Parse(new[] { "ENABLE_DESTRUCTIVE_COMMANDS=true" }).EnableDestructiveCommands && !new Config().EnableDestructiveCommands, "destructive commands are off unless enabled");
        rig.Cfg.EnableDestructiveCommands = true;
        JToken r = rig.Run("shutdown", new JObject());
        Check(r.Type == JTokenType.Null && rig.ShutdownCalls == 1, "shutdown enabled -> null reply and the after-reply callback runs once");
    }

    // ------------------------------------------------------------------ player actions

    static void PlayerActionTests()
    {
        var rig = new Rig();
        OnlinePlayer alice = rig.Game.Add(P1, "Alice", 1.234f, 5.678f, 9.1f);
        rig.Game.Add(P2, "Bob");

        JToken players = rig.Run("getPlayers", new JArray());
        Check(players is JArray pa && pa.Count == 2 && pa.All(p => (string)p["platformId"] == "steam:" + (string)p["gameId"]), "getPlayers -> bare array of IGamePlayer");
        foreach (JToken args in new JToken[] { J("{\"gameId\":\"" + P1 + "\"}"), J("{\"player\":{\"gameId\":\"" + P1 + "\"}}"), new JValue("{\"player\":{\"gameId\":\"" + P1 + "\"}}") })
        {
            JToken p = rig.Run("getPlayer", args);
            JToken loc = rig.Run("getPlayerLocation", args);
            Check((string)p["gameId"] == P1 && (string)p["name"] == "Alice" && (string)p["steamId"] == P1 && (double)loc["x"] == 1.23 && (double)loc["z"] == 9.1,
                "WIRE-4 getPlayer/getPlayerLocation resolve " + args.ToString(Newtonsoft.Json.Formatting.None));
        }
        JToken off = rig.Run("getPlayer", J("{\"gameId\":\"" + Offline + "\"}"));
        Check((string)off["gameId"] == Offline && (string)off["name"] == Offline, "getPlayer of an unknown SteamID64 -> identity, not an error");
        Check(rig.Run("getPlayer", J("{\"gameId\":\"nobody\"}")).Type == JTokenType.Null, "getPlayer of a non-Steam id -> null");
        Check(Code(rig.Fails("getPlayer", new JObject())) == ErrorCodes.InvalidArgs, "getPlayer without a gameId -> invalid_args");

        foreach (string list in new[] { "listItems", "listEntities", "listLocations" })
            Check(rig.Run(list, new JValue("{}")) is JArray arr && arr.Count > 0, list + " returns a bare array");

        // giveItem
        rig.Run("giveItem", J("{\"player\":{\"gameId\":\"" + P1 + "\"},\"item\":\"363\",\"amount\":2,\"quality\":null}"));
        rig.Run("giveItem", J("{\"gameId\":\"" + P1 + "\",\"item\":\"363\",\"amount\":null}"));
        Check(rig.Game.Gives.SequenceEqual(new[] { P1 + ":363x2", P1 + ":363x1" }), "giveItem gives; null amount -> 1", string.Join(",", rig.Game.Gives));
        alice.Dead = true;
        Exception dead = rig.Fails("giveItem", J("{\"gameId\":\"" + P1 + "\",\"item\":\"363\",\"amount\":1}"));
        Check(dead is ActionFailure && Code(dead) == ErrorCodes.GameError && dead.Message.Contains("dead") && rig.Game.Gives.Count == 2,
            "giveItem refuses a dead player with a game_error", dead?.Message ?? "no failure");
        alice.Dead = false;
        Check(Code(rig.Fails("giveItem", J("{\"gameId\":\"" + Offline + "\",\"item\":\"363\"}"))) == ErrorCodes.NotFound, "giveItem to an offline player -> not_found");
        Check(Code(rig.Fails("giveItem", J("{\"gameId\":\"" + P1 + "\",\"item\":\"nope\"}"))) == ErrorCodes.GameError, "giveItem of an unknown item -> game_error");
        Check(Code(rig.Fails("giveItem", J("{\"gameId\":\"" + P1 + "\",\"item\":\"363\",\"amount\":0}"))) == ErrorCodes.InvalidArgs
              && Code(rig.Fails("giveItem", J("{\"gameId\":\"" + P1 + "\",\"item\":\"363\",\"amount\":10001}"))) == ErrorCodes.InvalidArgs, "giveItem amount bounds 1..10000");
        Check(Code(rig.Fails("giveItem", J("{\"gameId\":\"" + P1 + "\"}"))) == ErrorCodes.InvalidArgs, "giveItem without an item -> invalid_args");

        // sendMessage
        rig.Run("sendMessage", J("{\"message\":\"hello all\",\"opts\":null}"));
        rig.Run("sendMessage", J("{\"message\":\"hi\",\"opts\":{\"recipient\":{\"gameId\":\"" + P2 + "\"}}}"));
        rig.Run("sendMessage", J("{\"message\":\"psst\",\"opts\":{\"recipient\":{\"player\":{\"gameId\":\"" + P1 + "\"}},\"senderNameOverride\":\"Shop\"}}"));
        List<Chat> chats; lock (rig.Game.Chats) chats = rig.Game.Chats.ToList();
        Check(chats.Count == 3 && chats[0].To == null && chats[0].Text == "Dev: hello all" && chats[0].Color == "#62C1FF", "sendMessage without a recipient is global, prefixed with the server name");
        Check(chats.Count == 3 && chats[1].To == P2 && chats[2].To == P1 && chats[2].Text == "Shop: psst", "sendMessage to a recipient is directed (flat or nested gameId), senderNameOverride used");
        Check(Code(rig.Fails("sendMessage", J("{\"message\":\"x\",\"opts\":{\"recipient\":{\"gameId\":\"" + Offline + "\"}}}"))) == ErrorCodes.NotFound, "sendMessage to an offline recipient -> not_found");
        Check(Code(rig.Fails("sendMessage", J("{\"message\":null}"))) == ErrorCodes.InvalidArgs, "sendMessage without a message -> invalid_args");

        // teleportPlayer
        rig.Run("teleportPlayer", J("{\"player\":{\"gameId\":\"" + P1 + "\"},\"x\":100,\"y\":\"40.5\",\"z\":-20,\"dimension\":null}"));
        Check(rig.Game.Teleports.Count == 1 && rig.Game.Teleports[0].SequenceEqual(new[] { 100f, 40.5f, -20f }), "teleportPlayer with numeric x, y, z (numeric string accepted)");
        Check(Code(rig.Fails("teleportPlayer", J("{\"gameId\":\"" + P1 + "\",\"x\":1,\"y\":2}"))) == ErrorCodes.InvalidArgs
              && Code(rig.Fails("teleportPlayer", J("{\"gameId\":\"" + P1 + "\",\"x\":1,\"y\":2,\"z\":null}"))) == ErrorCodes.InvalidArgs
              && Code(rig.Fails("teleportPlayer", J("{\"gameId\":\"" + P1 + "\",\"x\":\"abc\",\"y\":2,\"z\":3}"))) == ErrorCodes.InvalidArgs,
            "teleportPlayer without numeric x, y, z -> invalid_args");
        Check(rig.Game.Teleports.Count == 1, "a refused teleport never reaches the game");
        alice.Dead = true;
        Check(Code(rig.Fails("teleportPlayer", J("{\"gameId\":\"" + P1 + "\",\"x\":1,\"y\":2,\"z\":3}"))) == ErrorCodes.GameError, "teleportPlayer of a dead player -> game_error");
        alice.Dead = false;

        // kick
        rig.Run("kickPlayer", J("{\"player\":{\"gameId\":\"" + P2 + "\"},\"reason\":null}"));
        Check(!rig.Game.Online().Any(p => p.SteamId == P2), "kickPlayer removes the player");
        Check(Code(rig.Fails("kickPlayer", J("{\"gameId\":\"" + P2 + "\"}"))) == ErrorCodes.NotFound, "kickPlayer of an offline player -> not_found");

        JToken reach = rig.Run("testReachability", new JArray());
        Check((bool)reach["connectable"] && reach.ToString(Newtonsoft.Json.Formatting.None) == "{\"connectable\":true,\"reason\":null}", "testReachability -> connectable, reason null");
        Check(Code(rig.Fails("getGameIcon", new JObject())) == ErrorCodes.Unsupported, "getGameIcon without an icon -> unsupported");
        rig.Actions.Profile = new GameProfile("0.1.0", "3.24.0.0", new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });
        JToken icon = rig.Run("getGameIcon", new JObject());
        Check(icon["revision"] != null && Convert.FromBase64String((string)icon["data"]).Length == 4, "getGameIcon with a profile icon -> {revision,data}");

        byte[] png = GameProfile.LoadEmbeddedIcon();
        Check(png != null && png.Length <= 128 * 1024 && png[0] == 0x89 && png[1] == (byte)'P' && png[2] == (byte)'N' && png[3] == (byte)'G',
            "the icon is embedded, a PNG, within Takaro's 128 KiB limit", png == null ? "null" : png.Length + " bytes");
        var profile = new GameProfile("0.1.0", "3.24.0.0", png);
        JObject parameters = (JObject)Capabilities.Build(Actions.Declared, null, profile).First(c => (string)c["name"] == "game.profile")["parameters"];
        Check(parameters["icon"] != null && parameters["icon"]["revision"] != null && (string)parameters["name"] == "Unturned" && (string)parameters["version"] == "3.24.0.0",
            "game.profile declares name, version and an icon revision", parameters.ToString(Newtonsoft.Json.Formatting.None));
        rig.Actions.Profile = profile;
        JToken served = rig.Run("getGameIcon", new JArray());
        Check(png != null && (string)served["revision"] == (string)parameters["icon"]["revision"] && Convert.FromBase64String((string)served["data"]).SequenceEqual(png)
              && (int)parameters["icon"]["size"] == png.Length, "getGameIcon answers {revision,data} matching the declared icon");
        var identify = new JObject();
        profile.AddToIdentify(identify);
        Check((string)identify["game"] == "unturned" && (string)identify["connector"]["name"] == "takaro-unturned" && (string)identify["connector"]["version"] == "0.1.0",
            "identify names the game and the connector");
    }

    // ------------------------------------------------------------------ events

    sealed class Emitted { public string Type; public JObject Data; }

    static Events NewEvents(Config cfg, List<Emitted> sink, PlayerRegistry players = null)
    {
        return new Events(players ?? new PlayerRegistry(null), cfg, new TestLog(), (t, d) => { lock (sink) sink.Add(new Emitted { Type = t, Data = d }); }, () => "unturned-pei");
    }

    static string Keys(JObject o) { return string.Join(",", o.Properties().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal)); }

    static void EventTests()
    {
        var sink = new List<Emitted>();
        Events ev = NewEvents(new Config(), sink);
        var alice = new OnlinePlayer { SteamId = P1, CharacterName = "Alice", X = 1, Y = 2, Z = 3 };
        var bob = new OnlinePlayer { SteamId = P2, CharacterName = "", SteamName = "BobSteam", X = 4, Y = 5, Z = 6 };

        ev.Connected(alice); ev.Connected(alice);
        ev.Disconnected(alice); ev.Disconnected(alice);
        ev.Connected(alice);
        Check(sink.Select(e => e.Type).SequenceEqual(new[] { "player-connected", "player-disconnected", "player-connected" }), "connected/disconnected emit once per session",
            string.Join(",", sink.Select(e => e.Type)));
        Check(Keys(sink[0].Data) == "player,position" && (string)sink[0].Data["player"]["gameId"] == P1 && (string)sink[0].Data["position"]["dimension"] == "unturned-pei",
            "player-connected payload: player + position with dimension");
        sink.Clear();
        ev.AlreadyOnline(new[] { bob });
        ev.Connected(bob);
        Check(sink.Count == 0, "a player online at module start counts as connected without an event");
        ev.Disconnected(bob);
        Check(sink.Count == 1 && sink[0].Type == "player-disconnected" && (string)sink[0].Data["player"]["name"] == "BobSteam", "their disconnect still emits; empty character name -> Steam name");

        // death
        sink.Clear();
        ev.Death(alice, "GUN", "SKULL", bob);
        ev.Death(alice, "SUICIDE", "SPINE", alice);
        ev.Death(alice, "ZOMBIE", "LEFT_ARM", null);
        Check(sink.Count == 3 && sink.All(e => e.Type == "player-death"), "player-death emitted per death");
        Check(Keys(sink[0].Data) == "attacker,player,position" && (string)sink[0].Data["attacker"]["gameId"] == P2, "death by another player: player, attacker, position only", Keys(sink[0].Data));
        Check(Keys(sink[1].Data) == "player,position" && Keys(sink[2].Data) == "player,position", "self-kill and non-player death: no attacker, no extra fields", Keys(sink[1].Data) + " / " + Keys(sink[2].Data));
        Check(!sink.Any(e => e.Data.ToString().Contains("GUN") || e.Data.ToString().Contains("SKULL") || e.Data["meta"] != null), "cause and limb stay out of the payload (EventPlayerDeath is a whitelist)");

        // chat
        sink.Clear();
        ev.Chat(alice, "GLOBAL", "g"); ev.Chat(alice, "LOCAL", "l"); ev.Chat(alice, "GROUP", "t");
        ev.Chat(alice, "WELCOME", "w"); ev.Chat(alice, "SAY", "s"); ev.Chat(alice, "GLOBAL", "");
        Check(sink.Select(e => (string)e.Data["msg"] + ":" + (string)e.Data["channel"]).SequenceEqual(new[] { "g:global", "l:global", "t:team" }),
            "chat: GLOBAL->global, LOCAL->global, GROUP->team, other modes and empty text dropped", string.Join(",", sink.Select(e => (string)e.Data["msg"] + ":" + (string)e.Data["channel"])));
        Check(sink.All(e => e.Type == "chat-message" && Keys(e.Data) == "channel,msg,player,position"), "chat payload has no meta");

        // entity killed
        sink.Clear();
        ev.EntityKilled(alice, null, null);
        ev.EntityKilled(alice, "Mega Zombie", "Maplestrike");
        Check((string)sink[0].Data["weapon"] == "fists" && (string)sink[0].Data["entity"] == "unknown", "entity-killed defaults: weapon fists, entity unknown");
        Check((string)sink[1].Data["weapon"] == "Maplestrike" && (string)sink[1].Data["entity"] == "Mega Zombie" && Keys(sink[1].Data) == "entity,player,position,weapon", "entity-killed payload");
    }

    static void LogEventTests()
    {
        var sink = new List<Emitted>();
        Events ev = NewEvents(Config.Parse(new[] { "LOG_LINES_PER_MINUTE=3" }), sink);
        ev.Log("loading assets 1/9000");
        Check(sink.Count == 0, "log lines before LogOpen are dropped");
        ev.LogOpen = true;
        ev.Log("[Takaro] WARN something");
        ev.Log("   ");
        Check(sink.Count == 0, "own [Takaro] lines and blank lines are dropped");
        for (int i = 0; i < 5; i++) ev.Log("line " + i + "   ");
        Check(sink.Count == 3 && sink.All(e => e.Type == "log") && (string)sink[0].Data["msg"] == "line 0" && Keys(sink[0].Data) == "msg",
            "log is budgeted per minute (3 of 5 forwarded, trimmed, msg only)", sink.Count.ToString());
        ev.Log(new string('x', 5000));
        var big = new List<Emitted>();
        Events ev2 = NewEvents(new Config(), big);
        ev2.LogOpen = true;
        ev2.Log(new string('x', 5000));
        Check(big.Count == 1 && ((string)big[0].Data["msg"]).Length == 2000, "a long line is cut at 2000 characters");
        var off = new List<Emitted>();
        Events ev3 = NewEvents(Config.Parse(new[] { "FORWARD_LOG=false" }), off);
        ev3.LogOpen = true;
        ev3.Log("hello");
        Check(off.Count == 0, "FORWARD_LOG=false forwards nothing");
    }
}
