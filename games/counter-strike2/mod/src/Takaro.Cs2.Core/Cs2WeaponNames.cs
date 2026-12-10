namespace Takaro.Cs2.Core;

/// <summary>
/// Display names for CS2 weapon entity names, so inventories and kill events show what players see
/// in game instead of entity names such as weapon_knife.
/// </summary>
public static class Cs2WeaponNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weapon_ak47"] = "AK-47", ["weapon_m4a1"] = "M4A4", ["weapon_m4a1_silencer"] = "M4A1-S",
        ["weapon_awp"] = "AWP", ["weapon_famas"] = "FAMAS", ["weapon_galilar"] = "Galil AR",
        ["weapon_aug"] = "AUG", ["weapon_sg556"] = "SG 553", ["weapon_ssg08"] = "SSG 08",
        ["weapon_scar20"] = "SCAR-20", ["weapon_g3sg1"] = "G3SG1",
        ["weapon_mac10"] = "MAC-10", ["weapon_mp9"] = "MP9", ["weapon_mp7"] = "MP7", ["weapon_mp5sd"] = "MP5-SD",
        ["weapon_ump45"] = "UMP-45", ["weapon_p90"] = "P90", ["weapon_bizon"] = "PP-Bizon",
        ["weapon_nova"] = "Nova", ["weapon_xm1014"] = "XM1014", ["weapon_sawedoff"] = "Sawed-Off", ["weapon_mag7"] = "MAG-7",
        ["weapon_m249"] = "M249", ["weapon_negev"] = "Negev",
        ["weapon_glock"] = "Glock-18", ["weapon_hkp2000"] = "P2000", ["weapon_usp_silencer"] = "USP-S",
        ["weapon_p250"] = "P250", ["weapon_elite"] = "Dual Berettas", ["weapon_fiveseven"] = "Five-SeveN",
        ["weapon_tec9"] = "Tec-9", ["weapon_cz75a"] = "CZ75-Auto", ["weapon_deagle"] = "Desert Eagle",
        ["weapon_revolver"] = "R8 Revolver",
        ["weapon_hegrenade"] = "High Explosive Grenade", ["weapon_flashbang"] = "Flashbang",
        ["weapon_smokegrenade"] = "Smoke Grenade", ["weapon_molotov"] = "Molotov",
        ["weapon_incgrenade"] = "Incendiary Grenade", ["weapon_decoy"] = "Decoy Grenade",
        ["weapon_taser"] = "Zeus x27", ["weapon_c4"] = "C4 Explosive", ["weapon_healthshot"] = "Medi-Shot",
    };

    /// <summary>The in-game name for a weapon entity name; unknown names are tidied, never left raw.</summary>
    public static string Display(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return code;
        if (Names.TryGetValue(code, out var name)) return name;
        var bare = code.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase) ? code[7..] : code;
        // Every knife model (weapon_knife, weapon_knife_t, weapon_knife_karambit, weapon_bayonet, ...) is "Knife" in the HUD.
        if (bare.StartsWith("knife", StringComparison.OrdinalIgnoreCase) || bare.Equals("bayonet", StringComparison.OrdinalIgnoreCase))
            return "Knife";
        if (Names.TryGetValue($"weapon_{bare}", out name)) return name;
        return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(bare.Replace('_', ' '));
    }
}
