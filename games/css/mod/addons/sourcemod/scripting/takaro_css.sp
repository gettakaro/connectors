// Takaro connector for Counter-Strike: Source dedicated servers (SourceMod plugin). The game-neutral
// part is takaro_source_core.inc (shared with Left 4 Dead 2); this file is the Counter-Strike: Source
// adapter. SourceMod core and SDKTools only: no gamedata signatures and no cstrike extension natives,
// so Valve updates do not break it.

#pragma semicolon 1
#pragma newdecls required

#define PLUGIN_VERSION "0.1.0" // x-release-please-version
#define TAKARO_GAME_ID "css"
#define TAKARO_GAME_NAME "Counter-Strike: Source"

#include "takaro_source_core.inc"
#include "takaro_css_catalog.inc"

public Plugin myinfo = {
  name = "Takaro Counter-Strike: Source Connector",
  author = "Takaro",
  description = "Connects Counter-Strike: Source SourceMod servers to Takaro over the Generic Connector WebSocket",
  version = PLUGIN_VERSION,
  url = "https://github.com/gettakaro/connectors"
};

#define CSS_TEAM_T 2
#define CSS_TEAM_CT 3
#define CSS_MAX_MONEY 16000
#define CSS_GIVE_MAX 10

void Adapter_OnPluginStart()
{
  HookEvent("hostage_killed", Event_HostageKilled, EventHookMode_Post);
}

void Adapter_OnMapStart()
{
}

// hostage_killed { userid (killer), hostage (entity index) }.
void Event_HostageKilled(Event event, const char[] name, bool dontBroadcast)
{
  int attacker = GetClientOfUserId(event.GetInt("userid"));
  if (!IsTakaroClient(attacker) || IsFakeClient(attacker)) {
    return;
  }
  char weaponCode[64];
  char weapon[64];
  ActiveWeaponCode(attacker, weaponCode, sizeof(weaponCode));
  if (!CssItemName(weaponCode, weapon, sizeof(weapon))) {
    strcopy(weapon, sizeof(weapon), "Unknown weapon");
  }
  char detail[32];
  Format(detail, sizeof(detail), "entity %d", event.GetInt("hostage"));
  EmitEntityKilled(attacker, "Hostage", weapon, weaponCode, detail);
}

void Adapter_BotEntityName(int bot, char[] name, int maxlen)
{
  int team = GetClientTeam(bot);
  if (team == CSS_TEAM_T) {
    strcopy(name, maxlen, g_CssEntityNames[0]);
  } else if (team == CSS_TEAM_CT) {
    strcopy(name, maxlen, g_CssEntityNames[1]);
  } else {
    name[0] = '\0';
  }
}

// CS:S names the weapon in the kill itself (grenades included), so the attacker is not needed.
void Adapter_KillWeaponName(int attacker, const char[] weaponCode, char[] name, int maxlen)
{
  #pragma unused attacker
  if (!CssKillIconName(weaponCode, name, maxlen)) {
    strcopy(name, maxlen, weaponCode[0] != '\0' ? weaponCode : "Unknown weapon");
  }
}

void ActiveWeaponCode(int client, char[] code, int maxlen)
{
  code[0] = '\0';
  if (!IsPlayerAlive(client)) {
    return;
  }
  int weapon = GetEntPropEnt(client, Prop_Send, "m_hActiveWeapon");
  if (weapon > MaxClients && IsValidEntity(weapon)) {
    WeaponCode(weapon, code, maxlen);
  }
}

void WeaponCode(int weapon, char[] code, int maxlen)
{
  char classname[64];
  GetEntityClassname(weapon, classname, sizeof(classname));
  if (StrContains(classname, "weapon_") == 0) {
    strcopy(code, maxlen, classname[7]);
  } else {
    strcopy(code, maxlen, classname);
  }
}

