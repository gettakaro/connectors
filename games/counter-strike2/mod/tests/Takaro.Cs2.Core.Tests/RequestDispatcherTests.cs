using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Takaro.Cs2.Core;

namespace Takaro.Cs2.Core.Tests;

[TestClass]
public sealed class RequestDispatcherTests
{
    [TestMethod]
    public async Task DispatchesSupportedActionsToAdapter()
    {
        var adapter = new FakeAdapter();
        var dispatcher = new TakaroRequestDispatcher(adapter);
        var request = Request("sendMessage", """{"message":"hello"}""");

        var result = await dispatcher.DispatchAsync(request);

        Assert.IsTrue(result.Success);
        Assert.AreEqual("hello", adapter.LastMessage);
    }

    [TestMethod]
    public async Task RecipientAndSenderArePassedWithoutBroadcasting()
    {
        var adapter = new FakeAdapter();
        var result = await new TakaroRequestDispatcher(adapter).DispatchAsync(Request("sendMessage",
            """{"message":"private","opts":{"recipient":{"gameId":"76561198000000001"},"senderNameOverride":"Takaro"}}"""));
        Assert.IsTrue(result.Success);
        Assert.AreEqual("76561198000000001", adapter.LastRecipient);
        Assert.AreEqual("Takaro", adapter.LastSender);
    }

    [TestMethod]
    public async Task NestedAndFlatPlayerIdentifiersResolveForNewActions()
    {
        var adapter = new FakeAdapter();
        var dispatcher = new TakaroRequestDispatcher(adapter);
        var nested = await dispatcher.DispatchAsync(Request("getPlayerLocation", """{"player":{"gameId":"76561198000000001"}}"""));
        Assert.IsFalse(nested.Success);
        Assert.AreEqual("76561198000000001", adapter.LastIdentifier);
        var flat = await dispatcher.DispatchAsync(Request("getPlayerInventory", """{"gameId":"76561198000000001"}"""));
        Assert.IsFalse(flat.Success);
        Assert.AreEqual("76561198000000001", adapter.LastIdentifier);
    }

    [TestMethod]
    public async Task GiveItemAcceptsTakaroNameArgument()
    {
        var adapter = new FakeAdapter();
        var result = await new TakaroRequestDispatcher(adapter).DispatchAsync(Request("giveItem",
            """{"player":{"gameId":"76561198000000001"},"name":"weapon_deagle","amount":1,"quality":"1"}"""));
        Assert.AreEqual("unsupported", result.Error?.Code);
        Assert.AreEqual("weapon_deagle", adapter.LastItemCode);
        Assert.AreEqual(1, adapter.LastAmount);
    }

    [TestMethod]
    public async Task InvalidPositionFailsBeforeGameMutation()
    {
        var adapter = new FakeAdapter();
        var result = await new TakaroRequestDispatcher(adapter).DispatchAsync(Request("teleportPlayer",
            """{"gameId":"76561198000000001","position":{"x":1,"y":2}}"""));
        Assert.AreEqual("invalid_args", result.Error?.Code);
        Assert.IsNull(adapter.LastIdentifier);
    }

    [TestMethod]
    public async Task TeleportAcceptsTakaroFlatCoordinates()
    {
        var adapter = new FakeAdapter();
        var result = await new TakaroRequestDispatcher(adapter).DispatchAsync(Request("teleportPlayer",
            """{"player":{"gameId":"76561198000000001"},"x":334,"y":2434,"z":-120}"""));
        Assert.AreEqual("unsupported", result.Error?.Code);
        Assert.AreEqual(new TakaroPosition(334, 2434, -120), adapter.LastPosition);
    }

    [TestMethod]
    public async Task ReturnsInvalidArgsWhenRequiredCommandIsMissing()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var request = Request("executeConsoleCommand", "{}");

        var result = await dispatcher.DispatchAsync(request);

