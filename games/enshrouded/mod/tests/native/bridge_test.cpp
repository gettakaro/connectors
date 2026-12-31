// Bridge behaviour behind a loopback transport and a fake plugin: identify, heartbeat, request routing and
// its adversarial edges, outbox delivery/confirmation across reconnects, backlog latency, timed bans,
// reconciliation, location fallback and the log-tail fallback.
#include "fake_plugin.h"
#include "fake_transport.h"
#include "native/bridge.h"
#include "native/fileio.h"
#include "native/game_profile.h"
#include "native/mapping.h"
#include "testlib.h"

#include <algorithm>
#include <atomic>
#include <memory>
#include <regex>
#include <set>

using namespace native;

namespace {

const char* LIMON = "76561198000005875";
const char* GUEST = "76561198000001111";

struct Rig {
    t::FakePlugin fake;
    t::LoopbackTransport tr;
    std::string dir;
    std::unique_ptr<Store> store;
    std::unique_ptr<Bridge> bridge;
    std::atomic<int64_t> wall{1790000000000LL};
    BridgeOptions o;
    int n = 0;

    explicit Rig(const std::string& tag, std::string existingDir = "") {
        dir = existingDir.empty() ? t::TempDir(tag) : existingDir;
        fake.baseDir = dir;
        o.config.identityToken = "identity-secret-1";
        o.config.registrationToken = "registration-secret-2";
        o.config.serverName = "Rig";
        o.config.logTail = LogTailMode::Never;
        o.config.pollIntervalMs = 20;
        o.config.actionTimeoutMs = 5000;
        o.config.logFile = dir + "/enshrouded_server.log";
        o.game = &fake;
        o.transport = &tr;
        o.wallMs = [this] { return wall.load(); };
        o.banCheckIntervalMs = 50;
        o.healthIntervalMs = 100;
        o.reconcileIntervalMs = 200;
    }
    ~Rig() { Stop(); }
    std::string StateDir() { return dir + "/takaro/connector-state"; }
    void Start() {
        store.reset(new Store(ResolveStatePaths(dir, [](const char*) { return std::string(); })));
        o.store = store.get();
        bridge.reset(new Bridge(o));
        bridge->Start();
    }
    void Stop() {
        if (bridge) bridge->Stop();
        bridge.reset();
    }
    uint64_t Connect(bool identify = true) {
        uint64_t e = tr.Open();
        if (!identify) return e;
        tr.Inject(R"({"type":"connected","payload":{"clientId":"c1"}})");
        tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1"}})");
        CHECK(t::WaitFor([&] { return tr.identifiedEpoch == e; }, 2000));
        return e;
    }
    std::string Send(const std::string& action, const std::string& argsJson, std::string id = "") {
        if (id.empty()) id = "req-" + std::to_string(++n);
        tr.Inject("{\"type\":\"request\",\"requestId\":" + JsonStr(id) + ",\"payload\":{\"action\":" + JsonStr(action) +
                  ",\"args\":" + argsJson + "}}");
        return id;
    }
    // Waits for the (first) response to `id`.
    bool Response(const std::string& id, JsonValue& out, int timeoutMs = 5000) {
        return t::WaitFor(
            [&] {
                tr.Drain();
                auto f = tr.WireFrames("response", id);
                if (f.empty()) return false;
                out = f.front();
                return true;
            },
            timeoutMs);
    }
    JsonValue Call(const std::string& action, const std::string& argsJson) {
        JsonValue r;
        std::string id = Send(action, argsJson);
        if (!Response(id, r)) {
            CHECK_MSG(false, "no response to " + action);
            return JObj();
        }
        return r;
    }
    std::vector<JsonValue> Events(const std::string& type = "") {
        std::vector<JsonValue> out;
        for (auto& f : tr.WireFrames("gameEvent"))
            if (type.empty() || f.get("payload")->get("type")->str == type) out.push_back(f);
        return out;
    }
    JsonValue Health() {
        JsonValue h;
        ParseJson(bridge->HealthJson(), h);
        return h;
    }
    double HealthNum(const char* section, const char* key) {
        JsonValue h = Health();
        const JsonValue* s = section ? h.get(section) : &h;
        const JsonValue* v = s ? s->get(key) : nullptr;
        return v ? v->num : -1;
    }
};

std::string File(const std::string& p) { return t::ReadFile(p); }

void IdentifyAndHeartbeat() {
    t::Group("bridge-identify");
    Rig r("identify");
    r.o.config.protocolV1 = false;  // protocol=0: the identify is byte-for-byte the protocol 0 one
    r.Start();
    uint64_t e = r.tr.Open();
    std::vector<t::Written> w;
    CHECK(t::WaitFor([&] {
        auto d = r.tr.Drain();
        w.insert(w.end(), d.begin(), d.end());
        return !w.empty();
    }));
    CHECK(!w.empty() && w[0].kind == FrameKind::Control &&
          t::JsonTextEq(w[0].text, R"({"type":"identify","payload":{"identityToken":"identity-secret-1","registrationToken":"registration-secret-2","name":"Rig",)"
                                      R"("game":"enshrouded","connector":{"name":"takaro-enshrouded","version":")" +
                                      std::string(kConnectorVersion) + R"("}}})"));
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1"}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e; }));
    r.tr.Inject(R"({"type":"ping"})");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return !r.tr.WireFrames("pong").empty();
    }));
    JsonValue resp = r.Call("testReachability", "{}");
    CHECK(t::JsonTextEq(JsonDump(resp), R"({"type":"response","requestId":"req-1","payload":{"connectable":true,"reason":null}})"));
    CHECK(t::WaitFor([&] { return r.Health().get("identified") && r.Health().get("identified")->b; }));
    std::string h = r.bridge->HealthJson();
    CHECK(h.find("identity-secret-1") == std::string::npos && h.find("registration-secret-2") == std::string::npos);
    CHECK(r.fake.Capability("connectorState").rfind("ok|", 0) == 0);
}

void IdentifyError() {
    t::Group("bridge-identify-error");
    Rig r("identify-error");
    r.Start();
    uint64_t e = r.tr.Open();
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"error":{"name":"BadRequestError","message":"bad token identity-secret-1","http":400}}})");
    CHECK(t::WaitFor([&] { return !r.tr.CloseRequests().empty(); }));
    CHECK(!r.tr.CloseRequests().empty() && r.tr.CloseRequests()[0] == std::to_string(e) + ":identify rejected");
    CHECK(r.tr.identifiedEpoch == 0);
    bool seen = t::WaitFor([&] {
        JsonValue h = r.Health();
        const JsonValue* v = h.get("lastIdentifyError");
        return v && v->str.find("BadRequestError") != std::string::npos;
    });
    CHECK_MSG(seen, r.bridge->HealthJson().substr(0, 400));
    CHECK(r.bridge->HealthJson().find("identity-secret-1") == std::string::npos);  // redacted
}

void ReconfigureWhileRunning() {
    t::Group("bridge-reconfigure");
    Rig r("reconfigure");
    std::mutex mu;
    std::vector<std::string> accepted, rejected;
    r.o.onIdentified = [&](const LiveSettings& s) {
        std::lock_guard<std::mutex> g(mu);
        accepted.push_back(s.registrationToken + "|" + s.serverName);
    };
    r.o.onIdentifyRejected = [&](const std::string& summary, int status) {
        std::lock_guard<std::mutex> g(mu);
        rejected.push_back(std::to_string(status) + "|" + summary);
    };
    r.Start();
    r.tr.Open();
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"error":{"name":"AxiosError","message":"Request failed with status code 409","config":{"headers":{"x-takaro-token":"registration-secret-2"}},"status":409}}})");
    CHECK(t::WaitFor([&] {
        std::lock_guard<std::mutex> g(mu);
        return !rejected.empty();
    }));
    {
        std::lock_guard<std::mutex> g(mu);
        CHECK(!rejected.empty() && rejected[0] == "409|AxiosError: Request failed with status code 409 (HTTP 409)");
    }
    // A corrected token: the bridge retargets the transport, and the next connection identifies with it.
    r.bridge->Reconfigure({"wss://other:8443/", "registration-new-3", "identity-secret-1", "Rig 2"}, true);
    CHECK(t::WaitFor([&] { return !r.tr.Retargets().empty(); }));
    CHECK(!r.tr.Retargets().empty() && r.tr.Retargets()[0] == "wss://other:8443/|connect");
    r.tr.Close("connection settings changed");
    r.tr.Drain();
    uint64_t e2 = r.tr.Open();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return !r.tr.WireFrames("identify").empty();
    }));
    auto ids = r.tr.WireFrames("identify");
    CHECK(!ids.empty() && Str(AsRecord(ids.back().get("payload")).get("registrationToken")).value_or("") == "registration-new-3");
    CHECK(!ids.empty() && Str(AsRecord(ids.back().get("payload")).get("name")).value_or("") == "Rig 2");
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-2"}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e2; }));
    CHECK(t::WaitFor([&] {
        std::lock_guard<std::mutex> g(mu);
        return !accepted.empty();
    }));
    {
        std::lock_guard<std::mutex> g(mu);
        CHECK(!accepted.empty() && accepted[0] == "registration-new-3|Rig 2");
    }
    std::string h = r.bridge->HealthJson();
    CHECK(h.find("registration-secret-2") == std::string::npos && h.find("registration-new-3") == std::string::npos);
    CHECK(!ids.empty() && AsRecord(ids.back().get("payload")).get("protocolVersions"));
    // Only the protocol changed: reconnects, and the next identify is the plain protocol 0 one.
    r.bridge->Reconfigure({"wss://other:8443/", "registration-new-3", "identity-secret-1", "Rig 2", false}, true);
    CHECK(t::WaitFor([&] { return r.tr.Retargets().size() == 2; }));
    CHECK(r.tr.Retargets().size() == 2 && r.tr.Retargets()[1] == "wss://other:8443/|connect");
    r.tr.Close("connection settings changed");
    r.tr.Drain();
    const size_t before = r.tr.WireFrames("identify").size();
    r.tr.Open();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.tr.WireFrames("identify").size() > before;
    }));
    ids = r.tr.WireFrames("identify");
    CHECK(ids.size() > before && !AsRecord(ids.back().get("payload")).get("protocolVersions"));
    // Token removed: the transport goes idle.
    r.bridge->Reconfigure({"wss://other:8443/", "", "identity-secret-1", "Rig 2"}, false);
    CHECK(t::WaitFor([&] { return r.tr.Retargets().size() == 3; }));
    CHECK(r.tr.Retargets().size() == 3 && r.tr.Retargets()[2] == "wss://other:8443/|idle");
}

void EventsConfirmOnLaterPong() {
    t::Group("bridge-outbox-confirm");
    Rig r("confirm");
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    r.fake.PushEvent("chat-message", "{\"msg\":\"hi\",\"channel\":\"global\"}");
    r.fake.PushEvent("entity-killed", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\"},\"entity\":\"Wolf\"}");
    r.Start();
    uint64_t e = r.tr.Open();
    // nothing is delivered before identify
    std::this_thread::sleep_for(std::chrono::milliseconds(150));
    r.tr.Drain();
    CHECK(r.Events().empty());
    r.tr.Inject(R"({"type":"identifyResponse","payload":{}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e; }));
    // a ping written BEFORE the events: its pong must confirm nothing
    r.tr.Ping();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 3;
    }));
    auto ev = r.Events();
    CHECK(ev.size() == 3 && ev[0].get("payload")->get("type")->str == "player-connected" &&
          ev[1].get("payload")->get("type")->str == "chat-message" && ev[2].get("payload")->get("type")->str == "entity-killed");
    CHECK(ev.size() == 3 && t::JsonTextEq(JsonDump(*ev[0].get("payload")->get("data")),
                                          std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON +
                                              "\",\"platformId\":\"steam:" + LIMON + "\"}}"));
    r.tr.Pong();
    std::this_thread::sleep_for(std::chrono::milliseconds(700));
    CHECK_EQ(r.HealthNum("outbox", "pending"), 3.0);
    // a LATER ping's pong confirms all three
    r.tr.Ping();
    r.tr.Pong();
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "pending") == 0 && r.HealthNum("outbox", "confirmedTotal") == 3; }));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/event-outbox.json").find("\"pending\":[]") != std::string::npos; }));
    // the connect was admitted: online store updated in the sidecar's format
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/online-players.json").find(LIMON) != std::string::npos; }));
}

