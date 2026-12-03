using Newtonsoft.Json.Linq;

namespace TakaroVRising.Game
{
    // Tier 3 placeholders: replaced by real implementations before these actions are declared live.
    public sealed class Catalog
    {
        public JToken Items() { throw new UnsupportedException("listItems is not implemented yet"); }
        public JToken Entities() { throw new UnsupportedException("listEntities is not implemented yet"); }
        public object ResolveItem(string item) { throw new UnsupportedException("giveItem is not implemented yet"); }
    }

    public static class Inventory
    {
        public static JToken Read(string id, Catalog c) { throw new UnsupportedException("getPlayerInventory is not implemented yet"); }
        public static void Give(Players.Info p, object item, int amount) { throw new UnsupportedException("giveItem is not implemented yet"); }
    }

    public static class Progression
    {
        public static JToken Read(string id) { throw new UnsupportedException("getPlayerProgression is not implemented yet"); }
    }
}
