// Runs the parts of mod/TakaroConnector.cs that keep state about players (the event buffer
// across account changes, and the bans) against real files and a stand-in for Rust's user list.
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

internal static class Program
{
    private const string Alice = "76561198000000001";
    private const string Bob = "76561198000000002";
    private const ulong AliceId = 76561198000000001;
    private const string Url = "wss://connect.takaro.io/";

    private static int _checks;
    private static int _failures;
    private static string _dir;

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (ok) return;
        _failures++;
        Console.WriteLine("  FAIL: " + what);
    }

    private static int Main()
    {
        // Not UTC, so a date that loses its offset on the way is caught.
        if (TimeZoneInfo.Local.BaseUtcOffset == TimeSpan.Zero)
        {
            Console.WriteLine("  FAIL: run with TZ set to a zone other than UTC");
            return 1;
        }
        foreach (var test in new Action[]
        {
            NothingCollectedWithoutToken, AccountChangeDropsTheBuffer, SameAccountKeepsTheBuffer,
            PermanentBan, UnreadableExpiry, ExpiredBan, TimedBan, ExpiryKeepsItsInstant,
            StaffKeepTheirStatus, NativeSaveFails, SecondSaveFails,
            CorruptFileIsKept, PartlyUnreadableFile, UnreadableForAWhile, UncopiedFileIsNotOverwritten,
            FailedSaveIsAnError, OldFileFormat,
        })
        {
            try { Fresh(); test(); }
            catch (Exception ex) { Check(false, test.Method.Name + " threw " + ex.GetType().Name + ": " + ex.Message); }
            finally { Writable(true); }
        }
        Console.WriteLine("checks: " + _checks + ", failures: " + _failures);
        return _failures == 0 ? 0 : 1;
    }

    private static string DataFile { get { return Path.Combine(_dir, "TakaroConnector_bans.json"); } }

    private static void Fresh()
    {
        _dir = Path.Combine(Path.GetTempPath(), "takaro-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Interface.Oxide.DataDirectory = _dir;
        ServerUsers.Reset();
    }

    private static Plugin Start()
    {
        var plugin = new Plugin(Path.Combine(_dir, "TakaroConnector.json"));
        plugin.LoadBans();
        return plugin;
    }

    private static void Writable(bool yes)
    {
        const UnixFileMode read = UnixFileMode.UserRead;
        if (File.Exists(DataFile)) File.SetUnixFileMode(DataFile, yes ? read | UnixFileMode.UserWrite : read);
        File.SetUnixFileMode(_dir, read | UnixFileMode.UserExecute | (yes ? UnixFileMode.UserWrite : 0));
    }

    private static JObject Args(string gameId, JToken expiresAt, string reason = "cheating")
    {
        return new JObject { ["gameId"] = gameId, ["reason"] = reason, ["expiresAt"] = expiresAt };
    }

    private static string In(double hours) { return DateTime.UtcNow.AddHours(hours).ToString("o", CultureInfo.InvariantCulture); }

    // The code of the protocol error, or "ok".
    private static string Try(Action action)
    {
        try { action(); return "ok"; }
        catch (Plugin.ProtocolError ex) { return ex.Code; }
        catch (Exception ex) { return ex.GetType().Name; }
    }

    private static string StoredText(string name, string expiresAt)
    {
        return new JObject { [Bob] = new JObject { ["steamId"] = Bob, ["name"] = name, ["reason"] = "r", ["expiresAt"] = expiresAt } }.ToString();
    }

    private static string[] Copies() { return Directory.GetFiles(_dir, "*unreadable*"); }

    // --- Events ---

    private static void NothingCollectedWithoutToken()
    {
        var plugin = Start();
        plugin.Event("before any config");
        plugin.SaveConfig("", "id", Url);
        plugin.Event("no token");
        Check(plugin.Buffered() == "", "events: nothing is buffered without a token (" + plugin.Buffered() + ")");
        plugin.SaveConfig("token-a", "id", Url);
        plugin.Event("first");
        Check(plugin.Buffered() == "first", "events: collected once a token is set (" + plugin.Buffered() + ")");
        plugin.SaveConfig("", "id", Url);
        plugin.Event("after removal");
        Check(plugin.Buffered() == "", "events: removing the token drops the buffer and stops collecting");
    }

    private static void AccountChangeDropsTheBuffer()
    {
        foreach (var change in new[]
        {
            new[] { "token", "token-b", "id-a", Url },
            new[] { "identity", "token-a", "id-b", Url },
            new[] { "URL", "token-a", "id-a", "wss://other.example/" },
        })
        {
            var plugin = Start();
            plugin.SaveConfig("token-a", "id-a", Url);
            plugin.Event("for a");
            plugin.CachePosition(Alice);
            var stream = plugin.StreamId;
            var connects = plugin.Connects;

            plugin.SaveConfig(change[1], change[2], change[3]);
            Check(plugin.Buffered() == "", "events: a changed " + change[0] + " drops the buffer");
            Check(plugin.CachedPositions == 0, "events: a changed " + change[0] + " drops the last known positions");
            Check(plugin.StreamId != stream, "events: a changed " + change[0] + " starts a new stream");
            Check(plugin.Connects == connects + 1, "events: a changed " + change[0] + " reconnects");

            plugin.Event("for b");
            plugin.Ack(stream, 99);
            Check(plugin.Buffered() == "for b" && plugin.BufferedSeqs() == "1", "events: a changed " + change[0]
                + " numbers from 1, and a late ack for the old stream removes nothing");
        }
    }

    private static void SameAccountKeepsTheBuffer()
    {
        var plugin = Start();
        plugin.SaveConfig("token-a", "id-a", Url);
        plugin.Event("offline");
        plugin.Identified(1);
        plugin.Event("unacked");
        var stream = plugin.StreamId;
        plugin.DropAndReconnect();
        plugin.Event("while down");
        Check(plugin.Buffered() == "offline,unacked,while down" && plugin.StreamId == stream,
            "events: a dropped connection keeps the buffer and the stream (" + plugin.Buffered() + ")");
        plugin.SaveConfig("token-a", "id-a", Url, debug: true);
        Check(plugin.Settings.Debug && plugin.Buffered() == "offline,unacked,while down" && plugin.StreamId == stream,
            "events: a config change to the same account keeps the buffer");
    }

    // --- Ban expiry ---

    private static void PermanentBan()
    {
        foreach (var absent in new[] { true, false })
        {
            ServerUsers.Reset();
            var plugin = Start();
            var player = plugin.Online[AliceId] = new BasePlayer();
            var args = Args(Alice, null);
            if (absent) args.Remove("expiresAt");
            var what = absent ? "absent" : "null";
            Check(Try(() => plugin.Ban(args)) == "ok" && ServerUsers.Saved[AliceId] == ServerUsers.UserGroup.Banned,
                "ban: an " + what + " expiresAt is a permanent ban in Rust's list");
            Check(player.Kicks.Count == 1, "ban: the online player is kicked");
            Check(plugin.Bans().Count == 1 && plugin.Bans()[0]["expiresAt"].Type == JTokenType.Null, "ban: listed once without an expiry");
            plugin.Unban(Alice);
            Check(plugin.Bans().Count == 0 && ServerUsers.Saved.Count == 0, "unban: lifts it");
        }
    }

    private static void UnreadableExpiry()
    {
        foreach (var bad in new JToken[] { "soon", "", "2027-13-45T00:00:00Z", "10:00", "Jan 5 2030", "31/12/2030", 1893456000, true, new JObject() })
        {
            ServerUsers.Reset();
            var plugin = Start();
            var player = plugin.Online[AliceId] = new BasePlayer();
            var code = Try(() => plugin.Ban(Args(Alice, bad)));
            Check(code == "invalid_args", "ban: expiresAt " + bad.ToString(Newtonsoft.Json.Formatting.None) + " is invalid_args (" + code + ")");
            Check(plugin.Bans().Count == 0 && player.Kicks.Count == 0, "ban: expiresAt " + bad.ToString(Newtonsoft.Json.Formatting.None) + " bans and kicks nobody");
        }
    }

    private static void ExpiredBan()
    {
        var plugin = Start();
        var player = plugin.Online[AliceId] = new BasePlayer();
        Check(Try(() => plugin.Ban(Args(Alice, In(-1)))) == "ok", "ban: an already expired ban is answered as a success");
        Check(plugin.Bans().Count == 0 && player.Kicks.Count == 0 && plugin.MayLogin(Alice), "ban: an already expired ban bans and kicks nobody");
        plugin.Ban(Args(Alice, In(5)));
        plugin.Ban(Args(Alice, In(-1)));
        Check(!plugin.MayLogin(Alice), "ban: an already expired ban leaves a running one alone");
    }

    private static void TimedBan()
    {
        var plugin = Start();
        plugin.Ban(Args(Alice, null));
        plugin.Ban(Args(Alice, In(5)));
        Check(ServerUsers.Get(AliceId) == null && !plugin.MayLogin(Alice), "ban: a timed ban replaces the permanent one");
        Check(plugin.Bans().Count == 1, "ban: the replaced ban is not listed twice");
        Check(!Start().MayLogin(Alice), "ban: a timed ban survives a restart");
        plugin.Ban(Args(Alice, null));
        Check(plugin.Bans().Count == 1 && ServerUsers.Is(AliceId, ServerUsers.UserGroup.Banned), "ban: a permanent ban replaces the timed one");
        plugin.Unban(Alice);
        plugin.Ban(Args(Alice, DateTime.UtcNow.AddMilliseconds(300).ToString("o", CultureInfo.InvariantCulture)));
        Check(!plugin.MayLogin(Alice), "ban: enforced until it ends");
        System.Threading.Thread.Sleep(400);
        Check(plugin.MayLogin(Alice), "ban: lifted when it ends");
        plugin.SweepBans();
        Check(plugin.Bans().Count == 0 && !File.ReadAllText(DataFile).Contains(Alice), "ban: the sweep removes it from the file");
    }

    private static void ExpiryKeepsItsInstant()
    {
        var day = DateTime.UtcNow.Year + 1;
        var expected = new DateTimeOffset(day, 7, 1, 10, 0, 0, TimeSpan.Zero);
        foreach (var text in new[] { day + "-07-01T10:00:00Z", day + "-07-01T10:00:00.000Z", day + "-07-01T12:00:00+02:00", day + "-07-01T05:00:00-0500", day + "-07-01T10:00:00" })
        {
            // Both ways a frame can arrive: args as an object (Newtonsoft makes the date a Date
            // token), and a plain string.
            var parsed = JObject.Parse("{\"gameId\":\"" + Alice + "\",\"expiresAt\":\"" + text + "\"}");
            foreach (var args in new[] { parsed, Args(Alice, text) })
            {
                var plugin = Start();
                plugin.Ban(args);
                var listed = DateTimeOffset.Parse((string)plugin.Bans()[0]["expiresAt"], CultureInfo.InvariantCulture);
                Check(listed == expected, "expiry: " + text + " as " + args["expiresAt"].Type + " is " + listed.ToString("o"));
            }
        }
        // What Takaro sends for a permanent ban.
        var forever = Start();
        forever.Ban(JObject.Parse("{\"gameId\":\"" + Alice + "\",\"expiresAt\":\"3021-01-01T00:00:00.000Z\"}"));
        Check(!forever.MayLogin(Alice) && ((string)forever.Bans()[0]["expiresAt"]).StartsWith("3021-01-01T00:00:00"), "expiry: Takaro's year 3021 is kept");
    }

    // --- Staff ---

    private static void StaffKeepTheirStatus()
    {
        foreach (var group in new[] { ServerUsers.UserGroup.Owner, ServerUsers.UserGroup.Moderator, ServerUsers.UserGroup.SkipQueue })
        foreach (var expiresAt in new[] { In(5), null })
        {
            Fresh();
            ServerUsers.Set(AliceId, group, "Alice", "note");
            ServerUsers.Save();
            var plugin = Start();
            var player = plugin.Online[AliceId] = new BasePlayer();
            var what = group + (expiresAt == null ? " permanent" : " timed");

            plugin.Ban(Args(Alice, expiresAt == null ? null : (JToken)expiresAt));
            Check(ServerUsers.Is(AliceId, group) && ServerUsers.Saved[AliceId] == group, "staff: " + what + " ban keeps the status");
            Check(!plugin.MayLogin(Alice) && player.Kicks.Count == 1, "staff: " + what + " ban kicks and blocks the login");
            Check(plugin.Bans().Count == 1 && (plugin.Bans()[0]["expiresAt"].Type == JTokenType.Null) == (expiresAt == null), "staff: " + what + " ban is listed");
            plugin = Start();
            Check(!plugin.MayLogin(Alice), "staff: " + what + " ban survives a restart");
            plugin.Unban(Alice);
            Check(plugin.MayLogin(Alice) && ServerUsers.Is(AliceId, group) && ServerUsers.Saved[AliceId] == group, "staff: " + what + " unban gives the status back");
            plugin.Unban(Alice);
            Check(ServerUsers.Is(AliceId, group), "staff: unbanning a " + group + " who is not banned changes nothing");
        }
    }

    private static void NativeSaveFails()
    {
        var plugin = Start();
        var player = plugin.Online[AliceId] = new BasePlayer();
        ServerUsers.FailSave = true;
        Check(Try(() => plugin.Ban(Args(Alice, null))) == "game_error", "native: a failed save of a permanent ban is an error");
        Check(ServerUsers.Get(AliceId) == null && player.Kicks.Count == 0, "native: and the ban is not in force");
        ServerUsers.FailSave = false;
        plugin.Ban(Args(Alice, null));
        ServerUsers.FailSave = true;
        Check(Try(() => plugin.Unban(Alice)) == "game_error" && ServerUsers.Is(AliceId, ServerUsers.UserGroup.Banned), "native: a failed unban is an error and the ban stays");
    }

    private static void SecondSaveFails()
    {
        var plugin = Start();
        plugin.Ban(Args(Alice, In(5)));
        Writable(false);
        Check(Try(() => plugin.Ban(Args(Alice, null))) == "game_error", "both: a permanent ban over a timed one whose file cannot be saved is an error");
        Check(ServerUsers.Get(AliceId) == null && !ServerUsers.Saved.ContainsKey(AliceId) && !plugin.MayLogin(Alice), "both: and leaves only the timed ban");
        Writable(true);

        plugin.Ban(Args(Alice, null));
        ServerUsers.FailSave = true;
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "game_error", "both: a timed ban over a permanent one that Rust cannot save is an error");
        Check(ServerUsers.Is(AliceId, ServerUsers.UserGroup.Banned) && plugin.Bans().Count == 1, "both: and leaves only the permanent ban");
        ServerUsers.FailSave = false;
        Writable(false);
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "game_error"
            && ServerUsers.Saved.TryGetValue(AliceId, out var group) && group == ServerUsers.UserGroup.Banned, "both: nor is it lost when the file fails instead");
    }

    // --- The ban file ---

    private static void CorruptFileIsKept()
    {
        foreach (var broken in new[] { StoredText("Bob", In(5)).Substring(0, 60), "[]", "" })
        {
            Fresh();
            File.WriteAllText(DataFile, broken);
            var plugin = Start();
            Start();
            var what = "file: '" + broken.Replace("\n", " ") + "' ";
            Check(File.ReadAllText(DataFile) == broken, what + "is left as it was on load");
            Check(plugin.Warnings.Count == 2 && plugin.Warnings[1].Contains("unreadable-"), what + "is warned about, naming the copy");
            Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "ok" && !plugin.MayLogin(Alice), what + "does not stop new bans");
            Check(Copies().Length == 1 && File.ReadAllText(Copies()[0]) == broken, what + "is kept as one copy");
            Check(Try(() => plugin.Bans()) == "game_error" && Try(() => Start().Bans()) == "game_error",
                what + "makes listBans an error, also after a reload, so Takaro keeps its own record");
            foreach (var copy in Copies()) File.Delete(copy);
            Check(Start().Bans().Count == 1, what + "is over once the copy is gone");
        }
    }

    private static void PartlyUnreadableFile()
    {
        var stored = JObject.Parse(StoredText("Bob", In(5)));
        stored[Alice] = new JObject { ["steamId"] = Alice, ["name"] = "Alice", ["reason"] = "r", ["expiresAt"] = "garbage" };
        File.WriteAllText(DataFile, stored.ToString());
        var plugin = Start();
        plugin.SweepBans();
        Check(!plugin.MayLogin(Bob), "file: the readable bans of a damaged file are enforced");
        Check(plugin.MayLogin(Alice), "file: a ban with an unreadable expiry is not taken for a permanent one");
        Check(Copies().Length == 1 && File.ReadAllText(Copies()[0]).Contains("garbage"), "file: the ban that could not be read is in the copy");
        Check(Try(() => plugin.Bans()) == "game_error", "file: no list is sent while one of its bans is missing");
    }

    private static void UnreadableForAWhile()
    {
        File.WriteAllText(DataFile, StoredText("Bob", In(5)));
        File.SetUnixFileMode(DataFile, 0);
        var plugin = Start();
        plugin.SweepBans();
        Check(plugin.Warnings.Count == 1, "file: a locked file is warned about once, not every sweep (" + plugin.Warnings.Count + ")");
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "game_error", "file: no ban is taken while the stored ones cannot be read");
        Check(Try(() => plugin.Unban(Bob)) == "game_error", "file: nor an unban");
        Check(Try(() => plugin.Bans()) == "game_error", "file: nor is a short list sent, which Takaro would prune by");
        File.SetUnixFileMode(DataFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "ok", "file: it goes on once the file can be read");
        Check(!plugin.MayLogin(Bob) && File.ReadAllText(DataFile).Contains(Bob) && File.ReadAllText(DataFile).Contains(Alice),
            "file: and the stored bans are still there");
    }

    private static void UncopiedFileIsNotOverwritten()
    {
        File.WriteAllText(DataFile, "{ broken");
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var plugin = Start();
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "game_error" && File.ReadAllText(DataFile) == "{ broken",
            "file: a broken file that could not be copied is not overwritten");
    }

    private static void FailedSaveIsAnError()
    {
        var plugin = Start();
        plugin.Ban(Args(Bob, In(5)));
        var before = File.ReadAllText(DataFile);
        var player = plugin.Online[AliceId] = new BasePlayer();
        Writable(false);
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "game_error", "save: a timed ban that could not be saved is an error");
        Check(plugin.MayLogin(Alice) && player.Kicks.Count == 0, "save: and is not in force");
        Check(Try(() => plugin.Unban(Bob)) == "game_error" && !plugin.MayLogin(Bob), "save: an unban that could not be saved is an error and the ban stays");
        Check(File.ReadAllText(DataFile) == before, "save: the file is untouched");
        Writable(true);
        Check(Try(() => plugin.Ban(Args(Alice, In(5)))) == "ok" && !Start().MayLogin(Alice), "save: the next try works");
    }

    private static void OldFileFormat()
    {
        File.WriteAllText(DataFile, StoredText("Bob", In(5)));
        var plugin = Start();
        Check(!plugin.MayLogin(Bob) && plugin.Warnings.Count == 0 && Copies().Length == 0, "file: a file from an earlier version loads");
        File.WriteAllText(DataFile, "{}");
        Check(Start().Warnings.Count == 0, "file: an empty list is not a problem");
    }
}
