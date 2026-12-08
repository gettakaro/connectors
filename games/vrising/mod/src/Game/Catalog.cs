using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using ProjectM;
using ProjectM.Scripting;
using Stunlock.Core;
using Unity.Entities;

namespace TakaroVRising.Game
{
    /// <summary>
    /// Items and creatures, from the game's spawnable prefab names (Item_*, CHAR_*). The item code Takaro stores is the
    /// prefab name, which is stable across game updates; the display name is derived from it, because the dedicated
    /// server ships no localization (display texts live only in the client). Built once on first use. Main thread only.
    /// </summary>
    public sealed class Catalog
    {
        public sealed class Entry
        {
            public string Code;
            public string Name;
            public PrefabGUID Guid;
        }

        List<Entry> _items, _creatures;
        Dictionary<string, Entry> _byCode, _byName;
        Dictionary<int, Entry> _byGuid;

        /// <summary>True once the server world exists and its prefab data (names, item data) is loaded.</summary>
        public static bool WorldReady()
        {
            if (!Ecs.Ready) return false;
            var pcs = Ecs.System<PrefabCollectionSystem>();
            return pcs != null && pcs.GameDataInitialized && pcs._SpawnableNameToPrefabGuidDictionary.Count > 0;
        }

        void Build()
        {
            if (_items != null) return;
            if (!WorldReady()) throw new InvalidOperationException("the world is still loading");
            var pcs = Ecs.System<PrefabCollectionSystem>();
            var gds = Ecs.System<GameDataSystem>();
            var itemMap = gds.ItemHashLookupMap;
            var items = new List<Entry>();
            var creatures = new List<Entry>();
            var dict = pcs._SpawnableNameToPrefabGuidDictionary;
            foreach (var kv in dict)
            {
                string code = kv.Key;
                PrefabGUID g = kv.Value;
                if (code.StartsWith("Item_", StringComparison.Ordinal))
                {
                    if (!itemMap.ContainsKey(g) || Names.IsNonItem(code)) continue; // not an inventory item (visual, ability or dev prefabs)
                    items.Add(new Entry { Code = code, Name = Names.Item(code), Guid = g });
                }
                else if (code.StartsWith("CHAR_", StringComparison.Ordinal))
                {
                    if (Names.IsNonCreature(code)) continue;
                    creatures.Add(new Entry { Code = code, Name = Names.Creature(code), Guid = g });
                }
            }
            if (items.Count == 0) throw new InvalidOperationException("the item data is still loading");
            var unique = Names.Unique(items.Select(e => new KeyValuePair<string, string>(e.Code, e.Name)));
            foreach (Entry e in items) e.Name = unique[e.Code];
            unique = Names.UniqueCreatures(creatures.Select(e => e.Code));
            foreach (Entry e in creatures) e.Name = unique[e.Code];
            items.Sort((a, b) => string.CompareOrdinal(a.Code, b.Code));
            creatures.Sort((a, b) => string.CompareOrdinal(a.Code, b.Code));
            _items = items;
            _creatures = creatures;
            _byCode = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            _byName = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            _byGuid = new Dictionary<int, Entry>();
            foreach (Entry e in items.Concat(creatures))
            {
                _byCode[e.Code] = e;
                _byGuid[e.Guid.GuidHash] = e;
            }
            // Names are not unique (variants share one); the first code in sort order wins a name lookup.
            foreach (Entry e in items) if (!_byName.ContainsKey(e.Name)) _byName[e.Name] = e;
        }

        public int ItemCount { get { Build(); return _items.Count; } }

        public JToken Items()
        {
            Build();
            var arr = new JArray();
            foreach (Entry e in _items)
                arr.Add(new JObject { ["code"] = e.Code, ["name"] = e.Name, ["description"] = e.Name });
            return arr;
        }

        public JToken Entities()
        {
            Build();
            var arr = new JArray();
            foreach (Entry e in _creatures)
                arr.Add(new JObject { ["code"] = e.Code, ["name"] = e.Name, ["type"] = Names.CreatureType(e.Code) });
            return arr;
        }

        /// <summary>The entry for a prefab GUID hash (items and creatures), or null.</summary>
        public Entry ByGuid(PrefabGUID g) { Build(); return _byGuid.TryGetValue(g.GuidHash, out Entry e) ? e : null; }

        /// <summary>Accepts the prefab name (code), the display name, or the numeric prefab GUID.</summary>
        public Entry ResolveItem(string item)
        {
            Build();
            string s = item.Trim();
            if (_byCode.TryGetValue(s, out Entry e) && e.Code.StartsWith("Item_", StringComparison.Ordinal)) return e;
            if (_byName.TryGetValue(s, out e)) return e;
            if (int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int hash)
                && _byGuid.TryGetValue(hash, out e) && e.Code.StartsWith("Item_", StringComparison.Ordinal)) return e;
            throw new NotFoundException("unknown item: " + item);
        }

        /// <summary>Display name for any prefab GUID: catalogue name, else the derived name of the prefab, else the hash.</summary>
        public string NameOf(PrefabGUID g)
        {
            Entry e = ByGuid(g);
            if (e != null) return e.Name;
            return "prefab " + g.GuidHash.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Debug aid: every item and creature as "code -> name" lines.</summary>
        public IEnumerable<string> Dump()
        {
            Build();
            foreach (Entry e in _items) yield return "item " + e.Code + " -> " + e.Name;
            foreach (Entry e in _creatures) yield return "char " + e.Code + " -> " + e.Name + " (" + Names.CreatureType(e.Code) + ")";
        }
    }
}
