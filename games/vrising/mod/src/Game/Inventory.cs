using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using ProjectM;
using ProjectM.Scripting;
using Stunlock.Core;
using Unity.Entities;

namespace TakaroVRising.Game
{
    /// <summary>
    /// A player's items: the character's main inventory (and its bag) plus the equipped gear and weapon. Stacks of the
    /// same item are summed. giveItem goes through the game's own ServerGameManager.TryAddInventoryItem, which stacks
    /// into free slots like a pickup does. Main thread only.
    /// </summary>
    public static class Inventory
    {
        public static JToken Read(string id, Catalog catalog)
        {
            if (!Players.TryFind(id, out Players.Info p)) throw new NotFoundException("player not found: " + id);
            Entity ch = p.Character;
            if (ch == Entity.Null || !Ecs.EM.Exists(ch)) throw new InvalidOperationException("player has no character in the world");

            var totals = new Dictionary<int, (PrefabGUID guid, int amount)>();
            void Add(PrefabGUID g, int n)
            {
                if (g.GuidHash == 0 || n <= 0) return;
                totals[g.GuidHash] = totals.TryGetValue(g.GuidHash, out var t) ? (g, t.amount + n) : (g, n);
            }

            if (InventoryUtilities.TryGetInventoryEntity(Ecs.EM, ch, out Entity inv, 0) && Ecs.EM.Exists(inv))
            {
                var buf = Ecs.EM.GetBuffer<InventoryBuffer>(inv);
                for (int i = 0; i < buf.Length; i++) Add(buf[i].ItemType, buf[i].Amount);
            }
            if (Ecs.TryRead(ch, out Equipment eq))
            {
                foreach (EquipmentSlot s in new[]
                {
                    eq.WeaponSlot, eq.ArmorHeadgearSlot, eq.ArmorChestSlot, eq.ArmorGlovesSlot, eq.ArmorLegsSlot,
                    eq.ArmorFootgearSlot, eq.CloakSlot, eq.BagSlot, eq.GrimoireSlot,
                })
                    Add(s.SlotId, 1);
            }

            var arr = new JArray();
            foreach (var kv in totals.Values)
            {
                Catalog.Entry e = catalog.ByGuid(kv.guid);
                if (e == null || !e.Code.StartsWith("Item_", StringComparison.Ordinal)) continue; // ability or visual slot ids
                arr.Add(new JObject { ["code"] = e.Code, ["name"] = e.Name, ["amount"] = kv.amount });
            }
            return arr;
        }

        /// <summary>Adds the items to the player's inventory; fails (and adds nothing it reports) when it is full.</summary>
        public static int Give(Players.Info p, Catalog.Entry item, int amount)
        {
            Entity ch = p.Character;
            if (ch == Entity.Null || !Ecs.EM.Exists(ch)) throw new InvalidOperationException("player has no character in the world");
            ServerGameManager sgm = Ecs.System<ServerScriptMapper>().GetServerGameManager();
            AddItemResponse r = sgm.TryAddInventoryItem(ch, item.Guid, amount);
            if (r.Result != AddItemResult.Success_Complete && r.Result != AddItemResult.Success_Equipped)
            {
                if (r.Result == AddItemResult.Success_Partial)
                    throw new InvalidOperationException("inventory full: added " + (amount - r.RemainingAmount) + " of " + amount + " " + item.Name);
                throw new InvalidOperationException("could not add " + item.Name + ": " + r.Result);
            }
            return amount;
        }
    }
}