void ReconnectResend() {
    t::Group("bridge-reconnect");
    Rig r("reconnect");
    r.fake.PushEvent("chat-message", "{\"msg\":\"one\"}");
    r.fake.PushEvent("chat-message", "{\"msg\":\"two\"}");
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 2;
    }));
    // connection drops before any pong: both must go out again on the next epoch
    r.tr.Close("tcp abort");
    uint64_t e2 = r.tr.Open();
    std::vector<t::Written> w;
    CHECK(t::WaitFor([&] {
        auto d = r.tr.Drain();
        w.insert(w.end(), d.begin(), d.end());
        for (auto& x : w)
            if (x.text.find("\"identify\"") != std::string::npos) return true;
        return false;
    }));
    r.tr.Inject(R"({"type":"identifyResponse","payload":{}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e2; }));
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 4;
    }));
    r.tr.Ping();
    r.tr.Pong();
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "pending") == 0; }));
    // a result that completes after its connection closed is never sent on the new one
    r.fake.Gate("POST /kick");
    std::string id = r.Send("kickPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK(t::WaitFor([&] { return r.fake.Waiting() == 1; }));
    r.tr.Close("restart");
    uint64_t e3 = r.tr.Open();
    r.tr.Inject(R"({"type":"identifyResponse","payload":{}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e3; }));
    r.fake.Release("POST /kick");
    CHECK(t::WaitFor([&] { return r.HealthNum("requests", "droppedResponses") >= 1; }));
    r.tr.Drain();
    CHECK(r.tr.WireFrames("response", id).empty());
}

void BacklogLatency() {
    t::Group("bridge-backlog-latency");
    Rig r("backlog");
    for (int i = 0; i < 5000; i++) r.fake.PushEvent("chat-message", "{\"msg\":\"m" + std::to_string(i) + "\"}");
    r.Start();
    // wait until the whole backlog is in the outbox
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "admitted") == 5000; }, 10000));
    r.Connect();
    std::string id = r.Send("testReachability", "{}");
    int64_t t0 = t::SteadyMs();
    size_t eventsBefore = 0;
    bool answered = false;
    // a slow socket: 64 frames per 5 ms
    while (t::SteadyMs() - t0 < 5000) {
        for (auto& w : r.tr.Drain(64)) {
            if (w.kind == FrameKind::Event && !answered) eventsBefore++;
            if (w.text.find(id) != std::string::npos) answered = true;
        }
        if (answered) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    int64_t latency = t::SteadyMs() - t0;
    CHECK_MSG(answered, "request not answered during replay");
    CHECK_MSG(latency < 1000, "request latency " + std::to_string(latency) + "ms during a 5000-event replay");
    CHECK_MSG(eventsBefore < 2000, std::to_string(eventsBefore) + " events went out before the response");
    printf("backlog: response after %lldms with %zu of 5000 replay events ahead of it\n", (long long)latency, eventsBefore);
    // the replay itself completes and is confirmed
    CHECK(t::WaitFor(
        [&] {
            r.tr.Drain();
            return r.Events().size() >= 5000;
        },
        15000));
    r.tr.Ping();
    r.tr.Pong();
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "pending") == 0; }, 5000));
    CHECK_EQ(r.Events().size(), (size_t)5000);
}

void Adversarial() {
    t::Group("bridge-adversarial");
    Rig r("adversarial");
    r.Start();
    r.Connect();
    JsonValue resp;
    // duplicate requestId while the first is still running, and again after it completed
    r.fake.Gate("POST /kick");
    std::string id = r.Send("kickPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}", "dup-1");
    CHECK(t::WaitFor([&] { return r.fake.Waiting() == 1; }));
    r.Send("kickPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}", "dup-1");
    CHECK(r.Response("dup-1", resp) && resp.get("error") && resp.get("error")->str == "duplicate requestId");
    r.fake.Release("POST /kick");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.tr.WireFrames("response", "dup-1").size() == 2;
    }));
    CHECK_EQ(r.fake.CallCount("POST /kick"), 1);
    r.Send("getPlayers", "{}", "dup-1");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.tr.WireFrames("response", "dup-1").size() == 3;
    }));
    CHECK(r.tr.WireFrames("response", "dup-1").back().get("error")->str == "duplicate requestId");
    // requestId length: 128 served, 129 dropped
    std::string ok128(128, 'a'), bad129(129, 'b');
    r.Send("getPlayers", "{}", ok128);
    CHECK(r.Response(ok128, resp));
    r.Send("getPlayers", "{}", bad129);
    CHECK(!r.Response(bad129, resp, 300));
    CHECK(t::WaitFor([&] { return r.HealthNum("requests", "oversizeRequestIds") == 1; }));
    // malformed frames and nesting beyond 64 are ignored; the connection keeps serving
    r.tr.Inject("not json");
    r.tr.Inject("{\"type\":\"request\",");
    r.tr.Inject("{\"type\":\"request\",\"requestId\":\"deep\",\"payload\":" + std::string(70, '[') + std::string(70, ']') + "}");
    CHECK(!r.Response("deep", resp, 300));
    CHECK(t::WaitFor([&] { return r.HealthNum("requests", "malformedFrames") == 3; }));
    // args given as a JSON string nested too deep
    r.Send("getPlayer", JsonStr(std::string(65, '[') + std::string(65, ']')), "deep-args");
    CHECK(r.Response("deep-args", resp) && resp.get("error") &&
          resp.get("error")->str == "request args exceed JSON nesting depth 64");
    // explicit nulls in args (Takaro sends them for optional fields)
    resp = r.Call("giveItem", std::string("{\"gameId\":\"") + LIMON + "\",\"item\":\"Wood\",\"amount\":null,\"quality\":null}");
    CHECK(resp.get("payload") && !resp.get("error"));
    // a give that does not fit answers an error, never success, in the plugin's own words
    resp = r.Call("giveItem", std::string("{\"gameId\":\"") + LIMON + "\",\"item\":\"TooMany\",\"amount\":5}");
    CHECK(!resp.get("payload") && resp.get("error") &&
          resp.get("error")->str == "Limon has no inventory space for 5 x Torch; nothing was given");
    resp = r.Call("getPlayers", "null");  // (the kick above took Limon offline in the mock)
    CHECK(resp.get("payload") && resp.get("payload")->type == JsonValue::Array && resp.get("payload")->arr.size() == 1);
    // missing action / missing requestId
    r.tr.Inject(R"({"type":"request","requestId":"no-action","payload":{}})");
    CHECK(r.Response("no-action", resp) && resp.get("error")->str == "Takaro request missing action");
    r.tr.Inject(R"({"type":"request","payload":{"action":"getPlayers"}})");
    // unknown frame types and Takaro errors are tolerated
    r.tr.Inject(R"({"type":"error","payload":{"message":"something"}})");
    r.tr.Inject(R"({"type":"weird"})");
    resp = r.Call("testReachability", "{}");
    CHECK(resp.get("payload") && resp.get("payload")->get("connectable")->b);
}

void OverloadAndTimeouts() {
    t::Group("bridge-overload-timeouts");
    {
        Rig r("overload");
        r.o.config.actionWorkers = 4;
        r.o.config.actionTimeoutMs = 60000;
        r.Start();
        r.Connect();
        r.fake.Gate("POST /kick");
        for (int i = 0; i < 130; i++) r.Send("kickPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}", "o-" + std::to_string(i));
        int overloaded = 0;
        CHECK(t::WaitFor([&] {
            r.tr.Drain();
            overloaded = 0;
            for (auto& f : r.tr.WireFrames("response"))
                if (f.get("error") && f.get("error")->str == "native action queue overloaded") overloaded++;
            return overloaded == 2;
        }));
        CHECK_EQ(overloaded, 2);
        r.fake.Release("POST /kick");
        CHECK(t::WaitFor(
            [&] {
                r.tr.Drain();
                return r.tr.WireFrames("response").size() == 130;
            },
            10000));
    }
    {
        Rig r("timeout");
        r.o.config.actionWorkers = 1;
        r.o.config.actionTimeoutMs = 300;
        r.Start();
        r.Connect();
        r.fake.Gate("POST /kick");
        std::string a = r.Send("kickPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}", "slow-a");
        CHECK(t::WaitFor([&] { return r.fake.Waiting() == 1; }));
        std::string b = r.Send("kickPlayer", std::string("{\"gameId\":\"") + GUEST + "\"}", "slow-b");
        JsonValue ra, rb;
        CHECK(r.Response(a, ra, 2000) && ra.get("error") &&
              ra.get("error")->str == "Enshrouded plugin call 'kickPlayer' timed out after 300ms");
        CHECK(r.Response(b, rb, 2000) && rb.get("error") &&
              rb.get("error")->str.find("did not start 'kickPlayer'") != std::string::npos);
        r.fake.Release("POST /kick");
        CHECK(t::WaitFor([&] { return r.HealthNum("requests", "lateResults") == 1; }));
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        r.tr.Drain();
        CHECK_EQ(r.tr.WireFrames("response", a).size(), (size_t)1);  // the late result is dropped
        CHECK_EQ(r.tr.WireFrames("response", b).size(), (size_t)1);
        CHECK_EQ(r.fake.CallCount("POST /kick"), 1);  // the unstarted job was cancelled, never ran
    }
}