void Adapter_ListItems(JSONArray items)
{
  static const char kinds[][] = { "Weapon", "Equipment", "Cash in dollars" };
  for (int i = 0; i < CSS_ITEM_COUNT; i++) {
    PushItemDTO(items, g_CssItemCodes[i], g_CssItemNames[i], kinds[g_CssItemKinds[i]], "", 1);
  }
}

void Adapter_ListEntities(JSONArray entities)
{
  for (int i = 0; i < CSS_ENTITY_COUNT; i++) {
    PushEntityDTO(entities, g_CssEntityCodes[i], g_CssEntityNames[i], g_CssEntityTypes[i]);
  }
}

// Every weapon the player owns (grenades with their count), armor, defuse kit and cash.
void Adapter_GetInventory(int client, JSONArray inventory)
{
  int size = GetEntPropArraySize(client, Prop_Send, "m_hMyWeapons");
  for (int i = 0; i < size; i++) {
    int weapon = GetEntPropEnt(client, Prop_Send, "m_hMyWeapons", i);
    if (weapon <= MaxClients || !IsValidEntity(weapon)) {
      continue;
    }
    char code[64];
    WeaponCode(weapon, code, sizeof(code));
    char name[64];
    if (!CssItemName(code, name, sizeof(name))) {
      strcopy(name, sizeof(name), code);
    }
    int amount = 1;
    if (StrEqual(code, "hegrenade") || StrEqual(code, "flashbang") || StrEqual(code, "smokegrenade")) {
      int ammoType = GetEntProp(weapon, Prop_Send, "m_iPrimaryAmmoType");
      if (ammoType >= 0) {
        int count = GetEntProp(client, Prop_Send, "m_iAmmo", _, ammoType);
        amount = count > 0 ? count : 1;
      }
    }
    PushItemDTO(inventory, code, name, "Weapon", "", amount);
  }

  if (GetEntProp(client, Prop_Send, "m_ArmorValue") > 0) {
    bool helmet = GetEntProp(client, Prop_Send, "m_bHasHelmet") != 0;
    PushItemDTO(inventory, helmet ? "assaultsuit" : "kevlar", helmet ? "Kevlar + Helmet" : "Kevlar Vest", "Equipment", "", 1);
  }
  if (GetEntProp(client, Prop_Send, "m_bHasDefuser") != 0) {
    PushItemDTO(inventory, "defuser", "Defuse Kit", "Equipment", "", 1);
  }
  PushItemDTO(inventory, "money", "Money", "Cash in dollars", "", GetEntProp(client, Prop_Send, "m_iAccount"));
}

// Weapons are created with the game's own GivePlayerItem: a free slot takes it, otherwise it lands
// at the player's feet (CS:S lets a player hold one weapon per slot). Armor, defuse kit and money are
// set on the player and read back.
bool Adapter_GiveItem(int client, const char[] code, int amount, char[] error, int maxlen)
{
  int index = CssItemIndex(code);
  if (index < 0) {
    Format(error, maxlen, "unknown item '%s'; listItems has the codes", code);
    return false;
  }
  int team = GetClientTeam(client);
  if (team != CSS_TEAM_T && team != CSS_TEAM_CT) {
    strcopy(error, maxlen, "Only players on a team can be given items");
    return false;
  }

  int kind = g_CssItemKinds[index];
  if (kind == CSS_KIND_MONEY) {
    int before = GetEntProp(client, Prop_Send, "m_iAccount");
    if (before >= CSS_MAX_MONEY) {
      Format(error, maxlen, "The player already has the maximum of $%d", CSS_MAX_MONEY);
      return false;
    }
    int after = before + amount;
    if (after > CSS_MAX_MONEY || after < before) {
      after = CSS_MAX_MONEY;
    }
    SetEntProp(client, Prop_Send, "m_iAccount", after);
    if (GetEntProp(client, Prop_Send, "m_iAccount") != after) {
      strcopy(error, maxlen, "The game did not take the new cash value");
      return false;
    }
    return true;
  }

  if (kind == CSS_KIND_GEAR) {
    if (StrEqual(g_CssItemCodes[index], "defuser")) {
      if (team != CSS_TEAM_CT) {
        strcopy(error, maxlen, "Only Counter-Terrorists can carry a Defuse Kit");
        return false;
      }
      SetEntProp(client, Prop_Send, "m_bHasDefuser", 1);
      return GetEntProp(client, Prop_Send, "m_bHasDefuser") != 0 || FailWith(error, maxlen, "The game did not take the Defuse Kit");
    }
    SetEntProp(client, Prop_Send, "m_ArmorValue", 100);
    if (StrEqual(g_CssItemCodes[index], "assaultsuit")) {
      SetEntProp(client, Prop_Send, "m_bHasHelmet", 1);
    }
    return GetEntProp(client, Prop_Send, "m_ArmorValue") == 100 || FailWith(error, maxlen, "The game did not take the armor");
  }

  if (amount > CSS_GIVE_MAX) {
    Format(error, maxlen, "At most %d of a weapon at a time", CSS_GIVE_MAX);
    return false;
  }
  char classname[64];
  Format(classname, sizeof(classname), "weapon_%s", g_CssItemCodes[index]);
  for (int i = 0; i < amount; i++) {
    if (GivePlayerItem(client, classname) == -1) {
      Format(error, maxlen, "The game did not create %s", g_CssItemNames[index]);
      return false;
    }
  }
  return true;
}

