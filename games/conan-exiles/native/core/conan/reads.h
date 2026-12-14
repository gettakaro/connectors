// Lane L2a: the read actions of the native Conan connector.
//
//   getPlayers, getPlayer        PlayerArray -> PlayerState -> controller (Steam64, name, IP, ping)
//   getPlayerLocation            pawn -> RootComponent -> RelativeLocation (ComponentToWorld when attached)
//   getPlayerInventory           backpack, hotbar and equipment ItemInventory -> GameItem
//   listItems / listEntities / listLocations   the catalogues (conan/catalogue.h), built once
//
// Everything is read on worker threads through UE::Mem (process_vm_readv on our own pid), with
// torn-read checks. The game thread is used only for one-off startup self-checks of the
// non-reflected offsets (ExactPing, ComponentToWorld, the item stat arrays, the FText
// internals) against the engine's own getters, and as the fallback for a cell whose check
// failed. Method and offsets: El-Limon context/games/conan-exiles/evidence/spikes/S3-data.md.
#pragma once

#include "conan/catalogue.h"
#include "conan/player_snapshot.h"
#include "takaro/game.h"
#include "ue/safe_reflect.h"

#include <atomic>
#include <condition_variable>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>

namespace conan {

struct GameCalls {
    // Runs `fn` on the game thread; false when it did not run within `timeoutMs`.
    std::function<bool(std::function<void()> fn, int timeoutMs)> run;
    // Game thread only: ProcessEvent(obj, fn, parms) without our detour.
    std::function<void(uintptr_t obj, uintptr_t fn, void* parms)> call;
};

struct ReadOptions {
    const UE::Mem* mem = nullptr;
    uintptr_t objObjects = 0, nameBlocks = 0;
    GameCalls game;
    bool warmupThread = true;  // build the catalogues in the background after start
    int warmupRetryMs = 3000;
    int listWaitMs = 8000;  // a list action waits this long for a catalogue still building
    int refreshAfterJoinMs = 60000;  // after our own marker table load: rebuild this long after the first join
    // A joining player whose character is not readable yet is left out of getPlayers for this long,
    // so Takaro never records the player without the character (it would keep a stray one).
    int characterWaitMs = 15000;
    // The marker table load without a player waits until this says the world is loaded (empty: at
    // once). Production: ServerWorldReady() from the server log tail.
    std::function<bool()> worldReady;
};

enum class Check { Pending, Passed, Failed };
const char* CheckName(Check c);

class ReadService {
public:
    explicit ReadService(ReadOptions o);
    ~ReadService();
    ReadService(const ReadService&) = delete;
    ReadService& operator=(const ReadService&) = delete;

    static bool Handles(const std::string& action);
    // Action worker thread. Always produces a result (ok payload or a structured error).
    takaro::ActionResult Execute(const std::string& action, const JsonValue& args);
    // Worker thread: one online-player snapshot and location read for each pawn.
    // False means the batch is incomplete and must not replace Takaro's last snapshot.
    bool PositionSnapshot(JsonValue& positions);
    std::string HealthJson();

    // One warm-up step (index scan, layout, catalogues, text self-check). True once everything
    // is built. The background thread calls it until it returns true; tests call it directly.
    bool WarmupStep(std::string& status);
    bool CataloguesReady();  // every list action can be answered at once, with checked names

    // giveItem (lane L2b) can resolve item codes once the item catalogue is built.
    int32_t ResolveItemCode(const std::string& code);
    // listEntities display name of an NPC class ("BP_NPC_Wildlife_Rabbit_C" -> "Rabbit"); "" when
    // the entity catalogue is not built or has no row with that class. Any thread.
    std::string EntityNameForClass(const std::string& npcClass);
    // The player name from the last getPlayers/getPlayer snapshot that saw this Steam64; "" if none.
    std::string KnownName(const std::string& steam64);
    // "ExiledLands" / "IsleOfSiptah" once a GameState of the loaded map was found, else "". Any
    // thread, never waits on a read.
    std::string CurrentRegion();

private:
    takaro::ActionResult ExecuteImpl(const std::string& action, const JsonValue& args);
    bool EnsureIndex(std::string& error);
    bool EnsureGameStates(std::string& error);
    bool Snapshot(std::vector<PlayerRecord>& out, std::string& error);
    void RunPlayerChecks(const PlayerRecord& p);
    void RunStatsCheck(const InvItem& item);
    void RunTextCheck();
    bool CallOnGame(uintptr_t obj, uintptr_t fn, uint16_t parmsSize, const std::function<void(uint8_t*)>& before,
                    const std::function<void(uint8_t*)>& after);
    bool SlowText(uintptr_t ftext, std::string& out);
    bool SlowPing(uintptr_t ps, float& out);
    bool SlowLocation(uintptr_t pawn, double out[3]);
    bool SlowStats(uintptr_t item, InvItem& e);
    // Loads MapMarkers_ConanSandbox on the game thread (the game itself loads it only when a
    // player joins): KismetSystemLibrary LoadAsset_Blocking(Conv_SoftObjPathToSoftObjRef(
    // MakeSoftObjectPath(path))). True when the engine returned the table; `pickedUp` is false
    // when the game thread did not start the job in time (nothing was called).
    bool LoadMarkerTable(std::string& error, bool& pickedUp);
    std::string PlayerJson(const PlayerRecord& p);
    std::string Region();
    takaro::ActionResult ListResult(const std::string& action);
    static std::vector<std::string> Candidates(const JsonValue& args);
    const PlayerRecord* Match(const std::vector<PlayerRecord>& players, const std::vector<std::string>& ids);

