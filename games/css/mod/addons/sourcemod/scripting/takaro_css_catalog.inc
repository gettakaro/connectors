// Counter-Strike: Source catalogue: the items giveItem accepts (codes are the classnames without the
// weapon_/item_ prefix, plus "money") and the entities entity-killed reports, each with the name
// players see. Kept free of JSON and game state so games/css/tests/takaro_css_catalog_test.sp can test
// it directly.

#if defined _takaro_css_catalog_included
  #endinput
#endif
#define _takaro_css_catalog_included

#define CSS_KIND_WEAPON 0  // weapon_<code>
#define CSS_KIND_GEAR 1    // item_<code> (armor, defuse kit, night vision)
#define CSS_KIND_MONEY 2   // the player's cash (m_iAccount)

#define CSS_ITEM_COUNT 33

stock const char g_CssItemCodes[CSS_ITEM_COUNT][] = {
  "glock", "usp", "p228", "deagle", "elite", "fiveseven",
  "m3", "xm1014",
  "mac10", "tmp", "mp5navy", "ump45", "p90",
  "galil", "famas", "ak47", "m4a1", "sg552", "aug",
  "scout", "sg550", "awp", "g3sg1", "m249",
  "knife", "hegrenade", "flashbang", "smokegrenade", "c4",
  "kevlar", "assaultsuit", "defuser",
  "money"
};

stock const char g_CssItemNames[CSS_ITEM_COUNT][] = {
  "Glock-18", "USP Tactical", "P228", "Desert Eagle", "Dual Elites", "Five-SeveN",
  "M3 Super 90", "XM1014",
  "MAC-10", "TMP", "MP5 Navy", "UMP45", "P90",
  "Galil", "FAMAS", "AK-47", "M4A1", "SG 552", "AUG",
  "Scout", "SG 550", "AWP", "G3SG1", "M249",
  "Knife", "HE Grenade", "Flashbang", "Smoke Grenade", "C4 Explosive",
  "Kevlar Vest", "Kevlar + Helmet", "Defuse Kit",
  "Money"
};

stock const int g_CssItemKinds[CSS_ITEM_COUNT] = {
  0, 0, 0, 0, 0, 0,
  0, 0,
  0, 0, 0, 0, 0,
  0, 0, 0, 0, 0, 0,
  0, 0, 0, 0, 0,
  0, 0, 0, 0, 0,
  1, 1, 1,
  2
};

// Index of an item code (case-insensitive; a weapon_ or item_ prefix is accepted), -1 when unknown.
stock int CssItemIndex(const char[] code)
{
  int start = 0;
  if (StrContains(code, "weapon_", false) == 0) {
    start = 7;
  } else if (StrContains(code, "item_", false) == 0) {
    start = 5;
  }
  for (int i = 0; i < CSS_ITEM_COUNT; i++) {
    if (StrEqual(code[start], g_CssItemCodes[i], false)) {
      return i;
    }
  }
  return -1;
}

stock bool CssItemName(const char[] code, char[] name, int maxlen)
{
  int index = CssItemIndex(code);
  if (index < 0) {
    return false;
  }
  strcopy(name, maxlen, g_CssItemNames[index]);
  return true;
}

// CS:S has no creatures: the entities a player can kill are bots (AI-controlled players, when bots are
// not reported as players) and hostages.
#define CSS_ENTITY_COUNT 3

stock const char g_CssEntityCodes[CSS_ENTITY_COUNT][] = { "bot_t", "bot_ct", "hostage" };
stock const char g_CssEntityNames[CSS_ENTITY_COUNT][] = { "Terrorist Bot", "Counter-Terrorist Bot", "Hostage" };
stock const char g_CssEntityTypes[CSS_ENTITY_COUNT][] = { "hostile", "hostile", "friendly" };

// The player_death "weapon" string -> display name. Most are item codes; a few are not.
stock bool CssKillIconName(const char[] icon, char[] name, int maxlen)
{
  static const char icons[][] = { "world", "worldspawn", "player", "env_explosion", "trigger_hurt", "prop_physics", "point_hurt" };
  static const char names[][] = { "World", "World", "Player", "Explosion", "Damage Area", "Physics Object", "Damage Area" };
  for (int i = 0; i < sizeof(icons); i++) {
    if (StrEqual(icon, icons[i], false)) {
      strcopy(name, maxlen, names[i]);
      return true;
    }
  }
  return CssItemName(icon, name, maxlen);
}
