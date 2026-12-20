// World access: player transform/teleport, inventory read, give item, chat send/receive, death/kill events.
// See research/re-world-items.md and research/re-chat-death.md for the reverse-engineering behind every offset.
#pragma once
#include "common.h"
#include "gamedata.h"

#include <map>
#include <string>
#include <vector>

void WorldInitCapabilities();  // marks world capabilities "degraded: initializing" before resolution
void WorldHooksInit();         // resolve + hook; degrades per capability, never throws
void WorldHousekeep();         // periodic (250 ms) from the plugin thread
std::string WorldDiagnosticsJson();

struct Vec3 {
    double x = 0, y = 0, z = 0;
};

// All of these run the game-side work on the server thread and wait for it (never call from a game thread).
// `playerName` is the Steam persona name as the server stores it in the player slot.
bool WorldGetLocation(const std::string& playerName, Vec3& out, std::string& err);
// Positions of several players in one game-thread task. `out` is keyed by index into `playerNames`; a player without a
// spawned entity, or sharing a name with another, is left out.
bool WorldGetLocations(const std::vector<std::string>& playerNames, std::map<size_t, Vec3>& out, std::string& err);
bool WorldTeleport(const std::string& playerName, const Vec3& to, std::string& err);
bool WorldInventoryJson(const std::string& playerName, std::string& json, std::string& err);
// level: AdminInventoryCreateAction.level (1-255); 0 = the game's default level for the item.
// rarity: AdminInventoryCreateAction.rarity 0 Common, 1 Uncommon, 2 Rare, 3 Epic, 4 Legendary; -1 = the item's default.
// Ok only when the items are in the player's inventory. NoRoom: the amount does not fit; nothing was given, unless `err`
// says how many were (only on a game build without the inventoryAdd gamedata).
enum class GiveResult { Ok, NoRoom, Failed };
GiveResult WorldGiveItem(const std::string& playerName, const ItemDef& item, uint32_t amount, std::string& err,
                         std::string& detail, uint8_t level = 0, int rarity = -1);
// recipientMachine: "" broadcasts; otherwise the machine index printed in "[server] Machine 'M'" of the recipient.
bool WorldSendMessage(const std::string& text, const std::string& recipientMachine, uint8_t type, uint32_t senderHandle,
                      std::string& err);
// Diagnostic: entities with enemy/animal/npc/boss/faction components within `radius` metres of the player.
bool WorldNearbyJson(const std::string& playerName, double radius, std::string& json, std::string& err);
// Account hash of the logged-in slot on machine `machine` via the session table (1.0 gamedata layout).
bool WorldAccountForMachine(uint32_t machine, uint64_t& account, std::string& err);
bool WorldSlotsJson(std::string& json, std::string& err);  // diagnostic dump of the 16 player slots

// The compiled item and entity tables match game build 1313305 (items exported there; entities from 1267041 plus the Actor templates added up to 1313305). On another game
// build without a gamedata section their ids and names can be wrong, so lookups are refused.
void SetItemTablesBuild(const std::string& gameBuild, bool haveGamedataSection);
bool ItemTablesUsable();
std::string ItemTablesReason();
const ItemDef* FindItemByCode(const std::string& code);  // exact, then case-insensitive, then numeric/hex itemId
const std::string& ItemsJson();
const std::string& EntitiesJson();
const std::string& LocationsJson();
