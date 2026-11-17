#include "native_transport.h"
#include "reconnect_policy.h"

#include <libwebsockets.h>
#include <openssl/x509_vfy.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <mutex>
#include <optional>
#include <thread>
#include <vector>

namespace NativeTransport {
namespace {
using Clock = std::chrono::steady_clock;
struct Outbound { Kind kind; Frame frame; uint64_t outboxId; uint64_t writeId; bool pingAfterWrite; };
struct PendingPing { uint64_t id; uint64_t upToOutbox; uint64_t upToWrite; };
std::mutex mu;
Config cfg;
NoticeSink sink;
std::thread worker;
std::atomic<bool> stopping{false};
lws_context* context = nullptr; // read by Queue only while mu is held
std::deque<Outbound> controls, criticalResponses, responses, positions, events;
size_t controlBytes = 0, criticalBytes = 0, responseBytes = 0, positionBytes = 0, eventBytes = 0;
uint64_t rejected = 0, epoch = 0, nextWriteId = 0;
uint64_t prunedEvents = 0, minDeliverableOutboxId = 0;
std::atomic<size_t> transientBytes{0};
struct CloseRequest { uint64_t epoch; uint16_t code; std::string reason; };
std::unique_ptr<CloseRequest> closeRequest;
bool connected = false;
std::string lastError;
struct Target { std::string url; bool connect = true; uint64_t generation = 0; };
Target target; // protected by mu; written by Retarget, applied by the service thread
ReconnectPolicy policy; // protected by mu
int64_t NowMs() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now().time_since_epoch()).count();
}
bool Notify(NoticeType type, uint64_t atEpoch, uint64_t outboxId = 0, std::string text = {},
            uint64_t writeId = 0, bool pingAfterWrite = false) {
    // The bridge sink is a bounded, nonblocking queue insertion.
    return !sink || sink({type, atEpoch, outboxId, std::move(text), {atEpoch, writeId}, outboxId,
                          pingAfterWrite});
}

struct Session {
    lws* wsi = nullptr; // service thread only
    std::string inbound;
    Clock::time_point lastActivity = Clock::now();
    Clock::time_point lastPing = Clock::now();
    std::deque<PendingPing> pings;
    uint64_t nextPing = 0;
    uint64_t written = 0;
    uint64_t writtenWriteId = 0;
    uint64_t id = 0;
    bool open = false;
    bool timeoutSet = false;
    bool immediatePing = false;
    bool identifySeen = false;
};
Session session;
lws_sorted_usec_list serviceTimer;
void ServiceTimer(lws_sorted_usec_list* sul) {
    lws_sul_schedule(context, 0, sul, ServiceTimer, LWS_US_PER_SEC);
}
// lws_service() sleeps until the next scheduled timer, so without this one a reconnect would wait
// for the next 1 s service tick after its delay ran out. It only wakes the loop.
lws_sorted_usec_list connectTimer;
void ConnectTimer(lws_sorted_usec_list*) {}

bool Pop(Outbound& out) {
    std::lock_guard<std::mutex> g(mu);
    std::deque<Outbound>* q = nullptr;
    size_t* bytes = nullptr;
    if (!controls.empty()) { q = &controls; bytes = &controlBytes; }
    else if (!criticalResponses.empty()) { q = &criticalResponses; bytes = &criticalBytes; }
    else if (!responses.empty()) { q = &responses; bytes = &responseBytes; }
    else if (!positions.empty()) { q = &positions; bytes = &positionBytes; }
    else if (!events.empty()) { q = &events; bytes = &eventBytes; }
    if (!q) return false;
    out = std::move(q->front());
    *bytes -= out.frame->size();
    q->pop_front();
    return true;
}

