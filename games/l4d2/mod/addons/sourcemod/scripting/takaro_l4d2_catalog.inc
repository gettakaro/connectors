// Left 4 Dead 2 catalogue: the items giveItem accepts (codes are the game's own `give` names) and the
// entities entity-killed reports, each with the name players see. Kept free of JSON and game state so
// games/l4d2/tests/takaro_l4d2_catalog_test.sp can test it directly.

#if defined _takaro_l4d2_catalog_included
  #endinput
#endif
#define _takaro_l4d2_catalog_included

// Item kinds: how giveItem creates the item and reads it back.
#define L4D2_KIND_WEAPON 0   // weapon_<code> in a weapon slot
#define L4D2_KIND_MELEE 1    // weapon_melee whose m_strMapSetScriptName is <code>
#define L4D2_KIND_CARRY 2    // carried prop (gas can, propane tank, ...), held as weapon_<code>
#define L4D2_KIND_EFFECT 3   // not an object: health, ammo, laser sight

#define L4D2_ITEM_COUNT 53

stock const char g_L4d2ItemCodes[L4D2_ITEM_COUNT][] = {
  // pistols, SMGs, shotguns, rifles, snipers, special
  "pistol", "pistol_magnum", "smg", "smg_silenced", "smg_mp5",
  "pumpshotgun", "shotgun_chrome", "autoshotgun", "shotgun_spas",
  "rifle", "rifle_ak47", "rifle_desert", "rifle_sg552", "rifle_m60",
  "hunting_rifle", "sniper_military", "sniper_awp", "sniper_scout",
  "grenade_launcher", "chainsaw",
  // melee
  "baseball_bat", "cricket_bat", "crowbar", "electric_guitar", "fireaxe", "frying_pan",
  "golfclub", "katana", "knife", "machete", "tonfa", "pitchfork", "shovel",
  // throwables
  "molotov", "pipe_bomb", "vomitjar",
  // health and upgrades
  "first_aid_kit", "defibrillator", "pain_pills", "adrenaline",
  "upgradepack_incendiary", "upgradepack_explosive",
  // carried props
  "gascan", "propanetank", "oxygentank", "fireworkcrate", "gnome", "cola_bottles",
  // effects
  "health", "ammo", "laser_sight", "incendiary_ammo", "explosive_ammo"
};

stock const char g_L4d2ItemNames[L4D2_ITEM_COUNT][] = {
  "Pistol", "Magnum Pistol", "Submachine Gun", "Silenced Submachine Gun", "MP5",
  "Pump Shotgun", "Chrome Shotgun", "Tactical Shotgun", "Combat Shotgun",
  "M16 Assault Rifle", "AK-47", "Combat Rifle", "SG 552", "M60",
  "Hunting Rifle", "Military Sniper Rifle", "AWP", "Scout",
  "Grenade Launcher", "Chainsaw",
  "Baseball Bat", "Cricket Bat", "Crowbar", "Electric Guitar", "Fire Axe", "Frying Pan",
  "Golf Club", "Katana", "Knife", "Machete", "Nightstick", "Pitchfork", "Shovel",
  "Molotov", "Pipe Bomb", "Bile Bomb",
  "First Aid Kit", "Defibrillator", "Pain Pills", "Adrenaline",
  "Incendiary Ammo Pack", "Explosive Ammo Pack",
  "Gas Can", "Propane Tank", "Oxygen Tank", "Fireworks Crate", "Gnome Chompski", "Cola Bottles",
  "Full Health", "Ammo Refill", "Laser Sight", "Incendiary Ammo", "Explosive Ammo"
};

stock const int g_L4d2ItemKinds[L4D2_ITEM_COUNT] = {
  0, 0, 0, 0, 0,
  0, 0, 0, 0,
  0, 0, 0, 0, 0,
  0, 0, 0, 0,
  0, 0,
  1, 1, 1, 1, 1, 1,
  1, 1, 1, 1, 1, 1, 1,
  0, 0, 0,
  0, 0, 0, 0,
  0, 0,
  2, 2, 2, 2, 2, 2,
  3, 3, 3, 3, 3
};

