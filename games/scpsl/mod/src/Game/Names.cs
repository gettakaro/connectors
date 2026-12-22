using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TakaroScpsl.Game
{
    /// <summary>Human names for rooms (the game only has enum names for them).</summary>
    public static class Names
    {
        static readonly Dictionary<string, string> Rooms = new Dictionary<string, string>
        {
            { "LczClassDSpawn", "Class-D Cells" }, { "LczComputerRoom", "PC-15 Computer Room" }, { "LczCheckpointA", "Light Containment Checkpoint A" },
            { "LczCheckpointB", "Light Containment Checkpoint B" }, { "LczToilets", "Light Containment Toilets" }, { "LczArmory", "Light Containment Armory" },
            { "Lcz173", "SCP-173 Containment" }, { "LczGlassroom", "GR-18 Glass Room" }, { "Lcz330", "SCP-330 Room" }, { "Lcz914", "SCP-914 Room" },
            { "LczGreenhouse", "Greenhouse" }, { "LczAirlock", "Airlock" }, { "HczCheckpointToEntranceZone", "Entrance Zone Checkpoint" },
            { "HczCheckpointA", "Heavy Containment Checkpoint A" }, { "HczCheckpointB", "Heavy Containment Checkpoint B" }, { "HczWarhead", "Alpha Warhead Room" },
            { "Hcz049", "SCP-049 Containment" }, { "Hcz079", "SCP-079 Containment" }, { "Hcz096", "SCP-096 Containment" }, { "Hcz106", "SCP-106 Containment" },
            { "Hcz939", "SCP-939 Containment" }, { "HczMicroHID", "Micro-HID Room" }, { "HczArmory", "Heavy Containment Armory" }, { "HczServers", "Server Room" },
            { "HczTesla", "Tesla Gate" }, { "HczTestroom", "Test Room" }, { "Hcz127", "SCP-127 Containment" }, { "EzCollapsedTunnel", "Collapsed Tunnel" },
            { "EzGateA", "Gate A" }, { "EzGateB", "Gate B" }, { "EzRedroom", "Red Room" }, { "EzEvacShelter", "Evacuation Shelter" }, { "EzIntercom", "Intercom" },
            { "EzOfficeStoried", "Two-Storey Office" }, { "EzOfficeLarge", "Large Office" }, { "EzOfficeSmall", "Small Office" },
            { "HczAcroamaticAbatement", "Acroamatic Abatement" }, { "HczRampTunnel", "Ramp Tunnel" }, { "HczWaysideIncinerator", "Wayside Incinerator" },
            { "Outside", "Surface" }, { "Pocket", "Pocket Dimension" },
        };

        // Items the game has no English name for.
        static readonly Dictionary<string, string> Items = new Dictionary<string, string>
        {
            { "Ammo12gauge", "12 Gauge Ammo" }, { "Ammo44cal", ".44 Cal Ammo" }, { "Ammo556x45", "5.56x45mm Ammo" },
            { "Ammo762x39", "7.62x39mm Ammo" }, { "Ammo9x19", "9x19mm Ammo" },
            { "KeycardCustomManagement", "Custom Management Keycard" }, { "KeycardCustomMetalCase", "Custom Metal Case Keycard" },
            { "KeycardCustomSite02", "Custom Site-02 Keycard" }, { "KeycardCustomTaskForce", "Custom Task Force Keycard" },
        };

        public static string Item(string enumName)
        {
            return Items.TryGetValue(enumName, out string n) ? n : Words(enumName);
        }

        public static string Room(string enumName)
        {
            return Rooms.TryGetValue(enumName, out string n) ? n : Words(enumName);
        }

        /// <summary>"KeycardJanitor" -> "Keycard Janitor", the fallback when the game has no translation.</summary>
        /// <summary>A console line without the game's rich text tags.</summary>
        public static string Untagged(string s)
        {
            return Regex.Replace(s ?? "", "</?(color|b|i|size|noparse|u|s|mark|align|indent|link)(=[^>]*)?>", "", RegexOptions.IgnoreCase);
        }

        public static string Words(string s) { return Regex.Replace(s ?? "", "(?<=[a-z])(?=[A-Z0-9])", " "); }
    }
}
