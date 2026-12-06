using System.Collections.Generic;

namespace TakaroUnturned.Core
{
    /// <summary>
    /// One record per Takaro action and event. capabilities.json is asserted equal to this table by the contract
    /// tests, so docs cannot drift from behaviour. Only a live run may promote an entry to live-supported.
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
            new Entry("testReachability", "action", Live, "{connectable,reason}", "in-process: Provider.isServer and Level.isLoaded"),
            new Entry("getPlayers", "action", Live, "IGamePlayer[]", "Provider.clients; gameId = SteamID64"),
            new Entry("getPlayer", "action", Live, "IGamePlayer", "online from Provider.clients, offline from players.json or the requested id"),
            new Entry("getPlayerLocation", "action", Live, "{x,y,z,dimension}|null", "player transform; dimension = the level's map Dimension"),
            new Entry("getPlayerInventory", "action", Live, "IItemDTO[]", "PlayerInventory pages (hands, backpack, vest, shirt, pants) + worn clothing"),
            new Entry("getPlayerProgression", "action", Live, "ProgressionTrack[]|null", "PlayerSkills: one track per skill (offense/defense/support); the game has no single character level"),
            new Entry("giveItem", "action", Live, "null", "PlayerInventory.tryAddItem by legacy id, GUID or name; dropped at the player when the inventory is full"),
            new Entry("listItems", "action", Live, "IItemDTO[]", "every ItemAsset with its English name (cosmetics left out)"),
            new Entry("listEntities", "action", Live, "IEntityDTO[]", "zombie kinds + AnimalAsset names"),
            new Entry("listLocations", "action", Live, "ILocationDTO[]", "the level's named location nodes"),
            new Entry("executeConsoleCommand", "action", Live, "{success,rawResult,errorMessage}", "Commander.execute with the console output captured, allowlisted"),
            new Entry("sendMessage", "action", Live, "null", "ChatManager.serverSendMessage, global or to one player, sender name prefix and colour"),
            new Entry("teleportPlayer", "action", Live, "null", "Player.teleportToLocationUnsafe"),
            new Entry("kickPlayer", "action", Live, "null", "Provider.kick"),
            new Entry("banPlayer", "action", Live, "null", "the game's own ban list (SteamBlacklist, Blacklist.dat) with reason and expiry"),
            new Entry("unbanPlayer", "action", Live, "null", "SteamBlacklist.unban, works offline"),
            new Entry("listBans", "action", Live, "IBanDTO[]", "SteamBlacklist.list, expired rows left out"),
            new Entry("shutdown", "action", Live, "null", "Provider.shutdown after the reply, gated by ENABLE_DESTRUCTIVE_COMMANDS"),
            new Entry("getMapInfo", "action", Unsupported, "-", "protocol v0 only; the v1 map capability replaces it"),
            new Entry("getMapTile", "action", Live, "{mimeType,data}", "protocol v1: tiles cut from the level's own Map.png, bounds from its cartography volume"),
            new Entry("getGameIcon", "action", Live, "{revision,data}", "protocol v1: the shipped icon, declared in game.profile"),
            new Entry("player-connected", "event", Live, "EventPlayerConnected", "Provider.onEnemyConnected"),
            new Entry("player-disconnected", "event", Live, "EventPlayerDisconnected", "Provider.onEnemyDisconnected (also fires on kick and ban)"),
            new Entry("chat-message", "event", Live, "EventChatMessage", "ChatManager.onChatted: global, local (as global) and group (as team)"),
            new Entry("player-death", "event", Live, "EventPlayerDeath", "PlayerLife.onPlayerDied with the killing player"),
            new Entry("entity-killed", "event", Live, "EventEntityKilled", "kill stat (Player.onPlayerStatIncremented) + the last zombie/animal that player hit; weapon = held item"),
            new Entry("log", "event", Live, "EventLogLine", "server console (CommandWindow), budgeted per minute"),
        };
    }
}
