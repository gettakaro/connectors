using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Takaro.Valheim.Core;

namespace Takaro.Valheim.Core.Tests;

[TestClass]
public sealed class BanTermsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void TimedBanIsDueOnlyOnceItsEndHasPassed()
    {
        var terms = new BanTerms();
        terms.Record("Steam_76561198000735875", "griefing", Now.AddMinutes(5));
        terms.Record("Steam_76561198000000002", "spam", null);

        CollectionAssert.AreEqual(Array.Empty<string>(), terms.Due(Now).ToArray());
        CollectionAssert.AreEqual(new[] { "Steam_76561198000735875" }, terms.Due(Now.AddMinutes(5)).ToArray());
        CollectionAssert.AreEqual(new[] { "Steam_76561198000735875" }, terms.Due(Now.AddDays(400)).ToArray());
    }

    [TestMethod]
    public void TermsSurviveARestartAndAcceptEveryIdForm()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ban-terms-{Guid.NewGuid():N}.json");
        try
        {
            new BanTerms(path).Record("76561198000735875", "  griefing ", Now.AddHours(1));

            var reloaded = new BanTerms(path);
            reloaded.Load();

            Assert.IsTrue(reloaded.TryGet("Steam_76561198000735875", out var term));
            Assert.AreEqual("griefing", term.Reason);
            Assert.AreEqual(Now.AddHours(1), term.ExpiresAt);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void UnbanAndInGameLiftDropTheTerms()
    {
        var terms = new BanTerms();
        terms.Record("Steam_1", "a", Now.AddHours(1));
        terms.Record("Steam_2", "b", Now.AddHours(1));
        terms.Record("Steam_3", "c", null);

        Assert.AreEqual(1, terms.Forget(new[] { "Steam_1", "Steam_9" }));
        Assert.AreEqual(1, terms.Retain(new[] { "Steam_3" }));

        Assert.IsFalse(terms.TryGet("Steam_1", out _));
        Assert.IsFalse(terms.TryGet("Steam_2", out _));
        Assert.IsTrue(terms.TryGet("Steam_3", out _));
    }

    [TestMethod]
    public void AnUnreadableFileIsCopiedAsideAndNeverOverwritten()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ban-terms-{Guid.NewGuid():N}")).FullName;
        var path = Path.Combine(folder, "terms.json");
        try
        {
            const string broken = "{\"Steam_1\":{\"reason\":\"griefing\",\"expiresAt\":\"2031-01-01T00:00:00+00:00\"},\"Steam_2\":{\"rea";
            File.WriteAllText(path, broken);
            var terms = new BanTerms(path);

            Assert.ThrowsException<InvalidDataException>(() => terms.Load());
            Assert.IsNotNull(terms.Problem);
            Assert.ThrowsException<InvalidOperationException>(() => terms.Record("Steam_3", "spam", Now.AddHours(1)));
            Assert.ThrowsException<InvalidOperationException>(() => terms.Forget(new[] { "Steam_1" }));
            Assert.ThrowsException<InvalidOperationException>(() => terms.RequireReadable());

            Assert.AreEqual(broken, File.ReadAllText(path));
            var copies = Directory.GetFiles(folder, "terms.unreadable-*.json");
            Assert.AreEqual(1, copies.Length);
            Assert.AreEqual(broken, File.ReadAllText(copies[0]));

            // Repaired by hand: the next use reads it again and works.
            File.WriteAllText(path, "{\"Steam_1\":{\"reason\":\"griefing\",\"expiresAt\":\"2031-01-01T00:00:00+00:00\"}}");
            terms.Record("Steam_3", "spam", Now.AddHours(1));
            Assert.IsNull(terms.Problem);
            Assert.IsTrue(terms.TryGet("Steam_1", out _));
            Assert.IsTrue(terms.TryGet("Steam_3", out _));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void AFailedSaveThrowsAndChangesNothing()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ban-terms-{Guid.NewGuid():N}")).FullName;
        var path = Path.Combine(folder, "terms.json");
        try
        {
            var terms = new BanTerms(path);
            terms.Record("Steam_1", "griefing", Now.AddHours(1));
            // A directory where the temporary file goes: every write fails.
            Directory.CreateDirectory(path + ".tmp");

            Assert.IsTrue(Throws(() => terms.Record("Steam_2", "spam", null)), "a failed save must throw");
            Assert.IsFalse(terms.TryGet("Steam_2", out _));
            Assert.IsTrue(Throws(() => terms.Forget(new[] { "Steam_1" })));
            Assert.IsTrue(terms.TryGet("Steam_1", out _));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    [TestMethod]
    public void ListBansReportsStoredReasonAndExpiry()
    {
        var entries = ModerationFactory.CreateBanEntries(new[]
        {
            new ValheimBan("Steam_76561198000735875", "Hehe", Reason: "griefing", ExpiresAt: Now.AddHours(1)),
            new ValheimBan("Steam_76561198000000002", "Odin")
        });

        var response = TakaroProtocol.CreateResponse("list-bans", TakaroActionResult.Ok(entries));
        using var document = JsonDocument.Parse(response);
        var payload = document.RootElement.GetProperty("payload");

        Assert.AreEqual("griefing", payload[0].GetProperty("reason").GetString());
        Assert.AreEqual(Now.AddHours(1), DateTimeOffset.Parse(payload[0].GetProperty("expiresAt").GetString()!));
        Assert.AreEqual("", payload[1].GetProperty("reason").GetString());
        Assert.AreEqual(JsonValueKind.Null, payload[1].GetProperty("expiresAt").ValueKind);
    }
}
