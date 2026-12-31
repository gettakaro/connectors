// Exercises the real NativeBridge/NativeTransport workers against a local TLS peer.
// Only Dragonwilds game APIs are stubbed; no socket, JSON, or queue behavior is simulated.
// Every id is a fake fixture value.
#include "native_bridge.h"
#include "actions.h"
#include "gamethread.h"
#include "reflect.h"
#include "events.h"
#include "state.h"
#include "native_persistence.h"
#include "native_commands.h"
#include <atomic>
#include <thread>
#include <map>

#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iostream>
#include <mutex>
#include <stdexcept>
#include <string>

namespace {
std::mutex mu;
std::condition_variable cv;
bool released = false;
std::atomic<bool> holdPlayers{false};
std::atomic<bool> holdPositions{false};
std::atomic<unsigned> shutdownCalls{0};
std::atomic<size_t> pendingBanJobs{0};
std::atomic<bool> lateBanNext{false};
std::atomic<bool> holdBanNext{false};
std::atomic<bool> engineOnlyBanNext{false};
std::thread lateBanThread;
std::atomic<bool> pauseRename{false};
std::atomic<bool> failDirectorySync{false};
std::atomic<bool> failUnbanNext{false};
std::mutex gameBanMu;
std::map<std::string, std::string> gameBans;
void PersistGameBan(const std::string& id, bool add, const std::string& reason = {}) {
    std::lock_guard<std::mutex> lock(gameBanMu);
    if (add) gameBans[id] = reason; else gameBans.erase(id);
    std::string json = "[";
    for (const auto& value : gameBans)
        json += (json.size() > 1 ? "," : "") + std::string("{\"gameId\":") +
                JsonStr(value.first) + ",\"reason\":" + JsonStr(value.second) + "}";
    if (!WriteFileAtomic(PluginDataDir() + "/game-bans.fixture.json", json + "]"))
        throw std::runtime_error("fixture game ban write failed");
}
}

