// Shared helpers for the Takaro Enshrouded plugin (dbghelp.dll proxy).
#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <cstdint>
#include <map>
#include <string>
#include <vector>

#ifdef TAKARO_DEBUG_CORRUPT_SIG
#define TAKARO_PLUGIN_VERSION "0.4.2-debug-corrupt-" TAKARO_DEBUG_CORRUPT_SIG
#elif defined(TAKARO_DEBUG_GAME_BUILD)
#define TAKARO_PLUGIN_VERSION "0.0.0-debug-game-build-" TAKARO_DEBUG_GAME_BUILD
#else
#define TAKARO_PLUGIN_VERSION "0.15.0" // x-release-please-version
#endif

// Random per-process id (hex), so clients can tell a server restart from a cursor that merely lags.
const std::string& BootId();

// ---- locking (Win32 SRW; avoids depending on libc++ thread support) ----
class SrwLock {
public:
    void lock() { AcquireSRWLockExclusive(&l_); }
    void unlock() { ReleaseSRWLockExclusive(&l_); }
private:
    SRWLOCK l_ = SRWLOCK_INIT;
};
class Guard {
public:
    explicit Guard(SrwLock& l) : l_(l) { l_.lock(); }
    ~Guard() { l_.unlock(); }
    Guard(const Guard&) = delete;
    Guard& operator=(const Guard&) = delete;
private:
    SrwLock& l_;
};

// ---- plugin paths / logging ----
const std::string& PluginBaseDir();  // directory containing enshrouded_server.exe / dbghelp.dll
void PluginLog(const char* fmt, ...);  // appends to <base>\takaro\plugin.log (never calls into the game)

// ---- time ----
std::string IsoNowUtc();
uint64_t NowMs();  // monotonic

// ---- minimal JSON ----
std::string JsonEscape(const std::string& s);
inline std::string JsonStr(const std::string& s) { return "\"" + JsonEscape(s) + "\""; }

struct JsonValue {
    enum Type { Null, Bool, Number, String, Array, Object } type = Null;
    bool b = false;
    double num = 0;
    std::string str;  // string value, or the raw source text of a Number (keeps 64-bit integers exact)
    std::vector<JsonValue> arr;
    std::vector<std::pair<std::string, JsonValue>> obj;

    const JsonValue* get(const std::string& key) const;
    bool isNum() const { return type == Number; }
    bool isStr() const { return type == String; }
};
// Returns false on malformed input.
bool JsonParse(const std::string& text, JsonValue& out);

// Item level for give (console `give ... [level]`, POST /give `quality`): an integer 1-255, written as a number or a
// numeric string. Empty text, JSON null or an absent field give 0 = the item's default level. Returns false on anything
// else (not numeric, fractional, out of range, wrong JSON type).
bool ParseItemLevel(const std::string& text, uint8_t& level);
bool ParseItemLevel(const JsonValue* v, uint8_t& level);
// Ok only when the items are in the player's inventory. NoRoom: the amount does not fit; nothing was given, unless the
// error text says how many were (only on a game build without the inventoryAdd gamedata).
enum class GiveResult { Ok, NoRoom, Failed };
// What the game reported for a give that carried the whole amount in one action.
struct GiveReport {
    bool added;          // the game ran its add-item step for this give
    uint8_t gameError;   // its refusal code, 0 = none
    uint32_t remaining;  // how many did not fit
    bool measured;       // gained is known
    int64_t gained;      // change of the player's total of this item
};
const uint8_t kGiveDidNotFit = 0x1f;  // the game's own code for "no inventory takes this item"
GiveResult ExactGiveResult(const std::string& player, const std::string& item, uint32_t amount, const GiveReport& r, std::string& err);

// Why a give was refused for lack of space. fits: how many would have fitted; given: how many the player did get.
std::string GiveNoRoomText(const std::string& player, const std::string& item, uint32_t amount, uint32_t fits, uint32_t given);

// Item rarity for give (console `give ... [level] [rarity]`): common, uncommon, rare, epic or legendary, any case, as
// AdminInventoryCreateAction.rarity 0-4. Returns false on anything else.
bool ParseItemRarity(const std::string& text, int& rarity);
// Takaro giveItem `quality` (also sent by shop orders and modules): an item level 1-255, a rarity word, or both in any
// order separated by spaces or a comma ("5 legendary"). Absent, null or blank = level 0 and rarity -1 (the item's
// defaults). Returns false (level 0, rarity -1) on anything else, including a repeated level or rarity.
bool ParseItemQuality(const std::string& text, uint8_t& level, int& rarity);
bool ParseItemQuality(const JsonValue* v, uint8_t& level, int& rarity);