void TimedBans() {
    t::Group("bridge-timed-bans");
    Rig r("timed-bans");
    r.Start();
    r.Connect();
    std::string until = FormatIsoMs(r.wall + 60000);
    JsonValue resp = r.Call("banPlayer", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\"},\"reason\":\"grief\",\"expiresAt\":\"" + until + "\"}");
    CHECK(resp.get("payload") && !resp.get("error"));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(LIMON) != std::string::npos; }));
    CHECK(File(r.StateDir() + "/ban-intent.json") == "[]");
    resp = r.Call("listBans", "{}");
    const JsonValue* bans = resp.get("payload");
    CHECK(bans && bans->arr.size() == 1 && bans->arr[0].get("expiresAt")->str == until &&
          bans->arr[0].get("reason")->str == "grief");
    // a second timed ban on GUEST, then made permanent: the timed record goes away
    std::string until2 = FormatIsoMs(r.wall + 120000);
    r.Call("banPlayer", std::string("{\"gameId\":\"") + GUEST + "\",\"expiresAt\":\"" + until2 + "\"}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(GUEST) != std::string::npos; }));
    r.Call("banPlayer", std::string("{\"gameId\":\"") + GUEST + "\",\"expiresAt\":null}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(GUEST) == std::string::npos; }));
    // invalid expiry is refused before anything happens in the game
    int bansBefore = r.fake.CallCount("POST /ban");
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":\"next tuesday\"}");
    CHECK(resp.get("error") && resp.get("error")->str.find("not an ISO-8601") != std::string::npos);
    CHECK_EQ(r.fake.CallCount("POST /ban"), bansBefore);
    // time passes: the connector lifts the expired ban itself
    CHECK_EQ(r.fake.CallCount("POST /unban"), 0);
    r.wall += 61000;
    CHECK(t::WaitFor([&] { return r.fake.CallCount("POST /unban") == 1; }));
    t::RecordedRequest req;
    CHECK(r.fake.LastRequest("POST", "/unban", req) && req.body.get("gameId")->str == LIMON);
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json") == "[]"; }));
    CHECK(t::WaitFor([&] { return r.Health().get("timedBans") && r.Health().get("timedBans")->get("expired")->num == 1; }));
    resp = r.Call("listBans", "{}");
    bool limonGone = resp.get("payload") && !resp.get("payload")->arr.empty();  // GUEST's permanent ban stays
    for (auto& b : resp.get("payload") ? resp.get("payload")->arr : std::vector<JsonValue>())
        limonGone = limonGone && b.get("player")->get("gameId")->str == GUEST;
    CHECK(limonGone);
    // the expiry survives a restart
    r.Call("banPlayer", std::string("{\"gameId\":\"") + GUEST + "\",\"expiresAt\":\"" + FormatIsoMs(r.wall + 5000) + "\"}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(GUEST) != std::string::npos; }));
    r.Stop();
    r.wall += 6000;
    r.Start();
    CHECK(t::WaitFor([&] { return r.fake.CallCount("POST /unban") == 2; }));
}

// The game bans only connected accounts. A ban for an offline player (a dashboard ban, a global ban) succeeds,
// waits in deferred-bans.json and is applied the moment that player joins (it used to fail with "player not online").
void DeferredBans() {
    t::Group("bridge-deferred-bans");
    Rig r("deferred-bans");
    const char* NEWBIE = "76561198000009999";
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.neverSeen.push_back(NEWBIE);
        r.fake.banNeedsOnline = true;
    }
    r.Start();
    r.Connect();
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/known-players.json").find(LIMON) != std::string::npos; }));
    // never seen: the ban is kept, not refused
    JsonValue resp = r.Call("banPlayer", std::string("{\"player\":{\"gameId\":\"") + NEWBIE + "\"},\"reason\":\"grief\",\"expiresAt\":null}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json").find(NEWBIE) != std::string::npos; }));
    // nameless (never seen) entries stay out of listBans: Takaro rejects the whole list over one
    resp = r.Call("listBans", "{}");
    CHECK_MSG(resp.get("payload") && resp.get("payload")->arr.empty(), JsonDump(resp));
    // he joins: banned (the game kicks him) within the ban check, and the deferred record goes away
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players.arr.push_back(t::J(std::string("{\"gameId\":\"") + NEWBIE + "\",\"name\":\"Newbie\",\"steamId\":\"" +
                                          NEWBIE + "\",\"online\":true}"));
    }
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + NEWBIE + "\",\"name\":\"Newbie\",\"steamId\":\"" + NEWBIE + "\"}}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json") == "[]"; }, 5000));
    t::RecordedRequest req;
    CHECK(r.fake.LastRequest("POST", "/ban", req) && req.body.get("gameId")->str == NEWBIE &&
          req.body.get("reason")->str == "grief" && !req.body.get("expiresAt"));
    CHECK(t::WaitFor([&] { return r.Health().get("timedBans") && r.Health().get("timedBans")->get("deferredApplied")->num == 1; }));
    resp = r.Call("listBans", "{}");
    CHECK_MSG(resp.get("payload") && resp.get("payload")->arr.size() == 1, JsonDump(resp));

    // a known player who is offline: a timed ban waits, listBans reports it with his name and expiry, unban drops it
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players.arr.erase(r.fake.players.arr.begin());  // Limon leaves
    }
    r.fake.PushEvent("player-disconnected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    std::string until = FormatIsoMs(r.wall + 3600000);
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"reason\":\"afk farm\",\"expiresAt\":\"" + until + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json").find(LIMON) != std::string::npos; }));
    resp = r.Call("listBans", "{}");
    bool listed = false;
    for (auto& b : resp.get("payload") ? resp.get("payload")->arr : std::vector<JsonValue>())
        if (b.get("player")->get("gameId")->str == LIMON)
            listed = b.get("player")->get("name")->str == "Limon" && b.get("expiresAt")->str == until &&
                     b.get("reason")->str == "afk farm";
    CHECK_MSG(listed, JsonDump(resp));
    resp = r.Call("unbanPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json") == "[]"; }));

    // never seen + unban: the game has no ban to lift (404), dropping the deferred one is the unban
    const char* OTHER = "76561198000008888";
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.neverSeen.push_back(OTHER);
    }
    r.Call("banPlayer", std::string("{\"gameId\":\"") + OTHER + "\"}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json").find(OTHER) != std::string::npos; }));
    resp = r.Call("unbanPlayer", std::string("{\"gameId\":\"") + OTHER + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json") == "[]"; }));
    // still an error for an unban of someone with no ban at all
    resp = r.Call("unbanPlayer", std::string("{\"gameId\":\"") + OTHER + "\"}");
    CHECK(resp.get("error"));

    // a timed ban that runs out before the player ever joins is dropped, and survives a restart until then
    r.Call("banPlayer", std::string("{\"gameId\":\"") + OTHER + "\",\"expiresAt\":\"" + FormatIsoMs(r.wall + 10000) + "\"}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json").find(OTHER) != std::string::npos; }));
    r.Stop();
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] { return r.Health().get("timedBans") && r.Health().get("timedBans")->get("deferred")->num == 1; }));
    r.wall += 11000;
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json") == "[]"; }));
    // an expiry already in the past is nothing to enforce
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + OTHER + "\",\"expiresAt\":\"" + FormatIsoMs(r.wall - 1000) + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK_EQ(File(r.StateDir() + "/deferred-bans.json"), std::string("[]"));
}

void CorruptBanStore() {
    t::Group("bridge-corrupt-ban-store");
    Rig r("corrupt-bans");
    std::string err;
    EnsureDirectory(r.StateDir(), err);
    t::WriteFile(r.StateDir() + "/timed-bans.json", "[{\"gameId\":\"x\",\"expiresAt\":");
    r.Start();
    r.Connect();
    JsonValue resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":\"2030-01-01T00:00:00.000Z\"}");
    CHECK(resp.get("error") && resp.get("error")->str.find("timed-ban store") != std::string::npos);
    CHECK_EQ(r.fake.CallCount("POST /ban"), 0);
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}");  // permanent: allowed
    CHECK(resp.get("payload") && !resp.get("error"));
    resp = r.Call("listBans", "{}");
    CHECK(resp.get("error") && resp.get("error")->str.find("listBans refused") != std::string::npos);
    CHECK_EQ(File(r.StateDir() + "/timed-bans.json"), std::string("[{\"gameId\":\"x\",\"expiresAt\":"));  // untouched
    CHECK(t::WaitFor([&] { return r.fake.Capability("connectorState").rfind("degraded|", 0) == 0; }));
    resp = r.Call("testReachability", "{}");
    CHECK(resp.get("payload") && resp.get("payload")->get("connectable")->b);
}

void BanIntentRecovery() {
    t::Group("bridge-ban-intent-recovery");
    Rig r("intent");
    std::string err;
    EnsureDirectory(r.StateDir(), err);
    t::WriteFile(r.StateDir() + "/ban-intent.json",
                 std::string("[{\"id\":\"r1:a\",\"op\":\"ban\",\"gameId\":\"") + LIMON +
                     "\",\"expiresAt\":\"2030-01-01T00:00:00.000Z\",\"reason\":\"grief\",\"at\":1},"
                     "{\"id\":\"r2:b\",\"op\":\"unban\",\"gameId\":\"" + GUEST + "\",\"at\":2}]");
    r.Start();
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/ban-intent.json") == "[]"; }));
    std::string bans = File(r.StateDir() + "/timed-bans.json");
    CHECK(bans.find(LIMON) != std::string::npos && bans.find("2030-01-01T00:00:00.000Z") != std::string::npos);
    // the interrupted unban is finished by the expiry loop
    CHECK(t::WaitFor([&] { return r.fake.CallCount("POST /unban") == 1; }));
    t::RecordedRequest req;
    CHECK(r.fake.LastRequest("POST", "/unban", req) && req.body.get("gameId")->str == GUEST);
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(GUEST) == std::string::npos; }));
}

void ReconcileAndLocationFallback() {
    t::Group("bridge-reconcile");
    Rig r("reconcile");
    std::string err;
    EnsureDirectory(r.StateDir(), err);
    std::string limon = std::string("{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON +
                        "\",\"platformId\":\"steam:" + LIMON + "\"}";
    t::WriteFile(r.StateDir() + "/online-players.json", "[" + limon + "]");
    r.fake.players = t::J("[]");  // the server restarted while Limon was online
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
    auto ev = r.Events("player-disconnected");
    CHECK(!ev.empty() && t::JsonTextEq(JsonDump(*ev[0].get("payload")->get("data")), "{\"player\":" + limon + "}"));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/online-players.json") == "[]"; }));
    // Takaro asks for the location right after the event: no position is known, so none is invented (protocol 0
    // passes the plugin's error on; Takaro stores the event either way)
    JsonValue resp = r.Call("getPlayerLocation", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK_MSG(resp.get("error") && !resp.get("payload"), JsonDump(resp));
    // other players have no window
    resp = r.Call("getPlayerLocation", "{\"gameId\":\"nobody\"}");
    CHECK(resp.get("error") && resp.get("error")->str == "Enshrouded plugin HTTP 404 for /players/nobody/location: player not found");
}

void LocationAfterLeave() {
    t::Group("bridge-location-fallback");
    Rig r("location");
    r.Start();
    r.Connect();
    JsonValue resp = r.Call("getPlayerLocation", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK(resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"x":10.5,"y":20,"z":-3})"));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players.arr.erase(r.fake.players.arr.begin());
    }
    r.fake.PushEvent("player-disconnected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
    resp = r.Call("getPlayerLocation", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK(resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"x":10.5,"y":20,"z":-3})"));
}

void WindowRules() {
    t::Group("bridge-location-window");
    Rig r("window");
    r.o.transport = &r.tr;
    r.store.reset(new Store(ResolveStatePaths(r.dir, [](const char*) { return std::string(); })));
    r.o.store = r.store.get();
    Bridge b(r.o);  // not started: exercise the window bookkeeping directly
    JsonValue player = t::J(std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    JsonValue args = t::J(std::string("{\"gameId\":\"") + LIMON + "\"}");
    JsonValue fb;
    b.NoteConnectionEvent("chat-message", player, 0);
    CHECK(!b.EventLocationFallback(args, 0, fb));
    b.NoteConnectionEvent("player-disconnected", player, 1000);
    CHECK(!b.EventLocationFallback(args, 1000, fb));  // a window, but no real position: never 0,0,0
    r.store->Positions()[LIMON] = t::J(R"({"x":1.5,"y":2,"z":-3,"at":1})");
    CHECK(b.EventLocationFallback(args, 1000 + Bridge::kLocationFallbackMs, fb) && t::JsonTextEq(JsonDump(fb), R"({"x":1.5,"y":2,"z":-3})"));
    CHECK(!b.EventLocationFallback(args, 2000 + Bridge::kLocationFallbackMs, fb));
    CHECK(!b.EventLocationFallback(t::J("{\"gameId\":\"someone-else\"}"), 0, fb));
    CHECK(!b.EventLocationFallback(t::J("{}"), 0, fb));
}

// A crash with Limon online: the position sampled before it, persisted, places the reconciled disconnect.
void CrashKeepsLastPosition() {
    t::Group("bridge-crash-last-position");
    Rig r("crash-position");
    std::string err;
    EnsureDirectory(r.StateDir(), err);
    std::string limon = std::string("{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON +
                        "\",\"platformId\":\"steam:" + LIMON + "\"}";
    t::WriteFile(r.StateDir() + "/online-players.json", "[" + limon + "]");
    t::WriteFile(r.StateDir() + "/last-positions.json",
                 std::string("{\"") + LIMON + "\":{\"x\":3607.96,\"y\":867.27,\"z\":1336.6,\"at\":1}}");
    r.fake.players = t::J("[]");
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
    // the event itself stays exactly the DTO fields: Takaro drops events with keys it does not know
    auto ev = r.Events("player-disconnected");
    CHECK(!ev.empty() && t::JsonTextEq(JsonDump(*ev[0].get("payload")->get("data")), "{\"player\":" + limon + "}"));
    JsonValue resp = r.Call("getPlayerLocation", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK_MSG(resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"x":3607.96,"y":867.27,"z":1336.6})"),
              JsonDump(resp));
}

// While Limon is online the bridge reads his position itself (Takaro never asks here), keeps it on disk, and
// answers Takaro's location request after the disconnect with it. A new session forgets the old position.
void SampledPositionPlacesDisconnect() {
    t::Group("bridge-sampled-position");
    Rig r("sampled-position");
    r.o.positionSampleMs = 100;
    r.Start();
    r.Connect();
    std::string who = std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}";
    r.fake.PushEvent("player-connected", who);
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/last-positions.json").find("10.5") != std::string::npos; }, 8000));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);  // he walks on
        r.fake.locations = t::J(std::string("{\"") + LIMON + "\":{\"x\":44,\"y\":5,\"z\":6}}");
    }
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/last-positions.json").find("44") != std::string::npos; }, 8000));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);  // ... and leaves: the game no longer knows him
        r.fake.players.arr.erase(r.fake.players.arr.begin());
    }
    r.fake.PushEvent("player-disconnected", who);
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
    JsonValue resp = r.Call("getPlayerLocation", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK_MSG(resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"x":44,"y":5,"z":6})"), JsonDump(resp));
    r.fake.PushEvent("player-connected", who);
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/last-positions.json").find("44") == std::string::npos; }, 8000));
}