bool GameThread::Alive() { return true; }
bool Reflect::Validated() { return true; }
std::string Reflect::GameVersion() { return "1.0.1.1"; }
std::atomic<bool> playersOnline{true};
Actions::Result Actions::Players() {
    if (holdPlayers) {
        std::unique_lock<std::mutex> lock(mu);
        cv.wait(lock, [] { return released; });
    }
    if (!playersOnline) return {200, "[]"};
    return {200, R"([{"gameId":"0123456789abcdef0123456789abcdef","name":"Test player","characterName":"Character alias","online":true}])"};
}
Actions::Result Actions::PlayerLocation(const std::string& id) {
    if (id == "00000000000000000000000000000003")
        return {200, "{\"x\":1,\"y\":2,\"z\":3,\"yaw\":90,\"ageMs\":0}"};
    return {501, "{\"error\":\"location unavailable\"}"};
}
Actions::Result Actions::PlayerPositions() {
    if (holdPositions) {
        WriteFileAtomic(PluginDataDir() + "/position-read-held.fixture", "held");
        std::unique_lock<std::mutex> lock(mu);
        cv.wait(lock, [] { return released; });
    }
    return {200, "[]"};
}
Actions::Result Actions::Player(const std::string&) { return {404,"{}"}; }
Actions::Result Actions::PlayerInventory(const std::string&) { return {200,"[]"}; }
Actions::Result Actions::PlayerProgression(const std::string&) { return {404,"{}"}; }
Actions::Result Actions::Items(const std::string&) { return {200,"[]"}; }
Actions::Result Actions::Entities() { return {200,"[]"}; }
Actions::Result Actions::Locations() { return {200,"[]"}; }
Actions::Result Actions::Bans() {
    PluginState::Get().SetCapability("listBans", "ok");
    std::map<std::string, std::string> ids;
    { std::lock_guard<std::mutex> lock(gameBanMu); ids = gameBans; }
    const auto gameIds = ids;
    for (const auto& ban : state::BanList()) ids[ban.gameId] = ban.reason;
    std::string json = "[";
    std::map<std::string, bool> plugin;
    for (const auto& ban : state::BanList()) plugin[ban.gameId] = true;
    for (const auto& id : ids)
        json += (json.size() > 1 ? "," : "") + std::string("{\"gameId\":") +
                JsonStr(id.first) + ",\"reason\":" + JsonStr(id.second) +
                ",\"enforcedBy\":" + JsonStr(gameIds.count(id.first) ? "game" : "plugin") +
                ",\"inGameList\":" + (gameIds.count(id.first) ? "true" : "false") +
                ",\"inPluginList\":" + (plugin.count(id.first) ? "true" : "false") + "}";
    return {200, json + "]"};
}
Actions::Result Actions::Message(const JsonValue& body) {
    std::lock_guard<std::mutex> lock(gameBanMu);
    const auto* to = body.get("recipientGameId");
    std::ofstream(PluginDataDir() + "/messages.fixture", std::ios::app)
        << (to && to->isStr() ? to->str : "everyone") << " " << body.get("text")->str << "\n";
    return {200,"{}"};
}
Actions::Result Actions::Teleport(const JsonValue&) { return {200,"{}"}; }
Actions::Result Actions::Give(const JsonValue&) { return {200,"{}"}; }
Actions::Result Actions::Kick(const JsonValue&) { return {200,"{}"}; }
Actions::Result Actions::Ban(const JsonValue& body) {
    state::BanRecord ban;
    const auto* id = body.get("gameId");
    if (!id || !id->isStr()) return {400, R"({"error":"missing id"})"};
    ban.gameId = id->str;
    if (const auto* reason = body.get("reason"); reason && reason->isStr()) ban.reason = reason->str;
    if (const auto* expiry = body.get("expiresAt"); expiry && expiry->isStr()) ban.expiresAt = expiry->str;
    if (engineOnlyBanNext.exchange(false)) {
        ++pendingBanJobs;
        PersistGameBan(ban.gameId, true, ban.reason);
        if (!WriteFileAtomic(PluginDataDir() + "/engine-ban-written", "game saved; plugin state not saved"))
            throw std::runtime_error("cannot write engine crash marker");
        std::unique_lock<std::mutex> lock(mu);
        cv.wait(lock, [] { return released; });
        --pendingBanJobs;
    }
    if (holdBanNext.exchange(false)) {
        ++pendingBanJobs;
        std::unique_lock<std::mutex> lock(mu);
        cv.wait(lock, [] { return released; });
        --pendingBanJobs;
    }
    if (lateBanNext.exchange(false)) {
        ++pendingBanJobs;
        // Simulate a started game job that changed enforcement memory but is
        // still inside the engine when the caller's timeout expires.
        state::BanAdd(ban);
        PersistGameBan(ban.gameId, true, ban.reason);
        lateBanThread = std::thread([] {
            std::this_thread::sleep_for(std::chrono::seconds(2));
            state::FlushBans();
            --pendingBanJobs;
        });
        return {504, R"({"error":"game-thread job timed out"})"};
    }
    if (!state::BanAdd(ban) || !state::FlushBans()) return {503, R"({"error":"ban persistence failed"})"};
    PersistGameBan(ban.gameId, true, ban.reason);
    return {200,"{}"};
}
size_t Actions::PendingBanJobs() { return pendingBanJobs.load(); }
Actions::Result Actions::Unban(const JsonValue& body) {
    const auto* id = body.get("gameId");
    if (!id || !id->isStr()) return {400, R"({"error":"missing id"})"};
    state::BanRemove(id->str);
    if (failUnbanNext.exchange(false)) {
        state::FlushBans();
        return {409, R"({"error":"game ban still listed after failed engine write"})"};
    }
    PersistGameBan(id->str, false);
    return state::FlushBans() ? Actions::Result{200,"{}"} : Actions::Result{503, R"({"error":"ban persistence failed"})"};
}
Actions::Result Actions::Command(const JsonValue&) { return {200,"{}"}; }
Actions::Result Actions::UnbanIfRevision(const JsonValue& body, uint64_t expectedRevision) {
    if (state::BanRevision() != expectedRevision)
        return {409, R"({"error":"ban changed before timed expiry; preserving current ban"})"};
    return Unban(body);
}
Actions::Result Actions::Shutdown() { ++shutdownCalls; return {200,"{}"}; }
std::function<void(std::string)> rawLogSink;
void Events::SetRawLogSink(std::function<void(std::string)> sink) { rawLogSink = std::move(sink); }

