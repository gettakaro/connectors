// Takaro connector for Left 4 Dead 2 dedicated servers (SourceMod plugin). The game-neutral part is
// takaro_source_core.inc (shared with Counter-Strike: Source); this file is the Left 4 Dead 2 adapter.
// SourceMod core and SDKTools only: no gamedata signatures, so Valve updates do not break it.

#pragma semicolon 1
#pragma newdecls required

#define PLUGIN_VERSION "0.1.0" // x-release-please-version
#define TAKARO_GAME_ID "l4d2"
#define TAKARO_GAME_NAME "Left 4 Dead 2"

#include "takaro_source_core.inc"
#include "takaro_l4d2_catalog.inc"

public Plugin myinfo = {
  name = "Takaro Left 4 Dead 2 Connector",
  author = "Takaro",
  description = "Connects Left 4 Dead 2 SourceMod servers to Takaro over the Generic Connector WebSocket",
  version = PLUGIN_VERSION,
  url = "https://github.com/gettakaro/connectors"
};

#define L4D2_TEAM_SURVIVORS 2
#define L4D2_TEAM_INFECTED 3
#define L4D2_GIVE_MAX 10

void Adapter_OnPluginStart()
{
  HookEvent("infected_death", Event_InfectedDeath, EventHookMode_Post);
  HookEvent("witch_killed", Event_WitchKilled, EventHookMode_Post);
}

void Adapter_OnMapStart()
{
}

// Common and uncommon infected: infected_death { attacker (userid), infected_id (entity) }.
void Event_InfectedDeath(Event event, const char[] name, bool dontBroadcast)
{
  int attacker = GetClientOfUserId(event.GetInt("attacker"));
  if (!IsTakaroClient(attacker) || IsFakeClient(attacker)) {
    return;
  }

  char entity[64];
  int infected = event.GetInt("infected_id");
  char model[PLATFORM_MAX_PATH];
  if (infected > MaxClients && IsValidEntity(infected)) {
    GetEntPropString(infected, Prop_Data, "m_ModelName", model, sizeof(model));
  }
  L4d2CommonInfectedName(model, entity, sizeof(entity));

  char weaponCode[64];
  char weapon[64];
  ActiveWeaponCode(attacker, weaponCode, sizeof(weaponCode));
  if (event.GetBool("blast")) {
    strcopy(weapon, sizeof(weapon), "Explosion");
  } else if (event.GetBool("minigun")) {
    strcopy(weapon, sizeof(weapon), "Mounted Machine Gun");
  } else if (!L4d2ItemName(weaponCode, weapon, sizeof(weapon))) {
    strcopy(weapon, sizeof(weapon), "Unknown weapon");
  }

  char detail[32];
  Format(detail, sizeof(detail), "entity %d%s", infected, event.GetBool("headshot") ? ", headshot" : "");
  EmitEntityKilled(attacker, entity, weapon, weaponCode, detail);
}

// witch_killed { userid (killer), witchid, oneshot }.
void Event_WitchKilled(Event event, const char[] name, bool dontBroadcast)
{
  int attacker = GetClientOfUserId(event.GetInt("userid"));
  if (!IsTakaroClient(attacker) || IsFakeClient(attacker)) {
    return;
  }

  char weaponCode[64];
  char weapon[64];
  ActiveWeaponCode(attacker, weaponCode, sizeof(weaponCode));
  if (!L4d2ItemName(weaponCode, weapon, sizeof(weapon))) {
    strcopy(weapon, sizeof(weapon), "Unknown weapon");
  }
  char detail[32];
  Format(detail, sizeof(detail), "entity %d%s", event.GetInt("witchid"), event.GetBool("oneshot") ? ", one shot" : "");
  EmitEntityKilled(attacker, "Witch", weapon, weaponCode, detail);
}

// Special infected bots (and the Tank) by class; a survivor bot is a teammate, not a kill.
void Adapter_BotEntityName(int bot, char[] name, int maxlen)
{
  name[0] = '\0';
  if (GetClientTeam(bot) != L4D2_TEAM_INFECTED || !HasEntProp(bot, Prop_Send, "m_zombieClass")) {
    return;
  }
  L4d2ZombieClassName(GetEntProp(bot, Prop_Send, "m_zombieClass"), name, maxlen);
}

