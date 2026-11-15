using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Takaro.Valheim.Core.Tests;

[TestClass]
public sealed class CapabilityRegistryTests
{
    private static readonly string[] RequiredActions =
    [
        "testReachability",
        "getPlayers",
        "getPlayer",
        "getPlayerLocation",
        "getPlayerInventory",
        "getPlayerProgression",
        "giveItem",
        "sendMessage",
        "executeConsoleCommand",
        "listItems",
        "listEntities",
        "listLocations",
        "getMapInfo",
        "getMapTile",
        "teleportPlayer",
        "kickPlayer",
        "banPlayer",
        "unbanPlayer",
        "listBans",
        "shutdown",
        "getGameIcon"
    ];

    private static readonly string[] RequiredEvents =
    [
        "log",
        "player-connected",
        "player-disconnected",
        "chat-message",
        "player-death",
        "entity-killed",
        "player-positions"
    ];

    private static readonly HashSet<string> AllowedStatuses =
    [
        "live-supported",
        "schema-fallback",
        "unsupported"
    ];

    private static readonly HashSet<string> AllowedOwnership =
    [
        "server-owned",
        "client-reported",
        "upstream-blocked",
        "unsupported"
    ];

    [TestMethod]
    public void RegistryExhaustivelyClassifiesEveryActionAndEvent()
    {
        using var registry = ReadRegistry();
        var root = registry.RootElement;

        Assert.AreEqual(JsonValueKind.String, root.GetProperty("architecture").ValueKind);
        Assert.AreEqual(JsonValueKind.Array, root.GetProperty("notes").ValueKind);
        AssertCompleteRegistry(root.GetProperty("actions"), RequiredActions, "action");
        AssertCompleteRegistry(root.GetProperty("events"), RequiredEvents, "event");
        var ownership = root.GetProperty("ownership");
        AssertCompleteOwnership(
            ownership.GetProperty("actions"),
            RequiredActions,
            "action");
        AssertCompleteOwnership(
            ownership.GetProperty("events"),
            RequiredEvents,
            "event");
    }

    [TestMethod]
    public void PinnedTakaroActionListAt0c63cf1cMatchesDispatcherConstantsAndRegistry()
    {
        var upstreamActionsAt0c63cf1c = new[]
        {
            "testReachability", "getPlayers", "getPlayer", "getPlayerLocation",
            "getPlayerInventory", "giveItem", "sendMessage", "executeConsoleCommand",
            "listItems", "listEntities", "listLocations", "getMapInfo", "getMapTile",
            "teleportPlayer", "kickPlayer", "banPlayer", "unbanPlayer", "listBans", "shutdown"
        };

        CollectionAssert.AreEqual(upstreamActionsAt0c63cf1c, TakaroActionNames.All.ToArray());

        // getGameIcon and getPlayerProgression came with Generic Game Protocol v1, after 0c63cf1c.
        using var registry = ReadRegistry();
        CollectionAssert.AreEquivalent(
            upstreamActionsAt0c63cf1c
                .Append(TakaroActionNames.GetGameIcon)
                .Append(TakaroActionNames.GetPlayerProgression)
                .ToArray(),
            registry.RootElement.GetProperty("actions").EnumerateObject().Select(entry => entry.Name).ToArray());
    }

    [TestMethod]
    public void RegistryPublishesServerOnlyOwnership()
    {
        var raw = ReadValheimFile("capabilities.json");
        Assert.IsFalse(raw.Contains("companionMode", StringComparison.OrdinalIgnoreCase));

        using var registry = JsonDocument.Parse(raw);
        var root = registry.RootElement;

        Assert.AreEqual("dedicated-server-plugin-with-optional-inventory-companion", root.GetProperty("architecture").GetString());
        Assert.AreEqual("live-supported", root.GetProperty("actions").GetProperty("getPlayerInventory").GetString());
        // The map was proven on Takaro staging only, never on hosted takaro.io.
        Assert.AreEqual("schema-fallback", root.GetProperty("actions").GetProperty("getMapInfo").GetString());
        Assert.AreEqual("schema-fallback", root.GetProperty("actions").GetProperty("getMapTile").GetString());
        Assert.AreEqual("schema-fallback", root.GetProperty("actions").GetProperty("listLocations").GetString());
        foreach (var eventName in RequiredEvents)
        {
            Assert.AreEqual(eventName == "player-positions" ? "schema-fallback" : "live-supported",
                root.GetProperty("events").GetProperty(eventName).GetString(), eventName);
        }

        var ownership = root.GetProperty("ownership");
        // Only the optional inventory mod can answer getPlayerInventory; its data is client-reported.
        Assert.AreEqual(
            "client-reported",
            ownership.GetProperty("actions").GetProperty("getPlayerInventory").GetString());
        Assert.AreEqual(
            "server-owned",
            ownership.GetProperty("actions").GetProperty("listLocations").GetString());
        Assert.AreEqual(
            "server-owned",
            ownership.GetProperty("actions").GetProperty("getMapInfo").GetString());
        foreach (var action in new[] { "giveItem", "sendMessage" })
        {
            Assert.AreEqual(
                "server-owned",
                ownership.GetProperty("actions").GetProperty(action).GetString(),
                action);
        }

        foreach (var eventName in new[] { "chat-message", "player-death", "entity-killed" })
        {
            Assert.AreEqual(
                "server-owned",
                ownership.GetProperty("events").GetProperty(eventName).GetString(),
                eventName);
        }
    }

