#include "native/bridge.h"

#include "native/capabilities.h"
#include "native/json_util.h"
#include "native/mapping.h"

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cstdlib>
#include <optional>
#include <random>
#include <set>

namespace native {

namespace {

std::shared_ptr<const std::string> Text(std::string s) { return std::make_shared<const std::string>(std::move(s)); }

bool IsConnectionType(const std::string& t) { return t == "player-connected" || t == "player-disconnected"; }

// Actions whose protocol 1 answer is payload null (the reference protocol's void actions).
bool IsVoidAction(const std::string& a) {
    return a == "giveItem" || a == "sendMessage" || a == "teleportPlayer" || a == "kickPlayer" || a == "banPlayer" ||
           a == "unbanPlayer" || a == "shutdown";
}

std::string RandomStreamId() {
    std::random_device rd;
    unsigned char b[16];
    for (auto& c : b) c = (unsigned char)(rd() & 0xff);
    return UuidFromBytes(b);
}

// Which Takaro account events go to: a digest (FNV-1a 64) of the URL, registration token and identity. Kept
// in the outbox so a change, live or while the server was stopped, never sends one account's events to another.
std::string AccountKey(const std::string& url, const std::string& registration, const std::string& identity) {
    uint64_t h = 1469598103934665603ULL;
    for (const std::string* part : {&url, &registration, &identity}) {
        for (unsigned char c : *part) {
            h ^= c;
            h *= 1099511628211ULL;
        }
        h ^= 0xff;  // field separator
        h *= 1099511628211ULL;
    }
    char buf[20];
    snprintf(buf, sizeof buf, "%016llx", (unsigned long long)h);
    return buf;
}

std::string CursorJson(const SourceCursor& c) {
    return ObjBuilder().S("bootId", c.bootId).Raw("seq", std::to_string(c.seq)).Done();
}

const std::string* GameIdOf(const JsonValue& player) {
    const JsonValue* g = player.get("gameId");
    return g && g->type == JsonValue::String && !g->str.empty() ? &g->str : nullptr;
}

// One game-thread read for everybody. A player without a readable position (still spawning) is left out, so they never
// hold back the others.
ActionOutcome ReadPositionBatch(GameApi& game) {
    ActionOutcome out;
    GameResponse response = game.Call("GET", "/players/positions", "");
    JsonValue list;
    if (response.status != 200 || !ParseJson(response.body, list) || list.type != JsonValue::Array) return out;
    JsonValue positions = JArr();
    std::set<std::string> seen;
    for (const JsonValue& player : list.arr) {
        const std::string* id = GameIdOf(player);
        if (!id || seen.count(*id) || positions.arr.size() >= 1000) continue;
        try {
            JsonValue entry = JObj();
            JsonValue position = MapPosition(&player);
            Put(position, "dimension", JStr(kMapDimensionId));  // as getPlayerLocation answers on protocol v1
            Put(entry, "gameId", JStr(*id));
            Put(entry, "position", std::move(position));
            positions.arr.push_back(std::move(entry));
            seen.insert(*id);
        } catch (const std::exception&) {
        }
    }
    out.ok = true;
    out.payload = JObj();
    Put(out.payload, "positions", std::move(positions));
    return out;
}

// Long base64url runs (JWTs, keys) never reach a log line.
std::string ScrubSecrets(std::string t) {
    std::string out;
    size_t i = 0;
    while (i < t.size()) {
        size_t j = i;
        while (j < t.size() && (isalnum((unsigned char)t[j]) || t[j] == '-' || t[j] == '_' || t[j] == '.')) j++;
        if (j - i >= 40) out += "<redacted>";
        else out.append(t, i, j - i);
        if (j < t.size()) out += t[j];
        i = j + 1;
    }
    return out;
}

}  // namespace

std::string IdentifyErrorSummary(const JsonValue* error, int& httpStatus) {
    httpStatus = 0;
    if (!error) return "unknown error";
    std::string name, message;
    if (error->type == JsonValue::String) {
        message = error->str;
    } else if (error->type == JsonValue::Object) {
        name = Str(error->get("name")).value_or("");
        message = Str(error->get("message")).value_or("");
        for (const char* key : {"http", "status", "statusCode"}) {
            auto n = Num(error->get(key));
            if (n && *n >= 100 && *n < 600) {
                httpStatus = (int)*n;
                break;
            }
        }
        if (!httpStatus) {
            auto n = Num(AsRecord(error->get("response")).get("status"));
            if (n && *n >= 100 && *n < 600) httpStatus = (int)*n;
        }
    } else {
        message = "unexpected error value";
    }
    if (!httpStatus) {
        size_t p = message.find("status code ");
        if (p != std::string::npos) httpStatus = atoi(message.c_str() + p + 12);
        if (httpStatus < 100 || httpStatus >= 600) httpStatus = 0;
    }
    if (message.size() > 200) message.resize(200);
    std::string out = name.empty() ? message : message.empty() ? name : name + ": " + message;
    if (out.empty()) out = "no message";
    if (httpStatus) out += " (HTTP " + std::to_string(httpStatus) + ")";
    return ScrubSecrets(out);
}

Bridge::Bridge(BridgeOptions o) : o_(std::move(o)), tailer_(o_.config.logFile) {
    if (!o_.steadyMs)
        o_.steadyMs = [] {
            return (int64_t)std::chrono::duration_cast<std::chrono::milliseconds>(
                       std::chrono::steady_clock::now().time_since_epoch())
                .count();
        };
    if (!o_.wallMs)
        o_.wallMs = [] {
            return (int64_t)std::chrono::duration_cast<std::chrono::milliseconds>(
                       std::chrono::system_clock::now().time_since_epoch())
                .count();
        };
    if (!o_.newStreamId) o_.newStreamId = RandomStreamId;
    serverChatName_ = o_.config.serverChatName;
}

Bridge::~Bridge() { Stop(); }

bool Bridge::Start() {
    if (started_.exchange(true)) return false;
    stopping_ = false;
    LoadReport rep = o_.store->Load();
    for (auto& n : rep.notes) PluginLog("native: state: %s", n.c_str());
    for (auto& kv : o_.store->Errors()) PluginLog("native: state error [%s]: %s", kv.first.c_str(), kv.second.c_str());
    RecoverBanIntents();
    accountKey_ = AccountKey(o_.config.url, o_.config.registrationToken, o_.config.identityToken);
    collecting_ = !o_.config.registrationToken.empty();
    skipBacklog_ = o_.skipRingBacklog;
    if (o_.store->OutboxUsable()) {
        OutboxState& ob = o_.store->Outbox();
        if (ob.account.empty()) {
            ob.account = accountKey_;  // an outbox from before the account was recorded: it is this one's
            outboxDirty_ = true;
        } else if (ob.account != accountKey_) {
            ResetForAccount("the Takaro URL, registration token or identity changed while the server was stopped");
        }
    }
    if (o_.store->OutboxUsable() && o_.store->Outbox().streamId.empty()) {
        o_.store->Outbox().streamId = o_.newStreamId();
        outboxDirty_ = true;
    }
    reconcilePending_ = true;
    int64_t now = o_.steadyMs();
    startMs_ = now;
    nextPoll_ = nextHealth_ = nextBanCheck_ = now;
    nextReconcile_ = now + o_.reconcileIntervalMs;
    FlushState(now, true);
    Publish();
    thread_ = std::thread(&Bridge::Loop, this);
    for (unsigned i = 0; i < std::max(1u, o_.config.actionWorkers); i++) workers_.emplace_back(&Bridge::WorkerLoop, this);
    if (o_.transport) o_.transport->Start([this](Notice&& n) { return OnNotice(std::move(n)); });
    return true;
}

void Bridge::Stop() {
    if (!started_) return;
    if (o_.transport) o_.transport->Stop();
    {
        std::lock_guard<std::mutex> g(mu_);
        stopping_ = true;
    }
    cv_.notify_all();
    jobCv_.notify_all();
    if (thread_.joinable()) thread_.join();
    for (auto& w : workers_)
        if (w.joinable()) w.join();
    workers_.clear();
    started_ = false;
}

bool Bridge::OnNotice(Notice&& n) {
    {
        std::lock_guard<std::mutex> g(mu_);
        // Only inbound messages count against the bound; lifecycle and confirmation notices are tiny and must not be lost.
        if (n.type == NoticeType::Frame &&
            (notices_.size() >= kMaxNotices || noticeBytes_ + n.text.size() > kMaxNoticeBytes)) {
            noticeOverflows_++;
            return false;
        }
        noticeBytes_ += n.text.size();
        notices_.push_back(std::move(n));
    }
    cv_.notify_one();
    return true;
}

void Bridge::Reconfigure(const LiveSettings& s, bool connect) {
    {
        std::lock_guard<std::mutex> g(mu_);
        settingsPending_ = true;
        pendingSettings_ = s;
        pendingConnect_ = connect;
    }
    cv_.notify_one();
}

void Bridge::SetServerChatName(const std::string& name) {
    std::lock_guard<std::mutex> g(mu_);
    serverChatName_ = name;
}

void Bridge::ApplyPendingSettings() {
    LiveSettings s;
    bool connect;
    {
        std::lock_guard<std::mutex> g(mu_);
        if (!settingsPending_) return;
        settingsPending_ = false;
        s = pendingSettings_;
        connect = pendingConnect_;
    }
    for (const std::string* old : {&o_.config.identityToken, &o_.config.registrationToken})
        if (!old->empty() && std::find(oldSecrets_.begin(), oldSecrets_.end(), *old) == oldSecrets_.end())
            oldSecrets_.push_back(*old);
    o_.config.url = s.url;
    o_.config.identityToken = s.identityToken;
    o_.config.registrationToken = s.registrationToken;
    o_.config.serverName = s.serverName;
    o_.config.protocolV1 = s.protocolV1;
    lastIdentifyError_.clear();
    PluginLog("native: new connection settings; %s", connect ? "reconnecting now" : "disconnecting until they allow connecting");
    // Events are collected only for an account that can be connected to; what happens in between is never sent.
    collecting_ = connect && !s.registrationToken.empty();
    std::string key = AccountKey(s.url, s.registrationToken, s.identityToken);
    if (key != accountKey_) {
        accountKey_ = key;
        ResetForAccount("the Takaro URL, registration token or identity changed");
        skipBacklog_ = true;
    }
    if (o_.transport) o_.transport->Retarget(s.url, connect);
}

void Bridge::ResetForAccount(const std::string& why) {
    size_t dropped = 0;
    if (o_.store->OutboxUsable()) {
        OutboxState& ob = o_.store->Outbox();
        dropped = ob.pending.size();
        ob.pending.clear();
        ob.pendingBytes = 0;
        ob.streamId = o_.newStreamId();  // ids keep counting up; Takaro reads a new stream from its first seq
        ob.account = accountKey_;
        outboxDirty_ = true;
    }
    lastQueuedId_ = 0;
    positionBatchStream_ = RandomStreamId();
    positionBatchSeq_ = 0;
    positionBatchAwaitingAck_ = false;
    o_.store->Positions().clear();
    positionAt_.clear();
    positionsDirty_ = true;
    windows_.clear();
    missingStrikes_.clear();
    // Who is online stays true (deferred bans need it), but only as the game sees it now: a player who left while
    // the old account was connected must not turn into a disconnect for the new one.
    auto& online = o_.store->Online();
    online.clear();
    if (started_ && thread_.joinable()) {
        GameResponse r = o_.game->Call("GET", "/players", "");
        JsonValue players;
        if (r.status == 200 && ParseJson(r.body, players) && players.type == JsonValue::Array) {
            for (auto& p : players.arr) {
                try {
                    online.push_back(MapPlayer(&p));
                } catch (const std::exception&) {
                }
            }
        }
    }
    onlineDirty_ = true;
    viewDirty_ = true;
    PluginLog("native: %s: dropped %llu unsent events and the cached player positions; new event stream",
              why.c_str(), (unsigned long long)dropped);
}

std::string Bridge::HealthJson() const {
    std::lock_guard<std::mutex> g(healthMu_);
    return health_;
}

// ------------------------------------------------------------------------------------------------ loop

void Bridge::Loop() {
    while (!stopping_) {
        std::vector<Notice> batch;
        std::vector<std::shared_ptr<Job>> done;
        {
            std::unique_lock<std::mutex> l(mu_);
            cv_.wait_for(l, std::chrono::milliseconds(50), [&] {
                return stopping_ || settingsPending_ || !notices_.empty() || !completions_.empty();
            });
            if (stopping_) break;
            while (!notices_.empty() && batch.size() < kNoticeBatch) {
                noticeBytes_ -= notices_.front().text.size();
                batch.push_back(std::move(notices_.front()));
                notices_.pop_front();
            }
            done.assign(completions_.begin(), completions_.end());
            completions_.clear();
        }
        ApplyPendingSettings();
        for (auto& n : batch) HandleNotice(n);
        for (auto& j : done) Complete(j);
        int64_t now = o_.steadyMs();
        CheckDeadlines(now);
        if (now >= nextHealth_) {
            if (open_ && identifyHeld_)
                ReleaseIdentify(now);
            else
                RefreshHealth(now);
            nextHealth_ = now + (identifyHeld_ ? std::min<int64_t>(1000, o_.healthIntervalMs) : o_.healthIntervalMs);
        }
        if (now >= nextPoll_) {
            PollEvents(now);
            PollTail(now);
            nextPoll_ = now + o_.config.pollIntervalMs;
        }
        if (reconcilePending_ || now >= nextReconcile_) Reconcile(reconcilePending_, now);
        if (now >= nextBanCheck_) CheckTimedBans(now);
        if (now >= nextSample_) SamplePositions(now);
        if (now >= nextPositionBatch_) SchedulePositionBatch(now);
        DeliverEvents(now);
        FlushState(now, false);
        if (now >= nextPublish_) {
            Publish();
            nextPublish_ = now + 500;
        }
    }
    FlushState(o_.steadyMs(), true);
    Publish();
}

void Bridge::WorkerLoop() {
    for (;;) {
        std::shared_ptr<Job> job;
        {
            std::unique_lock<std::mutex> l(mu_);
            jobCv_.wait(l, [&] { return stopping_ || !jobQueue_.empty(); });
            if (stopping_) return;
            job = jobQueue_.front();
            jobQueue_.pop_front();
        }
        int expected = kQueued;
        if (!job->state.compare_exchange_strong(expected, kRunning)) continue;  // cancelled before it started
        job->startedMs = o_.steadyMs();
        if (job->positionBatch)
            job->outcome = ReadPositionBatch(*o_.game);
        else if (job->expiry)
            job->outcome = ExpireTimedBan(*o_.game, job->expiryGameId);
        else
            job->outcome = ExecuteAction(*o_.game, job->action, job->args, *job->view, o_.wallMs());
        job->finishedMs = o_.steadyMs();
        job->state = kDone;
        {
            std::lock_guard<std::mutex> g(mu_);
            completions_.push_back(job);
        }
        cv_.notify_one();
    }
}

// ------------------------------------------------------------------------------------------------ notices

void Bridge::HandleNotice(Notice& n) {
    switch (n.type) {
        case NoticeType::Open: {
            epoch_ = n.epoch;
            open_ = true;
            identified_ = false;
            protocol_ = 0;
            positionBatchAwaitingAck_ = false;
            positionBatchInFlight_ = false;
            positionBatchStream_ = RandomStreamId();
            positionBatchSeq_ = 0;
            lastQueuedId_ = 0;  // everything unconfirmed goes out again on this connection
            pendingIds_.clear();
            recentIds_.clear();
            recentIdSet_.clear();
            identifyHeld_ = false;
            {
                int64_t now = o_.steadyMs();
                RefreshHealth(now);
                if (!starting_.empty() && now < startMs_ + o_.startupHoldMs) {
                    identifyHeld_ = true;
                    PluginLog("native: Takaro WebSocket open (epoch %llu); identify waits for the game world to run "
                              "(starting: %s; at most %llds more)",
                              (unsigned long long)n.epoch, starting_.c_str(),
                              (long long)((startMs_ + o_.startupHoldMs - now) / 1000));
                    break;
                }
            }
            PluginLog("native: Takaro WebSocket open (epoch %llu), sending identify", (unsigned long long)n.epoch);
            SendIdentify(n.epoch);
            break;
        }
        case NoticeType::Frame:
            if (n.epoch == epoch_ && open_) HandleFrame(n.epoch, n.text);
            break;
        case NoticeType::Confirmed:
            // Protocol 1 confirms events with eventAck; the transport's ping watermark only counts on protocol 0.
            if (n.epoch == epoch_ && open_ && protocol_ == 0) {
                size_t k = o_.store->ConfirmThrough(n.outboxId);
                if (k) outboxDirty_ = true;
            }
            break;
        case NoticeType::Closed: {
            if (n.epoch != epoch_) break;
            open_ = false;
            identified_ = false;
            identifyHeld_ = false;
            protocol_ = 0;
            gameServerId_.clear();
            PluginLog("native: Takaro WebSocket closed (epoch %llu): %s", (unsigned long long)n.epoch,
                      Redact(n.text).c_str());
            // Unstarted requests of the dead connection can never be answered: cancel them.
            for (auto it = inflight_.begin(); it != inflight_.end();) {
                auto& job = it->second;
                int expected = kQueued;
                if (!job->expiry && !job->sample && !job->deferred && job->epoch == n.epoch &&
                    job->state.compare_exchange_strong(expected, kCancelled)) {
                    if (!job->intentId.empty()) {
                        auto& intents = o_.store->BanIntents();
                        intents.erase(std::remove_if(intents.begin(), intents.end(),
                                                     [&](const JsonValue& v) {
                                                         const JsonValue* id = v.get("id");
                                                         return id && id->str == job->intentId;
                                                     }),
                                      intents.end());
                        o_.store->SaveBanIntents();
                    }
                    it = inflight_.erase(it);
                } else {
                    ++it;
                }
            }
            break;
        }
        case NoticeType::Error:
            lastError_ = Redact(n.text);
            break;
    }
}

void Bridge::SendIdentify(uint64_t epoch) {
    auto st = o_.transport->Queue({FrameKind::Control,
                                   Text(CreateIdentify(o_.config.identityToken, o_.config.registrationToken,
                                                       o_.config.serverName,
                                                       o_.config.protocolV1 ? CapabilityManifestJson(o_.gameVersion) : "")),
                                   epoch, 0});
    if (st != QueueStatus::Accepted) o_.transport->RequestClose(epoch, "identify not queued");
}

// Called about once a second while identify is held: identify as soon as nothing is starting any more, or when the
// hold runs out (then testReachability names what is still not running, which by then is a real problem).
void Bridge::ReleaseIdentify(int64_t now) {
    RefreshHealth(now);
    bool expired = now >= startMs_ + o_.startupHoldMs;
    if (!starting_.empty() && !expired) return;
    identifyHeld_ = false;
    if (starting_.empty())
        PluginLog("native: the game world runs; sending identify (epoch %llu)", (unsigned long long)epoch_);
    else
        PluginLog("native: still starting after %llds (%s); sending identify anyway (epoch %llu)",
                  (long long)(o_.startupHoldMs / 1000), starting_.c_str(), (unsigned long long)epoch_);
    SendIdentify(epoch_);
}

void Bridge::HandleFrame(uint64_t epoch, const std::string& text) {
    JsonValue msg;
    if (text.size() > kMaxInboundBytes || !ParseJson(text, msg) || msg.type != JsonValue::Object) {
        if (malformed_++ < 5 || malformed_ % 100 == 0)
            PluginLog("native: ignoring invalid Takaro message (%zu bytes, malformed/too deep/too large)", text.size());
        return;
    }
    const JsonValue* t = msg.get("type");
    std::string type = t && t->type == JsonValue::String ? t->str : "";
    if (type == "request") {
        HandleRequest(epoch, msg);
    } else if (type == "ping") {
        auto st = o_.transport->Queue({FrameKind::Control, Text("{\"type\":\"pong\"}"), epoch, 0});
        if (st != QueueStatus::Accepted) o_.transport->RequestClose(epoch, "control queue full");
    } else if (type == "pong") {
        // heartbeat bookkeeping happens in the transport
    } else if (type == "identifyResponse") {
        const JsonValue& payload = AsRecord(msg.get("payload"));
        // protocol 1 failures carry a top-level error {code, message}; protocol 0 ones payload.error
        const JsonValue* error = Truthy(msg.get("error")) ? msg.get("error") : payload.get("error");
        if (Truthy(error)) {
            identifyErrors_++;
            int status = 0;
            lastIdentifyError_ = Redact(IdentifyErrorSummary(error, status));
            if (auto code = Str(AsRecord(error).get("code"))) lastIdentifyError_ = *code + ": " + lastIdentifyError_;
            PluginLog("native: Takaro identify failed: %s", lastIdentifyError_.c_str());
            o_.transport->RequestClose(epoch, "identify rejected");
            if (o_.onIdentifyRejected) o_.onIdentifyRejected(lastIdentifyError_, status);
            return;
        }
        identified_ = true;
        lastIdentifyError_.clear();
        // Takaro without protocol 1 sends no protocolVersion: that is protocol 0.
        auto pv = Num(payload.get("protocolVersion"));
        protocol_ = o_.config.protocolV1 && pv && *pv >= 1 ? 1 : 0;
        nextPositionBatch_ = o_.steadyMs() + kPositionIntervalMs;
        auto gs = Str(payload.get("gameServerId"));
        if (!gs) gs = Str(AsRecord(payload.get("server")).get("id"));
        gameServerId_ = gs.value_or("");
        o_.transport->MarkIdentified(epoch);
        PluginLog("native: identified with Takaro%s%s, protocol %d", gameServerId_.empty() ? "" : " gameServerId=",
                  gameServerId_.c_str(), protocol_);
        if (o_.onIdentified)
            o_.onIdentified({o_.config.url, o_.config.registrationToken, o_.config.identityToken, o_.config.serverName});
    } else if (type == "eventAck") {
        HandleEventAck(msg);
    } else if (type == "eventError") {
        eventErrors_++;
        const JsonValue& error = AsRecord(msg.get("error"));
        const JsonValue& p = AsRecord(msg.get("payload"));
        if (Str(p.get("streamId")).value_or("") == positionBatchStream_ &&
            Num(p.get("seq")).value_or(0) == (double)positionBatchSeq_) {
            positionBatchAwaitingAck_ = false;
            nextPositionBatch_ = o_.steadyMs() + kPositionIntervalMs;
        }
        lastEventError_ = Str(error.get("code")).value_or("?") + ": " + Str(error.get("message")).value_or("") +
                          " (seq " + (p.get("seq") ? JsString(p.get("seq")) : std::string("?")) + ")";
        PluginLog("native: Takaro rejected an event: %s", Redact(lastEventError_).c_str());
    } else if (type == "capabilitiesResponse") {
        if (Truthy(msg.get("error"))) {
            int status = 0;
            PluginLog("native: Takaro refused the capability manifest: %s",
                      Redact(IdentifyErrorSummary(msg.get("error"), status)).c_str());
        }
    } else if (type == "connected") {
        clientId_ = Str(AsRecord(msg.get("payload")).get("clientId")).value_or("");
        PluginLog("native: Takaro confirmed WebSocket connection");
    } else if (type == "error") {
        const JsonValue* p = msg.get("payload");
        if (!p || p->type == JsonValue::Null) p = msg.get("error");
        int status = 0;
        const JsonValue& rec = AsRecord(p);
        std::string summary = Redact(IdentifyErrorSummary(rec.type == JsonValue::Object && rec.get("error") ? rec.get("error") : p, status));
        lastError_ = "Takaro error: " + summary;
        PluginLog("native: %s", lastError_.c_str());
        // Before identify succeeds, an error message is Takaro refusing this server.
        if (!identified_ && o_.onIdentifyRejected) o_.onIdentifyRejected(summary, status);
    }
}

void Bridge::HandleRequest(uint64_t epoch, const JsonValue& msg) {
    requests_++;
    const JsonValue* rid = msg.get("requestId");
    std::string id = rid && rid->type == JsonValue::String ? rid->str : rid && rid->type == JsonValue::Number ? JsString(rid) : "";
    if (id.empty()) {
        PluginLog("native: ignoring Takaro request without requestId");
        return;
    }
    if (id.size() > kMaxRequestIdBytes) {
        oversizeIds_++;
        PluginLog("native: ignoring Takaro request with a %zu-byte requestId (max %zu)", id.size(), kMaxRequestIdBytes);
        return;
    }
    const JsonValue& payload = AsRecord(msg.get("payload"));
    const JsonValue* a = payload.get("action");
    std::string action = a && a->type == JsonValue::String ? a->str : "";
    lastRequestAction_ = action.substr(0, 64);
    auto fail = [&](const std::string& text, const char* code = "invalid_args") {
        errorResponses_++;
        PluginLog("native: Takaro request %s failed: %s", id.c_str(), text.c_str());
        SendResponse(epoch, FrameKind::CriticalResponse, ErrorFrame(id, code, text));
    };
    if (pendingIds_.count(id) || recentIdSet_.count(id)) {
        duplicates_++;
        fail("duplicate requestId");
        return;
    }
    auto remember = [&] {
        recentIds_.push_back(id);
        recentIdSet_.insert(id);
        if (recentIds_.size() > 1024) {
            recentIdSet_.erase(recentIds_.front());
            recentIds_.pop_front();
        }
    };
    if (action.empty()) {
        remember();
        fail("Takaro request missing action");
        return;
    }
    size_t userJobs = 0;
    for (auto& kv : inflight_) userJobs += !kv.second->expiry && !kv.second->sample && !kv.second->positionBatch;
    if (userJobs >= kMaxPendingActions) {
        overloads_++;
        remember();
        fail("native action queue overloaded", "internal");
        return;
    }
    const JsonValue* rawArgs = payload.get("args");
    if (rawArgs && rawArgs->type == JsonValue::String && JsonDepthExceeds(rawArgs->str, 64)) {
        remember();
        fail("request args exceed JSON nesting depth 64");
        return;
    }
    auto job = std::make_shared<Job>();
    job->id = nextJobId_++;
    job->requestId = id;
    job->action = action;
    job->args = NormalizeArgs(rawArgs);
    job->epoch = epoch;
    job->enqueuedMs = o_.steadyMs();
    job->deadlineMs = job->enqueuedMs + o_.config.actionTimeoutMs;

    if (action == "banPlayer" || action == "unbanPlayer") {
        // Journal the intent durably before the game acts, so a crash between the ban and the timed-ban
        // record is recovered at the next start (RecoverBanIntents).
        std::string gameId;
        try {
            gameId = StripSteamPrefix(PlayerId(job->args));
        } catch (const std::exception&) {
        }
        auto expires = Str(job->args.get("expiresAt"));
        job->intentId = "r" + std::to_string(job->id) + ":" + id;
        JsonValue intent = JObj();
        Put(intent, "id", JStr(job->intentId));
        Put(intent, "op", JStr(action == "banPlayer" ? "ban" : "unban"));
        Put(intent, "gameId", JStr(gameId));
        if (expires) Put(intent, "expiresAt", JStr(*expires));
        if (auto r = Str(job->args.get("reason"))) Put(intent, "reason", JStr(*r));
        Put(intent, "at", JNum((double)o_.wallMs()));
        o_.store->BanIntents().push_back(intent);
        if (!o_.store->SaveBanIntents() && action == "banPlayer" && expires) {
            o_.store->BanIntents().pop_back();
            remember();
            fail("banPlayer refused: the ban-intent journal cannot be written (" +
                     (o_.store->Errors().count("banIntent") ? o_.store->Errors().at("banIntent") : std::string("unknown")) +
                     "), so the expiry could be lost",
                 "game_error");
            return;
        }
    }
    job->view = View();
    pendingIds_.insert(id);
    inflight_[job->id] = job;
    {
        std::lock_guard<std::mutex> g(mu_);
        jobQueue_.push_back(job);
    }
    jobCv_.notify_one();
}

std::string Bridge::OkFrame(const std::string& requestId, const std::string& action, JsonValue payload) const {
    if (protocol_ == 0) {
        if (action == "getPlayers" || action == "getPlayer") StripCharacter(payload);
        return CreateResponse(requestId, payload);
    }
    if (IsVoidAction(action)) payload = JNull();
    if (action == "getPlayerLocation" && payload.type == JsonValue::Object) Put(payload, "dimension", JStr(kMapDimensionId));
    return CreateResponseV1(requestId, payload);
}

std::string Bridge::ErrorFrame(const std::string& requestId, const std::string& code, const std::string& message) const {
    return protocol_ == 0 ? CreateErrorResponse(requestId, message) : CreateErrorResponseV1(requestId, code, message);
}

void Bridge::HandleEventAck(const JsonValue& msg) {
    const JsonValue& p = AsRecord(msg.get("payload"));
    auto stream = Str(p.get("streamId"));
    auto upTo = Num(p.get("upTo"));
    if (protocol_ >= 1 && stream && *stream == positionBatchStream_ && upTo &&
        positionBatchAwaitingAck_ && *upTo == (double)positionBatchSeq_) {
        positionBatchAwaitingAck_ = false;
        nextPositionBatch_ = o_.steadyMs() + kPositionIntervalMs;
        if (o_.config.logFrames) PluginLog("native: position snapshot acknowledged seq %llu", (unsigned long long)positionBatchSeq_);
        return;
    }
    if (protocol_ == 0 || !stream || !upTo || *upTo < 1 || !o_.store->OutboxUsable()) return;
    if (*stream != o_.store->Outbox().streamId) return;  // an ack for a stream of an earlier outbox
    eventAcks_++;
    if (o_.store->ConfirmThrough((uint64_t)*upTo)) outboxDirty_ = true;
}

void Bridge::SendResponse(uint64_t epoch, FrameKind kind, const std::string& frame) {
    if (!open_ || epoch != epoch_) {
        droppedResponses_++;
        return;
    }
    QueueStatus st = o_.transport->Queue({kind, Text(frame), epoch, 0});
    if (st == QueueStatus::Accepted) {
        responses_++;
        if (o_.config.logFrames) PluginLog("native: frame out %s", frame.c_str());
        return;
    }
    droppedResponses_++;
    PluginLog("native: response not queued (%s)", QueueStatusName(st));
    if (st == QueueStatus::Full) {
        overloads_++;
        o_.transport->RequestClose(epoch, "response queue full");
    }
}

// ------------------------------------------------------------------------------------------------ actions

std::shared_ptr<const ActionView> Bridge::View() {
    std::string chatName;
    {
        std::lock_guard<std::mutex> g(mu_);
        chatName = serverChatName_;
    }
    if (view_ && view_->serverChatName != chatName) viewDirty_ = true;
    if (viewDirty_ || !view_) {
        auto v = std::make_shared<ActionView>();
        for (auto& k : o_.store->Known()) {
            JsonValue p = k;
            p.obj.erase(std::remove_if(p.obj.begin(), p.obj.end(), [](const std::pair<std::string, JsonValue>& kv) {
                            return kv.first == "lastSeen";
                        }),
                        p.obj.end());
            v->knownPlayers.push_back(std::move(p));
        }
        v->timedBans = o_.store->TimedBans();
        v->deferredBans = o_.store->DeferredBans();
        v->banStoreError = o_.store->BanStoreError();
        v->mapDir = o_.config.mapDir;
        v->serverChatName = chatName;
        view_ = v;
        viewDirty_ = false;
    }
    if (!tailActive_) return view_;
    // the tail changes the online list without marking the view dirty; this copy only happens while degraded
    auto v = std::make_shared<ActionView>(*view_);
    v->tailOwnsPlayers = true;
    v->tailOnline = o_.store->Online();
    return v;
}

void Bridge::Complete(const std::shared_ptr<Job>& job) {
    inflight_.erase(job->id);
    int64_t now = o_.steadyMs();
    ActionOutcome& out = job->outcome;
    int64_t wall = o_.wallMs();
    if (job->positionBatch) {
        if (job->epoch != epoch_) return;
        positionBatchInFlight_ = false;
        nextPositionBatch_ = now + kPositionIntervalMs;
        if (job->responded || !out.ok || !open_ || !identified_ || protocol_ < 1 || now > job->deadlineMs) return;
        const JsonValue* positions = out.payload.get("positions");
        if (!positions || positions->type != JsonValue::Array) return;
        if (positionBatchStream_.empty()) positionBatchStream_ = RandomStreamId();
        std::string frame = GameEventFrameV1(CreateGameEvent("player-positions", out.payload),
                                             positionBatchStream_, ++positionBatchSeq_);
        if (o_.transport->Queue({FrameKind::Control, Text(frame), epoch_, 0}) == QueueStatus::Accepted) {
            lastPositionBatchSent_ = now;
            positionBatchAwaitingAck_ = true;
            nextPositionBatch_ = now + kPositionIntervalMs;
            if (o_.config.logFrames) PluginLog("native: frame out %s", frame.c_str());
            for (const JsonValue& entry : positions->arr) {
                const std::string* id = GameIdOf(entry);
                if (id) RememberPosition(*id, *entry.get("position"), now);
            }
        }
        return;
    }
    if (job->sample) {
        std::string gid = Str(job->args.get("gameId")).value_or("");
        sampleInFlight_.erase(gid);
        if (out.ok) RememberPosition(gid, out.payload, now);
        return;
    }
    for (auto& kv : out.positions) RememberPosition(kv.first, kv.second, now);

    // State changes first: they happened in the game whether or not anyone still waits for the answer.
    for (auto& p : out.seenPlayers)
        if (o_.store->Remember(p, wall)) knownDirty_ = viewDirty_ = true;
    auto& bans = o_.store->TimedBans();
    auto& deferred = o_.store->DeferredBans();
    // A ban change Takaro asked for that could not be saved: the answer is an error, never ok.
    std::string saveError;
    bool keepIntent = false;
    const bool takaroRequest = !job->expiry && !job->deferred;
    if (out.ok && out.ban.op != BanChange::None && !o_.store->Fenced("deferredBans")) {
        const std::string& gid = out.ban.ban.gameId;
        auto prev = deferred.find(gid);
        std::optional<TimedBan> before;
        if (prev != deferred.end()) before = prev->second;
        bool changed = false;
        if (out.ban.op == BanChange::Defer) {
            deferred[gid] = out.ban.ban;
            changed = true;
            PluginLog("native: %s is offline; ban deferred until they join (%s)", gid.c_str(),
                      out.ban.ban.expiresAt.empty() ? "permanent" : ("until " + out.ban.ban.expiresAt).c_str());
        } else if (!job->expiry && deferred.erase(gid)) {
            changed = true;
            if (job->deferred) {
                appliedDeferredBans_++;
                PluginLog("native: deferred ban for %s applied", gid.c_str());
            }
        }
        if (changed) {
            viewDirty_ = true;
            if (!o_.store->SaveDeferredBans() && takaroRequest) {
                // what is on disk is what holds after a restart: keep memory the same and say so
                if (before)
                    deferred[gid] = *before;
                else
                    deferred.erase(gid);
                saveError = "the deferred-ban store could not be saved (" + StoreError("deferredBans") + ")";
            }
        }
    }
    if (out.ok && out.ban.op != BanChange::None && out.ban.op != BanChange::Defer && !o_.store->Fenced("timedBans")) {
        const std::string& gid = out.ban.ban.gameId;
        if (out.ban.op == BanChange::Upsert) {
            bans[gid] = out.ban.ban;
            PluginLog("native: timed ban for %s until %s", gid.c_str(), out.ban.ban.expiresAt.c_str());
        } else if (!job->expiry) {
            bans.erase(gid);
        } else {
            auto it = bans.find(gid);
            // a newer timed ban set while this unban ran keeps its own record
            if (it != bans.end() && it->second.expiresAtMs <= wall) bans.erase(it);
            expiredBans_++;
            PluginLog("native: timed ban for %s expired; unbanned", gid.c_str());
        }
        if (!o_.store->SaveTimedBans() && takaroRequest) {
            // The game already acted. Memory keeps the change (an expiry still runs while the server does) and the
            // intent stays journalled, so the next start restores the record instead of reading the stale file.
            keepIntent = true;
            if (saveError.empty())
                saveError = std::string(out.ban.op == BanChange::Upsert ? "banned in the game, but" : "done in the game, but") +
                            " the timed-ban store could not be saved (" + StoreError("timedBans") + ")";
        }
        viewDirty_ = true;
    }
    if (job->deferred) {
        std::string gid = Str(job->args.get("gameId")).value_or("");
        deferredInFlight_.erase(gid);
        auto it = deferred.find(gid);
        if (!out.ok && it != deferred.end()) {
            it->second.attempts++;
            int64_t backoff = std::min<int64_t>(5000LL << std::min(it->second.attempts, 6), 300000);
            it->second.nextAttemptMs = now + backoff;
            PluginLog("native: applying the deferred ban for %s failed (attempt %d, retry in %llds): %s", gid.c_str(),
                      it->second.attempts, (long long)(backoff / 1000), out.error.c_str());
        }
        return;
    }
    if (job->expiry) {
        expiryInFlight_.erase(job->expiryGameId);
        if (!out.ok) {
            auto it = bans.find(job->expiryGameId);
            if (it != bans.end()) {
                // Never given up: dropping the record would leave the game ban in place forever.
                it->second.attempts++;
                int64_t backoff = std::min<int64_t>(60000LL << std::min(it->second.attempts, 6), 3600000);
                it->second.nextAttemptMs = now + backoff;
                PluginLog("native: lifting the expired timed ban for %s failed (attempt %d, retry in %llds): %s",
                          job->expiryGameId.c_str(), it->second.attempts, (long long)(backoff / 1000),
                          out.error.c_str());
            }
        }
        return;
    }
    if (!job->intentId.empty() && !keepIntent) {
        auto& intents = o_.store->BanIntents();
        intents.erase(std::remove_if(intents.begin(), intents.end(),
                                     [&](const JsonValue& v) {
                                         const JsonValue* id = v.get("id");
                                         return id && id->str == job->intentId;
                                     }),
                      intents.end());
        o_.store->SaveBanIntents();
    }
    pendingIds_.erase(job->requestId);
    recentIds_.push_back(job->requestId);
    recentIdSet_.insert(job->requestId);
    if (recentIds_.size() > 1024) {
        recentIdSet_.erase(recentIds_.front());
        recentIds_.pop_front();
    }
    if (job->responded) {
        lateResults_++;
        PluginLog("native: late result for %s '%s' discarded (%s)", job->requestId.c_str(), job->action.c_str(),
                  out.ok ? "ok" : out.error.c_str());
        return;
    }
    JsonValue payload = out.payload;
    bool ok = out.ok;
    std::string error = out.error;
    std::string errorCode = out.errorCode;
    if (ok && !saveError.empty()) {
        ok = false;
        errorCode = "game_error";
        error = job->action + ": " + saveError;
    }
    if (job->action == "getPlayerLocation") {
        if (ok) {
            try {
                RememberPosition(PlayerId(job->args), payload, now);
            } catch (const std::exception&) {
                // no identifier: nothing to remember
            }
        } else {
            JsonValue fb;
            if (EventLocationFallback(job->args, now, fb)) {
                PluginLog("native: getPlayerLocation failed during a connect/disconnect event window (%s); answering "
                          "%s so Takaro stores the event",
                          error.c_str(), JsonDump(fb).c_str());
                payload = fb;
                ok = true;
            }
        }
    }
    if (!ok && protocol_ >= 1 && job->action == "getPlayerLocation" && out.errorCode == "not_found") {
        payload = JNull();  // protocol 1: an unknown or offline player has no position
        ok = true;
    }
    if (!ok) {
        errorResponses_++;
        PluginLog("native: Takaro request %s failed: %s", job->requestId.c_str(), error.c_str());
    }
    if (ok && job->action == "shutdown") FlushState(now, true);  // the game quits about 500 ms from now
    maxRequestLatencyMs_ = std::max<int64_t>(maxRequestLatencyMs_, now - job->enqueuedMs);
    SendResponse(job->epoch, FrameKind::Response,
                 ok ? OkFrame(job->requestId, job->action, payload) : ErrorFrame(job->requestId, errorCode, error));
}

void Bridge::CheckDeadlines(int64_t now) {
    for (auto it = inflight_.begin(); it != inflight_.end();) {
        auto job = it->second;
        if (job->positionBatch) {
            if (!job->responded && now > job->deadlineMs) {
                job->responded = true;  // discard a running job's eventual completion
                int expected = kQueued;
                bool neverStarted = job->state.compare_exchange_strong(expected, kCancelled);
                if (job->epoch == epoch_) {
                    positionBatchReadTimeouts_++;
                    PluginLog("native: position snapshot read exceeded %lldms (%s); discarded",
                              (long long)kPositionReadTimeoutMs, neverStarted ? "workers busy" : "still running");
                    if (neverStarted) {
                        positionBatchInFlight_ = false;
                        nextPositionBatch_ = now + kPositionIntervalMs;
                    }
                }
                if (neverStarted) {
                    it = inflight_.erase(it);
                    continue;
                }
            }
            ++it;
            continue;  // internal work has no Takaro requestId or response
        }
        if (job->expiry || job->sample || job->deferred || job->responded || now <= job->deadlineMs) {
            ++it;
            continue;
        }
        timeouts_++;
        int expected = kQueued;
        bool neverStarted = job->state.compare_exchange_strong(expected, kCancelled);
        std::string error = neverStarted ? "Enshrouded connector did not start '" + job->action + "' within " +
                                               std::to_string(o_.config.actionTimeoutMs) + "ms (action workers busy)"
                                         : "Enshrouded plugin call '" + job->action + "' timed out after " +
                                               std::to_string(o_.config.actionTimeoutMs) + "ms";
        JsonValue fb;
        bool fallback = job->action == "getPlayerLocation" && EventLocationFallback(job->args, now, fb);
        errorResponses_ += !fallback;
        PluginLog("native: Takaro request %s: %s", job->requestId.c_str(), error.c_str());
        SendResponse(job->epoch, FrameKind::CriticalResponse,
                     fallback ? OkFrame(job->requestId, job->action, fb) : ErrorFrame(job->requestId, "game_error", error));
        job->responded = true;
        pendingIds_.erase(job->requestId);
        if (neverStarted) {
            if (!job->intentId.empty()) {
                auto& intents = o_.store->BanIntents();
                intents.erase(std::remove_if(intents.begin(), intents.end(),
                                             [&](const JsonValue& v) {
                                                 const JsonValue* id = v.get("id");
                                                 return id && id->str == job->intentId;
                                             }),
                              intents.end());
                o_.store->SaveBanIntents();
            }
            it = inflight_.erase(it);
        } else {
            ++it;  // keep it: its completion still records state changes
        }
    }
}

void Bridge::RememberPosition(const std::string& gameId, const JsonValue& position, int64_t now) {
    const JsonValue* x = position.get("x");
    const JsonValue* y = position.get("y");
    const JsonValue* z = position.get("z");
    if (gameId.empty() || !x || !y || !z || x->type != JsonValue::Number || y->type != JsonValue::Number ||
        z->type != JsonValue::Number)
        return;
    JsonValue pos = JObj();
    Put(pos, "x", *x);
    Put(pos, "y", *y);
    Put(pos, "z", *z);
    Put(pos, "at", JNum((double)o_.wallMs()));
    auto& positions = o_.store->Positions();
    positions[gameId] = pos;
    positionAt_[gameId] = now;
    while (positions.size() > kMaxPositions) {
        auto oldest = std::min_element(positions.begin(), positions.end(), [](const auto& a, const auto& b) {
            return Num(a.second.get("at")).value_or(0) < Num(b.second.get("at")).value_or(0);
        });
        positionAt_.erase(oldest->first);
        positions.erase(oldest);
    }
    positionsDirty_ = true;
}

// One game-thread read per online player whose position is older than positionSampleMs, on an action worker.
void Bridge::SamplePositions(int64_t now) {
    nextSample_ = now + std::max<int64_t>(1000, o_.positionSampleMs / 2);
    if (o_.positionSampleMs <= 0 || !healthKnown_) return;
    for (auto& player : o_.store->Online()) {
        const std::string* gid = GameIdOf(player);
        if (!gid || sampleInFlight_.count(*gid)) continue;
        auto at = positionAt_.find(*gid);
        if (at != positionAt_.end() && now - at->second < o_.positionSampleMs) continue;
        auto job = std::make_shared<Job>();
        job->id = nextJobId_++;
        job->sample = true;
        job->action = "getPlayerLocation";
        job->args = JObj();
        Put(job->args, "gameId", JStr(*gid));
        job->deadlineMs = now + 60000;
        job->view = View();
        job->enqueuedMs = now;
        sampleInFlight_.insert(*gid);
        inflight_[job->id] = job;
        {
            std::lock_guard<std::mutex> g(mu_);
            jobQueue_.push_back(job);
        }
        jobCv_.notify_one();
    }
}

void Bridge::SchedulePositionBatch(int64_t now) {
    nextPositionBatch_ = now + kPositionIntervalMs;
    if (positionBatchAwaitingAck_) {
        if (now - lastPositionBatchSent_ >= kPositionAckTimeoutMs)
            o_.transport->RequestClose(epoch_, "position snapshot acknowledgement timed out");
        return;
    }
    if (positionBatchInFlight_ || !open_ || !identified_ || protocol_ < 1 || !healthKnown_) return;
    auto job = std::make_shared<Job>();
    job->id = nextJobId_++;
    job->positionBatch = true;
    job->deadlineMs = now + kPositionReadTimeoutMs;
    job->epoch = epoch_;
    job->enqueuedMs = now;
    positionBatchInFlight_ = true;
    inflight_[job->id] = job;
    {
        std::lock_guard<std::mutex> g(mu_);
        jobQueue_.push_back(job);
    }
    jobCv_.notify_one();
}

void Bridge::NoteConnectionEvent(const std::string& type, const JsonValue& data, int64_t nowMs) {
    if (!IsConnectionType(type)) return;
    const JsonValue& player = AsRecord(data.get("player"));
    for (auto* key : {"gameId", "steamId"}) {
        const JsonValue* v = player.get(key);
        if (v && v->type == JsonValue::String && !v->str.empty()) windows_[v->str] = nowMs + kLocationFallbackMs;
    }
}

bool Bridge::EventLocationFallback(const JsonValue& args, int64_t nowMs, JsonValue& out) {
    std::string id;
    try {
        id = PlayerId(args);
    } catch (const std::exception&) {
        return false;
    }
    auto it = windows_.find(id);
    if (it == windows_.end()) return false;
    if (it->second < nowMs) {
        windows_.erase(it);
        return false;
    }
    // Only a position the player really had; without one Takaro gets the plugin's own answer (protocol 1: null).
    auto pos = o_.store->Positions().find(id);
    if (pos == o_.store->Positions().end()) return false;
    out = JObj();
    for (auto* k : {"x", "y", "z"}) Put(out, k, *pos->second.get(k));
    return true;
}

// ------------------------------------------------------------------------------------------------ events

void Bridge::PollEvents(int64_t now) {
    if (!o_.store->OutboxUsable()) return;
    OutboxState& ob = o_.store->Outbox();
    // skipping reads the whole ring (5000 events at most) in one go
    for (int round = 0; round < (skipBacklog_ ? 16 : 8); round++) {
        GameResponse r = o_.game->Call("GET", "/events?since=" + std::to_string(ob.scan.seq) + "&limit=512", "");
        JsonValue v;
        if (r.status != 200 || !ParseJson(r.body, v) || v.type != JsonValue::Object) {
            lastError_ = "plugin /events failed (HTTP " + std::to_string(r.status) + ")";
            return;
        }
        std::string boot = Str(v.get("bootId")).value_or("");
        if (!boot.empty() && boot != ob.scan.bootId) {
            if (!ob.scan.bootId.empty()) {
                PluginLog("native: plugin reports a new server process (bootId %s -> %s); reconciling online players",
                          ob.scan.bootId.c_str(), boot.c_str());
                reconcilePending_ = true;
            }
            ob.scan = {boot, 0};
            outboxDirty_ = true;
            continue;
        }
        const JsonValue* events = v.get("events");
        if (!events || events->type != JsonValue::Array || events->arr.empty()) {
            if (skipBacklog_) PluginLog("native: skipped the plugin events recorded before this Takaro account");
            skipBacklog_ = false;
            return;
        }
        const JsonValue* truncated = v.get("truncated");
        if (truncated && truncated->type == JsonValue::Bool && truncated->b) {
            auto first = Num(events->arr.front().get("seq"));
            if (first && *first > (double)ob.scan.seq + 1) {
                uint64_t gap = (uint64_t)*first - ob.scan.seq - 1;
                ringGaps_ += gap;
                PluginLog("native: %llu plugin events were overwritten in the ring before they could be read",
                          (unsigned long long)gap);
            }
        }
        for (auto& e : events->arr) {
            auto seqNum = Num(e.get("seq"));
            if (!seqNum) continue;
            uint64_t seq = (uint64_t)*seqNum;
            if (seq <= ob.scan.seq) continue;
            const JsonValue* t = e.get("type");
            std::string type = t && t->type == JsonValue::String ? t->str : "";
            std::optional<MappedEvent> mapped;
            try {
                mapped = MapPluginEvent(type, e.get("data"));
            } catch (const std::exception& ex) {
                eventsMalformed_++;
                PluginLog("native: dropping malformed plugin event seq=%llu: %s", (unsigned long long)seq, ex.what());
            }
            if (mapped && !skipBacklog_ && collecting_) {
                bool suppressed = tailActive_ && IsConnectionType(mapped->type);
                bool filtered = mapped->type == "log" && !ShouldForwardLog(o_.config.logEvents, mapped->data);
                if (!suppressed && !filtered) {
                    AdmitEvent(mapped->type, mapped->data, {boot, seq}, now);
                    if (mapped->type != "log")
                        PluginLog("native: admitted plugin %s: %s", mapped->type.c_str(), JsonDump(mapped->data).c_str());
                }
            }
            ob.scan.seq = seq;
            outboxDirty_ = true;
        }
        if (events->arr.size() < 512) {
            if (skipBacklog_) PluginLog("native: skipped the plugin events recorded before this Takaro account");
            skipBacklog_ = false;
            return;
        }
    }
}

void Bridge::AdmitEvent(const std::string& type, const JsonValue& data, const SourceCursor& source, int64_t now) {
    if (!collecting_) return;  // no Takaro account to send it to
    OutboxState& ob = o_.store->Outbox();
    PendingEvent pe;
    pe.id = ob.nextId++;
    pe.source = source;
    pe.type = type;
    pe.frame = CreateGameEvent(type, data);
    uint64_t lossesBefore = ob.losses;
    o_.store->Admit(std::move(pe));
    if (ob.losses != lossesBefore && (ob.losses < 10 || ob.losses % 500 == 0))
        PluginLog("native: event outbox full; %llu events dropped so far", (unsigned long long)ob.losses);
    eventsAdmitted_++;
    outboxDirty_ = true;
    ObserveConnection(type, data, now);
}

void Bridge::ObserveConnection(const std::string& type, const JsonValue& data, int64_t now) {
    (void)now;
    if (!IsConnectionType(type)) return;
    const JsonValue& player = AsRecord(data.get("player"));
    const std::string* gid = GameIdOf(player);
    if (!gid) return;
    auto& online = o_.store->Online();
    online.erase(std::remove_if(online.begin(), online.end(),
                                [&](const JsonValue& p) {
                                    const std::string* g = GameIdOf(p);
                                    return g && *g == *gid;
                                }),
                 online.end());
    if (type == "player-connected") {
        // a new session: the position of the last one must never answer for this one
        if (o_.store->Positions().erase(*gid)) positionsDirty_ = true;
        positionAt_.erase(*gid);
        online.push_back(player);
        if (o_.store->Remember(player, o_.wallMs())) knownDirty_ = viewDirty_ = true;
    }
    missingStrikes_.erase(*gid);
    onlineDirty_ = true;
}

void Bridge::DeliverEvents(int64_t now) {
    if (!open_ || !identified_ || !o_.store->OutboxUsable()) return;
    auto& pending = o_.store->Outbox().pending;
    auto it = std::upper_bound(pending.begin(), pending.end(), lastQueuedId_,
                               [](uint64_t id, const PendingEvent& e) { return id < e.id; });
    size_t queued = 0;
    const std::string& stream = o_.store->Outbox().streamId;
    for (; it != pending.end() && queued < kNoticeBatch; ++it) {
        bool isLog = it->type == "log";
        if (isLog) {
            while (!logSentAt_.empty() && now - logSentAt_.front() >= o_.logWindowMs) logSentAt_.pop_front();
            if (logSentAt_.size() >= o_.logBudget) break;
        }
        // protocol 1: the same event with (streamId, seq = outbox id), so a resend after a reconnect dedups
        std::string frame = protocol_ >= 1 ? GameEventFrameV1(it->frame, stream, it->id) : EventFrameV0(it->frame);
        if (frame.empty()) {
            PluginLog("native: dropping an unreadable outbox event (id %llu)", (unsigned long long)it->id);
            lastQueuedId_ = it->id;
            continue;
        }
        QueueStatus st = o_.transport->Queue({FrameKind::Event, Text(frame), epoch_, it->id});
        if (st != QueueStatus::Accepted) {
            if (st == QueueStatus::TooLarge) {
                // cannot ever be sent: count it as lost rather than blocking the outbox forever
                PluginLog("native: dropping an event frame too large to send (%zu bytes)", frame.size());
                lastQueuedId_ = it->id;
                continue;
            }
            break;
        }
        lastQueuedId_ = it->id;
        queued++;
        if (isLog) logSentAt_.push_back(now);
        if (o_.config.logFrames) PluginLog("native: frame out %s", frame.c_str());
        eventsQueued_++;
        if (IsConnectionType(it->type)) {
            JsonValue frame;
            if (ParseJson(it->frame, frame))
                NoteConnectionEvent(it->type, AsRecord(AsRecord(frame.get("payload")).get("data")), now);
        }
    }
}

// ------------------------------------------------------------------------------------------------ periodic

void Bridge::Reconcile(bool immediate, int64_t now) {
    nextReconcile_ = now + o_.reconcileIntervalMs;
    if (o_.store->Fenced("online") || !o_.store->OutboxUsable() || !collecting_) {
        reconcilePending_ = false;
        return;
    }
    auto& online = o_.store->Online();
    // the log tail owns joins and leaves while it runs; the plugin's player list is not trustworthy then
    if (online.empty() || tailActive_) {
        reconcilePending_ = false;
        missingStrikes_.clear();
        return;
    }
    GameResponse r = o_.game->Call("GET", "/players", "");
    JsonValue players;
    std::set<std::string> current;
    try {
        if (r.status != 200 || !ParseJson(r.body, players) || players.type != JsonValue::Array)
            throw NativeError(ErrorKind::Plain, "HTTP " + std::to_string(r.status));
        for (auto& p : players.arr) current.insert(MapPlayer(&p).get("gameId")->str);
    } catch (const std::exception& e) {
        PluginLog("native: online reconciliation postponed, plugin getPlayers failed: %s", e.what());
        return;
    }
    std::vector<JsonValue> snapshot = online;
    for (auto& player : snapshot) {
        const std::string* gid = GameIdOf(player);
        if (!gid) continue;
        if (current.count(*gid)) {
            missingStrikes_.erase(*gid);
            continue;
        }
        // periodic check: two misses in a row, so a disconnect already on its way through the ring wins
        if (!immediate && ++missingStrikes_[*gid] < 2) continue;
        JsonValue data = JObj();
        Put(data, "player", player);
        std::string name = Str(player.get("name")).value_or("?");
        PluginLog("native: reconcile: %s (%s) is no longer on the server; queued player-disconnected", name.c_str(),
                  gid->c_str());
        AdmitEvent("player-disconnected", data, {o_.store->Outbox().scan.bootId, 0}, now);
        reconciled_++;
    }
    reconcilePending_ = false;
}

void Bridge::RefreshHealth(int64_t now) {
    (void)now;
    GameResponse r = o_.game->Call("GET", "/health", "");
    JsonValue h;
    bool ok = r.status == 200 && ParseJson(r.body, h) && h.type == JsonValue::Object;
    healthKnown_ = ok;
    pluginStatus_ = ok ? Str(h.get("status")).value_or("") : "unreachable";
    starting_.clear();
    const JsonValue* starting = ok ? h.get("starting") : nullptr;
    if (starting && starting->type == JsonValue::Array)
        for (auto& c : starting->arr)
            if (c.type == JsonValue::String) starting_ += (starting_.empty() ? "" : ", ") + c.str;
    bool want = ShouldTailLog(o_.config.logTail, ok ? &h : nullptr);
    if (want && !tailActive_) {
        PluginLog("native: enabling log-tail fallback for connect/disconnect (%s)", tailer_.File().c_str());
        tailer_.Start();
    } else if (!want && tailActive_) {
        PluginLog("native: plugin connection events healthy; disabling log-tail fallback");
        tailer_.Stop();
    }
    tailActive_ = want;
}

void Bridge::PollTail(int64_t now) {
    if (!tailActive_) return;
    std::string err;
    auto events = tailer_.Poll(&err);
    for (auto& ev : events) {
        const JsonValue& p = AsRecord(ev.data.get("player"));
        PluginLog("native: log tail %s: %s (%s)", ev.type.c_str(), Str(p.get("name")).value_or("?").c_str(),
                  Str(p.get("gameId")).value_or("?").c_str());
        if (!o_.store->OutboxUsable()) continue;
        AdmitEvent(ev.type, ev.data, {o_.store->Outbox().scan.bootId, 0}, now);
        tailEvents_++;
    }
}

void Bridge::CheckTimedBans(int64_t now) {
    nextBanCheck_ = now + o_.banCheckIntervalMs;
    if (!o_.store->BanStoreError().empty()) return;
    int64_t wall = o_.wallMs();
    // Deferred bans: drop the ones whose time ran out while the player stayed away; ban the ones whose player is
    // online now (the game kicks them as it bans them).
    auto& deferred = o_.store->DeferredBans();
    bool dropped = false;
    for (auto it = deferred.begin(); it != deferred.end();) {
        if (it->second.expiresAtMs > 0 && it->second.expiresAtMs <= wall && !deferredInFlight_.count(it->first)) {
            PluginLog("native: deferred ban for %s ran out before they joined", it->first.c_str());
            it = deferred.erase(it);
            dropped = true;
        } else {
            ++it;
        }
    }
    if (dropped) {
        o_.store->SaveDeferredBans();
        viewDirty_ = true;
    }
    for (auto& kv : deferred) {
        TimedBan& b = kv.second;
        if (b.nextAttemptMs > now || deferredInFlight_.count(b.gameId)) continue;
        bool online = false;
        for (auto& p : o_.store->Online()) {
            const std::string* g = GameIdOf(p);
            online = online || (g && *g == b.gameId);
        }
        if (!online) continue;
        auto job = std::make_shared<Job>();
        job->id = nextJobId_++;
        job->deferred = true;
        job->action = "banPlayer";
        ObjBuilder args;
        args.S("gameId", b.gameId);
        if (!b.reason.empty()) args.S("reason", b.reason);
        if (!b.expiresAt.empty()) args.S("expiresAt", b.expiresAt);
        ParseJson(args.Done(), job->args);
        job->deadlineMs = now + 600000;
        job->view = View();
        deferredInFlight_.insert(b.gameId);
        inflight_[job->id] = job;
        {
            std::lock_guard<std::mutex> g(mu_);
            jobQueue_.push_back(job);
        }
        jobCv_.notify_one();
    }
    for (auto& kv : o_.store->TimedBans()) {
        TimedBan& b = kv.second;
        if (b.expiresAtMs > wall || b.nextAttemptMs > now || expiryInFlight_.count(b.gameId)) continue;
        auto job = std::make_shared<Job>();
        job->id = nextJobId_++;
        job->expiry = true;
        job->expiryGameId = b.gameId;
        job->action = "expireTimedBan";
        job->deadlineMs = now + 600000;
        job->view = View();
        expiryInFlight_.insert(b.gameId);
        inflight_[job->id] = job;
        {
            std::lock_guard<std::mutex> g(mu_);
            jobQueue_.push_back(job);
        }
        jobCv_.notify_one();
    }
}

std::string Bridge::StoreError(const char* area) const {
    auto errors = o_.store->Errors();
    auto it = errors.find(area);
    return it == errors.end() ? std::string("unknown") : it->second;
}

void Bridge::RecoverBanIntents() {
    auto& intents = o_.store->BanIntents();
    if (intents.empty() || !o_.store->BanStoreError().empty()) return;
    auto& bans = o_.store->TimedBans();
    int64_t wall = o_.wallMs();
    for (auto& in : intents) {
        std::string op = Str(in.get("op")).value_or("");
        std::string gid = Str(in.get("gameId")).value_or("");
        if (gid.empty()) continue;
        auto expires = Str(in.get("expiresAt"));
        int64_t ms = 0;
        if (op == "ban" && expires && ParseIsoMs(*expires, ms)) {
            // The game may or may not have applied it: keep the expiry so it can never turn permanent.
            TimedBan b;
            b.gameId = gid;
            b.expiresAt = *expires;
            b.expiresAtMs = ms;
            b.reason = Str(in.get("reason")).value_or("");
            b.createdAtMs = wall;
            bans[gid] = b;
            PluginLog("native: recovered an interrupted timed ban for %s (until %s)", gid.c_str(), expires->c_str());
        } else if (op == "ban") {
            bans.erase(gid);
            PluginLog("native: recovered an interrupted permanent ban for %s", gid.c_str());
        } else if (op == "unban") {
            // Finish what Takaro asked for: the expiry loop lifts it now.
            TimedBan b;
            b.gameId = gid;
            b.expiresAt = FormatIsoMs(wall);
            b.expiresAtMs = wall;
            b.createdAtMs = wall;
            bans[gid] = b;
            PluginLog("native: recovered an interrupted unban for %s; retrying it", gid.c_str());
        }
    }
    viewDirty_ = true;
    if (!o_.store->SaveTimedBans()) {
        PluginLog("native: recovered ban intents kept in the journal: the timed-ban store could not be saved (%s)",
                  StoreError("timedBans").c_str());
        return;
    }
    intents.clear();
    o_.store->SaveBanIntents();
}

void Bridge::FlushState(int64_t now, bool force) {
    // The outbox file is rewritten whole: while Takaro is away and it grows, write it less often
    // (250 ms when small, up to 5 s near the 32 MiB bound).
    int64_t outboxGap = std::min<int64_t>(5000, 250 * (1 + (int64_t)(o_.store->Outbox().pendingBytes >> 18)));
    if (outboxDirty_ && (force || now - lastOutboxSave_ >= outboxGap)) {
        lastOutboxSave_ = now;
        outboxDirty_ = !o_.store->SaveOutbox() && o_.store->OutboxUsable();
    }
    if (onlineDirty_) onlineDirty_ = !o_.store->SaveOnline() && !o_.store->Fenced("online");
    if (positionsDirty_ && (force || now - lastPositionsSave_ >= 5000)) {
        lastPositionsSave_ = now;
        positionsDirty_ = !o_.store->SavePositions() && !o_.store->Fenced("positions");
    }
    if (knownDirty_ && (force || now - lastKnownSave_ >= 5000)) {
        lastKnownSave_ = now;
        knownDirty_ = !o_.store->SaveKnown() && !o_.store->Fenced("known");
    }
    auto errors = o_.store->Errors();
    std::string detail;
    for (auto& kv : errors) detail += (detail.empty() ? "" : "; ") + kv.first + ": " + kv.second;
    std::string state = detail.empty() ? "ok" : "degraded";
    if (state + detail != lastConnectorState_) {
        lastConnectorState_ = state + detail;
        o_.game->SetCapability("connectorState", state,
                               detail.empty() ? "native connector state files healthy" : "connector state: " + detail);
    }
}

std::string Bridge::Redact(std::string text) const {
    std::vector<const std::string*> secrets = {&o_.config.identityToken, &o_.config.registrationToken};
    for (auto& s : oldSecrets_) secrets.push_back(&s);
    for (const std::string* secret : secrets) {
        if (secret->size() < 4) continue;
        for (size_t at = 0; (at = text.find(*secret, at)) != std::string::npos;) {
            text.replace(at, secret->size(), "[redacted]");
            at += 10;
        }
    }
    return text;
}

void Bridge::Publish() {
    OutboxState& ob = o_.store->Outbox();
    std::string errors = "{";
    bool first = true;
    for (auto& kv : o_.store->Errors()) {
        errors += (first ? "" : ",") + JsonStr(kv.first) + ":" + JsonStr(kv.second);
        first = false;
    }
    errors += "}";
    size_t userJobs = 0, running = 0;
    for (auto& kv : inflight_) {
        userJobs += !kv.second->expiry && !kv.second->sample && !kv.second->positionBatch;
        running += kv.second->state == kRunning;
    }
    uint64_t overflows;
    {
        std::lock_guard<std::mutex> g(mu_);
        overflows = noticeOverflows_;
        o_.config.serverChatName = serverChatName_;  // health shows the name the next action uses
    }
    std::string state = !open_ ? "connecting" : identified_ ? "identified" : identifyHeld_ ? "waiting-for-game" : "open";
    std::string h = ObjBuilder()
                        .B("enabled", true)
                        .S("state", state)
                        .Raw("epoch", std::to_string(epoch_))
                        .B("identified", identified_)
                        .N("protocol", protocol_)
                        .S("gameServerId", gameServerId_)
                        .S("starting", starting_)
                        .S("lastError", lastError_)
                        .S("lastIdentifyError", lastIdentifyError_)
                        .Raw("config", ConfigSummaryJson(o_.config))
                        .Raw("transport", o_.transport ? o_.transport->StatsJson() : "null")
                        .Raw("requests", ObjBuilder()
                                             .N("received", (double)requests_)
                                             .N("responses", (double)responses_)
                                             .N("errors", (double)errorResponses_)
                                             .N("duplicates", (double)duplicates_)
                                             .N("oversizeRequestIds", (double)oversizeIds_)
                                             .N("malformedFrames", (double)malformed_)
                                             .N("overloads", (double)overloads_)
                                             .N("timeouts", (double)timeouts_)
                                             .N("lateResults", (double)lateResults_)
                                             .N("droppedResponses", (double)droppedResponses_)
                                             .N("identifyErrors", (double)identifyErrors_)
                                             .N("noticeOverflows", (double)overflows)
                                             .N("pendingActions", (double)userJobs)
                                             .N("runningActions", (double)running)
                                             .N("maxLatencyMs", (double)maxRequestLatencyMs_)
                                             .S("lastAction", lastRequestAction_)
                                             .Done())
                        .Raw("positions", ObjBuilder()
                                              .N("readTimeouts", (double)positionBatchReadTimeouts_)
                                              .B("readInFlight", positionBatchInFlight_)
                                              .B("awaitingAck", positionBatchAwaitingAck_)
                                              .Done())
                        .Raw("outbox", ObjBuilder()
                                           .B("usable", o_.store->OutboxUsable())
                                           .N("pending", (double)ob.pending.size())
                                           .N("pendingBytes", (double)ob.pendingBytes)
                                           .Raw("queuedThrough", std::to_string(lastQueuedId_))
                                           .Raw("scan", CursorJson(ob.scan))
                                           .Raw("confirmed", CursorJson(ob.confirmed))
                                           .N("confirmedTotal", (double)ob.confirmedTotal)
                                           .N("losses", (double)ob.losses)
                                           .N("admitted", (double)eventsAdmitted_)
                                           .N("queued", (double)eventsQueued_)
                                           .N("malformedDropped", (double)eventsMalformed_)
                                           .N("ringGaps", (double)ringGaps_)
                                           .S("streamId", ob.streamId)
                                           .N("eventAcks", (double)eventAcks_)
                                           .N("eventErrors", (double)eventErrors_)
                                           .S("lastEventError", lastEventError_)
                                           .Done())
                        .N("onlinePlayers", (double)o_.store->Online().size())
                        .N("knownPlayers", (double)o_.store->Known().size())
                        .N("knownPositions", (double)o_.store->Positions().size())
                        .N("reconciledDisconnects", (double)reconciled_)
                        .Raw("timedBans", ObjBuilder()
                                              .N("active", (double)o_.store->TimedBans().size())
                                              .N("expired", (double)expiredBans_)
                                              .N("intents", (double)o_.store->BanIntents().size())
                                              .N("deferred", (double)o_.store->DeferredBans().size())
                                              .N("deferredApplied", (double)appliedDeferredBans_)
                                              .S("storeError", o_.store->BanStoreError())
                                              .Done())
                        .Raw("logTail", ObjBuilder()
                                            .B("active", tailActive_)
                                            .S("file", tailer_.File())
                                            .N("events", (double)tailEvents_)
                                            .S("pluginStatus", pluginStatus_)
                                            .Done())
                        .Raw("persistence", ObjBuilder()
                                                .S("dir", o_.store->Paths().dir)
                                                .N("writes", (double)o_.store->WriteCount())
                                                .Raw("errors", errors)
                                                .Done())
                        .Done();
    std::lock_guard<std::mutex> g(healthMu_);
    health_ = std::move(h);
}

}  // namespace native