        Assert.IsFalse(result.Success);
        Assert.AreEqual("invalid_args", result.Error?.Code);
    }

    [TestMethod]
    public async Task ReturnsVerifiedEntityCatalogAndRoutesLocationCatalog()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var entities = await dispatcher.DispatchAsync(Request("listEntities", """{}"""));
        Assert.IsTrue(entities.Success);
        var catalog = JsonSerializer.SerializeToElement(entities.Payload);
        Assert.AreEqual("chicken", catalog[0].GetProperty("code").GetString());
        Assert.AreEqual("neutral", catalog[0].GetProperty("type").GetString());

        var locations = await dispatcher.DispatchAsync(Request("listLocations", """{}"""));
        Assert.IsFalse(locations.Success);
        Assert.AreEqual("unsupported", locations.Error?.Code);
    }

    [TestMethod]
    public async Task ProgressionAnswersNullForUnknownAndEmptyForKnownPlayers()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var unknown = await dispatcher.DispatchAsync(Request("getPlayerProgression", """{"gameId":"nobody"}"""));
        Assert.IsTrue(unknown.Success);
        Assert.IsNull(unknown.Payload);

        var known = await dispatcher.DispatchAsync(Request("getPlayerProgression", """{"gameId":"known"}"""));
        Assert.IsTrue(known.Success);
        Assert.AreEqual(0, JsonSerializer.SerializeToElement(known.Payload).GetArrayLength());
    }

    [TestMethod]
    public async Task MapInfoIsNotAVersionOneAction()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var result = await dispatcher.DispatchAsync(Request("getMapInfo", """{}"""));
        Assert.AreEqual("unsupported_action", result.Error?.Code);
    }

    [TestMethod]
    public async Task MapTileReadsTheVersionOneArguments()
    {
        var adapter = new FakeAdapter();
        var dispatcher = new TakaroRequestDispatcher(adapter);
        await dispatcher.DispatchAsync(Request("getMapTile", """{"dimension":"de_dust2","zoom":3,"x":1,"y":2}"""));
        Assert.AreEqual((1, 2, 3), adapter.LastTile);

        var result = await dispatcher.DispatchAsync(Request("getMapTile", """{"dimension":"de_dust2","zoom":0,"x":1.5,"y":2}"""));
        Assert.AreEqual("invalid_args", result.Error?.Code);
    }

    [TestMethod]
    public async Task ReturnsUnsupportedActionForUnknownFunction()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var result = await dispatcher.DispatchAsync(Request("unknownAction", """{}"""));

        Assert.IsFalse(result.Success);
        Assert.AreEqual("unsupported_action", result.Error?.Code);
    }

    [TestMethod]
    public async Task TestReachabilityReturnsCanonicalConnectableDto()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var request = Request("testReachability", "{}");

        var result = await dispatcher.DispatchAsync(request);

        Assert.IsTrue(result.Success);
        var json = JsonSerializer.SerializeToElement(result.Payload);
        Assert.IsTrue(json.GetProperty("connectable").GetBoolean());
        Assert.IsFalse(json.TryGetProperty("reachable", out _));
    }

    [TestMethod]
    public async Task ExecuteConsoleCommandReturnsCanonicalCommandOutputDto()
    {
        var dispatcher = new TakaroRequestDispatcher(new FakeAdapter());
        var request = Request("executeConsoleCommand", """{"command":"status"}""");

        var result = await dispatcher.DispatchAsync(request);

        Assert.IsTrue(result.Success);
        var json = JsonSerializer.SerializeToElement(result.Payload);
        Assert.IsTrue(json.GetProperty("success").GetBoolean());
        Assert.AreEqual("Executed: status", json.GetProperty("rawResult").GetString());
    }

    [DataTestMethod]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":1767225600000}""")]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":""}""")]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":"   "}""")]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":{}}""")]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":true}""")]
    public async Task BanWithBadExpiresAtIsRefusedNotPermanent(string args)
    {
        var adapter = new FakeAdapter();
        var result = await new TakaroRequestDispatcher(adapter).DispatchAsync(Request("banPlayer", args));
        Assert.IsFalse(result.Success);
        Assert.AreEqual("invalid_args", result.Error?.Code);
        Assert.AreEqual(0, adapter.BanCalls);
    }

    [DataTestMethod]
    [DataRow("""{"gameId":"76561198000000001"}""", null)]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":null}""", null)]
    [DataRow("""{"gameId":"76561198000000001","expiresAt":"3021-01-01T00:00:00.000Z"}""", "3021-01-01T00:00:00.000Z")]
    public async Task BanWithoutOrWithStringExpiresAtIsPassedOn(string args, string? expected)
    {
        var adapter = new FakeAdapter();
        var result = await new TakaroRequestDispatcher(adapter).DispatchAsync(Request("banPlayer", args));
        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, adapter.BanCalls);
        Assert.AreEqual(expected, adapter.LastExpiresAt);
    }

    private static TakaroRequest Request(string action, string args)
    {
        using var json = JsonDocument.Parse(args);
        return new TakaroRequest("req", action, json.RootElement.Clone());
    }

    private sealed class FakeAdapter : ICs2TakaroAdapter
    {
        public Task<object?> GetPlayerProgressionAsync(string identifier, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(identifier == "known" ? Array.Empty<object>() : null);
        public IReadOnlyList<object> GetCapabilities() => [];
        public string? LastMessage { get; private set; }
        public string? LastRecipient { get; private set; }
        public string? LastSender { get; private set; }
        public int BanCalls { get; private set; }
        public string? LastExpiresAt { get; private set; }
        public string? LastIdentifier { get; private set; }
        public string? LastItemCode { get; private set; }
        public int? LastAmount { get; private set; }
        public TakaroPosition? LastPosition { get; private set; }
        public (int X, int Y, int Zoom)? LastTile { get; private set; }

        public Task<TakaroActionResult> TestReachabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(TakaroActionResult.Ok(new { connectable = true, reason = (string?)null }));

        public Task<IReadOnlyList<TakaroPlayer>> GetPlayersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TakaroPlayer>>([]);

        public Task<TakaroPlayer?> GetPlayerAsync(string identifier, CancellationToken cancellationToken = default) =>
            Task.FromResult<TakaroPlayer?>(null);

        public Task<TakaroActionResult> SendMessageAsync(string message, string? recipient, string? sender, CancellationToken cancellationToken = default)
        {
            LastMessage = message;
            LastRecipient = recipient;
            LastSender = sender;
            return Task.FromResult(TakaroActionResult.Ok());
        }

        public Task<TakaroActionResult> ExecuteConsoleCommandAsync(string command, CancellationToken cancellationToken = default) =>
            Task.FromResult(TakaroActionResult.Ok(new { success = true, rawResult = $"Executed: {command}" }));

        public Task<TakaroActionResult> GetPlayerLocationAsync(string identifier, CancellationToken cancellationToken = default) { LastIdentifier = identifier; return Unsupported(); }
        public Task<TakaroActionResult> GetPlayerInventoryAsync(string identifier, CancellationToken cancellationToken = default) { LastIdentifier = identifier; return Unsupported(); }
        public Task<TakaroActionResult> GiveItemAsync(string identifier, string code, int amount, CancellationToken cancellationToken = default)
        {
            LastIdentifier = identifier;
            LastItemCode = code;
            LastAmount = amount;
            return Unsupported();
        }
        public Task<TakaroActionResult> ListItemsAsync(CancellationToken cancellationToken = default) => Unsupported();
        public Task<TakaroActionResult> ListLocationsAsync(CancellationToken cancellationToken = default) => Unsupported();
        public Task<TakaroActionResult> GetMapTileAsync(int x, int y, int zoom, CancellationToken cancellationToken = default)
        {
            LastTile = (x, y, zoom);
            return Unsupported();
        }
        public Task<TakaroActionResult> TeleportPlayerAsync(string identifier, TakaroPosition position, CancellationToken cancellationToken = default)
        {
            LastPosition = position;
            return Unsupported();
        }
        public Task<TakaroActionResult> KickPlayerAsync(string identifier, string? reason, CancellationToken cancellationToken = default) => Unsupported();
        public Task<TakaroActionResult> BanPlayerAsync(string identifier, string? reason, string? expiresAt, CancellationToken cancellationToken = default)
        {
            BanCalls++;
            LastExpiresAt = expiresAt;
            return Task.FromResult(TakaroActionResult.Ok());
        }
        public Task<TakaroActionResult> UnbanPlayerAsync(string identifier, CancellationToken cancellationToken = default) => Unsupported();
        public Task<TakaroActionResult> ListBansAsync(CancellationToken cancellationToken = default) => Unsupported();
        public Task<TakaroActionResult> ShutdownAsync(CancellationToken cancellationToken = default) => Unsupported();
        private static Task<TakaroActionResult> Unsupported() => Task.FromResult(TakaroActionResult.Fail("unsupported", "fake"));
    }
}
