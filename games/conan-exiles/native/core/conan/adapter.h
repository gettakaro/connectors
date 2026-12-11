// The Conan game half behind takaro::Game: dispatches Takaro actions by the coverage registry,
// owns the event queue the game hooks feed, and holds the refusal state of an unknown build.
#pragma once
#include "conan/actions.h"
#include "conan/chat.h"
#include "takaro/game.h"

#include <deque>
#include <atomic>
#include <condition_variable>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <thread>

namespace conan {

// How long the first connection waits for the catalogues. They take about a minute on a busy host.
constexpr int64_t kCatalogueHoldMs = 240000;

struct AdapterOptions {
    bool ready = false;           // build pinned and the ProcessEvent hook installed
    std::string refusal;          // why not ready (unknown build, scan failure, hook failure)
    std::string buildId, build;   // for health and the critical notice
    std::string pinsDetail;       // one line per signature, for health
    double pinsScanMs = 0;
    std::string version;          // library version
    // sendMessage backend; defaults to SendChat (the game thread). Host tests inject a fake.
    std::function<ChatOutcome(const ChatRequest&)> chat;
    // takaro.json `serverChatName` as it is now (ConfigWatcher::ServerChatName). Any thread.
    std::function<std::string()> serverChatName;
    // Read actions (lane L2a, conan/reads.h): returns false when it does not handle `action`.
    // Defaults to the production ReadService; host tests inject a fake.
    std::function<bool(const std::string& action, const JsonValue& args, takaro::ActionResult& out)> reads;
    std::function<std::string()> readsHealth;
    std::function<bool(JsonValue&)> positions;
    // Mutation actions (giveItem, teleport, console, kick, ban, unban, listBans, shutdown; lane
    // L2b). Created when `savedDir` is set (the server) or a game is injected (host tests).
    std::string savedDir;
    std::shared_ptr<MutationGame> mutationGame;  // default: the real UE game (actions_game.h)
    MutationOptions mutationOptions;             // savedDir is filled in from above
    // The loaded map ("ExiledLands" / "IsleOfSiptah", "" until known; conan/map.h). Any thread, cheap.
    // Defaults to the production ReadService; host tests inject a fake.
    std::function<std::string()> region;
};

// sendMessage arguments as Takaro sends them: { message, opts: { recipient: { gameId }, senderNameOverride } }
// plus the flat and nested player shapes modules use. Returns false with `error` when message is missing.
// The sender is ResolveSender(senderNameOverride, configuredSender) (conan/text.h).
bool ParseSendMessage(const JsonValue& args, ChatRequest& out, std::string& error,
                      const std::string& configuredSender = "");

class Adapter : public takaro::Game {
public:
    explicit Adapter(AdapterOptions o);
    ~Adapter() override;
    takaro::ActionResult Execute(const std::string& action, const JsonValue& args) override;
    // Protocol 1: positions carry the loaded map's Dimension id, and an unknown player's location is
    // payload null (protocol 0 keeps the error Takaro needs there).
    takaro::ActionResult Execute(const std::string& action, const JsonValue& args, int protocolVersion) override;
    // The actions in the coverage registry with native code (live-supported or not-requested), every
    // live-supported event, `game.profile` (name, the pinned server build, icon) and `map` with the
    // loaded map's Dimension once it is known. Only `game.profile` (without a version) on a refused
    // build (every action is refused there anyway).
    std::string CapabilityManifest() override;
    // The protocol 1 capability of a Takaro action ("players.list"); "" for testReachability and the
    // protocol 0 map actions.
    static std::string CapabilityName(const std::string& action);
    // conan-exiles / takaro-conan-exiles / the release version (TAKARO_CONAN_NATIVE_VERSION).
    takaro::ConnectorIdentity Identity() override;
    bool ReadyToConnect() override;
    void DrainEvents(std::vector<takaro::GameEvent>& out) override;
    std::string HealthJson() override;
    // Any thread: queue an event for Takaro (bounded; the oldest `log` event is dropped first).
    void Emit(takaro::GameEvent ev);
    // True while the player has an active ban (false without the mutation actions). Any thread.
    bool IsBanned(const std::string& steam64) const;

    static constexpr size_t kMaxQueuedEvents = 4096;

private:
    takaro::ActionResult Fail(const std::string& error);
    AdapterOptions o_;
    std::mutex mu_;
    std::deque<takaro::GameEvent> events_;
    std::unique_ptr<Mutations> mutations_;
    uint64_t dropped_ = 0, chatSent_ = 0, chatFailed_ = 0;
    double lastChatMs_ = 0;
    std::thread positionWorker_;
    std::mutex positionMu_;
    std::condition_variable positionCv_;
    std::atomic<bool> positionStopping_{false};
};

}  // namespace conan
