using System.Collections.Generic;

namespace TakaroSpaceEngineers.Core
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

        public const string Live = "live-supported", Unsupported = "unsupported";

        public static readonly List<Entry> All = new List<Entry>
        {
            new Entry("testReachability", "action", Live, "{connectable,reason}", "in-process: MySession.Ready"),
            new Entry("getPlayers", "action", Live, "IGamePlayer[]", "MyPlayerCollection.GetOnlinePlayers without bots; gameId = SteamID64 (Xbox or PlayStation account id on crossplay servers)"),
            new Entry("getPlayer", "action", Live, "IGamePlayer", "online from the game, offline from players.json or the requested id"),
            new Entry("getPlayerLocation", "action", Live, "{x,y,z}|null", "position of the player's character, the last known one while dead or offline"),
            new Entry("getPlayerInventory", "action", Live, "IItemDTO[]", "the character's inventory; fractional ore and ingot amounts are rounded down"),
            new Entry("getPlayerProgression", "action", Live, "ProgressionTrack[]|null", "survival buff levels, one track per buff; null when the world has survival buffs off"),
            new Entry("giveItem", "action", Live, "null", "MyInventory.AddItems by Type/Subtype or name; what does not fit is dropped at the player"),
            new Entry("listItems", "action", Live, "IItemDTO[]", "every public physical item definition with its display name, mods included"),
            new Entry("listEntities", "action", Live, "IEntityDTO[]", "bot definitions: creatures and combat bots"),
            new Entry("listLocations", "action", Live, "ILocationDTO[]", "planets and moons (centre and radius) and the factions' trade stations"),
            new Entry("executeConsoleCommand", "action", Live, "{success,rawResult,errorMessage}", "the connector's own commands, allowlisted; the server has no command console"),
            new Entry("sendMessage", "action", Live, "null", "scripted chat sent to each client, or to the one recipient only, with sender name and colour"),
            new Entry("teleportPlayer", "action", Live, "null", "MyEntity.Teleport of the character to the nearest free spot; a seated player leaves the seat"),
            new Entry("kickPlayer", "action", Live, "null", "KickClient without the game's five-minute rejoin block; the reason is shown in chat first"),
            new Entry("banPlayer", "action", Live, "null", "the server's own ban list; reason and expiry are kept in bans.json"),
            new Entry("unbanPlayer", "action", Live, "null", "the server's own ban list, works offline"),
            new Entry("listBans", "action", Live, "IBanDTO[]", "the server's own ban list with reason and expiry from bans.json"),
            new Entry("shutdown", "action", Live, "null", "saves the world and exits after the reply, gated by ENABLE_DESTRUCTIVE_COMMANDS"),
            new Entry("getMapInfo", "action", Unsupported, "-", "the game has no 2D map; its planets are spheres in open space"),
            new Entry("getMapTile", "action", Unsupported, "-", "the game has no 2D map; its planets are spheres in open space"),
            new Entry("getGameIcon", "action", Live, "{revision,data}", "protocol v1: the shipped icon, declared in game.profile"),
            new Entry("player-connected", "event", Live, "EventPlayerConnected", "MyPlayerCollection.PlayersChanged"),
            new Entry("player-disconnected", "event", Live, "EventPlayerDisconnected", "MyPlayerCollection.PlayersChanged (also on kick and ban)"),
            new Entry("chat-message", "event", Live, "EventChatMessage", "MyMultiplayerBase.ChatMessageReceived: global, faction (as team) and private (as whisper)"),
            new Entry("player-death", "event", Live, "EventPlayerDeath", "MyDamageSystem destroy handler with the killing player"),
            new Entry("entity-killed", "event", Live, "EventEntityKilled", "MyDamageSystem destroy handler: creature, player and weapon"),
            new Entry("log", "event", Live, "EventLogLine", "the server's log file without periodic statistics, budgeted per minute"),
        };
    }
}