void Adapter_KillWeaponName(int attacker, const char[] weaponCode, char[] name, int maxlen)
{
  // Melee kills report "melee"; the swung weapon says which one.
  if (StrEqual(weaponCode, "melee", false)) {
    char held[64];
    ActiveWeaponCode(attacker, held, sizeof(held));
    if (L4d2ItemName(held, name, maxlen)) {
      return;
    }
  }
  if (!L4d2KillIconName(weaponCode, name, maxlen)) {
    strcopy(name, maxlen, weaponCode[0] != '\0' ? weaponCode : "Unknown weapon");
  }
}

// Item code of the weapon a client holds: the classname without weapon_, or the melee script name.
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
  if (StrEqual(classname, "weapon_melee") && HasEntProp(weapon, Prop_Data, "m_strMapSetScriptName")) {
    GetEntPropString(weapon, Prop_Data, "m_strMapSetScriptName", code, maxlen);
    return;
  }
  if (StrContains(classname, "weapon_") == 0) {
    strcopy(code, maxlen, classname[7]);
  } else {
    strcopy(code, maxlen, classname);
  }
}

void Adapter_ListItems(JSONArray items)
{
  static const char kinds[][] = { "Weapon", "Melee weapon", "Carried item", "Effect" };
  for (int i = 0; i < L4D2_ITEM_COUNT; i++) {
    PushItemDTO(items, g_L4d2ItemCodes[i], g_L4d2ItemNames[i], kinds[g_L4d2ItemKinds[i]], "", 1);
  }
}

void Adapter_ListEntities(JSONArray entities)
{
  for (int i = 0; i < L4D2_ENTITY_COUNT; i++) {
    PushEntityDTO(entities, g_L4d2EntityCodes[i], g_L4d2EntityNames[i], "hostile");
  }
}

// Survivor slots: 0 primary, 1 secondary (pistols or melee), 2 throwable, 3 medkit/defib/upgrade pack,
// 4 pills/adrenaline, 5 carried prop.
void Adapter_GetInventory(int client, JSONArray inventory)
{
  if (GetClientTeam(client) != L4D2_TEAM_SURVIVORS) {
    return;
  }
  for (int slot = 0; slot <= 5; slot++) {
    int weapon = GetPlayerWeaponSlot(client, slot);
    if (weapon <= MaxClients || !IsValidEntity(weapon)) {
      continue;
    }
    char code[64];
    WeaponCode(weapon, code, sizeof(code));
    char name[64];
    if (!L4d2ItemName(code, name, sizeof(name))) {
      strcopy(name, sizeof(name), code);
    }
    // Dual pistols are one weapon_pistol entity with m_isDualWielding.
    int amount = 1;
    if (StrEqual(code, "pistol") && HasEntProp(weapon, Prop_Send, "m_isDualWielding") && GetEntProp(weapon, Prop_Send, "m_isDualWielding")) {
      amount = 2;
    }
    char quality[16];
    Format(quality, sizeof(quality), "slot_%d", slot);
    PushItemDTO(inventory, code, name, "Carried by the survivor", quality, amount);
  }
}

// The game's own give command (a cheat command, so the flag is lifted for this one call). A survivor
// has one item per slot: amount > 1 gives the item again, and the game drops the one already held
// at the survivor's feet. Effects (health, ammo, laser sight, special ammo) apply once.
bool Adapter_GiveItem(int client, const char[] code, int amount, char[] error, int maxlen)
{
  int index = L4d2ItemIndex(code);
  if (index < 0) {
    Format(error, maxlen, "unknown item '%s'; listItems has the codes", code);
    return false;
  }
  if (GetClientTeam(client) != L4D2_TEAM_SURVIVORS) {
    strcopy(error, maxlen, "Only survivors can be given items");
    return false;
  }
  if (amount > L4D2_GIVE_MAX) {
    Format(error, maxlen, "At most %d of an item at a time", L4D2_GIVE_MAX);
    return false;
  }

  int kind = g_L4d2ItemKinds[index];
  if (kind == L4D2_KIND_EFFECT) {
    char command[64];
    strcopy(command, sizeof(command), g_L4d2EffectCommands[index - (L4D2_ITEM_COUNT - sizeof(g_L4d2EffectCommands))]);
    RunCheatCommand(client, command);
    return true;
  }

  char command[80];
  Format(command, sizeof(command), "give %s", g_L4d2ItemCodes[index]);
  for (int i = 0; i < amount; i++) {
    RunCheatCommand(client, command);
  }

  // Read back: the survivor must now hold it.
  if (!HoldsItem(client, g_L4d2ItemCodes[index])) {
    Format(error, maxlen, "The game did not give %s (a melee weapon needs a map that has it)", g_L4d2ItemNames[index]);
    return false;
  }
  return true;
}

