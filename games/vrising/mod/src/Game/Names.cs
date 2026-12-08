using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TakaroVRising.Game
{
    /// <summary>Readable names from prefab names, e.g. Item_Weapon_Sword_T01_Bone becomes "Bone Sword".</summary>
    public static class Names
    {
        static readonly Regex Tier = new Regex("^T(\\d+|0X)$", RegexOptions.Compiled);
        static readonly Regex Camel = new Regex("(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=\\d)", RegexOptions.Compiled);
        // Leading category words that say what kind of thing it is, not what it is called.
        static readonly HashSet<string> ItemCategory = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Ingredient", "Consumable", "Weapon", "Equipment", "Armor", "Armour", "Building", "Resource", "Headgear",
            "Magic", "Source", "General", "Plant", "Plants", "Mineral", "Gem", "Blueprint", "Structure",
        };
        static readonly HashSet<string> CreatureCategory = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Bandit", "Farmland", "Militia", "Undead", "Forest", "Cursed", "Gloomrot", "Harpy", "Spider", "Town",
            "ChurchOfLight", "Geomancer", "Vampire", "Mutant", "Wildlife", "Monster", "Legion", "Winter", "Werewolf",
        };

        public static string Item(string code)
        {
            List<string> t = Tokens(code.Substring("Item_".Length));
            // Recipe books: Item_Ingredient_Book_Armor_Gloves_T06_Scholar -> "Book: Scholar Gloves".
            int book = t.FindIndex(x => x == "Book");
            if (book >= 0 && book <= 1)
            {
                List<string> rest = t.Skip(book + 1).ToList();
                while (rest.Count > 1 && (ItemCategory.Contains(rest[0]) || rest[0] == "Consumable")) rest.RemoveAt(0);
                return "Book: " + Join(Reorder(rest, false));
            }
            // Spell jewels: Item_Jewel_Frost_T02_IceNova -> "Ice Nova Jewel (Frost)".
            if (t.Count > 0 && t[0] == "Jewel")
            {
                int tier = t.FindIndex(x => Tier.IsMatch(x));
                if (tier > 1 && tier < t.Count - 1)
                    return Join(t.Skip(tier + 1).ToList()) + " Jewel (" + Join(t.Skip(1).Take(tier - 1).ToList()) + ")";
                t.RemoveAt(0);
                return Join(Reorder(t, false)) + " Jewel";
            }
            // Soul shards: Item_MagicSource_SoulShard_Dracula -> "Soul Shard of Dracula".
            int shard = t.FindIndex(x => x == "Soul");
            if (shard >= 0 && shard + 2 < t.Count && t[shard + 1] == "Shard")
                return "Soul Shard of " + Join(t.Skip(shard + 2).ToList());
            if (t.Count > 0 && t[0] == "New" && t.Count > 1 && t[1] == "Bag") t.RemoveAt(0);
            // Amulets: Item_MagicSource_General_T08_Illusion -> "Illusion Amulet".
            bool amulet = t.Count > 1 && t[0] == "Magic" && t[1] == "Source";
            while (t.Count > 1 && ItemCategory.Contains(t[0])) t.RemoveAt(0);
            string name = Join(Reorder(t, true));
            if (amulet && !Regex.IsMatch(name, "Pendant|Amulet|Necklace|Medallion|Talisman|Charm|Locket|Chain|Ring|Signet|Eye")) name += " Amulet";
            return name;
        }

        /// <summary>
        /// Makes display names unique within one list: a name shared by several codes gets the tier from its code
        /// (Healing Potion (Tier 2)); one still shared after that gets the rest of the code that differs.
        /// </summary>
        public static Dictionary<string, string> Unique(IEnumerable<KeyValuePair<string, string>> codeToName)
        {
            var result = codeToName.ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var g in result.GroupBy(kv => kv.Value).Where(g => g.Count() > 1).ToList())
                foreach (var kv in g.ToList())
                {
                    Match m = TierInCode.Match(kv.Key);
                    if (m.Success && !kv.Value.Contains("(Tier "))
                        result[kv.Key] = kv.Value + " (Tier " + (m.Groups[1].Value == "0X" ? "X" : int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)) + ")";
                }
            foreach (var g in result.GroupBy(kv => kv.Value).Where(g => g.Count() > 1).ToList())
                foreach (var kv in g.ToList())
                    result[kv.Key] = kv.Value + " [" + kv.Key.Substring(kv.Key.LastIndexOf('_') + 1) + "]";
            return result;
        }

        static readonly Regex TierInCode = new Regex("_T(\\d+|0X)(_|$)", RegexOptions.Compiled);

        /// <summary>Internal prefabs that are spawnable but never meant to be held: dummies and placeholders.</summary>
        public static bool IsNonItem(string code)
        {
            return code.StartsWith("Item_Dummy_", StringComparison.Ordinal)
                || code.EndsWith("_Fake", StringComparison.Ordinal)
                || code.IndexOf("_Test", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("_DEV", StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// "Wolf" for CHAR_Forest_Wolf. With qualified, the faction or region stays in front ("Forest Wolf"), which is
        /// how same-named creatures of different regions are told apart.
        /// </summary>
        public static string Creature(string code, bool qualified = false)
        {
            List<string> t = Tokens(code.Substring("CHAR_".Length));
            t.RemoveAll(x => x.Equals("VBlood", StringComparison.OrdinalIgnoreCase) || x.Equals("Standard", StringComparison.OrdinalIgnoreCase));
            for (int i = t.Count - 2; i >= 0; i--)
                if (t[i] == "V" && t[i + 1].Equals("Blood", StringComparison.OrdinalIgnoreCase)) t.RemoveRange(i, 2);
            for (int i = 0; i < t.Count; i++)
                if (t[i] == "SUMMON") t[i] = "Summon";
            var prefix = new List<string>();
            while (t.Count > 1 && CreatureCategory.Contains(t[0])) { prefix.Add(t[0] == "ChurchOfLight" ? "Church of Light" : t[0]); t.RemoveAt(0); }
            string name = Join(Reorder(t, false));
            if (qualified && prefix.Count > 0) name = string.Join(" ", prefix) + " " + name;
            return code.IndexOf("VBlood", StringComparison.OrdinalIgnoreCase) >= 0 ? name + " (V Blood)" : name;
        }

        /// <summary>Creature names made unique: colliding names get their faction or region, then the code's last token.</summary>
        public static Dictionary<string, string> UniqueCreatures(IEnumerable<string> codes)
        {
            var result = codes.ToDictionary(c => c, c => Creature(c));
            foreach (var g in result.GroupBy(kv => kv.Value).Where(g => g.Count() > 1).ToList())
                foreach (var kv in g.ToList()) result[kv.Key] = Creature(kv.Key, true);
            return Unique(result);
        }

        public static bool IsNonCreature(string code)
        {
            // Spawnable CHAR_ prefabs that are not creatures a player meets (cosmetics, dev and summon helpers).
            return code.IndexOf("_Dummy", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("_Test", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("_DEV", StringComparison.Ordinal) >= 0;
        }

        public static string CreatureType(string code)
        {
            if (code.IndexOf("_Wildlife", StringComparison.OrdinalIgnoreCase) >= 0 || code.IndexOf("Critter", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("_Mount", StringComparison.OrdinalIgnoreCase) >= 0 || code.IndexOf("Horse", StringComparison.OrdinalIgnoreCase) >= 0)
                return "neutral";
            if (code.IndexOf("Servant", StringComparison.OrdinalIgnoreCase) >= 0 || code.IndexOf("Villager", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("Vendor", StringComparison.OrdinalIgnoreCase) >= 0 || code.IndexOf("Trader", StringComparison.OrdinalIgnoreCase) >= 0)
                return "friendly";
            return "hostile";
        }

        // Name parts before a tier token (T01) are the kind, the parts after it are the variant (material, colour):
        // Sword T01 Bone -> Bone Sword. Without a variant the tier is what tells items apart: Healing Potion (Tier 2).
        static List<string> Reorder(List<string> t, bool tierSuffix)
        {
            int tier = t.FindIndex(x => Tier.IsMatch(x));
            if (tier < 0) return t;
            var kind = t.Take(tier).ToList();
            // Unique Pistols, Legendary Reaper: the rarity word goes first.
            foreach (string r in new[] { "Legendary", "Unique" })
                if (kind.Remove(r)) kind.Insert(0, r);
            var variant = t.Skip(tier + 1).ToList();
            if (variant.Count > 0 && variant[0] == "Variation")
                return kind.Concat(new[] { "(" + string.Join(" ", variant) + ")" }).ToList();
            if (variant.Count > 0)
            {
                // Patched Cloak, not Patched Cloak Cloak.
                if (kind.Count > 0 && variant[variant.Count - 1].Equals(kind[kind.Count - 1], StringComparison.OrdinalIgnoreCase)) return variant;
                return variant.Concat(kind).ToList();
            }
            if (tierSuffix && int.TryParse(t[tier].Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                kind.Add("(Tier " + n.ToString(CultureInfo.InvariantCulture) + ")");
            return kind;
        }

        static List<string> Tokens(string s)
        {
            var list = new List<string>();
            foreach (string part in s.Split('_'))
            {
                if (part.Length == 0) continue;
                if (Tier.IsMatch(part)) { list.Add(part); continue; }
                foreach (string w in Camel.Split(part)) if (w.Length > 0) list.Add(w);
            }
            return list;
        }

        static string Join(List<string> t)
        {
            var sb = new StringBuilder();
            foreach (string w in t)
            {
                if (Tier.IsMatch(w)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(w.StartsWith("(") || (w.Length > 1 && w.ToUpperInvariant() == w) && w.Any(char.IsLetter) ? w : char.ToUpperInvariant(w[0]) + w.Substring(1));
            }
            return sb.Length == 0 ? "Unknown" : sb.ToString();
        }
    }
}
