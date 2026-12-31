using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TakaroVRising.Game;
using TakaroVRising.Protocol;

/// <summary>banPlayer's expiresAt and the connector's own ban file (bans.json).</summary>
public static partial class ContractTests
{
    static DateTime? Expiry(string argsJson) { return Args.Parse(new JValue(argsJson)).BanExpiry(); }

    static bool Rejected(string argsJson)
    {
        try { Expiry(argsJson); return false; }
        catch (ArgsException) { return true; }
    }

    static void BanExpiryTests()
    {
        Check(Expiry("{\"gameId\":\"1\"}") == null, "BAN expiresAt absent = permanent");
        Check(Expiry("{\"expiresAt\":null}") == null, "BAN expiresAt null = permanent");
        Check(Expiry("{\"expiresAt\":\"3021-01-01T00:00:00.000Z\"}") == new DateTime(3021, 1, 1, 0, 0, 0, DateTimeKind.Utc), "BAN Takaro's year 3021 permanent ban stays a date");
        DateTime? off = Expiry("{\"expiresAt\":\"2030-06-01T12:00:00+02:00\"}");
        Check(off == new DateTime(2030, 6, 1, 10, 0, 0, DateTimeKind.Utc) && off.Value.Kind == DateTimeKind.Utc, "BAN UTC offset honoured", off?.ToString("o"));
        Check(Expiry("{\"expiresAt\":\"2030-06-01T12:00:00\"}") == new DateTime(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc), "BAN no offset = UTC");
        var obj = new JObject { ["expiresAt"] = new DateTime(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc) };
        Check(Args.Parse(obj).BanExpiry() == new DateTime(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc), "BAN date token in an args object");
        foreach (string bad in new[] { "\"\"", "\"garbage\"", "\"2027-13-45T00:00:00Z\"", "\"10:00\"", "1767225600000", "true", "{}", "[]" })
            Check(Rejected("{\"expiresAt\":" + bad + "}"), "BAN expiresAt " + bad + " is invalid args, not permanent");
    }

    static void BanStoreTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vrising-bans-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "bans.json");
        var until = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var store = new BanStore(path);
        store.Put(1, "Timed", "r1", until);
        store.Put(2, "Perm", "r2", null);
        var again = new BanStore(path);
        Check(again.Problem == null && again.Get(1)?.ExpiresAt == until && again.Get(2) != null && again.Get(2).ExpiresAt == null,
            "BANSTORE round trip keeps expiry and permanence");

        // The format written before this file existed (Newtonsoft DateTime, ulong keys) still loads.
        File.WriteAllText(path, "{\"5\":{\"Name\":\"Old\",\"Reason\":\"x\",\"ExpiresAt\":\"2030-01-01T00:00:00Z\"},\"6\":{\"Name\":null,\"Reason\":null,\"ExpiresAt\":null}}");
        var old = new BanStore(path);
        Check(old.Problem == null && old.Get(5)?.ExpiresAt == until && old.Get(6) != null, "BANSTORE reads the earlier file format");

        // Cut-off file: copied aside, never overwritten, every change and the list refused.
        string broken = "{\"5\":{\"Name\":\"Old\",\"Reason\":\"x\",\"ExpiresAt\":\"2030-01-01T00:0";
        File.WriteAllText(path, broken);
        string warned = null;
        var cut = new BanStore(path, w => warned = w);
        string[] copies = Directory.GetFiles(dir, "bans.unreadable-*.json");
        Check(cut.Problem != null && warned != null && copies.Length == 1 && File.ReadAllText(copies[0]) == broken, "BANSTORE unreadable file copied aside and reported");
        bool refused = false;
        try { cut.Put(7, "New", "r", until); } catch (InvalidOperationException) { refused = true; }
        Check(refused && File.ReadAllText(path) == broken, "BANSTORE refuses to write while incomplete, file untouched");
        refused = false;
        try { cut.RequireWhole(); } catch (InvalidOperationException) { refused = true; }
        Check(refused, "BANSTORE RequireWhole throws while incomplete (listBans errors)");
        cut.Forget(5);
        Check(File.ReadAllText(path) == broken, "BANSTORE expiry sweep does not write while incomplete");

        // Still refused on the next start while the copy is there, even with the file fixed.
        File.WriteAllText(path, "{}");
        Check(new BanStore(path).Problem != null, "BANSTORE stays refused until the copy is deleted");
        File.Delete(copies[0]);
        Check(new BanStore(path).Problem == null, "BANSTORE whole again once restored and the copy deleted");

        // One unreadable entry among good ones: the good ones are kept, the store is still refused.
        File.WriteAllText(path, "{\"8\":{\"Name\":\"A\",\"Reason\":\"\",\"ExpiresAt\":\"2030-01-01T00:00:00.000Z\"},\"9\":{\"Name\":\"B\",\"Reason\":\"\"}}");
        var part = new BanStore(path);
        Check(part.Problem != null && part.Get(8)?.ExpiresAt == until && part.Get(9) == null, "BANSTORE entry without ExpiresAt is unreadable, not permanent");
        foreach (string c in Directory.GetFiles(dir, "bans.unreadable-*.json")) File.Delete(c);

        // A failed save answers an error and leaves memory as it was.
        File.WriteAllText(path, "{}");
        var ro = new BanStore(path);
        Directory.CreateDirectory(path + ".tmp"); // the temp file cannot be created
        refused = false;
        try { ro.Put(10, "X", "r", until); } catch (InvalidOperationException) { refused = true; }
        Check(refused && ro.Get(10) == null && File.ReadAllText(path) == "{}", "BANSTORE failed save throws and is undone");
        Directory.Delete(path + ".tmp");

        Directory.Delete(dir, true);
    }
}