int Callback(lws* wsi, lws_callback_reasons reason, void* /*user*/, void* in, size_t len) {
    try {
    switch (reason) {
    case LWS_CALLBACK_CLIENT_ESTABLISHED: {
        session.wsi = wsi;
        session.open = true;
        session.inbound.clear();
        session.pings.clear();
        session.nextPing = session.written = session.writtenWriteId = 0;
        session.lastActivity = session.lastPing = Clock::now();
        {
            std::lock_guard<std::mutex> g(mu);
            connected = true;
            session.id = ++epoch;
            minDeliverableOutboxId = 0;
            lastError.clear();
        }
        if (!Notify(NoticeType::Open, session.id)) return -1;
        lws_callback_on_writable(wsi);
        return 0;
    }
    case LWS_CALLBACK_CLIENT_RECEIVE: {
        session.lastActivity = Clock::now();
        if (session.inbound.size() + len > 1024 * 1024) {
            Notify(NoticeType::Error, session.id, 0, "incoming message exceeds 1 MiB");
            return -1;
        }
        session.inbound.append(static_cast<const char*>(in), len);
        if (lws_is_final_fragment(wsi) && lws_remaining_packet_payload(wsi) == 0) {
            // The reconnect policy needs the identify time even when the bridge drains this socket's
            // Closed notice before its frames. A refused identify is closed at once by the bridge,
            // so it never reaches the stable window.
            if (!session.identifySeen && session.inbound.find("\"identifyResponse\"") != std::string::npos) {
                session.identifySeen = true;
                std::lock_guard<std::mutex> g(mu);
                policy.OnIdentified(NowMs());
            }
            if (!Notify(NoticeType::Frame, session.id, 0, std::move(session.inbound))) return -1;
            session.inbound.clear();
        }
        return 0;
    }
    case LWS_CALLBACK_CLIENT_RECEIVE_PONG: {
        session.lastActivity = Clock::now();
        if (session.pings.empty()) return 0;
        if (!in || !len) return 0;
        std::string payload(static_cast<const char*>(in), len);
        if (!std::all_of(payload.begin(), payload.end(), [](char c) { return c >= '0' && c <= '9'; })) return 0;
        uint64_t received = 0;
        try { received = std::stoull(payload); } catch (...) { return 0; }
        auto it = std::find_if(session.pings.begin(), session.pings.end(),
                               [received](const PendingPing& p) { return p.id == received; });
        if (it == session.pings.end()) return 0;
        uint64_t confirmed = it->upToOutbox;
        uint64_t confirmedWrite = it->upToWrite;
        session.pings.erase(session.pings.begin(), std::next(it));
        if (!Notify(NoticeType::Confirmed, session.id, confirmed, {}, confirmedWrite)) return -1;
        return 0;
    }
    case LWS_CALLBACK_CLIENT_WRITEABLE: {
        if (!session.open) return 0;
        {
            std::lock_guard<std::mutex> g(mu);
            if (closeRequest && closeRequest->epoch == session.id) {
                unsigned char reason[124]{};
                const size_t n = std::min(closeRequest->reason.size(), sizeof(reason));
                memcpy(reason, closeRequest->reason.data(), n);
                lws_close_reason(wsi, static_cast<lws_close_status>(closeRequest->code), reason, n);
                closeRequest.reset();
                return -1;
            }
        }
        const auto now = Clock::now();
        if (session.immediatePing || now - session.lastPing >= std::chrono::seconds(5)) {
            if (session.pings.size() >= 2 || now - session.lastActivity > std::chrono::seconds(20)) {
                Notify(NoticeType::Error, session.id, 0, "heartbeat timeout");
                return -1;
            }
            std::string id = std::to_string(++session.nextPing);
            std::vector<unsigned char> buf(LWS_PRE + id.size());
            memcpy(buf.data() + LWS_PRE, id.data(), id.size());
            // LWS reports payload length for TEXT, but PING may report the
            // full encoded control frame length (header and mask included).
            if (lws_write(wsi, buf.data() + LWS_PRE, id.size(), LWS_WRITE_PING) < 0) return -1;
            session.pings.push_back({session.nextPing, session.written, session.writtenWriteId});
            session.lastPing = now;
            session.immediatePing = false;
            return 0;
        }
        Outbound out;
        if (!Pop(out)) return 0;
        if (out.kind == Kind::Event) {
            std::lock_guard<std::mutex> g(mu);
            if (out.outboxId < minDeliverableOutboxId) {
                ++prunedEvents;
                lws_callback_on_writable(wsi);
                return 0;
            }
        }
        transientBytes = out.frame->size();
        std::vector<unsigned char> buf(LWS_PRE + out.frame->size());
        memcpy(buf.data() + LWS_PRE, out.frame->data(), out.frame->size());
        if (lws_write(wsi, buf.data() + LWS_PRE, out.frame->size(), LWS_WRITE_TEXT) != static_cast<int>(out.frame->size())) {
            transientBytes = 0;
            return -1;
        }
        transientBytes = 0;
        if (out.kind == Kind::Event) session.written = std::max(session.written, out.outboxId);
        session.writtenWriteId = out.writeId;
        if (!Notify(NoticeType::Written, session.id, session.written, {}, out.writeId,
                    out.pingAfterWrite)) return -1;
        if (out.pingAfterWrite) session.immediatePing = true;
        lws_callback_on_writable(wsi);
        return 0;
    }
    case LWS_CALLBACK_WS_PEER_INITIATED_CLOSE: {
        // Name the close in plugin.log: a Takaro-side close otherwise looks like any other drop.
        std::string why = "Takaro closed the connection";
        if (in && len >= 2) {
            const auto* b = static_cast<const unsigned char*>(in);
            why += " (code " + std::to_string((b[0] << 8) | b[1]);
            if (len > 2) {
                std::string reason(reinterpret_cast<const char*>(b) + 2, std::min<size_t>(len - 2, 120));
                for (char& c : reason) if (static_cast<unsigned char>(c) < 0x20 || c == 0x7f) c = ' ';
                why += ": " + reason; // the bridge redacts secrets before logging
            }
            why += ")";
        }
        Notify(NoticeType::Error, session.id, 0, std::move(why));
        return 0;
    }
    case LWS_CALLBACK_CLIENT_CONNECTION_ERROR:
        if (session.wsi && wsi != session.wsi) return 0;
        if (in) Notify(NoticeType::Error, session.id, 0, static_cast<const char*>(in));
        [[fallthrough]];
    case LWS_CALLBACK_CLIENT_CLOSED: {
        if (session.wsi && wsi != session.wsi) return 0;
        if (session.open) Notify(NoticeType::Closed, session.id);
        session = Session{};
        std::lock_guard<std::mutex> g(mu);
        connected = false;
        // Every queued outbound frame belongs to the old connection. The bridge
        // retains event ownership and replays after the next identify.
        controls.clear(); criticalResponses.clear(); responses.clear(); positions.clear(); events.clear();
        controlBytes = criticalBytes = responseBytes = positionBytes = eventBytes = 0;
        closeRequest.reset();
        return 0;
    }
    default: return 0;
    }
    } catch (...) {
        // A C callback must never unwind into libwebsockets or the game process.
        transientBytes = 0;
        return -1;
    }
}

