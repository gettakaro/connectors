using System.Collections.Generic;
using System.Linq;

namespace TakaroVRising.Core
{
    /// <summary>
    /// One record per Takaro action and event. capabilities.json is asserted equal to this table by the contract
    /// tests, and the protocol v1 manifest declares exactly the live-supported actions, so docs, manifest and
    /// behaviour cannot drift apart.
    /// </summary>
    public static class Coverage
    {
        public sealed class Entry
        {
            public string Name, Kind, Status, ResponseShape, Reason;
            public Entry(string name, string kind, string status, string shape, string reason)
            { Name = name; Kind = kind; Status = status; ResponseShape = shape; Reason = reason; }
        }

        public const string Live = "live-supported", Fallback = "schema-fallback", Unsupported = "unsupported";

        public static readonly List<Entry> All = new List<Entry>
        {
            new Entry("testReachability", "action", Live, "{connectable,reason}", "answers once the server world is loaded"),
            new Entry("getPlayers", "action", Live, "IGamePlayer[]", "connected User entities with a vampire name; gameId = SteamID64"),
            new Entry("getPlayer", "action", Live, "IGamePlayer|null", "any User entity, offline users included"),
            new Entry("getPlayerLocation", "action", Live, "{x,y,z}|null", "the vampire's world position"),
            new Entry("getPlayerInventory", "action", Live, "IItemDTO[]", "main inventory and bag plus equipped gear and weapon, stacks summed"),
            new Entry("getPlayerProgression", "action", Live, "ProgressionTrack[]|null", "Gear Level as the game shows it and the number of V Blood bosses defeated; read from the server"),
            new Entry("giveItem", "action", Live, "null", "the game's own add-to-inventory, by prefab name, display name or prefab GUID"),
            new Entry("listItems", "action", Live, "IItemDTO[]", "spawnable Item_ prefabs with item data; names derived from the prefab names (the server ships no localization)"),
            new Entry("listEntities", "action", Live, "IEntityDTO[]", "spawnable CHAR_ creatures; names derived from the prefab names"),
            new Entry("listLocations", "action", Fallback, "[]", "the game has no named locations a server mod can list; not declared on protocol v1"),
            new Entry("executeConsoleCommand", "action", Live, "{success,rawResult,errorMessage}", "connector commands (help, players, say, version, bans, nearby) limited by CONSOLE_ALLOWLIST; the server has no console a mod can drive"),
            new Entry("sendMessage", "action", Live, "null", "system chat message to everyone or to one user"),
            new Entry("teleportPlayer", "action", Live, "null", "moves the vampire and its last valid position, like the game's own teleport"),
            new Entry("kickPlayer", "action", Live, "null", "the game's own kick"),
            new Entry("banPlayer", "action", Live, "null", "the game's ban list (banlist.txt); reason and expiry kept in bans.json, timed bans lifted by the connector"),
            new Entry("unbanPlayer", "action", Live, "null", "removes the ban from the game's list, works while the player is offline"),
            new Entry("listBans", "action", Live, "IBanDTO[]", "the game's ban list with reason, name and expiry from bans.json"),
            new Entry("shutdown", "action", Live, "null", "saves and quits the server, gated by ENABLE_DESTRUCTIVE_COMMANDS"),
            new Entry("getMapInfo", "action", Unsupported, "-", "protocol v0 only"),
            new Entry("getMapTile", "action", Unsupported, "-", "no map rendering yet"),
            new Entry("getGameIcon", "action", Live, "{revision,data}", "protocol v1: the shipped icon, declared in game.profile"),
            new Entry("player-connected", "event", Live, "EventPlayerConnected", "connection flag of the User entities, once the vampire has a name"),
            new Entry("player-disconnected", "event", Live, "EventPlayerDisconnected", "connection flag of the User entities (quit, kick, ban, timeout)"),
            new Entry("chat-message", "event", Live, "EventChatMessage", "ChatMessageSystem: global, local and region as global, team, whisper"),
            new Entry("player-death", "event", Live, "EventPlayerDeath", "DeathEventListenerSystem, with the attacking player and the position"),
            new Entry("entity-killed", "event", Live, "EventEntityKilled", "DeathEventListenerSystem: a creature killed by a player, with the weapon held"),
            new Entry("log", "event", Unsupported, "-", "no useful server log stream to forward"),
        };

        /// <summary>The actions the protocol v1 manifest declares: every live-supported action.</summary>
        public static readonly string[] DeclaredActions = All.Where(e => e.Kind == "action" && e.Status == Live).Select(e => e.Name).ToArray();

        /// <summary>The events the connector sends.</summary>
        public static readonly string[] DeclaredEvents = All.Where(e => e.Kind == "event" && e.Status == Live).Select(e => e.Name).ToArray();
    }
}