    [TestMethod]
    public void DestructiveActionsCarryExactLiveProofInTheRegistryAndDeveloperDoc()
    {
        using var registry = ReadRegistry();
        var root = registry.RootElement;
        var notes = root.GetProperty("notes")
            .EnumerateArray()
            .Select(note => note.GetString() ?? string.Empty)
            .ToArray();
        var developerDoc = ReadValheimFile("DEVELOPMENT.md");

        // These four were live-proven on 2026-09-02 against a real dedicated server and a
        // real game client. Each must stay backed by a dated note recording that run,
        // so a future status change cannot quietly drop the evidence behind it.
        foreach (var action in new[] { "kickPlayer", "banPlayer", "unbanPlayer", "shutdown" })
        {
            Assert.AreEqual("live-supported", root.GetProperty("actions").GetProperty(action).GetString(), action);
            StringAssert.Contains(developerDoc, $"| `{action}` | `live-supported` |");
            Assert.IsTrue(
                notes.Any(note =>
                    note.Contains("2026-09-02 acceptance run", StringComparison.Ordinal)
                    && note.Contains(action, StringComparison.Ordinal)),
                $"missing dated live-proof note for {action}");
        }

        // The headless server crashes if moderation disconnects a peer directly, so the
        // built-in Kicked RPC is the only accepted path and the developer doc must keep saying so.
        StringAssert.Contains(developerDoc, "ZNet.Disconnect(peer)");
    }

    [TestMethod]
    public void ListLocationsDocumentsTheNotablePlacesAndWhereTheyAreProven()
    {
        using var document = ReadRegistry();
        var notes = document.RootElement.GetProperty("notes")
            .EnumerateArray()
            .Select(note => note.GetString() ?? string.Empty)
            .ToArray();
        var developerDoc = ReadValheimFile("DEVELOPMENT.md");

        Assert.IsTrue(notes.Any(note => note.StartsWith("listLocations returns the notable places", StringComparison.Ordinal)
            && note.Contains("Takaro staging", StringComparison.Ordinal)
            && note.Contains("hosted takaro.io is not yet verified", StringComparison.Ordinal)));
        Assert.IsFalse(notes.Any(note => note.Contains("upstream support", StringComparison.Ordinal)));
        StringAssert.Contains(developerDoc, "| `listLocations` | `schema-fallback`");
        StringAssert.Contains(developerDoc, "locations.list");
    }

    [TestMethod]
    public void DeveloperDocDoesNotAdvertiseMissingValheimJustRecipes()
    {
        var developerDoc = ReadValheimFile("DEVELOPMENT.md");
        var justfile = ReadValheimFile("../../justfile");

        // The developer doc documents the scripts directly rather than the just recipes, so it must
        // not send a reader to a recipe name. It may only name a recipe the justfile defines.
        StringAssert.Contains(developerDoc, "./scripts/setup-environment.sh");

        if (developerDoc.Contains("just valheim-setup", StringComparison.Ordinal))
        {
            StringAssert.Contains(justfile, "valheim-setup:");
        }

        if (developerDoc.Contains("just build-release-valheim", StringComparison.Ordinal))
        {
            StringAssert.Contains(justfile, "build-release-valheim ");
        }
    }

    [TestMethod]
    public void RegistryAndDeveloperDocSupportMatricesStaySynchronized()
    {
        using var registry = ReadRegistry();
        var developerDoc = ReadValheimFile("DEVELOPMENT.md");

        foreach (var sectionName in new[] { "actions", "events" })
        {
            foreach (var entry in registry.RootElement.GetProperty(sectionName).EnumerateObject())
            {
                StringAssert.Contains(
                    developerDoc,
                    $"| `{entry.Name}` | `{entry.Value.GetString()}` |",
                    $"Developer doc status mismatch for {entry.Name}.");
            }
        }
    }

    private static JsonDocument ReadRegistry()
    {
        return JsonDocument.Parse(ReadValheimFile("capabilities.json"));
    }

    private static string ReadValheimFile(string relativePath)
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../",
            relativePath));

        return File.ReadAllText(path);
    }

    private static void AssertCompleteRegistry(JsonElement entries, string[] expectedNames, string kind)
    {
        Assert.AreEqual(JsonValueKind.Object, entries.ValueKind, kind);
        var actualNames = entries.EnumerateObject().Select(entry => entry.Name).Order().ToArray();
        var expected = expectedNames.Order().ToArray();
        CollectionAssert.AreEqual(expected, actualNames, $"Unexpected {kind} registry keys.");

        foreach (var entry in entries.EnumerateObject())
        {
            Assert.AreEqual(JsonValueKind.String, entry.Value.ValueKind, entry.Name);
            Assert.IsTrue(AllowedStatuses.Contains(entry.Value.GetString()!), $"Invalid status for {entry.Name}.");
        }
    }

    private static void AssertCompleteOwnership(
        JsonElement entries,
        string[] expectedNames,
        string kind)
    {
        Assert.AreEqual(JsonValueKind.Object, entries.ValueKind, kind);
        CollectionAssert.AreEqual(
            expectedNames.Order().ToArray(),
            entries.EnumerateObject().Select(entry => entry.Name).Order().ToArray(),
            $"Unexpected {kind} ownership keys.");
        foreach (var entry in entries.EnumerateObject())
        {
            Assert.IsTrue(
                AllowedOwnership.Contains(entry.Value.GetString()!),
                $"Invalid ownership for {entry.Name}.");
        }
    }
}
