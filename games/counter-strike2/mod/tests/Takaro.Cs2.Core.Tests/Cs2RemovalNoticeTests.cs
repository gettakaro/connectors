using Microsoft.VisualStudio.TestTools.UnitTesting;
using Takaro.Cs2.Core;

namespace Takaro.Cs2.Core.Tests;

[TestClass]
public sealed class Cs2RemovalNoticeTests
{
    [DataTestMethod]
    [DataRow(false, "Team killing", "You are being kicked from this server: Team killing")]
    [DataRow(true, "Cheating", "You are banned from this server: Cheating")]
    [DataRow(true, null, "You are banned from this server.")]
    [DataRow(false, "  ", "You are being kicked from this server.")]
    [DataRow(true, "line one\r\nline\u0004 two", "You are banned from this server: line one line two")]
    public void CarriesTheReasonOnOneLine(bool banned, string? reason, string expected) =>
        Assert.AreEqual(expected, Cs2RemovalNotice.Text(banned, reason));

    [TestMethod]
    public void CutsAVeryLongReason() =>
        Assert.AreEqual("You are banned from this server: " + new string('a', 200),
            Cs2RemovalNotice.Text(true, new string('a', 500)));
}