lws_protocols protocols[] = {
    {"takaro-native", Callback, 0, 1024 * 1024, 0, nullptr, 0},
    {}
};

void Run() {
    const std::string caPath = cfg.caFile.empty() ? "/etc/ssl/certs/ca-certificates.crt" : cfg.caFile;
    X509_STORE* trust = X509_STORE_new();
    if (!trust || X509_STORE_load_file(trust, caPath.c_str()) != 1) {
        if (trust) X509_STORE_free(trust);
        Notify(NoticeType::Error, 0, 0, "could not load trusted CA file: " + caPath);
        return;
    }
    X509_STORE_free(trust);
    lws_context_creation_info info{};
    info.port = CONTEXT_PORT_NO_LISTEN;
    info.protocols = protocols;
    info.options = LWS_SERVER_OPTION_DO_SSL_GLOBAL_INIT;
    info.fd_limit_per_thread = 16;
    info.client_ssl_ca_filepath = caPath.c_str();
    lws_context* local = lws_create_context(&info);
    if (!local) { Notify(NoticeType::Error, 0, 0, "libwebsockets context creation failed"); return; }
    { std::lock_guard<std::mutex> g(mu); context = local; }
    lws_sul_schedule(local, 0, &serviceTimer, ServiceTimer, LWS_US_PER_SEC);
    std::string host, uriPath;
    int port = 0;
    bool connectEnabled = false;
    auto applyUrl = [&](std::string url, bool connect) {
        const char *protocol = nullptr, *address = nullptr, *path = nullptr;
        int parsedPort = 0;
        const bool valid = !lws_parse_uri(url.data(), &protocol, &address, &parsedPort, &path) && protocol &&
                           strcmp(protocol, "wss") == 0 && address && *address && path;
        if (!valid) {
            // Held until a corrected URL arrives through Retarget; the loop keeps serving.
            Notify(NoticeType::Error, 0, 0, "TAKARO_WS_URL must be a valid wss:// URL");
            connectEnabled = false;
            return;
        }
        host = address; uriPath = path; port = parsedPort;
        if (uriPath.empty() || uriPath[0] != '/') uriPath.insert(uriPath.begin(), '/');
        connectEnabled = connect;
    };
    uint64_t appliedGeneration = 0;
    {
        std::lock_guard<std::mutex> g(mu);
        if (target.generation) { cfg.url = target.url; cfg.connect = target.connect; appliedGeneration = target.generation; }
    }
    applyUrl(cfg.url, cfg.connect);
    {
        ReconnectPolicy::Params params;
        params.baseMs = cfg.reconnectBaseMs;
        params.maxMs = cfg.reconnectMaxMs;
        std::lock_guard<std::mutex> g(mu);
        policy = ReconnectPolicy(params, 0);
    }
    auto nextConnect = Clock::now();
    bool awaiting = false, redialNow = false;
    while (!stopping) {
        std::optional<Target> retarget;
        {
            std::lock_guard<std::mutex> g(mu);
            if (target.generation != appliedGeneration) { retarget = target; appliedGeneration = target.generation; }
        }
        if (retarget) {
            applyUrl(retarget->url, retarget->connect);
            { std::lock_guard<std::mutex> g(mu); policy.Reset(); }
            nextConnect = Clock::now();
            // The old socket's own CLOSED callback resets `session`; only then does the loop dial
            // again, so a late callback of the old socket can never touch the new connection.
            if (session.wsi) { lws_set_timeout(session.wsi, PENDING_TIMEOUT_CLOSE_SEND, LWS_TO_KILL_ASYNC); redialNow = true; }
        }
        if (connectEnabled && !session.wsi && Clock::now() >= nextConnect) {
            lws_client_connect_info ci{};
            ci.context = local;
            ci.address = host.c_str(); ci.port = port;
            ci.path = uriPath.c_str(); ci.host = host.c_str(); ci.origin = host.c_str();
            // Takaro's endpoint does not advertise a WS subprotocol. Bind our
            // local callback without adding Sec-WebSocket-Protocol to the wire.
            ci.local_protocol_name = protocols[0].name;
            ci.ssl_connection = LCCSCF_USE_SSL; // SNI and hostname verification are LWS defaults.
            session.wsi = lws_client_connect_via_info(&ci);
            if (!session.wsi) Notify(NoticeType::Error, 0, 0, "Takaro connection initiation failed");
            awaiting = true;
        }
        if (connectEnabled && !session.wsi) {
            // Re-armed every pass: the timer can fire a little before nextConnect, and a missed
            // dial would otherwise sleep until the next 1 s service tick.
            const auto left = std::chrono::duration_cast<std::chrono::microseconds>(nextConnect - Clock::now()).count();
            if (left > 0) lws_sul_schedule(local, 0, &connectTimer, ConnectTimer, static_cast<lws_usec_t>(left) + 1000);
        }
        lws_service(local, 100);
        if (redialNow && !session.wsi) {
            nextConnect = Clock::now();
            awaiting = redialNow = false;
        } else if (awaiting && !session.wsi) {
            bool established = false;
            unsigned delay = 0, streak = 0;
            {
                std::lock_guard<std::mutex> g(mu);
                delay = policy.NextDelayMs(NowMs(), &established);
                streak = policy.Streak();
            }
            nextConnect = Clock::now() + std::chrono::milliseconds(delay);
            awaiting = false;
            if (cfg.log)
                cfg.log(established ? "native: reconnecting to Takaro in " + std::to_string(delay) +
                                          "ms (established connection lost)"
                                    : "native: reconnecting to Takaro in " + std::to_string(delay) +
                                          "ms (failure " + std::to_string(streak) + " in a row)");
        }
        if (session.open) {
            const auto now = Clock::now();
            if (!session.timeoutSet &&
                ((session.pings.size() >= 2 && now - session.lastPing >= std::chrono::seconds(5)) ||
                 now - session.lastActivity > std::chrono::seconds(20))) {
                // Timeout is set on the LWS service thread. It closes even when
                // the socket never becomes writable again.
                lws_set_timeout(session.wsi, PENDING_TIMEOUT_CLOSE_SEND, 1);
                session.timeoutSet = true;
            }
            if (session.immediatePing || Clock::now() - session.lastPing >= std::chrono::seconds(5))
                lws_callback_on_writable(session.wsi);
            std::lock_guard<std::mutex> g(mu);
            if (closeRequest || !controls.empty() || !criticalResponses.empty() || !responses.empty() || !positions.empty() || !events.empty())
                lws_callback_on_writable(session.wsi);
        }
    }
    { std::lock_guard<std::mutex> g(mu); context = nullptr; connected = false; }
    lws_sul_cancel(&serviceTimer);
    lws_sul_cancel(&connectTimer);
    lws_context_destroy(local);
    session = Session{};
    transientBytes = 0;
}
} // namespace