// Takaro's shutdown reads everyone's position first, so the disconnects of the shutdown are placed exactly.
void ShutdownReadsPositions() {
    t::Group("bridge-shutdown-positions");
    Rig r("shutdown-positions");
    r.o.positionSampleMs = 0;  // only the shutdown read
    r.Start();
    r.Connect();
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.locations = t::J(std::string("{\"") + LIMON + "\":{\"x\":7,\"y\":8,\"z\":9}}");
    }
    r.Call("shutdown", "{}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/last-positions.json").find("\"x\":7") != std::string::npos; }));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[]");
    }
    r.fake.PushEvent("player-disconnected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
    JsonValue resp = r.Call("getPlayerLocation", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK_MSG(resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"x":7,"y":8,"z":9})"), JsonDump(resp));
}

void LogTailFallback() {
    t::Group("bridge-log-tail");
    Rig r("logtail");
    r.o.config.logTail = LogTailMode::Auto;
    r.fake.health = t::J(R"({"status":"ok","capabilities":{"logEvents":"degraded","players":"degraded"}})");
    t::WriteFile(r.o.config.logFile, "[I 00:00:01,000] boot\n");
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"RingName\",\"steamId\":\"" + LIMON + "\"}}");
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] { return r.Health().get("logTail") && r.Health().get("logTail")->get("active")->b; }));
    FILE* f = fopen(r.o.config.logFile.c_str(), "ab");
    std::string lines = std::string("[I 00:03:52,650] [online] Added peer 0(1) (steamid:") + LIMON + ")\n" +
                        "[I 00:04:24,062] [server] Machine '1': Player '0(0)' logged in\n"
                        "[I 00:04:24,063] [server] Player 'Limon' logged in with Permissions:\n";
    fwrite(lines.data(), 1, lines.size(), f);
    fclose(f);
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-connected").size() == 1;
    }));
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    r.tr.Drain();
    auto ev = r.Events("player-connected");
    CHECK_EQ(ev.size(), (size_t)1);  // the ring's connect was suppressed while the tail owns joins
    CHECK(!ev.empty() && ev[0].get("payload")->get("data")->get("player")->get("name")->str == "Limon");
    // the plugin's player list is empty while degraded; reconciliation must not drop the tail's join
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[]");
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(700));
    r.tr.Drain();
    CHECK(r.Events("player-disconnected").empty());
    // getPlayers answers from the tail's list, not the plugin's empty one
    JsonValue players = r.Call("getPlayers", "{}");
    const JsonValue* list = players.get("payload");
    CHECK(list && list->type == JsonValue::Array && list->arr.size() == 1 &&
          list->arr[0].get("gameId")->str == LIMON && list->arr[0].get("name")->str == "Limon");
    // the hook recovers: the tail switches off
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.health = t::J(R"({"status":"ok","capabilities":{"logEvents":"ok","players":"ok"}})");
    }
    CHECK(t::WaitFor([&] { return !r.Health().get("logTail")->get("active")->b; }));
}

void LogFilter() {
    t::Group("bridge-log-filter");
    for (int mode = 0; mode < 2; mode++) {
        Rig r(mode ? "logfilter-none" : "logfilter");
        r.o.config.logEvents = mode ? LogEventsMode::None : LogEventsMode::Filtered;
        r.fake.PushEvent("log", "{\"msg\":\"-------------- Session ----------------\",\"level\":\"info\"}");
        r.fake.PushEvent("log", "{\"msg\":\"[server] Saved\",\"level\":\"info\"}");
        r.fake.PushEvent("chat-message", "{\"msg\":\"marker\"}");
        r.Start();
        r.Connect();
        CHECK(t::WaitFor([&] {
            r.tr.Drain();
            return r.Events("chat-message").size() == 1;
        }));
        auto logs = r.Events("log");
        CHECK_EQ(logs.size(), (size_t)(mode ? 0 : 1));
        if (!mode && !logs.empty()) CHECK(t::JsonTextEq(JsonDump(*logs[0].get("payload")->get("data")), R"({"msg":"[server] Saved"})"));
    }
}

void LogBudget() {
    t::Group("bridge-log-budget");
    Rig r("logbudget");
    r.o.logBudget = 10;
    r.o.logWindowMs = 400;
    for (int i = 0; i < 25; i++) r.fake.PushEvent("log", "{\"msg\":\"[boot] line " + std::to_string(i) + "\",\"level\":\"info\"}");
    r.fake.PushEvent("chat-message", "{\"msg\":\"after the boot lines\"}");
    r.Start();
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "admitted") == 26; }));
    r.Connect();
    // the first window carries the budget and no more; the chat line waits behind the logs, in order
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("log").size() >= 10;
    }));
    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    r.tr.Drain();
    CHECK_EQ(r.Events("log").size(), (size_t)10);
    CHECK_EQ(r.Events("chat-message").size(), (size_t)0);
    // later windows deliver the rest; nothing is dropped
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("chat-message").size() == 1;
    }, 5000));
    auto logs = r.Events("log");
    CHECK_EQ(logs.size(), (size_t)25);
    if (logs.size() == 25)
        CHECK(t::JsonTextEq(JsonDump(*logs[24].get("payload")->get("data")), R"({"msg":"[boot] line 24"})"));
}

void OutboxSurvivesRestart() {
    t::Group("bridge-outbox-restart");
    Rig r("restart");
    r.fake.PushEvent("chat-message", "{\"msg\":\"durable\"}");
    r.Start();
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/event-outbox.json").find("durable") != std::string::npos; }));
    r.Stop();
    // the process died: the ring is gone, a new boot starts empty
    r.fake.NewBoot("boot-b");
    r.tr.wire.clear();
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("chat-message").size() == 1;
    }));
    r.tr.Ping();
    r.tr.Pong();
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/event-outbox.json").find("durable") == std::string::npos; }));
    CHECK(File(r.StateDir() + "/event-outbox.json").find("\"bootId\":\"boot-b\"") != std::string::npos);
}

void NewBootReconciles() {
    t::Group("bridge-new-boot");
    Rig r("newboot");
    r.Start();
    r.Connect();
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + GUEST + "\",\"name\":\"Guest\",\"steamId\":\"" + GUEST + "\"}}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/online-players.json").find(GUEST) != std::string::npos; }));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[]");
    }
    r.fake.NewBoot("boot-new");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
}

void PeriodicReconcileNeedsTwoMisses() {
    t::Group("bridge-periodic-reconcile");
    Rig r("periodic");
    r.o.reconcileIntervalMs = 150;
    r.Start();
    r.Connect();
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + LIMON + "\",\"name\":\"Limon\",\"steamId\":\"" + LIMON + "\"}}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/online-players.json").find(LIMON) != std::string::npos; }));
    std::this_thread::sleep_for(std::chrono::milliseconds(400));  // several checks while Limon is listed
    r.tr.Drain();
    CHECK(r.Events("player-disconnected").empty());
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[]");  // left without a leave line reaching the ring
    }
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-disconnected").size() == 1;
    }));
}

void OfflineGetPlayer() {
    t::Group("bridge-offline-getplayer");
    Rig r("offline");
    r.Start();
    r.Connect();
    r.Call("getPlayers", "{}");
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players.arr.pop_back();  // Guest leaves
    }
    CHECK(t::WaitFor([&] {
        JsonValue resp = r.Call("getPlayer", std::string("{\"gameId\":\"") + GUEST + "\"}");
        return resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")),
                                                    std::string("{\"gameId\":\"") + GUEST + "\",\"name\":\"Guest\",\"steamId\":\"" +
                                                        GUEST + "\",\"platformId\":\"steam:" + GUEST + "\"}");
    }, 2000));
    JsonValue resp = r.Call("getPlayer", "{\"gameId\":\"123\"}");
    CHECK(resp.get("payload") && t::JsonTextEq(JsonDump(*resp.get("payload")), "{}"));
}

void CorruptOutbox() {
    t::Group("bridge-corrupt-outbox");
    Rig r("corrupt-outbox");
    std::string err;
    EnsureDirectory(r.StateDir(), err);
    t::WriteFile(r.StateDir() + "/event-outbox.json", "garbage");
    r.fake.PushEvent("chat-message", "{\"msg\":\"x\"}");
    r.Start();
    r.Connect();
    JsonValue resp = r.Call("getPlayers", "{}");
    CHECK(resp.get("payload"));
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    r.tr.Drain();
    CHECK(r.Events().empty());
    CHECK_EQ(File(r.StateDir() + "/event-outbox.json"), std::string("garbage"));
    CHECK(t::WaitFor([&] { return r.fake.Capability("connectorState").find("outbox") != std::string::npos; }));
    CHECK(t::WaitFor([&] { return r.Health().get("outbox") && !r.Health().get("outbox")->get("usable")->b; }));
}


// ---- ban safety: events never reach another Takaro account; ban dates, ban stores and expiries ----

bool OutboxHas(Rig& r, const std::string& text) { return File(r.StateDir() + "/event-outbox.json").find(text) != std::string::npos; }

// Delivered chat-message texts, in order.
std::vector<std::string> ChatTexts(Rig& r) {
    std::vector<std::string> out;
    for (auto& f : r.Events("chat-message")) out.push_back(Str(f.get("payload")->get("data")->get("msg")).value_or(""));
    return out;
}

