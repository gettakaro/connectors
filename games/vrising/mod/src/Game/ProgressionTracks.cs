using System;
using Newtonsoft.Json.Linq;

namespace TakaroVRising.Game
{
    /// <summary>
    /// The getPlayerProgression answer, built from values read off the game. Game-free so tests can assert it.
    /// V Rising has no experience: a vampire's level is the gear level of what it wears and wields (the number the
    /// game shows, rounded like the game does: the sum is a float, 88 can read as 87.999), and its progress through the world is the set of V Blood bosses it has defeated.
    /// </summary>
    public static class ProgressionTracks
    {
        public const string CharacterKey = "character", VBloodKey = "vblood";

        public static JArray Build(float gearLevel, int vbloodsDefeated)
        {
            int level = float.IsNaN(gearLevel) || gearLevel < 0 ? 0 : (int)Math.Round(gearLevel, MidpointRounding.AwayFromZero);
            return new JArray
            {
                new JObject { ["key"] = CharacterKey, ["name"] = "Gear Level", ["level"] = level },
                new JObject { ["key"] = VBloodKey, ["name"] = "V Blood bosses defeated", ["level"] = Math.Max(0, vbloodsDefeated) },
            };
        }
    }
}
