using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace TakaroVRising.Protocol
{
    /// <summary>The Capability Manifest a protocol v1 identify carries. Anything not declared is unsupported.</summary>
    public static class Capabilities
    {
        public static readonly int[] OfferedVersions = { 0, 1 };

        /// <summary>
        /// Takaro's action -> Capability table. testReachability is always allowed; getMapTile is covered by the
        /// `map` Capability, declared only when a planet has terrain; getMapInfo is protocol v0 only.
        /// </summary>
        public static readonly IDictionary<string, string> ForAction = new Dictionary<string, string>
        {
            { "getPlayers", "players.list" },
            { "getPlayer", "players.get" },
            { "getPlayerLocation", "players.location" },
            { "getPlayerInventory", "players.inventory" },
            { "getPlayerProgression", "players.progression" },
            { "teleportPlayer", "players.teleport" },
            { "listItems", "items.list" },
            { "giveItem", "items.give" },
            { "listEntities", "entities.list" },
            { "listLocations", "locations.list" },
            { "sendMessage", "chat.send" },
            { "executeConsoleCommand", "console.execute" },
            { "kickPlayer", "moderation.kick" },
            { "banPlayer", "moderation.ban" },
            { "unbanPlayer", "moderation.unban" },
            { "listBans", "moderation.listBans" },
            { "shutdown", "server.shutdown" },
        };

        /// <summary>
        /// Parameters of a Capability. Progression is computed by the server from the vampire's gear and its V Blood
        /// unlocks, so the client cannot claim a level. players.characters is not declared: a user has one vampire per
        /// server and a death does not end it, which is Takaro's implicit Character.
        /// </summary>
        static readonly IDictionary<string, JObject> Parameters = new Dictionary<string, JObject>
        {
            { "players.progression", new JObject { ["source"] = "server" } },
        };

        public static string[] EventTypes { get { return TakaroVRising.Core.Coverage.DeclaredEvents; } }

        public static JArray Build(IEnumerable<string> actions, JObject mapCapability, GameProfile profile = null)
        {
            var manifest = new JArray();
            var seen = new HashSet<string>();
            foreach (string action in actions)
                if (ForAction.TryGetValue(action, out string cap) && seen.Add(cap))
                {
                    var entry = new JObject { ["name"] = cap };
                    if (Parameters.TryGetValue(cap, out JObject parameters)) entry["parameters"] = parameters.DeepClone();
                    manifest.Add(entry);
                }
            foreach (string type in EventTypes) manifest.Add(new JObject { ["name"] = "events." + type });
            if (mapCapability != null) manifest.Add(mapCapability);
            if (profile != null) manifest.Add(profile.ToCapability());
            return manifest;
        }
    }

    /// <summary>The error codes of a protocol v1 response.</summary>
    public static class ErrorCodes
    {
        public const string Unsupported = "unsupported", InvalidArgs = "invalid_args", NotFound = "not_found",
            GameError = "game_error", Internal = "internal";
    }
}