void AccountChangeLive() {
    t::Group("bridge-account-change-live");
    Rig r("account-live");
    r.fake.PushEvent("chat-message", "{\"msg\":\"for-account-a\"}");
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + GUEST + "\",\"name\":\"Guest\",\"steamId\":\"" + GUEST + "\"}}");
    r.Start();
    CHECK(t::WaitFor([&] { return OutboxHas(r, "for-account-a"); }));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/online-players.json").find(GUEST) != std::string::npos; }));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[]");  // Guest left while account A was connected
    }
    // a new identity: the unsent events of A are dropped, not sent to B
    r.bridge->Reconfigure({"", "registration-secret-2", "identity-other", "Rig"}, true);
    CHECK(t::WaitFor([&] { return !OutboxHas(r, "for-account-a"); }));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/online-players.json") == "[]"; }));
    r.fake.PushEvent("chat-message", "{\"msg\":\"for-account-b\"}");
    CHECK(t::WaitFor([&] { return OutboxHas(r, "for-account-b"); }));
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return ChatTexts(r).size() == 1;
    }));
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    r.tr.Drain();
    auto texts = ChatTexts(r);
    CHECK_MSG(texts.size() == 1 && texts[0] == "for-account-b", JsonDump(JStr(texts.empty() ? "" : texts[0])));
    CHECK(r.Events("player-disconnected").empty());  // Guest's leave belongs to account A
    // a changed URL is another account too
    r.fake.PushEvent("chat-message", "{\"msg\":\"unsent-b\"}");
    CHECK(t::WaitFor([&] { return OutboxHas(r, "unsent-b"); }));
    r.bridge->Reconfigure({"wss://elsewhere:8443/", "registration-secret-2", "identity-other", "Rig"}, true);
    CHECK(t::WaitFor([&] { return !OutboxHas(r, "unsent-b"); }));
}

void AccountChangeWhileStopped() {
    t::Group("bridge-account-change-restart");
    Rig r("account-restart");
    r.fake.PushEvent("chat-message", "{\"msg\":\"old-account\"}");
    r.Start();
    CHECK(t::WaitFor([&] { return OutboxHas(r, "old-account"); }));
    r.Stop();
    std::string streamBefore = File(r.StateDir() + "/event-outbox.json");
    r.o.config.registrationToken = "registration-other";
    r.fake.NewBoot("boot-b");
    r.tr.wire.clear();
    r.Start();
    r.Connect();
    r.fake.PushEvent("chat-message", "{\"msg\":\"new-account\"}");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return !ChatTexts(r).empty();
    }));
    auto texts = ChatTexts(r);
    CHECK(texts.size() == 1 && texts[0] == "new-account");
    CHECK(!OutboxHas(r, "old-account"));
    // the same account after a restart keeps what was not sent yet
    r.Stop();
    r.fake.PushEvent("chat-message", "{\"msg\":\"kept\"}");
    r.Start();
    CHECK(t::WaitFor([&] { return OutboxHas(r, "kept"); }));
    r.Stop();
    r.fake.NewBoot("boot-c");
    r.tr.wire.clear();
    r.Start();
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        auto t2 = ChatTexts(r);
        return std::find(t2.begin(), t2.end(), "kept") != t2.end();
    }));
}

void NoTokenNoEvents() {
    t::Group("bridge-no-token-no-events");
    // started late (the token was pasted after the server ran): the plugin's earlier events are not sent
    Rig r("late-start");
    r.fake.PushEvent("chat-message", "{\"msg\":\"before-token\"}");
    r.fake.PushEvent("player-connected", std::string("{\"player\":{\"gameId\":\"") + GUEST + "\",\"name\":\"Guest\",\"steamId\":\"" + GUEST + "\"}}");
    r.o.skipRingBacklog = true;
    r.Start();
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    r.fake.PushEvent("chat-message", "{\"msg\":\"after-token\"}");
    CHECK(t::WaitFor([&] { return OutboxHas(r, "after-token"); }));
    CHECK(!OutboxHas(r, "before-token"));
    r.Connect();
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return !ChatTexts(r).empty();
    }));
    CHECK(ChatTexts(r).size() == 1 && ChatTexts(r)[0] == "after-token");
    CHECK(r.Events("player-connected").empty());
    // the token removed: nothing is collected until one is back, and the queue does not carry over
    r.fake.PushEvent("chat-message", "{\"msg\":\"unsent\"}");
    CHECK(t::WaitFor([&] { return OutboxHas(r, "unsent") || r.HealthNum("outbox", "pending") == 0; }));
    r.bridge->Reconfigure({"", "", "identity-secret-1", "Rig"}, false);
    CHECK(t::WaitFor([&] { return !OutboxHas(r, "unsent") || !ChatTexts(r).empty(); }));
    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    r.fake.PushEvent("chat-message", "{\"msg\":\"no-token\"}");
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    CHECK(!OutboxHas(r, "no-token"));
    r.bridge->Reconfigure({"", "registration-secret-2", "identity-secret-1", "Rig"}, true);
    CHECK(t::WaitFor([&] { return r.tr.Retargets().size() == 2; }));
    std::this_thread::sleep_for(std::chrono::milliseconds(100));  // the ring is read up to the change first
    r.fake.PushEvent("chat-message", "{\"msg\":\"token-back\"}");
    CHECK(t::WaitFor([&] { return OutboxHas(r, "token-back"); }));
    CHECK(!OutboxHas(r, "no-token"));
}

void BanDates() {
    t::Group("bridge-ban-dates");
    Rig r("ban-dates");
    r.Start();
    r.Connect();
    // only absent or null is permanent: anything else that is not a date is refused before the game acts
    for (const char* bad : {"\"\"", "\"   \"", "true", "{}", "[]", "\"garbage\"", "\"2030-01-01T00:00:00\"", "-5"}) {
        JsonValue resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":" + bad + "}");
        CHECK_MSG(resp.get("error"), std::string("expiresAt ") + bad + ": " + JsonDump(resp));
    }
    CHECK_EQ(r.fake.CallCount("POST /ban"), 0);
    // a date already over bans nobody, even an online player
    JsonValue resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":\"" + FormatIsoMs(r.wall - 1000) + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK_EQ(r.fake.CallCount("POST /ban"), 0);
    // UTC offsets count: 1 minute ahead written as +02:00
    std::string iso = FormatIsoMs(r.wall + 2 * 3600000 + 60000);  // ...Z, two hours and a minute ahead
    std::string local = iso.substr(0, iso.size() - 1) + "+02:00";  // the same wall clock at +02:00 = one minute ahead
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":\"" + local + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(LIMON) != std::string::npos; }));
    r.wall += 61000;
    CHECK(t::WaitFor([&] { return r.fake.CallCount("POST /unban") == 1; }));
    // Takaro's own "permanent" is a timed ban in 3021: kept as a timed ban, not refused
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + GUEST + "\",\"expiresAt\":\"3021-12-31T00:00:00.000Z\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find("3021-12-31") != std::string::npos; }));
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + GUEST + "\",\"expiresAt\":null}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
}

void BanStoreSaveFails() {
    t::Group("bridge-ban-store-save-fails");
    Rig r("ban-save-fails");
    const char* AWAY = "76561198000007777";
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.neverSeen.push_back(AWAY);
        r.fake.banNeedsOnline = true;
    }
    r.Start();
    r.Connect();
    std::string err;
    // a directory where the file goes: every save of the deferred store fails
    CHECK(EnsureDirectory(r.StateDir() + "/deferred-bans.json", err));
    JsonValue resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + AWAY + "\",\"reason\":\"grief\"}");
    CHECK_MSG(resp.get("error") && resp.get("error")->str.find("could not be saved") != std::string::npos, JsonDump(resp));
    CHECK(t::WaitFor([&] { return r.Health().get("timedBans") && r.Health().get("timedBans")->get("deferred")->num == 0; }));
    std::remove((r.StateDir() + "/deferred-bans.json").c_str());
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + AWAY + "\",\"reason\":\"grief\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/deferred-bans.json").find(AWAY) != std::string::npos; }));

    // the timed store cannot be written: the game ban happened, so the answer says so and the intent stays journalled
    CHECK(EnsureDirectory(r.StateDir() + "/timed-bans.json", err));
    std::string until = FormatIsoMs(r.wall + 3600000);
    resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":\"" + until + "\"}");
    CHECK_MSG(resp.get("error") && resp.get("error")->str.find("timed-ban store could not be saved") != std::string::npos, JsonDump(resp));
    CHECK(File(r.StateDir() + "/ban-intent.json").find(LIMON) != std::string::npos);
    r.Stop();
    std::remove((r.StateDir() + "/timed-bans.json").c_str());
    r.Start();  // recovery puts the expiry back
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json").find(until) != std::string::npos; }));
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/ban-intent.json") == "[]"; }));
}

void ExpiryNeverGivesUp() {
    t::Group("bridge-expiry-never-gives-up");
    Rig r("expiry-retry");
    std::atomic<int64_t> steady{1000000};
    r.o.steadyMs = [&] { return steady.load(); };
    r.Start();
    r.Connect();
    JsonValue resp = r.Call("banPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"expiresAt\":\"" + FormatIsoMs(r.wall + 5000) + "\"}");
    CHECK_MSG(resp.get("payload") && !resp.get("error"), JsonDump(resp));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.neverSeen.push_back(LIMON);  // the lift fails, as for a lost account hash
    }
    r.wall += 6000;
    for (int i = 1; i <= 24; i++) {
        steady += 3700000;
        CHECK_MSG(t::WaitFor([&] { return r.fake.CallCount("POST /unban") >= i; }), "attempt " + std::to_string(i));
        std::this_thread::sleep_for(std::chrono::milliseconds(50));  // the failure is recorded before the clock moves
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    CHECK(File(r.StateDir() + "/timed-bans.json").find(LIMON) != std::string::npos);
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.neverSeen.clear();
    }
    steady += 3700000;
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/timed-bans.json") == "[]"; }));
}
}  // namespace

// ---- protocol 1 ----

// Opens a connection and returns the identify frame the bridge wrote.
JsonValue OpenForIdentify(Rig& r) {
    r.tr.Open();
    JsonValue identify;
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        auto f = r.tr.WireFrames("identify");
        if (f.empty()) return false;
        identify = f.back();
        return true;
    }));
    return identify;
}

uint64_t IdentifyV1(Rig& r) {
    uint64_t e = r.tr.Epoch();
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1","protocolVersion":1}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e; }));
    CHECK(t::WaitFor([&] { return r.HealthNum(nullptr, "protocol") == 1; }));
    return e;
}