    ReadOptions o_;
    std::unique_ptr<UE::Reflection> r_;
    std::mutex mu_;  // serialises every read action and the warm-up
    bool indexed_ = false;
    uint64_t lastScanMs_ = 0, lastStateScanMs_ = 0;
    std::string indexError_;
    PlayerLayout layout_;
    std::vector<uintptr_t> gameStates_;
    std::mutex regionMu_;
    std::string region_;  // Region() of the last GameState scan, for CurrentRegion()
    // UFunctions for the self-checks and the fallbacks
    UE::FuncInfo fnPing_, fnLocation_, fnIntStat_, fnFloatStat_, fnTextToString_;
    uintptr_t textLibCdo_ = 0;
    // The marker table load without a player (LoadMarkerTable)
    int markerLoads_ = 0;
    uint64_t nextMarkerLoadMs_ = 0, nextRefreshMs_ = 0;
    int refreshTries_ = 0;
    std::atomic<bool> cataloguesChecked_{false};
    bool markersForced_ = false;     // the locations came from our own load, not the game's
    bool worldWaitLogged_ = false;   // logged once that the marker load waits for the world
    bool refreshAfterJoin_ = false;  // rebuild every catalogue once a player has joined
    std::atomic<uint64_t> firstPlayerMs_{0};  // when a snapshot first saw an online player
    int32_t textRetOffset_ = -1, intStatRet_ = -1, floatStatRet_ = -1, locationRet_ = -1, pingRet_ = -1;

    std::shared_ptr<const Catalogue> catalogue_;  // replaced as a whole, read without the lock
    std::string itemsJson_, entitiesJson_, locationsJson_;
    std::mutex catMu_;
    std::condition_variable catCv_;
    bool catalogueDone_ = false;
    std::string catalogueStatus_ = "not started";
    std::string lastHealth_;
    std::string lastStatus_;  // warm-up thread only

    uint64_t lastSlowPositionMs_ = 0;
    Check pingCheck_ = Check::Pending, locationCheck_ = Check::Pending, statsCheck_ = Check::Pending,
          textCheck_ = Check::Pending;
    bool textRebuilt_ = false;
    std::string checkDetail_;
    struct Known {
        std::string json;
        bool haveLocation = false;
        double loc[3] = {0, 0, 0};
        std::string progression;  // the last track array answered
    };
    std::map<std::string, Known> known_;  // Steam64 -> last seen
    struct SessionCharacter {
        int64_t id = 0;  // 0: none read yet this session
        std::string name;
        uint64_t sinceMs = 0;  // first snapshot of this session
    };
    std::map<std::string, SessionCharacter> session_;  // Steam64 -> online players of the last snapshot
    // Fills a missing character from the session, or reports a join still waiting for its character.
    bool ResolveCharacter(PlayerRecord& p, uint64_t now);
    std::atomic<uint64_t> calls_{0}, errors_{0};
    uint64_t gameThreadJobs_ = 0, gameThreadNs_ = 0, lastSnapshotNs_ = 0;
    uint64_t snapshotReads_ = 0;

    std::thread warm_;
    std::atomic<bool> stop_{false};
    std::mutex stopMu_;
    std::condition_variable stopCv_;
};

// The production service (SelfMem, the pinned globals, GameThread::Run, ProcessEvent). Created
// on first use once UE::SetGlobals has run; nullptr before that (refused build, host tests).
ReadService* ProductionReads();

}  // namespace conan