bool FailWith(char[] error, int maxlen, const char[] message)
{
  strcopy(error, maxlen, message);
  return false;
}

// Places from the running map: team spawns, bombsites and hostages.
void Adapter_ListLocations(JSONArray locations, const char[] map)
{
  char code[192];
  float origin[3];

  static const char spawnClasses[][] = { "info_player_terrorist", "info_player_counterterrorist" };
  static const char spawnCodes[][] = { "t_spawn", "ct_spawn" };
  static const char spawnNames[][] = { "Terrorist spawn", "Counter-Terrorist spawn" };
  for (int i = 0; i < sizeof(spawnClasses); i++) {
    int spawn = FindEntityByClassname(-1, spawnClasses[i]);
    if (spawn == -1) {
      continue;
    }
    GetEntPropVector(spawn, Prop_Data, "m_vecAbsOrigin", origin);
    Format(code, sizeof(code), "%s:%s", map, spawnCodes[i]);
    StringToLower(code);
    PushLocationDTO(locations, code, spawnNames[i], map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 256);
  }

  // The player resource knows the bombsite centres by letter.
  int resource = FindEntityByClassname(-1, "cs_player_manager");
  if (resource != -1) {
    static const char siteProps[][] = { "m_bombsiteCenterA", "m_bombsiteCenterB" };
    static const char siteCodes[][] = { "bombsite_a", "bombsite_b" };
    static const char siteNames[][] = { "Bombsite A", "Bombsite B" };
    for (int i = 0; i < sizeof(siteProps); i++) {
      if (!HasEntProp(resource, Prop_Send, siteProps[i])) {
        continue;
      }
      GetEntPropVector(resource, Prop_Send, siteProps[i], origin);
      if (origin[0] == 0.0 && origin[1] == 0.0 && origin[2] == 0.0) {
        continue;
      }
      Format(code, sizeof(code), "%s:%s", map, siteCodes[i]);
      StringToLower(code);
      PushLocationDTO(locations, code, siteNames[i], map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 256);
    }
  }

  int hostage = -1;
  int index = 0;
  while ((hostage = FindEntityByClassname(hostage, "hostage_entity")) != -1) {
    index++;
    GetEntPropVector(hostage, Prop_Data, "m_vecAbsOrigin", origin);
    Format(code, sizeof(code), "%s:hostage_%d", map, index);
    StringToLower(code);
    char name[32];
    Format(name, sizeof(name), "Hostage %d", index);
    PushLocationDTO(locations, code, name, map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 128);
  }
}