void ProtocolV1Identify() {
    t::Group("bridge-v1-identify");
    Rig r("v1-identify");
    r.o.gameVersion = "1269579";
    r.Start();
    JsonValue id = OpenForIdentify(r);
    const JsonValue& p = AsRecord(id.get("payload"));
    CHECK_EQ(JsonDump(*p.get("protocolVersions")), std::string("[0,1]"));
    const JsonValue* caps = p.get("capabilities");
    CHECK(caps && caps->type == JsonValue::Array && caps->arr.size() == 27);
    std::set<std::string> names;
    const JsonValue* map = nullptr;
    const JsonValue* profile = nullptr;
    const JsonValue* progression = nullptr;
    const JsonValue* characters = nullptr;
    const JsonValue* positionBatch = nullptr;
    for (auto& c : caps->arr) {
        std::string n = c.get("name")->str;
        CHECK_MSG(std::regex_match(n, std::regex("^[a-z][a-zA-Z0-9]*(\\.[a-z][a-zA-Z0-9-]*)*$")), n);
        CHECK_MSG(names.insert(n).second, "duplicate " + n);
        if (n == "map") map = &c;
        if (n == "game.profile") profile = &c;
        if (n == "players.progression") progression = &c;
        if (n == "players.characters") characters = &c;
        if (n == "events.player-positions") positionBatch = &c;
    }
    CHECK(characters && t::JsonTextEq(JsonDump(*characters->get("parameters")), R"({"held":"client"})"));
    CHECK(progression && t::JsonTextEq(JsonDump(*progression->get("parameters")), R"({"source":"client-reported"})"));
    for (const char* need : {"players.list", "players.location", "items.give", "moderation.listBans", "server.shutdown",
                             "locations.list", "events.chat-message", "events.entity-killed"})
        CHECK_MSG(names.count(need), need);
    CHECK(!names.count("testReachability"));
    CHECK(positionBatch && Num(AsRecord(positionBatch->get("parameters")).get("intervalSeconds")) == 3);
    CHECK(map != nullptr);
    if (map) {
        CHECK(t::JsonTextEq(JsonDump(*map->get("parameters")),
                            R"({"dimensions":[{"id":"embervale","name":"Embervale",)"
                            R"("axes":{"horizontal":{"field":"x","direction":"right"},"vertical":{"field":"z","direction":"up"}},)"
                            R"("bounds":{"horizontal":{"min":0,"max":10240},"vertical":{"min":0,"max":10240}},)"
                            R"("source":{"type":"none"}}]})"));
    }
    CHECK(profile != nullptr);
    if (profile) {
        CHECK(t::JsonTextEq(JsonDump(*profile->get("parameters")),
                            R"({"name":"Enshrouded","version":"1269579","icon":{"revision":")" + GameIconRevision() +
                                R"(","size":)" + std::to_string(GameIconPng().size()) + "}}"));
    }
    CHECK_EQ(Str(p.get("game")).value_or(""), std::string("enshrouded"));
    CHECK_EQ(Str(AsRecord(p.get("connector")).get("version")).value_or(""), std::string(kConnectorVersion));
    CHECK(JsonDump(id).find("identity-secret-1") != std::string::npos);  // the identify itself carries the token
    IdentifyV1(r);
    // getGameIcon: the declared revision and the whole PNG in one response, args "{}"
    JsonValue resp = r.Call("getGameIcon", "{}");
    const JsonValue& icon = AsRecord(resp.get("payload"));
    CHECK(!resp.get("error"));
    CHECK_EQ(Str(icon.get("revision")).value_or(""), GameIconRevision());
    CHECK_EQ(Str(icon.get("data")).value_or("").size(), (GameIconPng().size() + 2) / 3 * 4);
}

void ProtocolV1UnknownBuild() {
    t::Group("bridge-v1-unknown-build");
    Rig r("v1-unknown-build");  // gameVersion "": the profile has no version, the rest is unchanged
    r.Start();
    JsonValue id = OpenForIdentify(r);
    const JsonValue* profile = nullptr;
    for (auto& c : AsRecord(id.get("payload")).get("capabilities")->arr)
        if (c.get("name")->str == "game.profile") profile = &c;
    CHECK(profile && !profile->get("parameters")->get("version") && profile->get("parameters")->get("icon"));
}

void PlayerProgression() {
    t::Group("bridge-player-progression");
    Rig r("v1-progression");
    r.Start();
    OpenForIdentify(r);
    IdentifyV1(r);
    std::string limon = std::string("{\"gameId\":\"") + LIMON + "\"}";
    auto setLevel = [&](const std::string& fields) {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J(std::string(R"([{"gameId":")") + LIMON + R"(","steamId":")" + LIMON +
                              R"(","name":"Limon","online":true)" + fields + "}]");
    };
    auto payload = [&](const std::string& args) {
        JsonValue resp = r.Call("getPlayerProgression", args);
        CHECK_MSG(!resp.get("error") && resp.get("payload"), JsonDump(resp));
        return resp.get("payload") ? JsonDump(*resp.get("payload")) : std::string();
    };
    // the character track, with progress as the share of the experience this level needs
    setLevel(R"(,"level":12,"experience":340,"experienceRequired":800)");
    CHECK_MSG(t::JsonTextEq(payload(limon), R"([{"key":"character","name":"Level","level":12,"experience":340,"progress":0.425}])"),
              payload(limon));
    CHECK(t::JsonTextEq(payload(std::string("{\"gameId\":\"steam:") + LIMON + "\"}"),
                        R"([{"key":"character","name":"Level","level":12,"experience":340,"progress":0.425}])"));
    // nothing to divide by at the level cap; never past 1 if the game overshoots
    setLevel(R"(,"level":25,"experience":0,"experienceRequired":0)");
    CHECK_MSG(t::JsonTextEq(payload(limon), R"([{"key":"character","name":"Level","level":25,"experience":0}])"), payload(limon));
    setLevel(R"(,"level":7,"experience":900,"experienceRequired":800)");
    CHECK_MSG(t::JsonTextEq(payload(limon), R"([{"key":"character","name":"Level","level":7,"experience":900,"progress":1}])"),
              payload(limon));
    // online but not read yet, or read while the character is still loading: no tracks, never level 0
    setLevel("");
    CHECK_EQ(payload(limon), std::string("[]"));
    setLevel(R"(,"level":0,"experience":0,"experienceRequired":0)");
    CHECK_EQ(payload(limon), std::string("[]"));
    // unknown player: null, not an error
    CHECK_EQ(payload(R"({"gameId":"76561198000009999"})"), std::string("null"));
}

const char* const kCharacterField = R"("character":{"id":"8471ed03199476459871b310d8735318","name":"Character 1"})";

std::string PlayerWithCharacter() {
    return std::string(R"({"gameId":")") + LIMON + R"(","steamId":")" + LIMON + R"(","name":"Character 1",)" + kCharacterField + "}";
}

void PlayerCharacters() {
    t::Group("bridge-player-characters");
    Rig r("v1-characters");
    r.Start();
    OpenForIdentify(r);
    IdentifyV1(r);
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[" + PlayerWithCharacter() + "]");
    }
    std::string limon = std::string("{\"gameId\":\"") + LIMON + "\"}";
    // getPlayers and getPlayer carry it
    JsonValue resp = r.Call("getPlayers", "{}");
    CHECK_MSG(JsonDump(resp).find(kCharacterField) != std::string::npos, JsonDump(resp));
    resp = r.Call("getPlayer", limon);
    CHECK_MSG(JsonDump(resp).find(kCharacterField) != std::string::npos, JsonDump(resp));
    // every pushed event names the character of its player
    r.fake.PushEvent("player-connected", "{\"player\":" + PlayerWithCharacter() + "}");
    r.fake.PushEvent("chat-message", "{\"msg\":\"hi\",\"channel\":\"global\",\"player\":" + PlayerWithCharacter() + "}");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-connected").size() == 1 && r.Events("chat-message").size() == 1;
    }));
    CHECK_MSG(JsonDump(r.Events("player-connected")[0]).find(kCharacterField) != std::string::npos,
              JsonDump(r.Events("player-connected")[0]));
    CHECK_MSG(JsonDump(r.Events("chat-message")[0]).find(kCharacterField) != std::string::npos,
              JsonDump(r.Events("chat-message")[0]));
    // no id read yet, or no name: the player goes without one
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J(std::string(R"([{"gameId":")") + LIMON + R"(","name":"Limon","character":{"name":"x"}}])");
    }
    resp = r.Call("getPlayers", "{}");
    CHECK_MSG(JsonDump(resp).find("character") == std::string::npos, JsonDump(resp));
}

void PlayerCharactersProtocol0() {
    t::Group("bridge-player-characters-protocol-0");
    Rig r("v0-characters");
    r.fake.PushEvent("player-connected", "{\"player\":" + PlayerWithCharacter() + "}");
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[" + PlayerWithCharacter() + "]");
    }
    r.Start();
    r.Connect();
    CHECK_EQ(r.HealthNum(nullptr, "protocol"), 0.0);
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events("player-connected").size() == 1;
    }));
    CHECK_MSG(JsonDump(r.Events("player-connected")[0]).find("character") == std::string::npos,
              JsonDump(r.Events("player-connected")[0]));
    JsonValue resp = r.Call("getPlayers", "{}");
    CHECK_MSG(JsonDump(resp).find("\"character\"") == std::string::npos, JsonDump(resp));
    resp = r.Call("getPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}");
    CHECK_MSG(JsonDump(resp).find("\"character\"") == std::string::npos, JsonDump(resp));
}

void PlayerProgressionOffline() {
    t::Group("bridge-player-progression-offline");
    Rig r("v1-progression-offline");
    r.Start();
    OpenForIdentify(r);
    IdentifyV1(r);
    std::string limon = std::string("{\"gameId\":\"") + LIMON + "\"}";
    r.Call("getPlayers", "{}");  // seen once, so a known player from here on
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.players = t::J("[]");
    }
    JsonValue resp = r.Call("getPlayerProgression", limon);
    CHECK_MSG(resp.get("payload") && JsonDump(*resp.get("payload")) == "[]", JsonDump(resp));
}

void UnsupportedGameBuildReason() {
    t::Group("bridge-unsupported-game-build");
    Rig r("unsupported-build");
    r.Start();
    r.Connect();
    const std::string notice =
        "game build 9999999 is not supported by plugin 0.8.1: no gamedata section for this build (this plugin has 1267041, "
        "1273043); the item and entity tables are for another build; capabilities off: giveItem, listItems; update the "
        "plugin to a release that supports this game build";
    {
        std::lock_guard<std::mutex> g(r.fake.mu);
        r.fake.health = t::J(R"({"status":"ok","gameBuild":"9999999","capabilities":{"giveItem":"degraded","listItems":"degraded","players":"ok"},"gameSupport":")" +
                             notice + "\"}");
    }
    JsonValue resp = r.Call("testReachability", "{}");
    const JsonValue* p = resp.get("payload");
    CHECK_MSG(p && p->get("connectable") && p->get("connectable")->b && p->get("reason") && p->get("reason")->str == notice,
              JsonDump(resp));
    {
        std::lock_guard<std::mutex> g(r.fake.mu);  // a supported build sends "" and keeps the capability list
        r.fake.health = t::J(R"({"status":"ok","capabilities":{"kick":"degraded"},"gameSupport":""})");
    }
    resp = r.Call("testReachability", "{}");
    p = resp.get("payload");
    CHECK_MSG(p && p->get("reason") && p->get("reason")->str == "capabilities not ok: kick=degraded", JsonDump(resp));
}