int main(int argc, char** argv) {
    if (argc != 4) return 2;
    unsetenv("TAKARO_NATIVE_GATE");
    unsetenv("TAKARO_NATIVE_DISABLE");
    setenv("TAKARO_WS_URL", argv[1], 1);
    setenv("TAKARO_CA_FILE", argv[2], 1);
    setenv("TAKARO_PLUGIN_DATA_DIR", argv[3], 1);
    setenv("TAKARO_STATE_DIR", argv[3], 1);
    setenv("TAKARO_IDENTITY_TOKEN", "test-identity", 1);
    setenv("TAKARO_REGISTRATION_TOKEN", "test-registration", 0);  // a case may leave it to takaro.cfg
    setenv("TAKARO_CONFIG_FILE", (std::string(argv[3]) + "/takaro.cfg").c_str(), 1);
    const std::string marker = std::string(argv[3]) + "/before-rename";
    NativePersistence::TestBeforeRename([marker](const std::string& path) {
        if (path.find("event-outbox.json") == std::string::npos || !pauseRename.exchange(false)) return;
        if (!WriteFileAtomic(marker, "temp fsynced; rename pending"))
            throw std::runtime_error("cannot write test synchronization marker");
        std::unique_lock<std::mutex> lock(mu);
        cv.wait(lock, [] { return released; });
    });
    NativePersistence::TestDirectorySyncFailure([](const std::string& path) {
        return path.find("event-outbox.json") != std::string::npos && failDirectorySync.load();
    });
    state::BansLoad();
    std::string gameBanData;
    JsonValue gameBanRows;
    if (ReadFile(PluginDataDir() + "/game-bans.fixture.json", gameBanData) &&
        JsonParse(gameBanData, gameBanRows) && gameBanRows.type == JsonValue::Array)
        for (const auto& row : gameBanRows.arr) {
            const auto* id = row.get("gameId");
            const auto* reason = row.get("reason");
            if (id && id->isStr()) gameBans[id->str] = reason && reason->isStr() ? reason->str : "";
        }
    PluginState::Get().SetCapability("gameThread", "ok");
    PluginState::Get().SetCapability("players", "ok");
    if (const char* fixture = getenv("FIXTURE_PLAYERS"); fixture && std::string(fixture) == "none") playersOnline = false;
    if (!NativeBridge::Start()) {
        std::cout << "FAILED " << NativeBridge::HealthJson() << std::endl;
        return 3;
    }
    std::cout << "READY" << std::endl;
    std::string command;
    while (std::getline(std::cin, command)) {
        if (command == "health") std::cout << "HEALTH " << NativeBridge::HealthJson() << std::endl;
        else if (command == "holdpositions") { holdPositions = true; std::cout << "POSITIONSHELD" << std::endl; }
        else if (command == "hold") { holdPlayers = true; std::cout << "HELD" << std::endl; }
        else if (command == "lateban") { lateBanNext = true; std::cout << "LATEBAN" << std::endl; }
        else if (command == "holdban") { holdBanNext = true; std::cout << "HOLDBAN" << std::endl; }
        else if (command == "engine-only-ban") { engineOnlyBanNext = true; std::cout << "ENGINEONLY" << std::endl; }
        else if (command == "external-permanent") {
            JsonValue body;
            JsonParse(R"({"gameId":"0123456789abcdef0123456789abcdef","reason":"external newer permanent"})", body);
            auto result = Actions::Ban(body);
            std::cout << "EXTERNAL " << result.status << std::endl;
        }
        else if (command.rfind("external-timed:", 0) == 0) {
            JsonValue body;
            JsonParse("{\"gameId\":\"0123456789abcdef0123456789abcdef\",\"reason\":\"external newer timed\",\"expiresAt\":" +
                      JsonStr(command.substr(15)) + "}", body);
            auto result = Actions::Ban(body);
            std::cout << "EXTERNAL " << result.status << std::endl;
        }
        else if (command == "arm-write") { pauseRename = true; std::cout << "ARMED" << std::endl; }
        else if (command == "fail-dir-sync") { failDirectorySync = true; std::cout << "SYNCFAILED" << std::endl; }
        else if (command == "restore-dir-sync") { failDirectorySync = false; std::cout << "SYNCRESTORED" << std::endl; }
        else if (command == "fail-unban") { failUnbanNext = true; std::cout << "FAILUNBAN" << std::endl; }
        else if (command == "release") {
            { std::lock_guard<std::mutex> lock(mu); released = true; }
            cv.notify_all();
            std::cout << "RELEASED" << std::endl;
        } else if (command == "shutdowns") std::cout << "SHUTDOWNS " << shutdownCalls.load() << std::endl;
        else if (command.rfind("emit-many:", 0) == 0) {
            const int count = std::stoi(command.substr(10));
            for (int i = 0; i < count; ++i)
                PluginState::Get().EmitEvent("chat-message",
                    "{\"msg\":\"backlog-" + std::to_string(i) + "\",\"channel\":\"global\"}");
            std::cout << "EMITTED " << count << std::endl;
        }
        else if (command.rfind("rawlog-many:", 0) == 0) {
            const int count = std::stoi(command.substr(12));
            for (int i = 0; count > 0 && rawLogSink && i < count; ++i)
                rawLogSink("[2026.09.28-20.04.15:922][394]LogDominionSaveGame: autosave rawlog-" + std::to_string(i));
            std::cout << "RAWLOGGED " << count << std::endl;
        }
        else if (command == "players-offline") { playersOnline = false; std::cout << "OFFLINE" << std::endl; }
        else if (command == "players-online") { playersOnline = true; std::cout << "ONLINE" << std::endl; }
        else if (command.rfind("rawlog:", 0) == 0) {
            if (rawLogSink) rawLogSink(command.substr(7));
            std::cout << "RAWLOGGED" << std::endl;
        }
        else if (command.rfind("emit-join:", 0) == 0) {
            PluginState::Get().EmitEvent("player-connected", "{\"player\":{\"gameId\":" + JsonStr(command.substr(10)) +
                ",\"name\":\"Hendrik\",\"characterName\":\"Limon\",\"platformName\":\"Hendrik\",\"characterGuid\":\"41C4\"}}");
            std::cout << "EMITTED" << std::endl;
        }
        else if (command.rfind("emit-kill:", 0) == 0) {
            PluginState::Get().EmitEvent("entity-killed", "{\"entity\":" + JsonStr(command.substr(10)) +
                ",\"entityCode\":\"BP_AI_Goblin_C\",\"entityClass\":\"BP_AI_Goblin_C\",\"weapon\":\"Rune Sword\","
                "\"weaponCode\":\"Item_Sword_Rune\",\"weaponSource\":\"loadout\",\"source\":\"BP_OnDeath\","
                "\"attribution\":\"the only player in the world\",\"player\":{\"gameId\":\"0123456789abcdef0123456789abcdef\","
                "\"name\":\"Hendrik\",\"characterName\":\"Limon\"}}");
            std::cout << "EMITTED" << std::endl;
        }
        else if (command.rfind("emit-death:", 0) == 0) {
            // emit-death:<attacker gameId>; the victim is always 0123...cdef.
            PluginState::Get().EmitEvent("player-death", "{\"player\":{\"gameId\":\"0123456789abcdef0123456789abcdef\","
                "\"name\":\"Hendrik\",\"characterName\":\"Limon\"},\"attacker\":{\"gameId\":" + JsonStr(command.substr(11)) +
                ",\"name\":\"Hendrik\",\"characterName\":\"Limon\"},\"source\":\"telemetry\"}");
            std::cout << "EMITTED" << std::endl;
        }
        else if (command.rfind("chat:", 0) == 0) {
            // What the chat hook does with a line from the one online player.
            const std::string id = "0123456789abcdef0123456789abcdef", line = command.substr(5);
            const bool taken = NativeCommands::TakeLine(line, id, [id] {
                return "{\"gameId\":" + JsonStr(id) + ",\"name\":\"Test player\",\"characterGuid\":\"41C4\"}"; });
            if (!taken) PluginState::Get().EmitEvent("chat-message", "{\"msg\":" + JsonStr(line) + ",\"channel\":\"global\"}");
            std::cout << "CHAT " << (taken ? "taken" : "public") << std::endl;
        }
        else if (command.rfind("emit:", 0) == 0) {
            PluginState::Get().EmitEvent("chat-message", "{\"msg\":" + JsonStr(command.substr(5)) + ",\"channel\":\"global\"}");
            std::cout << "EMITTED" << std::endl;
        } else if (command == "quit") break;
    }
    { std::lock_guard<std::mutex> lock(mu); released = true; }
    cv.notify_all();
    if (lateBanThread.joinable()) lateBanThread.join();
    NativeBridge::Stop();
    return 0;
}