// The `give`/`upgrade_add` argument for effects; empty for objects.
stock const char g_L4d2EffectCommands[][] = { "give health", "give ammo", "upgrade_add LASER_SIGHT",
  "upgrade_add INCENDIARY_AMMO", "upgrade_add EXPLOSIVE_AMMO" };

// Index of an item code (case-insensitive; a "weapon_" prefix is accepted), -1 when unknown.
stock int L4d2ItemIndex(const char[] code)
{
  int start = StrContains(code, "weapon_", false) == 0 ? 7 : 0;
  for (int i = 0; i < L4D2_ITEM_COUNT; i++) {
    if (StrEqual(code[start], g_L4d2ItemCodes[i], false)) {
      return i;
    }
  }
  return -1;
}

stock bool L4d2ItemName(const char[] code, char[] name, int maxlen)
{
  int index = L4d2ItemIndex(code);
  if (index < 0) {
    return false;
  }
  strcopy(name, maxlen, g_L4d2ItemNames[index]);
  return true;
}

// Entities entity-killed reports: the special infected (by m_zombieClass), the Witch, the commons.
#define L4D2_ENTITY_COUNT 16

stock const char g_L4d2EntityCodes[L4D2_ENTITY_COUNT][] = {
  "smoker", "boomer", "hunter", "spitter", "jockey", "charger", "witch", "tank",
  "infected", "ceda", "clown", "mud", "riot", "roadcrew", "jimmy", "fallen_survivor"
};
stock const char g_L4d2EntityNames[L4D2_ENTITY_COUNT][] = {
  "Smoker", "Boomer", "Hunter", "Spitter", "Jockey", "Charger", "Witch", "Tank",
  "Common Infected", "CEDA Hazmat Infected", "Clown Infected", "Mudman", "Riot Infected",
  "Road Crew Infected", "Jimmy Gibbs Jr.", "Fallen Survivor"
};

// m_zombieClass 1-8 -> entity code index; 7 is the Witch (not a player), 9 is a survivor.
stock bool L4d2ZombieClassName(int zombieClass, char[] name, int maxlen)
{
  static const int classToIndex[] = { -1, 0, 1, 2, 3, 4, 5, 6, 7 };
  if (zombieClass < 1 || zombieClass > 8) {
    name[0] = '\0';
    return false;
  }
  strcopy(name, maxlen, g_L4d2EntityNames[classToIndex[zombieClass]]);
  return true;
}

// Common infected model (models/infected/common_male_ceda.mdl ...) -> display name.
stock void L4d2CommonInfectedName(const char[] model, char[] name, int maxlen)
{
  static const char markers[][] = { "_ceda", "_clown", "_mud", "_riot", "_roadcrew", "_jimmy", "fallen_survivor" };
  for (int i = 0; i < sizeof(markers); i++) {
    if (StrContains(model, markers[i], false) != -1) {
      strcopy(name, maxlen, g_L4d2EntityNames[9 + i]);
      return;
    }
  }
  strcopy(name, maxlen, g_L4d2EntityNames[8]);
}

// The player_death "weapon" string for kills without a held weapon -> display name.
stock bool L4d2KillIconName(const char[] icon, char[] name, int maxlen)
{
  static const char icons[][] = { "inferno", "entityflame", "env_fire", "pipe_bomb", "prop_minigun",
    "prop_minigun_l4d1", "world", "worldspawn", "player", "pain_pills", "melee", "grenade_launcher_projectile",
    "prop_physics", "env_explosion", "point_hurt", "tank_rock", "trigger_hurt", "dual_pistols", "upgrade_ammo" };
  static const char names[][] = { "Fire", "Fire", "Fire", "Pipe Bomb", "Mounted Machine Gun",
    "Mounted Machine Gun", "World", "World", "Shove", "Pain Pills", "Melee Weapon", "Grenade Launcher",
    "Physics Object", "Explosion", "Damage Area", "Tank Rock", "Damage Area", "Dual Pistols", "Special Ammo" };
  for (int i = 0; i < sizeof(icons); i++) {
    if (StrEqual(icon, icons[i], false)) {
      strcopy(name, maxlen, names[i]);
      return true;
    }
  }
  return L4d2ItemName(icon, name, maxlen);
}
