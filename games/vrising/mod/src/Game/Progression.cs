using System;
using Newtonsoft.Json.Linq;
using ProjectM;
using Unity.Entities;

namespace TakaroVRising.Game
{
    /// <summary>
    /// Reads a vampire's gear level (Equipment on the character) and defeated V Blood bosses (the UnlockedVBlood
    /// buffer on the user's progression entity). Both live in the server's world, offline vampires included,
    /// so nothing is cached. Main thread only.
    /// </summary>
    public static class Progression
    {
        /// <summary>The tracks, or null when the player is unknown or has no vampire on this server yet.</summary>
        public static JToken Read(string id)
        {
            if (!Players.TryFind(id, out Players.Info p)) return JValue.CreateNull();
            Entity ch = p.Character;
            if (ch == Entity.Null || !Ecs.EM.Exists(ch) || !Ecs.TryRead(ch, out Equipment eq)) return JValue.CreateNull();
            return ProgressionTracks.Build(GearLevel(eq), VBloods(p.UserEntity));
        }

        static float GearLevel(Equipment eq)
        {
            try { return eq.GetFullLevel(); }
            catch (Exception) { return eq.ArmorLevel.Value + eq.WeaponLevel.Value + eq.SpellLevel.Value; }
        }

        static int VBloods(Entity user)
        {
            if (!Ecs.TryRead(user, out ProgressionMapper pm)) return 0;
            Entity prog = pm.ProgressionEntity.GetEntityOnServer();
            if (prog == Entity.Null || !Ecs.EM.Exists(prog) || !Ecs.EM.HasBuffer<UnlockedVBlood>(prog)) return 0;
            return Ecs.EM.GetBuffer<UnlockedVBlood>(prog).Length;
        }
    }
}
