using Microsoft.VisualStudio.TestTools.UnitTesting;
using Takaro.Cs2.Core;

namespace Takaro.Cs2.Core.Tests;

[TestClass]
public sealed class Cs2BanStoreTests
{
    [TestMethod]
    public void BanPersistsAcrossRestartAndExpires()
    {
        var root = Path.Combine(Path.GetTempPath(), "takaro-cs2-test-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "bans.json");
        try
        {
            var first = new Cs2BanStore(path);
            first.Add("76561198000000001", "Player", "test", DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.IsTrue(new Cs2BanStore(path).IsBanned("76561198000000001"));
            first.Add("76561198000000002", "Expired", "test", DateTimeOffset.UtcNow.AddSeconds(-1));
            Assert.IsFalse(new Cs2BanStore(path).IsBanned("76561198000000002"));
            Assert.IsTrue(new Cs2BanStore(path).Remove("76561198000000001"));
            Assert.IsFalse(new Cs2BanStore(path).IsBanned("76561198000000001"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public void ListedBansCarryTheLastKnownNameAndNeverTheSteamId()
    {
        var root = Path.Combine(Path.GetTempPath(), "takaro-cs2-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var players = new Cs2PlayerStore(Path.Combine(root, "players.json"));
            players.Remember(new TakaroPlayer("76561198000000001", "Limon", "76561198000000001", "steam:76561198000000001", null, null));
            var bans = new Cs2BanStore(Path.Combine(root, "bans.json"));
            bans.Add("76561198000000001", "76561198000000001", "offline ban", null);
            bans.Add("76561198000000002", "76561198000000002", "never seen", null);
            bans.Add("76561198000000003", "Online", "online ban", null);
            bans.Add("76561198000000004", "", "blank name", null);

            CollectionAssert.AreEquivalent(new[] { "Limon", "Online" }, bans.Named(players).Select(ban => ban.Name).ToArray());
            Assert.IsTrue(bans.IsBanned("76561198000000002"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