bool Start(Config config, NoticeSink noticeSink) {
    if (worker.joinable()) return false;
    static bool exitStopRegistered = false;
    if (!exitStopRegistered) { std::atexit([] { Stop(); }); exitStopRegistered = true; }
    { std::lock_guard<std::mutex> g(mu); target = Target{}; }
    cfg = std::move(config); sink = std::move(noticeSink); stopping = false;
    worker = std::thread(Run);
    return true;
}
void Stop() {
    stopping = true;
    { std::lock_guard<std::mutex> g(mu); if (context) lws_cancel_service(context); }
    if (worker.joinable()) worker.join();
    std::lock_guard<std::mutex> g(mu);
    controls.clear(); criticalResponses.clear(); responses.clear(); positions.clear(); events.clear();
    controlBytes = criticalBytes = responseBytes = positionBytes = eventBytes = 0;
    closeRequest.reset();
    connected = false;
    transientBytes = 0;
}
size_t PruneEventsBefore(uint64_t minOutboxId, uint64_t expectedEpoch) {
    std::lock_guard<std::mutex> g(mu);
    if (expectedEpoch != epoch) return 0;
    minDeliverableOutboxId = std::max(minDeliverableOutboxId, minOutboxId);
    size_t removed = 0;
    for (auto it = events.begin(); it != events.end();) {
        if (it->outboxId < minDeliverableOutboxId) {
            eventBytes -= it->frame->size(); it = events.erase(it); ++removed;
        } else ++it;
    }
    prunedEvents += removed;
    return removed;
}
QueueResult Queue(Send send) {
    std::lock_guard<std::mutex> g(mu);
    if (stopping || !connected) return {QueueStatus::Disconnected, {}};
    if (send.expectedEpoch && send.expectedEpoch != epoch) return {QueueStatus::StaleEpoch, {}};
    if (!send.frame) return {QueueStatus::TooLarge, {}};
    if (send.kind == Kind::Event && send.outboxId < minDeliverableOutboxId)
        return {QueueStatus::StaleEpoch, {}};
    const size_t n = send.frame->size();
    std::deque<Outbound>* q = nullptr;
    size_t* bytes = nullptr;
    size_t maxCount = 0, maxBytes = 0;
    switch (send.kind) {
    case Kind::Control: q=&controls; bytes=&controlBytes; maxCount=128; maxBytes=1024*1024; break;
    case Kind::CriticalResponse: q=&criticalResponses; bytes=&criticalBytes; maxCount=128; maxBytes=1024*1024; break;
    // The bridge reserves 16 MiB of the aggregate 32 MiB response budget.
    // Normal and critical responses share this transport half.
    case Kind::Response: q=&responses; bytes=&responseBytes; maxCount=128; maxBytes=16*1024*1024; break;
    case Kind::Position: q=&positions; bytes=&positionBytes; maxCount=1; maxBytes=1024*1024; break;
    // The bridge's durable outbox owns the same immutable frame reference.
    // This logical byte tally limits staging, but the payload is not copied.
    case Kind::Event: q=&events; bytes=&eventBytes; maxCount=5000; maxBytes=32*1024*1024; break;
    }
    if ((send.kind == Kind::Response && n > 8*1024*1024) || n > maxBytes) {
        ++rejected; return {QueueStatus::TooLarge, {}};
    }
    if (send.kind == Kind::Position) { q->clear(); *bytes = 0; }
    if (q->size() >= maxCount || *bytes + n > maxBytes ||
        ((send.kind == Kind::Response || send.kind == Kind::CriticalResponse) &&
         responseBytes + criticalBytes + n > 16*1024*1024)) {
        ++rejected; return {QueueStatus::Full, {}};
    }
    Ticket ticket{epoch, ++nextWriteId};
    *bytes += n;
    q->push_back({send.kind, std::move(send.frame), send.outboxId, ticket.writeId, send.pingAfterWrite});
    if (context) lws_cancel_service(context);
    return {QueueStatus::Accepted, ticket};
}
bool Queue(Kind kind, std::string value, uint64_t eventSeq, uint64_t expectedEpoch) {
    return static_cast<bool>(Queue({kind, std::make_shared<const std::string>(std::move(value)),
                                    expectedEpoch, eventSeq, false}));
}
bool RequestClose(uint64_t expectedEpoch, uint16_t code, std::string reason) {
    std::lock_guard<std::mutex> g(mu);
    if (stopping || !connected || expectedEpoch != epoch) return false;
    if (reason.size() > 123) reason.resize(123);
    closeRequest = std::make_unique<CloseRequest>(CloseRequest{expectedEpoch, code, std::move(reason)});
    if (context) lws_cancel_service(context);
    return true;
}
bool Retarget(std::string url, bool connect) {
    std::lock_guard<std::mutex> g(mu);
    if (stopping) return false;
    target.url = std::move(url);
    target.connect = connect;
    ++target.generation;
    if (context) lws_cancel_service(context);
    return true;
}
Stats Snapshot() {
    std::lock_guard<std::mutex> g(mu);
    return {connected, epoch, controls.size()+criticalResponses.size()+responses.size()+positions.size()+events.size(),
            controlBytes+criticalBytes+responseBytes+positionBytes+eventBytes, transientBytes.load(),
            rejected, prunedEvents, lastError};
}
} // namespace NativeTransport