bool HoldsItem(int client, const char[] code)
{
  for (int slot = 0; slot <= 5; slot++) {
    int weapon = GetPlayerWeaponSlot(client, slot);
    if (weapon <= MaxClients || !IsValidEntity(weapon)) {
      continue;
    }
    char held[64];
    WeaponCode(weapon, held, sizeof(held));
    if (StrEqual(held, code, false)) {
      return true;
    }
  }
  return false;
}

// "give <x>" and "upgrade_add <x>" are cheat commands; lift the flag for this call only.
void RunCheatCommand(int client, const char[] commandLine)
{
  char command[32];
  int space = SplitString(commandLine, " ", command, sizeof(command));
  if (space == -1) {
    strcopy(command, sizeof(command), commandLine);
  }
  int flags = GetCommandFlags(command);
  SetCommandFlags(command, flags & ~FCVAR_CHEAT);
  FakeClientCommand(client, "%s", commandLine);
  SetCommandFlags(command, flags);
}

// Places from the running map's own entities: where survivors start, the saferoom doors, the end
// saferoom (level change trigger) and the finale.
void Adapter_ListLocations(JSONArray locations, const char[] map)
{
  char code[192];
  float origin[3];

  int start = FindEntityByClassname(-1, "info_player_start");
  if (start != -1) {
    GetEntPropVector(start, Prop_Data, "m_vecAbsOrigin", origin);
    Format(code, sizeof(code), "%s:start", map);
    StringToLower(code);
    PushLocationDTO(locations, code, "Survivor start", map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 256);
  }

  int door = -1;
  int index = 0;
  while ((door = FindEntityByClassname(door, "prop_door_rotating_checkpoint")) != -1) {
    index++;
    GetEntPropVector(door, Prop_Data, "m_vecAbsOrigin", origin);
    Format(code, sizeof(code), "%s:saferoom_door_%d", map, index);
    StringToLower(code);
    char name[64];
    Format(name, sizeof(name), "Saferoom door %d", index);
    PushLocationDTO(locations, code, name, map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 128);
  }

  int change = FindEntityByClassname(-1, "info_changelevel");
  if (change != -1 && BrushCenter(change, origin)) {
    Format(code, sizeof(code), "%s:end_saferoom", map);
    StringToLower(code);
    PushLocationDTO(locations, code, "End saferoom", map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 256);
  }

  int finale = FindEntityByClassname(-1, "trigger_finale");
  if (finale != -1) {
    GetEntPropVector(finale, Prop_Data, "m_vecAbsOrigin", origin);
    Format(code, sizeof(code), "%s:finale", map);
    StringToLower(code);
    PushLocationDTO(locations, code, "Finale", map, RoundToFloor(origin[0]), RoundToFloor(origin[1]), RoundToFloor(origin[2]), 256);
  }
}

// Centre of a brush entity: its origin plus the middle of its collision box.
bool BrushCenter(int entity, float center[3])
{
  if (!HasEntProp(entity, Prop_Send, "m_vecMins") || !HasEntProp(entity, Prop_Send, "m_vecMaxs")) {
    return false;
  }
  float origin[3], mins[3], maxs[3];
  GetEntPropVector(entity, Prop_Data, "m_vecAbsOrigin", origin);
  GetEntPropVector(entity, Prop_Send, "m_vecMins", mins);
  GetEntPropVector(entity, Prop_Send, "m_vecMaxs", maxs);
  for (int i = 0; i < 3; i++) {
    center[i] = origin[i] + (mins[i] + maxs[i]) / 2.0;
  }
  return true;
}
