using System.Collections.Generic;

namespace TakaroScpsl.Core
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
            new Entry("testReachability", "action", Live, "{connectable,reason}", "in-process: the server is up and accepting players"),
            new Entry("getPlayers", "action", Live, "IGamePlayer[]", "authenticated players; gameId = SteamID64 (Discord and Northwood accounts keep their full id)"),
            new Entry("getPlayer", "action", Live, "IGamePlayer", "online player, or players.json / the requested id when offline"),
            new Entry("getPlayerLocation", "action", Live, "{x,y,z}|null", "player position inside the facility; last known when offline"),
            new Entry("getPlayerInventory", "action", Live, "IItemDTO[]", "the 8 item slots plus reserve ammo; empty for spectators"),
            new Entry("getPlayerProgression", "action", Unsupported, "-", "the game keeps no levels or skills between rounds"),
            new Entry("giveItem", "action", Live, "null", "only for a spawned player; dropped at the player when the 8 slots are full; items last until the round ends"),
            new Entry("listItems", "action", Live, "IItemDTO[]", "every item type with its in-game English name"),
            new Entry("listEntities", "action", Live, "IEntityDTO[]", "the playable roles (the game has no other creatures)"),
            new Entry("listLocations", "action", Live, "ILocationDTO[]", "the rooms of the current round; the facility is generated anew every round"),
            new Entry("executeConsoleCommand", "action", Live, "{success,rawResult,errorMessage}", "server console command, allowlisted"),
            new Entry("sendMessage", "action", Live, "null", "on-screen hint and console line, to everyone or one player"),
            new Entry("teleportPlayer", "action", Live, "null", "only for a spawned player"),
            new Entry("kickPlayer", "action", Live, "null", "the game kick"),
            new Entry("banPlayer", "action", Live, "null", "the game ban list (UserIdBans.txt) with reason and expiry, plus kick"),
            new Entry("unbanPlayer", "action", Live, "null", "removes the game ban, works offline"),
            new Entry("listBans", "action", Live, "IBanDTO[]", "the game user id ban list, expired rows left out"),
            new Entry("shutdown", "action", Live, "null", "server shutdown after the reply, gated by ENABLE_DESTRUCTIVE_COMMANDS"),
            new Entry("getMapInfo", "action", Unsupported, "-", "the facility is generated anew every round, there is no fixed map"),
            new Entry("getMapTile", "action", Unsupported, "-", "the facility is generated anew every round, there is no fixed map"),
            new Entry("getGameIcon", "action", Live, "{revision,data}", "protocol v1: the shipped icon, declared in game.profile"),
            new Entry("player-connected", "event", Live, "EventPlayerConnected", "LabAPI Joined"),
            new Entry("player-disconnected", "event", Live, "EventPlayerDisconnected", "LabAPI Left (also on kick and ban)"),
            new Entry("chat-message", "event", Live, "EventChatMessage", "the game has no text chat: players type .chat text or ./command in the game console"),
            new Entry("player-death", "event", Live, "EventPlayerDeath", "LabAPI Death, attacker when another player did it"),
            new Entry("entity-killed", "event", Live, "EventEntityKilled", "a player kills a bot (dummy); kills of players are player-death"),
            new Entry("log", "event", Live, "EventLogLine", "server console, budgeted per minute"),
        };
    }
}