// Boot: the hooks are installed but the game world does not run yet. Identify waits, so Takaro's first
// reachability answer (the one it records as the server's status) is the real one, not the start-up state.
void IdentifyWaitsForGameWorld() {
    t::Group("bridge-identify-waits-for-game");
    const char* starting =
        R"({"status":"ok","capabilities":{"players":"ok","gameThread":"degraded","kick":"degraded","teleport":"degraded"},)"
        R"("starting":["gameThread","kick","teleport"],"gameSupport":""})";
    const char* running =
        R"({"status":"ok","capabilities":{"players":"ok","gameThread":"ok","kick":"ok","teleport":"ok"},"starting":[],"gameSupport":""})";
    auto identifies = [](Rig& r) {
        r.tr.Drain();
        return r.tr.WireFrames("identify").size();
    };
    {
        Rig r("identify-waits");
        {
            std::lock_guard<std::mutex> g(r.fake.mu);
            r.fake.health = t::J(starting);
        }
        r.Start();
        uint64_t e = r.tr.Open();
        CHECK(t::WaitFor([&] { return r.Health().get("state")->str == "waiting-for-game"; }));
        CHECK_EQ(r.Health().get("starting")->str, std::string("gameThread, kick, teleport"));
        std::this_thread::sleep_for(std::chrono::milliseconds(400));
        CHECK_EQ(identifies(r), (size_t)0);
        {
            std::lock_guard<std::mutex> g(r.fake.mu);
            r.fake.health = t::J(running);
        }
        CHECK(t::WaitFor([&] { return identifies(r) == 1; }, 3000));
        r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1"}})");
        CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e; }));
        JsonValue resp = r.Call("testReachability", "{}");
        const JsonValue* p = resp.get("payload");
        CHECK_MSG(p && p->get("connectable")->b && p->get("reason") && p->get("reason")->type == JsonValue::Null, JsonDump(resp));
        // a reconnect once the world runs identifies at once
        r.tr.Close();
        r.tr.Open();
        CHECK(t::WaitFor([&] { return identifies(r) == 2; }, 1000));
    }
    {
        // a hook that never runs is a real problem: after the hold, identify anyway and say so in the reason
        Rig r("identify-hold-expires");
        r.o.startupHoldMs = 300;
        {
            std::lock_guard<std::mutex> g(r.fake.mu);
            r.fake.health = t::J(starting);
        }
        r.Start();
        uint64_t e = r.tr.Open();
        CHECK(t::WaitFor([&] { return identifies(r) == 1; }, 3000));
        r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1"}})");
        CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == e; }));
        JsonValue resp = r.Call("testReachability", "{}");
        const JsonValue* p = resp.get("payload");
        CHECK_MSG(p && p->get("reason") &&
                      p->get("reason")->str == "capabilities not ok: gameThread=degraded, kick=degraded, teleport=degraded",
                  JsonDump(resp));
    }
}

// sendMessage sender name: Takaro's senderNameOverride, else plugin.json serverChatName, else the plain text;
// a new chat name applies to the next message without a reconnect.
void ServerChatName() {
    t::Group("bridge-server-chat-name");
    Rig r("server-chat-name");
    r.o.config.serverChatName = "Embervale";
    r.Start();
    r.Connect();
    auto sent = [&](const std::string& args, std::string* recipient = nullptr) {
        JsonValue resp = r.Call("sendMessage", args);
        CHECK_MSG(!resp.get("error"), JsonDump(resp));
        t::RecordedRequest req;
        if (!r.fake.LastRequest("POST", "/message", req)) return std::string("<none>");
        if (recipient) *recipient = Str(req.body.get("recipientGameId")).value_or("");
        return Str(req.body.get("text")).value_or("");
    };
    CHECK_EQ(sent(R"({"message":"hello"})"), std::string("Embervale: hello"));
    CHECK_EQ(sent(R"({"message":"hello","opts":{"senderNameOverride":"Takaro Bot"}})"), std::string("Takaro Bot: hello"));
    CHECK_EQ(sent(R"({"message":"hello","opts":{"senderNameOverride":"  "}})"), std::string("Embervale: hello"));
    std::string to;
    CHECK_EQ(sent(std::string(R"({"message":"psst","opts":{"recipient":{"gameId":")") + LIMON + "\"}}}", &to),
             std::string("Embervale: psst"));
    CHECK(!to.empty());
    to.clear();
    CHECK_EQ(sent(std::string(R"({"message":"psst","opts":{"senderNameOverride":"Ward","recipient":{"gameId":")") + LIMON +
                      "\"}}}",
                  &to),
             std::string("Ward: psst"));
    CHECK(!to.empty());
    r.bridge->SetServerChatName("Shroud");
    CHECK_EQ(sent(R"({"message":"next"})"), std::string("Shroud: next"));
    CHECK(t::WaitFor([&] {  // /health shows the live name, not the startup one
        const JsonValue* c = r.Health().get("config");
        return c && c->get("serverChatName") && c->get("serverChatName")->str == "Shroud";
    }));
    r.bridge->SetServerChatName("");
    CHECK_EQ(sent(R"({"message":"plain"})"), std::string("plain"));
    CHECK(r.tr.Retargets().empty());  // a chat name is not a connection setting
}

void ProtocolV1Responses() {
    t::Group("bridge-v1-responses");
    Rig r("v1-responses");
    r.Start();
    OpenForIdentify(r);
    IdentifyV1(r);
    std::string limon = std::string("{\"gameId\":\"") + LIMON + "\"}";
    // void actions answer payload null
    JsonValue resp = r.Call("kickPlayer", limon);
    CHECK_MSG(t::JsonTextEq(JsonDump(resp), R"({"type":"response","requestId":"req-1","payload":null})"), JsonDump(resp));
    resp = r.Call("sendMessage", R"({"message":"hello"})");
    CHECK(resp.get("payload") && resp.get("payload")->type == JsonValue::Null && !resp.get("error"));
    // positions carry the declared Dimension
    resp = r.Call("getPlayerLocation", limon);
    CHECK_MSG(t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"x":10.5,"y":20,"z":-3,"dimension":"embervale"})"),
              JsonDump(resp));
    // an unknown player has no position: payload null, not an error
    resp = r.Call("getPlayerLocation", R"({"gameId":"76561198000009999"})");
    CHECK_MSG(resp.get("payload") && resp.get("payload")->type == JsonValue::Null && !resp.get("error"), JsonDump(resp));
    resp = r.Call("getPlayer", R"({"gameId":"76561198000009999"})");
    CHECK(resp.get("payload") && resp.get("payload")->type == JsonValue::Null);
    // failures use {"error":{"code","message"}} with a protocol 1 code
    auto code = [](const JsonValue& v) {
        const JsonValue& e = AsRecord(v.get("error"));
        return Str(e.get("code")).value_or("<none>");
    };
    resp = r.Call("sendMessage", "{}");
    CHECK_EQ(code(resp), std::string("invalid_args"));
    CHECK(Str(AsRecord(resp.get("error")).get("message")).value_or("") == "sendMessage requires 'message'");
    CHECK(!resp.get("payload"));
    resp = r.Call("getPlayerInventory", R"({"gameId":"76561198000009999"})");
    CHECK_EQ(code(resp), std::string("not_found"));
    resp = r.Call("fooBar", "{}");
    CHECK_EQ(code(resp), std::string("unsupported"));
    r.fake.unimplemented.insert("POST /teleport");
    resp = r.Call("teleportPlayer", std::string("{\"gameId\":\"") + LIMON + "\",\"x\":1,\"y\":2,\"z\":3}");
    CHECK_EQ(code(resp), std::string("unsupported"));
    std::string dup = r.Send("testReachability", "{}", "dup-1");
    r.Response(dup, resp);
    r.Send("testReachability", "{}", "dup-1");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        auto f = r.tr.WireFrames("response", "dup-1");
        return f.size() == 2 && Str(AsRecord(f[1].get("error")).get("code")).value_or("") == "invalid_args";
    }));
    // non-void results are unchanged
    resp = r.Call("testReachability", "{}");
    CHECK(t::JsonTextEq(JsonDump(*resp.get("payload")), R"({"connectable":true,"reason":null})"));
}

std::string PayloadStream(const JsonValue& ev) { return Str(ev.get("payload")->get("streamId")).value_or(""); }
double PayloadSeq(const JsonValue& ev) { return Num(ev.get("payload")->get("seq")).value_or(-1); }

void ProtocolV1Events() {
    t::Group("bridge-v1-events");
    Rig r("v1-events");
    r.fake.PushEvent("chat-message", "{\"msg\":\"one\",\"channel\":\"global\"}");
    r.fake.PushEvent("chat-message", "{\"msg\":\"two\",\"channel\":\"global\"}");
    r.Start();
    OpenForIdentify(r);
    // nothing before identifyResponse
    std::this_thread::sleep_for(std::chrono::milliseconds(150));
    r.tr.Drain();
    CHECK(r.Events().empty());
    IdentifyV1(r);
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 2;
    }));
    auto ev = r.Events();
    std::string stream = Str(r.Health().get("outbox")->get("streamId")).value_or("");
    CHECK(ValidStreamId(stream) && stream.size() == 36);
    CHECK(ev.size() == 2 && PayloadStream(ev[0]) == stream && PayloadStream(ev[1]) == stream);
    CHECK(ev.size() == 2 && PayloadSeq(ev[0]) == 1 && PayloadSeq(ev[1]) == 2);
    CHECK(ev.size() == 2 && t::JsonTextEq(JsonDump(*ev[0].get("payload")->get("data")), R"({"msg":"one","channel":"global"})"));
    // the ping watermark confirms nothing on protocol 1: only eventAck does
    r.tr.Ping();
    r.tr.Pong();
    std::this_thread::sleep_for(std::chrono::milliseconds(300));
    CHECK_EQ(r.HealthNum("outbox", "pending"), 2.0);
    r.tr.Inject(R"({"type":"eventAck","payload":{"streamId":"some-other-stream","upTo":2}})");
    r.tr.Inject("{\"type\":\"eventAck\",\"payload\":{\"streamId\":" + JsonStr(stream) + ",\"upTo\":1}}");
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "pending") == 1; }));
    // a reconnect resends what is not acknowledged, with the same stream and seq
    r.tr.Close("tcp abort");
    r.tr.wire.clear();
    OpenForIdentify(r);
    IdentifyV1(r);
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 1;
    }));
    ev = r.Events();
    CHECK(ev.size() == 1 && PayloadSeq(ev[0]) == 2 && PayloadStream(ev[0]) == stream &&
          ev[0].get("payload")->get("data")->get("msg")->str == "two");
    // new events continue the sequence
    r.fake.PushEvent("chat-message", "{\"msg\":\"three\",\"channel\":\"global\"}");
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 2;
    }));
    ev = r.Events();
    CHECK(ev.size() == 2 && PayloadSeq(ev[1]) == 3);
    r.tr.Inject(R"({"type":"eventError","payload":{"streamId":"x","seq":3},"error":{"code":"invalid_args","message":"bad data"}})");
    r.tr.Inject("{\"type\":\"eventAck\",\"payload\":{\"streamId\":" + JsonStr(stream) + ",\"upTo\":3}}");
    CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "pending") == 0 && r.HealthNum("outbox", "eventErrors") == 1; }));
    // the stream outlives a restart together with the outbox, so a resend after it still dedups
    r.fake.PushEvent("chat-message", "{\"msg\":\"four\",\"channel\":\"global\"}");
    CHECK(t::WaitFor([&] { return File(r.StateDir() + "/event-outbox.json").find("four") != std::string::npos; }));
    r.Stop();
    CHECK(File(r.StateDir() + "/event-outbox.json").find(stream) != std::string::npos);
    r.fake.NewBoot("boot-b");
    r.tr.wire.clear();
    r.Start();
    OpenForIdentify(r);
    IdentifyV1(r);
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return r.Events().size() == 1;
    }));
    ev = r.Events();
    CHECK(ev.size() == 1 && PayloadStream(ev[0]) == stream && PayloadSeq(ev[0]) == 4);
}

