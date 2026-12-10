using Microsoft.VisualStudio.TestTools.UnitTesting;
using Takaro.Cs2.Core;

namespace Takaro.Cs2.Core.Tests;

[TestClass]
public sealed class Cs2WeaponNamesTests
{
    [DataTestMethod]
    [DataRow("weapon_knife", "Knife")]
    [DataRow("weapon_knife_t", "Knife")]
    [DataRow("weapon_knife_karambit", "Knife")]
    [DataRow("weapon_bayonet", "Knife")]
    [DataRow("knife", "Knife")]
    [DataRow("weapon_glock", "Glock-18")]
    [DataRow("glock", "Glock-18")]
    [DataRow("weapon_c4", "C4 Explosive")]
    [DataRow("weapon_hkp2000", "P2000")]
    [DataRow("hegrenade", "High Explosive Grenade")]
    public void ShowsTheInGameName(string code, string expected) =>
        Assert.AreEqual(expected, Cs2WeaponNames.Display(code));

    [TestMethod]
    public void NeverLeavesAnUnknownEntityNameRaw() =>
        Assert.AreEqual("Future Gun", Cs2WeaponNames.Display("weapon_future_gun"));
}
