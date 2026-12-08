using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using ProjectM;
using ProjectM.Network;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace TakaroVRising.Game
{
    /// <summary>
    /// Players are the game's User entities. Every user who ever joined keeps one (offline users included), keyed by
    /// PlatformId = SteamID64, which is the Takaro gameId. The character name is set once per server at character
    /// creation; until then a connected user has no name and is not reported. Main thread only.
    /// </summary>
    public static class Players
    {
        public struct Info
        {
            public Entity UserEntity;
            public ulong PlatformId;
            public string Name;
            public bool Connected;
            public bool IsAdmin;
            public Entity Character;
            public string GameId { get { return PlatformId.ToString(CultureInfo.InvariantCulture); } }
        }

        public static IEnumerable<Info> All()
        {
            foreach (Entity e in Ecs.All<User>())
            {
                User u = Ecs.Read<User>(e);
                if (u.PlatformId == 0) continue;
                yield return Make(e, u);
            }
        }

        static Info Make(Entity e, User u)
        {
            Entity ch = Entity.Null;
            try { ch = u.LocalCharacter.GetEntityOnServer(); } catch (Exception) { }
            return new Info
            {
                UserEntity = e,
                PlatformId = u.PlatformId,
                Name = u.CharacterName.ToString(),
                Connected = u.IsConnected,
                IsAdmin = u.IsAdmin,
                Character = ch,
            };
        }

        public static bool TryFind(string gameId, out Info info)
        {
            info = default;
            if (!ulong.TryParse(StripPlatform(gameId), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)) return false;
            foreach (Info p in All())
                if (p.PlatformId == id) { info = p; return true; }
            return false;
        }

        /// <summary>Accepts a bare SteamID64 or the platformId form steam:&lt;id&gt;.</summary>
        public static string StripPlatform(string gameId)
        {
            if (gameId == null) return null;
            int colon = gameId.IndexOf(':');
            return colon >= 0 ? gameId.Substring(colon + 1) : gameId;
        }

        /// <summary>EOS product user ids of connected clients, by SteamID64 (the server knows them only while connected).</summary>
        public static Dictionary<ulong, string> EosIds()
        {
            var map = new Dictionary<ulong, string>();
            try
            {
                var boot = Ecs.System<ServerBootstrapSystem>();
                var lookup = boot._ApprovedUsersLookup;
                for (int i = 0; i < lookup.Length; i++)
                {
                    var c = lookup[i];
                    if (c == null || !c.Exists || c.PlatformId == 0) continue;
                    string eos = c.EOSId;
                    if (!string.IsNullOrEmpty(eos)) map[c.PlatformId] = eos;
                }
            }
            catch (Exception) { }
            return map;
        }

        /// <summary>The Takaro player object (IGamePlayer): gameId, name, steamId, platformId, and the EOS id when known.</summary>
        public static JObject ToJson(Info p, Dictionary<ulong, string> eos = null)
        {
            var o = new JObject
            {
                ["gameId"] = p.GameId,
                ["name"] = p.Name,
                ["steamId"] = p.GameId,
                ["platformId"] = "steam:" + p.GameId,
            };
            if (eos != null && eos.TryGetValue(p.PlatformId, out string e)) o["epicOnlineServicesId"] = e;
            return o;
        }

        public static bool TryPosition(Info p, out float3 pos)
        {
            pos = default;
            Entity ch = p.Character;
            if (ch == Entity.Null || !Ecs.EM.Exists(ch)) return false;
            if (Ecs.TryRead(ch, out Translation t)) { pos = t.Value; return true; }
            if (Ecs.TryRead(ch, out LocalTransform lt)) { pos = lt.Position; return true; }
            return false;
        }

        public static void Teleport(Info p, float3 to)
        {
            Entity ch = p.Character;
            if (ch == Entity.Null || !Ecs.EM.Exists(ch)) throw new InvalidOperationException("player has no character in the world");
            if (Ecs.Has<Translation>(ch)) Ecs.Write(ch, new Translation { Value = to });
            if (Ecs.Has<LastTranslation>(ch)) Ecs.Write(ch, new LastTranslation { Value = to });
            // The movement validation snaps a player back to this point unless it moves too (the game's own
            // PlayerTeleportSystem writes the same three components).
            if (Ecs.Has<PlayerLastValidPosition>(ch)) Ecs.Write(ch, new PlayerLastValidPosition { LastValidPosition = to });
            if (Ecs.TryRead(ch, out LocalTransform lt)) { lt.Position = to; Ecs.Write(ch, lt); }
        }
    }
}