void ProtocolV1Fallbacks() {
    t::Group("bridge-v1-fallbacks");
    {
        // Takaro without protocol 1 (no protocolVersion): protocol 0 shapes, ping-watermark confirmation
        Rig r("v1-old-takaro");
        r.fake.PushEvent("chat-message", "{\"msg\":\"old\"}");
        r.Start();
        r.Connect();
        CHECK_EQ(r.HealthNum(nullptr, "protocol"), 0.0);
        CHECK(t::WaitFor([&] {
            r.tr.Drain();
            return r.Events().size() == 1;
        }));
        CHECK(r.Events().size() == 1 && !r.Events()[0].get("payload")->get("seq"));
        JsonValue resp = r.Call("kickPlayer", std::string("{\"gameId\":\"") + LIMON + "\"}");
        CHECK(t::JsonTextEq(JsonDump(*resp.get("payload")), "{}"));
        resp = r.Call("sendMessage", "{}");
        CHECK(resp.get("error") && resp.get("error")->type == JsonValue::String);
        r.tr.Ping();
        r.tr.Pong();
        r.tr.Ping();
        r.tr.Pong();
        CHECK(t::WaitFor([&] { return r.HealthNum("outbox", "pending") == 0; }));
    }
    {
        // protocol 1 identify failure: top-level error, the code reaches health
        Rig r("v1-identify-error");
        r.Start();
        uint64_t e = r.tr.Open();
        r.tr.Inject(R"({"type":"identifyResponse","payload":null,"error":{"code":"invalid_args","message":"No registrationToken provided"}})");
        CHECK(t::WaitFor([&] { return !r.tr.CloseRequests().empty(); }));
        CHECK(!r.tr.CloseRequests().empty() && r.tr.CloseRequests()[0] == std::to_string(e) + ":identify rejected");
        bool seen = t::WaitFor([&] {
            JsonValue h = r.Health();
            const JsonValue* v = h.get("lastIdentifyError");
            return v && v->str.find("invalid_args: No registrationToken provided") != std::string::npos;
        });
        CHECK_MSG(seen, r.bridge->HealthJson().substr(0, 600));
    }
}

void ProtocolV1PositionBatch() {
    t::Group("bridge-v1-position-batch");
    std::atomic<int64_t> steady{100000};
    Rig r("v1-position-batch");
    r.fake.delays["GET /players/positions"] = 100;
    r.o.steadyMs = [&] { return steady.load(); };
    r.Start();
    OpenForIdentify(r);
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1","protocolVersion":1}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == r.tr.Epoch(); }));
    steady += 500;
    CHECK(t::WaitFor([&] { return r.HealthNum(nullptr, "protocol") == 1; }));
    steady += 5000;
    CHECK(t::WaitFor([&] {
        r.tr.Drain();
        return !r.Events("player-positions").empty();
    }, 7000));
    auto events = r.Events("player-positions");
    CHECK_EQ(events.size(), size_t(1));
    if (!events.empty()) {
        const JsonValue& payload = AsRecord(events[0].get("payload"));
        const JsonValue& data = AsRecord(payload.get("data"));
        const JsonValue* positions = data.get("positions");
        CHECK(positions && positions->type == JsonValue::Array && positions->arr.size() == 2);
        if (positions && positions->arr.size() == 2) {
            CHECK_EQ(Str(positions->arr[0].get("gameId")).value_or(""), std::string(LIMON));
            CHECK_EQ(Num(AsRecord(positions->arr[0].get("position")).get("x")).value_or(0), 10.5);
            CHECK_EQ(Str(AsRecord(positions->arr[0].get("position")).get("dimension")).value_or(""), std::string("embervale"));
            CHECK_EQ(Str(positions->arr[1].get("gameId")).value_or(""), std::string(GUEST));
        }
        CHECK(ValidStreamId(PayloadStream(events[0])));
        CHECK_EQ(PayloadSeq(events[0]), 1.0);
    }
    CHECK(r.fake.CallCount("GET /players/positions") >= 1);
    CHECK(r.tr.WireFrames("response").empty());
    CHECK_EQ(r.HealthNum("requests", "timeouts"), 0.0);
    CHECK_EQ(r.HealthNum("requests", "errors"), 0.0);
    steady += 10000;
    std::this_thread::sleep_for(std::chrono::milliseconds(150));
    r.tr.Drain();
    CHECK_EQ(r.Events("player-positions").size(), size_t(1));
    r.tr.Inject("{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"wrong-stream\",\"upTo\":1}}");
    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    r.tr.Drain();
    CHECK_EQ(r.Events("player-positions").size(), size_t(1));
    r.tr.Inject("{\"type\":\"eventAck\",\"payload\":{\"streamId\":" + JsonStr(PayloadStream(events[0])) + ",\"upTo\":1}}");
    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    steady += 2999;
    std::this_thread::sleep_for(std::chrono::milliseconds(150));
    r.tr.Drain();
    CHECK_EQ(r.Events("player-positions").size(), size_t(1));
    steady += 1;
    CHECK(t::WaitFor([&] { r.tr.Drain(); return r.Events("player-positions").size() == 2; }));
    r.tr.Close("reconnect");
    r.tr.wire.clear();
    OpenForIdentify(r);
    IdentifyV1(r);
    r.tr.Drain();
    CHECK(r.Events("player-positions").empty());
    steady += 3000;
    CHECK(t::WaitFor([&] { r.tr.Drain(); return !r.Events("player-positions").empty(); }));
    auto reconnected = r.Events("player-positions");
    if (!reconnected.empty()) {
        CHECK(PayloadStream(reconnected[0]) != PayloadStream(events[0]));
        CHECK_EQ(PayloadSeq(reconnected[0]), 1.0);
    }

    Rig missing("v1-position-batch-missing");
    missing.fake.locations.obj.erase(
        std::remove_if(missing.fake.locations.obj.begin(), missing.fake.locations.obj.end(),
                       [](const std::pair<std::string, JsonValue>& item) { return item.first == GUEST; }),
        missing.fake.locations.obj.end());
    missing.Start();
    OpenForIdentify(missing);
    IdentifyV1(missing);
    // a player who has no position yet is left out and never holds back the others
    CHECK(t::WaitFor([&] { missing.tr.Drain(); return !missing.Events("player-positions").empty(); }, 7000));
    auto partial = missing.Events("player-positions");
    const JsonValue* rows = partial.empty() ? nullptr
                                            : AsRecord(AsRecord(partial[0].get("payload")).get("data")).get("positions");
    CHECK(rows && rows->arr.size() == 1 && Str(rows->arr[0].get("gameId")).value_or("") == LIMON);
}


void PositionBatchReadDeadline() {
    t::Group("bridge-position-read-deadline");
    std::atomic<int64_t> steady{100000};
    Rig r("position-read-deadline");
    r.o.steadyMs = [&] { return steady.load(); };
    auto identify = [&] {
        r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1","protocolVersion":1}})");
        CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == r.tr.Epoch(); }));
        steady += 500;
        CHECK(t::WaitFor([&] { return r.HealthNum(nullptr, "protocol") == 1; }));
    };
    r.Start();
    OpenForIdentify(r);
    identify();
    r.fake.Gate("GET /players/positions");
    steady += 5000;
    CHECK(t::WaitFor([&] { return r.fake.Waiting() > 0; }));
    std::this_thread::sleep_for(std::chrono::milliseconds(100));
    r.tr.Drain();
    CHECK(r.tr.WireFrames("response").empty());
    CHECK(r.tr.CloseRequests().empty());
    steady += 5001;
    CHECK(t::WaitFor([&] { return r.HealthNum("positions", "readTimeouts") == 1; }));
    r.fake.Release("GET /players/positions");
    CHECK(t::WaitFor([&] { return r.fake.Waiting() == 0; }));
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    r.tr.Drain();
    CHECK(r.Events("player-positions").empty());
    CHECK(r.tr.WireFrames("response").empty());
    CHECK_EQ(r.HealthNum("requests", "timeouts"), 0.0);
    CHECK_EQ(r.HealthNum("requests", "errors"), 0.0);
    CHECK_EQ(r.HealthNum("positions", "readTimeouts"), 1.0);
    CHECK(r.tr.CloseRequests().empty());  // a slow game never costs the connection
    steady += 3000;
    CHECK(t::WaitFor([&] { r.tr.Drain(); return !r.Events("player-positions").empty(); }));
    CHECK_EQ(PayloadSeq(r.Events("player-positions")[0]), 1.0);
}

void QueuedPositionBatchDeadline() {
    t::Group("bridge-position-queued-deadline");
    std::atomic<int64_t> steady{100000};
    Rig r("position-queued-deadline");
    r.o.steadyMs = [&] { return steady.load(); };
    r.o.config.actionTimeoutMs = 30000;
    r.Start();
    OpenForIdentify(r);
    r.tr.Inject(R"({"type":"identifyResponse","payload":{"gameServerId":"gs-1","protocolVersion":1}})");
    CHECK(t::WaitFor([&] { return r.tr.identifiedEpoch == r.tr.Epoch(); }));
    steady += 500;
    CHECK(t::WaitFor([&] { return r.HealthNum(nullptr, "protocol") == 1; }));
    r.fake.Gate("POST /message");
    for (int i = 0; i < 4; ++i) r.Send("sendMessage", R"({"message":"hold"})");
    CHECK(t::WaitFor([&] { return r.fake.Waiting() == 4; }));
    steady += 3000;
    CHECK(t::WaitFor([&] { return AsRecord(r.Health().get("positions")).get("readInFlight") && AsRecord(r.Health().get("positions")).get("readInFlight")->b; }));
    steady += 5001;
    CHECK(t::WaitFor([&] { return r.HealthNum("positions", "readTimeouts") == 1; }));
    r.tr.Drain();
    CHECK(r.tr.WireFrames("response").empty());
    CHECK(r.tr.CloseRequests().empty());
    CHECK_EQ(r.HealthNum("requests", "timeouts"), 0.0);
    r.fake.Release("POST /message");
    CHECK(t::WaitFor([&] { r.tr.Drain(); return r.tr.WireFrames("response").size() == 4; }));
    steady += 3000;
    CHECK(t::WaitFor([&] { r.tr.Drain(); return !r.Events("player-positions").empty(); }));
    CHECK_EQ(PayloadSeq(r.Events("player-positions")[0]), 1.0);
}

void RunBridgeTests() {
    IdentifyAndHeartbeat();
    IdentifyError();
    ReconfigureWhileRunning();
    EventsConfirmOnLaterPong();
    ReconnectResend();
    BacklogLatency();
    Adversarial();
    OverloadAndTimeouts();
    TimedBans();
    DeferredBans();
    CorruptBanStore();
    BanIntentRecovery();
    ReconcileAndLocationFallback();
    CrashKeepsLastPosition();
    SampledPositionPlacesDisconnect();
    ShutdownReadsPositions();
    LocationAfterLeave();
    WindowRules();
    LogTailFallback();
    LogFilter();
    LogBudget();
    OutboxSurvivesRestart();
    NewBootReconciles();
    PeriodicReconcileNeedsTwoMisses();
    OfflineGetPlayer();
    CorruptOutbox();
    ProtocolV1Identify();
    ProtocolV1UnknownBuild();
    PlayerProgression();
    PlayerProgressionOffline();
    PlayerCharacters();
    PlayerCharactersProtocol0();
    UnsupportedGameBuildReason();
    IdentifyWaitsForGameWorld();
    ProtocolV1Responses();
    ServerChatName();
    ProtocolV1Events();
    ProtocolV1Fallbacks();
    ProtocolV1PositionBatch();
    PositionBatchReadDeadline();
    QueuedPositionBatchDeadline();
    AccountChangeLive();
    AccountChangeWhileStopped();
    NoTokenNoEvents();
    BanDates();
    BanStoreSaveFails();
    ExpiryNeverGivesUp();
}
