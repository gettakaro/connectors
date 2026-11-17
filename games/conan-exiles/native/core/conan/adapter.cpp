#include "conan/adapter.h"

#include "conan/actions_game.h"
#include "conan/coverage.h"
#include "conan/game_profile.h"
#include "conan/map.h"
#include "conan/reads.h"
#include "conan/text.h"
#include "gtstats.h"
#include "takaro/json_util.h"
#include "takaro/protocol.h"
#include "takaro/position_pacer.h"

#include <algorithm>
#include <chrono>

namespace conan {

using takaro::ActionResult;
using takaro::AsRecord;
using takaro::GameEvent;
using takaro::ObjBuilder;
using takaro::Str;

namespace {

std::string First(const std::vector<const JsonValue*>& records, std::initializer_list<const char*> keys) {
    for (auto* r : records)
        for (auto* k : keys)
            if (auto v = Str(r->get(k))) return *v;
    return "";
}

}  // namespace

bool ParseSendMessage(const JsonValue& args, ChatRequest& out, std::string& error,
                      const std::string& configuredSender) {
    out = ChatRequest();
    auto msg = Str(args.get("message"));
    if (!msg) msg = Str(args.get("text"));
    if (!msg) {
        error = "sendMessage needs a non-empty message";
        return false;
    }
    out.message = *msg;
    const JsonValue& opts = AsRecord(args.get("opts"));
    std::vector<const JsonValue*> records = {&args, &AsRecord(args.get("player")), &opts,
                                             &AsRecord(opts.get("recipient")), &AsRecord(args.get("recipient"))};
    std::string recipient = First(records, {"platformId"});
    if (recipient.empty()) recipient = First(records, {"steamId"});
    if (recipient.empty()) recipient = First(records, {"gameId", "userId", "playerId"});
    if (recipient.empty()) recipient = First(records, {"name", "playerName"});
    if (recipient.empty()) {
        const JsonValue* r = args.get("recipient");
        if (r && r->type == JsonValue::String) recipient = r->str;
    }
    out.recipient = NormalizeRecipient(recipient);
    std::string sender = Str(opts.get("senderNameOverride")).value_or(Str(args.get("senderNameOverride")).value_or(""));
    out.sender = ResolveSender(sender, configuredSender, &out.senderFrom);
    return true;
}

Adapter::Adapter(AdapterOptions o) : o_(std::move(o)) {
    if (!o_.chat) o_.chat = SendChat;
    if (!o_.reads) {
        o_.reads = [](const std::string& action, const JsonValue& args, ActionResult& out) {
            if (!ReadService::Handles(action)) return false;
            ReadService* rs = ProductionReads();
            if (rs) out = rs->Execute(action, args);
            else out.error = action + ": the engine globals are not set (no verified server build)";
            return true;
        };
        o_.readsHealth = [] {
            ReadService* rs = ProductionReads();
            return rs ? rs->HealthJson() : std::string("null");
        };
        o_.positions = [](JsonValue& out) {
            ReadService* rs = ProductionReads();
            return rs && rs->PositionSnapshot(out);
        };
        if (o_.ready) ProductionReads();  // starts the catalogue warm-up on its worker thread
    }
    if (!o_.region) {
        bool ready = o_.ready;
        o_.region = [ready] {
            ReadService* rs = ready ? ProductionReads() : nullptr;
            return rs ? rs->CurrentRegion() : std::string();
        };
    }
    if (o_.ready && (!o_.savedDir.empty() || o_.mutationGame)) {
        MutationOptions mo = o_.mutationOptions;
        mo.savedDir = o_.savedDir;
        mutations_.reset(new Mutations(mo, o_.mutationGame ? o_.mutationGame : MakeUeMutationGame()));
    }
    if (!o_.ready) {
        // The one critical notice of this process. It goes through the durable outbox like any event,
        // so it reaches Takaro after the first identify even when Takaro is down right now.
        GameEvent ev;
        ev.type = "log";
        ev.data = takaro::JObj();
        takaro::Put(ev.data, "msg",
                    takaro::JStr("[Takaro Conan native] CRITICAL: " + o_.refusal +
                                 ". The connector is connected but refuses every action and installed no hook; "
                                 "update the connector to a release pinned to this server build."));
        Emit(std::move(ev));
    }
    if (o_.ready && o_.positions) {
        positionWorker_ = std::thread([this] {
            std::unique_lock<std::mutex> lock(positionMu_);
            while (!positionStopping_) {
                if (positionCv_.wait_for(lock, std::chrono::milliseconds(takaro::kPositionIntervalMs),
                                         [this] { return positionStopping_.load(); }))
                    break;
                lock.unlock();
                JsonValue positions;
                if (o_.positions(positions) && positions.type == JsonValue::Array && positions.arr.size() <= 1000) {
                    if (const MapCalibration* map = MapForRegion(o_.region()))
                        for (auto& entry : positions.arr)
                            for (auto& field : entry.obj)
                                if (field.first == "position")
                                    takaro::Put(field.second, "dimension", takaro::JStr(map->id));
                    GameEvent event;
                    event.type = "player-positions";
                    event.data = takaro::JObj();
                    takaro::Put(event.data, "positions", std::move(positions));
                    Emit(std::move(event));
                }
                lock.lock();
            }
        });
    }
}

Adapter::~Adapter() {
    positionStopping_ = true;
    positionCv_.notify_all();
    if (positionWorker_.joinable()) positionWorker_.join();
}

ActionResult Adapter::Fail(const std::string& error) {
    ActionResult r;
    r.error = error;
    return r;
}

ActionResult Adapter::Execute(const std::string& action, const JsonValue& args) {
    const Coverage* cov = ActionCoverage(action);
    if (!cov) return Fail("unknown action '" + action + "'");
    if (!o_.ready) {
        if (action == "testReachability") {
            ActionResult r;
            r.ok = true;
            r.payload = takaro::JObj();
            takaro::Put(r.payload, "connectable", takaro::JBool(false));
            takaro::Put(r.payload, "reason", takaro::JStr("Conan native connector refused this server: " + o_.refusal));
            return r;
        }
        return Fail(action + " refused: " + o_.refusal + " (the native connector does not touch an unverified build)");
    }
    if (std::string(cov->implementation) != "native")
        return Fail(action + " is not implemented by the native Conan connector yet (" + cov->reason + ")");

    ActionResult r;
    if (action == "testReachability") {
        r.ok = true;
        r.payload = takaro::JObj();
        takaro::Put(r.payload, "connectable", takaro::JBool(true));
        takaro::Put(r.payload, "reason", takaro::JNull());
        return r;
    }
    if (action == "getMapInfo") {
        r.ok = true;
        r.payload = takaro::JObj();
        takaro::Put(r.payload, "enabled", takaro::JBool(false));
        for (auto* k : {"mapBlockSize", "maxZoom", "mapSizeX", "mapSizeY", "mapSizeZ"})
            takaro::Put(r.payload, k, takaro::JNum(0));
        return r;
    }
    if (mutations_ && Mutations::Handles(action)) return mutations_->Execute(action, args);
    if (action == "getMapTile") return Fail("getMapTile is not supported: " + std::string(cov->reason));
    if (action == "sendMessage") {
        ChatRequest req;
        std::string error;
        if (!ParseSendMessage(args, req, error, o_.serverChatName ? o_.serverChatName() : "")) return Fail(error);
        ChatOutcome out = o_.chat(req);
        {
            std::lock_guard<std::mutex> g(mu_);
            (out.success ? chatSent_ : chatFailed_)++;
            lastChatMs_ = out.gameThreadMs;
        }
        if (!out.success) return Fail(out.error);
        r.ok = true;  // payload Null answers {}
        return r;
    }
    if (o_.reads(action, args, r)) return r;
    return Fail(action + " has no native handler");
}

ActionResult Adapter::Execute(const std::string& action, const JsonValue& args, int protocolVersion) {
    if (action == "getGameIcon" && protocolVersion >= 1) {  // the compiled-in icon; needs no game
        ActionResult icon;
        icon.ok = true;
        icon.payload = GameIconPayload();
        return icon;
    }
    if (action == "getPlayerProgression" && protocolVersion < 1) {  // version 1 only
        ActionResult none;
        none.error = "getPlayerProgression needs protocol version 1";
        return none;
    }
    ActionResult r = Execute(action, args);
    if (protocolVersion < 1) return r;
    if (!r.ok && r.code.empty()) {
        if (!ActionCoverage(action)) r.code = takaro::kUnsupported;
    }
    if (action == "getPlayerLocation") {
        if (r.ok && r.payload.type == JsonValue::Object) {
            const MapCalibration* map = MapForRegion(o_.region());
            if (map) takaro::Put(r.payload, "dimension", takaro::JStr(map->id));
        } else if (!r.ok && r.code == takaro::kNotFound) {
            r = ActionResult();
            r.ok = true;  // payload null: the protocol's answer for a player without a position
        }
    }
    return r;
}

std::string Adapter::CapabilityName(const std::string& action) {
    static const std::pair<const char*, const char*> kCapabilityOf[] = {
        {"getPlayers", "players.list"},
        {"getPlayer", "players.get"},
        {"getPlayerLocation", "players.location"},
        {"getPlayerInventory", "players.inventory"},
        {"getPlayerProgression", "players.progression"},
        {"teleportPlayer", "players.teleport"},
        {"listItems", "items.list"},
        {"giveItem", "items.give"},
        {"listEntities", "entities.list"},
        {"listLocations", "locations.list"},
        {"sendMessage", "chat.send"},
        {"executeConsoleCommand", "console.execute"},
        {"kickPlayer", "moderation.kick"},
        {"banPlayer", "moderation.ban"},
        {"unbanPlayer", "moderation.unban"},
        {"listBans", "moderation.listBans"},
        {"shutdown", "server.shutdown"},
    };
    for (auto& n : kCapabilityOf)
        if (action == n.first) return n.second;
    return "";
}

takaro::ConnectorIdentity Adapter::Identity() { return {kGameSlug, kConnectorName, TAKARO_CONAN_NATIVE_VERSION}; }

std::string Adapter::CapabilityManifest() {
    if (!o_.ready) return "[" + GameProfileCapability("") + "]";
    std::string out = "[";
    auto add = [&](const std::string& entry) { out += (out.size() > 1 ? "," : "") + entry; };
    add(GameProfileCapability(o_.build));
    for (const Coverage* c : ActionCoverages()) {
        std::string name = CapabilityName(c->name), status = c->status;
        if (name.empty() || std::string(c->implementation) != "native") continue;
        if (status != "live-supported" && status != "not-requested") continue;
        ObjBuilder entry;
        entry.S("name", name);
        // The server owns level and experience: characters live in its save, not on the client.
        if (name == "players.progression") entry.Raw("parameters", ObjBuilder().S("source", "server").Done());
        add(entry.Done());
    }
    // One character per account, but deleting it and making a new one gives a new stable id.
    add(ObjBuilder().S("name", "players.characters").Raw("parameters", ObjBuilder().S("held", "server").Done()).Done());
    for (const Coverage* c : EventCoverages())
        if (std::string(c->status) == "live-supported") add(ObjBuilder().S("name", std::string("events.") + c->name).Done());
    if (o_.ready && o_.positions)
        add(ObjBuilder().S("name", "events.player-positions")
                .Raw("parameters", ObjBuilder().N("intervalSeconds", takaro::kPositionIntervalMs / 1000).Done()).Done());
    if (const MapCalibration* map = MapForRegion(o_.region()))
        add(ObjBuilder()
                .S("name", "map")
                .Raw("parameters", ObjBuilder().Raw("dimensions", "[" + DimensionJson(*map) + "]").Done())
                .Done());
    return out + "]";
}

bool Adapter::IsBanned(const std::string& steam64) const { return mutations_ && mutations_->IsBanned(steam64); }

void Adapter::Emit(GameEvent ev) {
    std::lock_guard<std::mutex> g(mu_);
    if (ev.type == "player-positions") {
        ev.capturedAtMs = NowMs();
        events_.erase(std::remove_if(events_.begin(), events_.end(),
                                    [](const GameEvent& e) { return e.type == "player-positions"; }), events_.end());
    }
    while (events_.size() >= kMaxQueuedEvents) {
        auto victim = std::find_if(events_.begin(), events_.end(), [](const GameEvent& e) { return e.type == "log"; });
        if (victim == events_.end()) victim = events_.begin();
        events_.erase(victim);
        dropped_++;
    }
    events_.push_back(std::move(ev));
}

void Adapter::DrainEvents(std::vector<GameEvent>& out) {
    std::lock_guard<std::mutex> g(mu_);
    while (!events_.empty()) {
        out.push_back(std::move(events_.front()));
        events_.pop_front();
    }
}

bool Adapter::ReadyToConnect() {
    ReadService* rs = ProductionReads();
    return !rs || rs->CataloguesReady();
}

std::string Adapter::HealthJson() {
    std::lock_guard<std::mutex> g(mu_);
    return ObjBuilder()
        .S("version", o_.version)
        .B("ready", o_.ready)
        .S("refusal", o_.refusal)
        .S("buildId", o_.buildId)
        .S("build", o_.build)
        .S("pins", o_.pinsDetail)
        .N("pinsScanMs", o_.pinsScanMs)
        .N("queuedEvents", (double)events_.size())
        .N("droppedEvents", (double)dropped_)
        .N("chatSent", (double)chatSent_)
        .N("chatFailed", (double)chatFailed_)
        .N("lastChatGameThreadMs", lastChatMs_)
        .Raw("reads", o_.readsHealth ? o_.readsHealth() : std::string("null"))
        .Raw("mutations", mutations_ ? mutations_->HealthJson() : "null")
        .Raw("gameThread", GtStats::HealthJson())
        .Done();
}

}  // namespace conan
