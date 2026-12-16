// The adapter contract between takaro_source_core.inc and a game's plugin. Every game plugin
// (games/<game>/mod/addons/sourcemod/scripting/takaro_<game>.sp) implements these functions; the
// core calls them and never touches a game-specific entity, netprop or event itself.
//
//   void Adapter_OnPluginStart()
//     Hook the game's own events (kills of non-player entities and the like).
//   void Adapter_OnMapStart()
//     Reset per-map caches.
//   void Adapter_ListItems(JSONArray items)
//     Push every item giveItem accepts, with its display name (PushItemDTO).
//   void Adapter_ListEntities(JSONArray entities)
//     Push every entity entity-killed can report, with its display name (PushEntityDTO).
//   void Adapter_ListLocations(JSONArray locations, const char[] map)
//     Push the current map's named places from its own entities (PushLocationDTO).
//   void Adapter_GetInventory(int client, JSONArray inventory)
//     Push what a living player carries, with the same codes as listItems.
//   bool Adapter_GiveItem(int client, const char[] code, int amount, char[] error, int maxlen)
//     Create the item for a living player and read the effect back. On failure return false
//     with error starting "unknown item" for a code that is not in the catalogue.
//   void Adapter_BotEntityName(int bot, char[] name, int maxlen)
//     Display name of an AI-controlled player killed by a real player (entity-killed); empty
//     to report nothing.
//   void Adapter_KillWeaponName(int attacker, const char[] weaponCode, char[] name, int maxlen)
//     Display name of the weapon in a kill event's "weapon" string.

#if defined _takaro_source_adapter_included
  #endinput
#endif
#define _takaro_source_adapter_included
