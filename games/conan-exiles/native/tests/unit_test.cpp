// Host unit tests for everything that does not need a game process or a socket: JSON and the
// Takaro protocol shapes, config (env first, then takaro.json, identity write-back, live reload, the
// JSON key edit, error redaction), the durable
// outbox, the frame queues and heartbeat, the pins scanner and its refusal rules, the Conan
// adapter (argument shapes, refusal, pending actions), the coverage registry, text and the
// ChatRpcData layout, and the ELF / /proc/self/maps helpers.
#include "common.h"
#include "gtstats.h"
#include "conan/adapter.h"
#include "conan/coverage.h"
#include "conan/game_profile.h"
#include "conan/map.h"
#include "conan/text.h"
#include "elfscan.h"
#include "pins/pins.h"
#include "takaro/bridge.h"
#include <algorithm>
#include <mutex>
#include "takaro/config.h"
#include "takaro/reconnect.h"
#include "takaro/config_watch.h"
#include "takaro/fileio.h"
#include "takaro/json_util.h"
#include "takaro/outbox.h"
#include "takaro/protocol.h"
#include "takaro/transport.h"
#include "takaro/position_pacer.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dirent.h>
#include <functional>
#include <map>
#include <string>
#include <sys/stat.h>
#include <thread>
#include <unistd.h>
#include <vector>

using namespace conan;

static int g_failed = 0, g_ran = 0;

#define CHECK(cond, ...)                                                \
    do {                                                                \
        g_ran++;                                                        \
        if (!(cond)) {                                                  \
            g_failed++;                                                 \
            printf("FAIL %s:%d: %s\n     ", __FILE__, __LINE__, #cond); \
            printf(__VA_ARGS__);                                        \
            printf("\n");                                               \
        }                                                               \
    } while (0)
#define EQ(a, b) CHECK((a) == (b), "got '%s' want '%s'", std::string(a).c_str(), std::string(b).c_str())

static JsonValue J(const std::string& text) {
    JsonValue v;
    if (!JsonParse(text, v)) printf("bad test json: %s\n", text.c_str());
    return v;
}

static void TestProtocol() {
    using namespace takaro;
    EQ(JsonDump(NormalizeArgs(nullptr)), "{}");
    JsonValue arr = J("[]"), nul = J("null"), str = J("\"{\\\"message\\\":\\\"hi\\\"}\""), blank = J("\"  \"");
    JsonValue obj = J("{\"a\":1}"), bad = J("\"{oops\""), strArr = J("\"[1,2]\"");
    EQ(JsonDump(NormalizeArgs(&arr)), "{}");
    EQ(JsonDump(NormalizeArgs(&nul)), "{}");
    EQ(JsonDump(NormalizeArgs(&str)), "{\"message\":\"hi\"}");
    EQ(JsonDump(NormalizeArgs(&blank)), "{}");
    EQ(JsonDump(NormalizeArgs(&obj)), "{\"a\":1}");
    EQ(JsonDump(NormalizeArgs(&bad)), "{}");
    EQ(JsonDump(NormalizeArgs(&strArr)), "{}");

    EQ(PlayerId(J("{\"gameId\":\"7656\"}")), "7656");
    EQ(PlayerId(J("{\"gameId\":null,\"player\":{\"gameId\":\"p1\"}}")), "p1");
    EQ(PlayerId(J("{\"playerRef\":{\"steamId\":\"s1\"}}")), "s1");
    EQ(PlayerId(J("{\"player\":null}")), "");
    EQ(StripSteamPrefix("steam:76561198000000001"), "76561198000000001");
    EQ(StripSteamPrefix("Platform:Steam:76561198000000001"), "76561198000000001");
    EQ(StripSteamPrefix("eos:abc"), "eos:abc");

    JsonValue v;
    CHECK(JsonParse(CreateIdentify("i", "r", "n"), v), "identify json");
    EQ(JsonDump(v), "{\"type\":\"identify\",\"payload\":{\"identityToken\":\"i\",\"registrationToken\":\"r\",\"name\":\"n\"}}");
    EQ(CreateResponse("r1", JsonValue()), "{\"type\":\"response\",\"requestId\":\"r1\",\"payload\":{}}");
    EQ(CreateErrorResponse("r2", "bad \"x\""), "{\"type\":\"response\",\"requestId\":\"r2\",\"error\":\"bad \\\"x\\\"\"}");
    EQ(CreateGameEvent("log", J("{\"msg\":\"m\"}")), "{\"type\":\"gameEvent\",\"payload\":{\"type\":\"log\",\"data\":{\"msg\":\"m\"}}}");
    CHECK(IsAction("getMapTile") && IsAction("shutdown") && !IsAction("rcon"), "actions");
    CHECK(IsEventType("entity-killed") && IsEventType("player-positions") && !IsEventType("player-joined"), "events");

    int64_t ms = 0;
    CHECK(ParseIsoMs("2026-10-03T10:00:00.250Z", ms) && ms == 1791021600250LL, "iso %lld", (long long)ms);
    CHECK(ParseIsoMs("2026-10-03T12:00:00+02:00", ms) && ms == 1791021600000LL, "offset");
    CHECK(!ParseIsoMs("2026-10-03T10:00:00", ms), "no zone refused");
    EQ(FormatIsoMs(1791021600250LL), "2026-10-03T10:00:00.250Z");
}

static void TestConfig() {
    using namespace takaro;
    std::map<std::string, std::string> envs;
    EnvFn env = [&](const char* n) { return envs.count(n) ? envs[n] : std::string(); };
    const std::string saved = "/srv/conan/ConanSandbox/Saved";
    EQ(ConfigFilePath(saved, env), "/srv/conan/ConanSandbox/Saved/Config/Takaro/takaro.json");
    auto resolve = [&](const std::string& file, bool exists, const std::string& writeError = "") {
        ConfigInput in;
        in.savedDir = saved;
        in.env = env;
        in.fileText = file;
        in.fileExists = exists;
        in.writeError = writeError;
        return ResolveConfig(in);
    };

    // The created file (identity filled in by the watcher) holds for the token.
    const std::string created = *SetJsonString(kConfigTemplate, "identityToken", "0123abcd-0000-4000-8000-000000000001");
    Config c = resolve(created, true);
    CHECK(!c.enabled && !c.inert && c.hold == Hold::NoToken, "%s", c.disabledReason.c_str());
    CHECK(c.disabledReason.find("registrationToken") != std::string::npos, "%s", c.disabledReason.c_str());
    EQ(c.serverName, "Conan Exiles (0123abcd)");
    CHECK(c.identitySource == Source::File && c.nameSource == Source::Default, "sources");
    EQ(c.url, kDefaultUrl);
    // No identity anywhere: held (the watcher could not write one), with the reason.
    c = resolve(kConfigTemplate, true, "read-only file system");
    CHECK(c.hold == Hold::NoIdentity && c.disabledReason.find("read-only file system") != std::string::npos, "%s",
          c.disabledReason.c_str());
    // Token pasted: connects.
    c = resolve("{\"registrationToken\":\"reg-5678\",\"identityToken\":\"id-1\"}", true);
    CHECK(c.enabled && c.registrationSource == Source::File, "%s", c.disabledReason.c_str());
    EQ(c.serverName, "Conan Exiles (id-1)");
    // Everything from the file.
    c = resolve("{\"identityToken\":\"file-id-1234\",\"registrationToken\":\"file-reg-5678\",\"serverName\":\"F\","
                "\"caFile\":\"ca.pem\",\"_comment\":\"x\"}",
                true);
    CHECK(c.enabled, "%s", c.disabledReason.c_str());
    EQ(c.identityToken, "file-id-1234");
    EQ(c.serverName, "F");
    EQ(c.caFile, saved + "/ca.pem");
    EQ(c.stateDir, saved + "/Takaro/state");
    // Half-saved / wrong types: hold with the reason.
    c = resolve("{\"identityToken\": oops", true);
    CHECK(c.hold == Hold::FileError && c.fileError.find("not valid JSON") != std::string::npos, "%s",
          c.fileError.c_str());
    c = resolve("\xEF\xBB\xBF{\"registrationToken\":\"reg-5678\",\"identityToken\":\"id-1\"}", true);
    CHECK(c.enabled && c.fileError.empty(), "a UTF-8 byte order mark is accepted: %s", c.fileError.c_str());
    c = resolve("[1]", true);
    CHECK(c.hold == Hold::FileError, "non-object file holds");
    c = resolve("{\"registrationToken\":5}", true);
    CHECK(c.hold == Hold::FileError && c.fileError.find("must be a string") != std::string::npos, "%s",
          c.fileError.c_str());
    c = resolve("{\"registrationToken\":\"r-1234\",\"identityToken\":\"i-1\",\"bogus\":\"1\"}", true);
    CHECK(c.enabled && c.warnings.size() == 1, "unknown key warns");
    // Environment wins per field.
    envs["TAKARO_IDENTITY_TOKEN"] = "env-id-9999";
    envs["TAKARO_WS_URL"] = "wss://example.test/ws";
    c = resolve("{\"identityToken\":\"file-id-1234\",\"registrationToken\":\"file-reg-5678\"}", true);
    CHECK(c.enabled && c.identitySource == Source::Env, "env+file");
    EQ(c.identityToken, "env-id-9999");
    EQ(c.registrationToken, "file-reg-5678");
    EQ(c.url, "wss://example.test/ws");
    std::string summary = ConfigSummaryJson(c);
    CHECK(summary.find("env-id-9999") == std::string::npos && summary.find("file-reg-5678") == std::string::npos,
          "summary leaks a token: %s", summary.c_str());
    CHECK(summary.find("\"identityToken\":\"env TAKARO_IDENTITY_TOKEN\"") != std::string::npos, "%s", summary.c_str());
    EQ(c.Redact("error: token env-id-9999 and file-reg-5678 rejected"), "error: token [redacted] and [redacted] rejected");
    envs["TAKARO_WS_URL"] = "ws://plain/";
    c = resolve("{\"registrationToken\":\"r-1234\"}", true);
    CHECK(c.hold == Hold::BadUrl && c.disabledReason.find("wss://") != std::string::npos, "plaintext refused");
    envs["TAKARO_WS_URL"] = "";
    envs["TAKARO_CONAN_NATIVE_DISABLE"] = "1";
    c = resolve("{\"registrationToken\":\"r-1234\"}", true);
    CHECK(c.inert && !c.enabled && c.disabledReason.find("DISABLE") != std::string::npos, "kill switch");
    envs.clear();
    envs["TAKARO_CONAN_CONFIG"] = "/etc/takaro/conan.json";
    EQ(ConfigFilePath(saved, env), "/etc/takaro/conan.json");
    envs["TAKARO_RECONNECT_BASE_MS"] = "abc";
    c = LoadConfig(saved, env, "", false);
    CHECK(c.reconnectBaseMs == 2000 && !c.warnings.empty(), "bad number warns and defaults");
    envs.clear();
    EQ(StateDirFor(saved, env, "{\"stateDir\":\"/var/lib/takaro\"}"), "/var/lib/takaro");

    std::string a = NewIdentity(), b = NewIdentity();
    CHECK(a.size() == 36 && a[14] == '4' && a != b, "uuid v4 %s", a.c_str());
}

static void TestSetJsonString() {
    using namespace takaro;
    auto set = [](const std::string& t, const std::string& k, const std::string& v) {
        auto r = SetJsonString(t, k, v);
        return r ? *r : std::string("<none>");
    };
    EQ(set("{\n  \"a\": \"1\",\n  \"identityToken\": \"\",\n  \"b\": [1, {\"identityToken\": 2}]\n}\n", "identityToken",
           "x-1"),
       "{\n  \"a\": \"1\",\n  \"identityToken\": \"x-1\",\n  \"b\": [1, {\"identityToken\": 2}]\n}\n");
    EQ(set("{\r\n  \"a\": \"1\"\r\n}\r\n", "name", "N \"q\""), "{\r\n  \"a\": \"1\",\r\n  \"name\": \"N \\\"q\\\"\"\r\n}\r\n");
    EQ(set("{}", "name", "n"), "{\n  \"name\": \"n\"\n}");
    EQ(set("{\"b\":{\"name\":\"inner\"},\"x\":\"\\\"}\"}", "name", "n"),
       "{\"b\":{\"name\":\"inner\"},\"x\":\"\\\"}\",\n  \"name\": \"n\"}");
    EQ(set(kConfigTemplate, "identityToken", "abc"),
       std::string(kConfigTemplate).replace(std::string(kConfigTemplate).find("\"identityToken\": \"\"") + 17, 2,
                                            "\"abc\""));
    EQ(set("{\"name\": 5}", "name", "n"), "<none>");
    EQ(set("{\"name\": ", "name", "n"), "<none>");
    EQ(set("[]", "name", "n"), "<none>");
    EQ(set("\xEF\xBB\xBF{\"a\": \"1\"}", "a", "2"), "\xEF\xBB\xBF{\"a\": \"2\"}");
}

static void TestConfigWatcher() {
    using namespace takaro;
    char tmpl[] = "/tmp/conan-watch-XXXXXX";
    std::string root = mkdtemp(tmpl);
    std::string savedDir = root + "/Saved";
    std::map<std::string, std::string> envs;
    EnvFn env = [&](const char* n) { return envs.count(n) ? envs[n] : std::string(); };
    std::string err, text;
    bool exists = false;
    auto read = [&](const std::string& p) {
        text.clear();
        ReadWholeFile(p, text, exists, err);
        return exists ? text : std::string("<missing>");
    };
    ConfigWatcher::Options o;
    o.savedDir = savedDir;
    o.env = env;
    o.newIdentity = [] { return std::string("feedc0de-1111-4111-8111-111111111111"); };
    o.pollMs = 10;
    o.settleMs = 5;

    // Fresh: no file -> created with the generated identity and name; held.
    ConfigWatcher w(o);
    Config c = w.Load();
    CHECK(c.hold == Hold::NoToken, "%s", c.disabledReason.c_str());
    const std::string file = savedDir + "/Config/Takaro/takaro.json";
    EQ(w.FilePath(), file);
    std::string f = read(file);
    CHECK(f.find("\"identityToken\": \"feedc0de-1111-4111-8111-111111111111\"") != std::string::npos &&
              f.find("\"name\": \"Conan Exiles (feedc0de)\"") != std::string::npos &&
              f.find("\"registrationToken\": \"\"") != std::string::npos,
          "file created with identity: %s", f.c_str());
    struct stat st {};
    CHECK(stat(file.c_str(), &st) == 0 && (st.st_mode & 0777) == 0600, "created 0600: %o", st.st_mode & 0777);
    std::vector<std::string> names;
    for (auto* d = opendir((savedDir + "/Config/Takaro").c_str()); d;) {
        dirent* e = readdir(d);
        if (!e) {
            closedir(d);
            break;
        }
        if (e->d_name[0] != '.') names.push_back(e->d_name);
    }
    CHECK(names.size() == 1, "takaro.json is the only file written (%zu)", names.size());

    // Token pasted while running: applied after the settle read, not before; the file is not rewritten.
    chmod(file.c_str(), 0640);
    std::string withToken = *SetJsonString(f, "registrationToken", "reg-AAAA-1111");
    CHECK(ReplaceUserFile(file, withToken, 0600, err), "%s", err.c_str());
    Config next;
    CHECK(!w.Poll(100, next), "first sight of a change waits for the settle read");
    CHECK(w.Poll(105, next) && next.enabled && next.registrationToken == "reg-AAAA-1111", "token applied");
    EQ(read(file), withToken);
    // Unchanged text: no reload. Half-saved text: ignored, settings kept.
    CHECK(!w.Poll(200, next) && !w.Poll(300, next), "unchanged");
    CHECK(ReplaceUserFile(file, "{\"registrationToken\": \"reg-B", 0600, err), "half");
    CHECK(!w.Poll(400, next) && !w.Poll(405, next), "half-saved ignored");
    // A save that empties the identity: the running one is written back (mode kept), no reconnect.
    CHECK(ReplaceUserFile(file, "{\"registrationToken\": \"reg-AAAA-1111\", \"identityToken\": \"\"}", 0600, err), "w");
    CHECK(!w.Poll(500, next) && !w.Poll(505, next), "same identity: no reconnect");
    f = read(file);
    CHECK(f.find("feedc0de-1111") != std::string::npos && f.find("reg-AAAA-1111") != std::string::npos,
          "running identity written back: %s", f.c_str());
    CHECK(stat(file.c_str(), &st) == 0 && (st.st_mode & 0777) == 0640, "mode kept on rewrite: %o", st.st_mode & 0777);
    // A changed protocol alone reconnects with it.
    CHECK(ReplaceUserFile(file,
                          "{\"registrationToken\": \"reg-AAAA-1111\", \"identityToken\": "
                          "\"feedc0de-1111-4111-8111-111111111111\", \"protocol\": 0}",
                          0600, err),
          "w");
    CHECK(!w.Poll(550, next) && w.Poll(555, next) && next.enabled && next.protocol == 0, "protocol change reconnects");
    // Token emptied: disconnects (hold).
    CHECK(ReplaceUserFile(file, *SetJsonString(f, "registrationToken", ""), 0600, err), "w");
    CHECK(!w.Poll(600, next) && w.Poll(605, next) && next.hold == Hold::NoToken, "emptied token holds");

    // A restart: identity from the file.
    CHECK(ReplaceUserFile(file, withToken, 0600, err), "w");
    ConfigWatcher w2(o);
    c = w2.Load();
    CHECK(c.enabled && c.identitySource == Source::File && c.identityToken == "feedc0de-1111-4111-8111-111111111111",
          "%s", ConfigSummaryJson(c).c_str());

    // A file without an identity that cannot be rewritten: held, no identity in use.
    if (geteuid() != 0) {
        const std::string ro = root + "/ro/Saved";
        o.savedDir = ro;
        CHECK(EnsureDirectory(ro + "/Config/Takaro", err), "%s", err.c_str());
        CHECK(ReplaceUserFile(ro + "/Config/Takaro/takaro.json", "{\"registrationToken\": \"reg-C\"}", 0600, err), "w");
        chmod((ro + "/Config/Takaro").c_str(), 0500);
        ConfigWatcher w3(o);
        c = w3.Load();
        chmod((ro + "/Config/Takaro").c_str(), 0700);
        CHECK(c.hold == Hold::NoIdentity && c.identityToken.empty(), "%s", c.disabledReason.c_str());
    }

    // Environment-only install: no file created.
    std::string root2 = root + "/envonly";
    o.savedDir = root2 + "/Saved";
    envs["TAKARO_IDENTITY_TOKEN"] = "env-id";
    envs["TAKARO_REGISTRATION_TOKEN"] = "env-reg";
    ConfigWatcher w4(o);
    c = w4.Load();
    CHECK(c.enabled && read(o.savedDir + "/Config/Takaro/takaro.json") == "<missing>", "env-only install writes nothing");

    // Identify errors: name/message/status only; JWTs and our tokens scrubbed.
    JsonValue e;
    JsonParse("{\"name\":\"BadRequestError\",\"message\":\"Invalid token env-reg\",\"http\":400,"
              "\"meta\":{\"request\":{\"headers\":{\"x-takaro-token\":\"eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc\"}}}}",
              e);
    bool taken = true;
    EQ(DescribeTakaroError(&e, c, &taken), "BadRequestError: Invalid token [redacted] (HTTP 400)");
    CHECK(!taken, "not a name conflict");
    JsonParse("{\"message\":\"Request failed with status code 409\"}", e);
    DescribeTakaroError(&e, c, &taken);
    CHECK(taken, "409 is a name conflict");
    JsonParse("\"bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig\"", e);
    EQ(DescribeTakaroError(&e, c), "bearer [redacted]");
}

static void TestOutbox() {
    using namespace takaro;
    char tmpl[] = "/tmp/conan-outbox-XXXXXX";
    std::string dir = mkdtemp(tmpl);
    {
        Store s(dir + "/state");
        std::string notes = s.Load();
        CHECK(notes.find("created") != std::string::npos && s.OutboxUsable(), "%s", notes.c_str());
        for (int i = 1; i <= 3; i++)
            CHECK(s.Admit("chat-message", CreateGameEvent("chat-message", J("{\"msg\":\"m" + std::to_string(i) + "\"}"))) ==
                      (uint64_t)i,
                  "ids");
        CHECK(s.SaveOutbox(), "save");
        CHECK(s.ConfirmThrough(1) == 1 && s.Outbox().pending.size() == 2, "confirm 1");
        CHECK(s.ConfirmThrough(1) == 0, "confirm is idempotent");
        CHECK(s.SaveOutbox(), "save");
    }
    {
        Store s(dir + "/state");
        std::string notes = s.Load();
        CHECK(s.Outbox().pending.size() == 2 && s.Outbox().pending.front().id == 2 && s.Outbox().nextId == 4,
              "reload keeps the unconfirmed tail: %s", notes.c_str());
        CHECK(s.Outbox().confirmedTotal == 1, "confirmed total persisted");
    }
    {
        std::string err;
        AtomicWriteFile(dir + "/state/event-outbox.json", "{\"version\":1,\"nextId\":", err);
        Store s(dir + "/state");
        s.Load();
        CHECK(!s.OutboxUsable() && s.Errors().count("outbox"), "corrupt outbox is fenced");
        CHECK(!s.SaveOutbox(), "fenced outbox is never overwritten");
        std::string text;
        bool exists;
        ReadWholeFile(dir + "/state/event-outbox.json", text, exists, err);
        EQ(text, "{\"version\":1,\"nextId\":");
    }
    {
        Store s(dir + "/full");
        s.Load();
        for (size_t i = 0; i < Store::kMaxPendingEvents; i++) s.Admit(i == 10 ? "log" : "chat-message", "{}");
        s.Admit("player-death", "{}");
        CHECK(s.Outbox().losses == 1 && s.Outbox().pending.size() == Store::kMaxPendingEvents, "bounded");
        bool logLeft = false;
        for (auto& e : s.Outbox().pending) logLeft = logLeft || e.type == "log";
        CHECK(!logLeft, "the log event is dropped first");
    }
    {
        Store s(dir + "/positions");
        s.Load();
        s.Admit("chat-message", "chat");
        s.Admit("player-positions", "old positions");
        s.Admit("player-death", "death");
        CHECK(s.DiscardType("player-positions") == 1, "stale position batch discarded");
        CHECK(s.Outbox().pending.size() == 2 && s.Outbox().pendingBytes == 9,
              "other events and byte count are preserved");
        CHECK(s.DiscardType("player-positions") == 0, "discard is idempotent");
        s.Admit("player-positions", "new positions");
        CHECK(s.Outbox().pending.back().seq == 4, "a fresh batch has a new stream sequence");
    }
    std::string text = OutboxJson(OutboxState());
    OutboxState o;
    std::string err;
    CHECK(ParseOutbox(text, o, err), "%s", err.c_str());
    CHECK(!ParseOutbox("{\"version\":2,\"nextId\":1,\"pending\":[]}", o, err), "version");
    CHECK(!ParseOutbox("{\"version\":1,\"nextId\":3,\"pending\":[{\"id\":2,\"type\":\"log\",\"frame\":\"{}\"},"
                       "{\"id\":1,\"type\":\"log\",\"frame\":\"{}\"}]}",
                       o, err),
          "order");
}

static void TestQueuesAndHeartbeat() {
    using namespace takaro;
    FrameQueues q;
    auto f = [](FrameKind k, const std::string& t) {
        OutFrame o;
        o.kind = k;
        o.text = std::make_shared<const std::string>(t);
        return o;
    };
    q.Push(f(FrameKind::Event, "e"));
    q.Push(f(FrameKind::Position, "p"));
    q.Push(f(FrameKind::Response, "r"));
    q.Push(f(FrameKind::Control, "c"));
    q.Push(f(FrameKind::CriticalResponse, "x"));
    std::string order;
    OutFrame out;
    while (q.Pop(out)) order += *out.text;
    EQ(order, "cxrpe");
    CHECK(q.Push(f(FrameKind::Position, "p")) == QueueStatus::Accepted, "position queue admits one frame");
    CHECK(q.Push(f(FrameKind::Position, "p")) == QueueStatus::Full, "position queue is bounded to one frame");
    q.Clear();
    CHECK(q.Push(f(FrameKind::Response, std::string(kMaxOutboundFrame + 1, 'a'))) == QueueStatus::TooLarge, "too large");
    for (int i = 0; i < 64; i++) q.Push(f(FrameKind::Control, "c"));
    CHECK(q.Push(f(FrameKind::Control, "c")) == QueueStatus::Full, "control bound");

    Heartbeat::Params p;
    Heartbeat h(p);
    h.Reset(0);
    CHECK(!h.PingDue(100, true), "nothing to confirm yet");
    h.OnEventWritten(3);
    CHECK(!h.PingDue(500, true) && h.PingDue(1000, true), "eager ping 1 s after a burst");
    CHECK(h.NextPingId() == 1, "first ping id");
    h.OnPingSent(1000);  // ping 1 covers events <= 3
    h.OnEventWritten(5);
    h.OnPingSent(2000);  // ping 2 covers <= 5
    h.OnEventWritten(9);
    h.OnPingSent(3000);  // ping 3 covers <= 9
    CHECK(h.OnPongId(7) == 0 && h.Outstanding() == 3, "unknown pong confirms nothing");
    CHECK(h.OnPongId(2) == 5 && h.Outstanding() == 1, "pong 2 confirms through 5 and retires ping 1");
    CHECK(h.OnPongId(1) == 0, "an already retired ping confirms nothing");
    CHECK(h.Stalled(3000 + p.intervalMs) == false, "one outstanding is not stalled");
    h.OnPingSent(4000);
    CHECK(h.Stalled(4000 + p.intervalMs) && !h.Stalled(4000 + p.intervalMs - 1), "two unanswered for an interval");
    CHECK(h.OnPongId(4) == 9 && h.Confirmed() == 9, "pong 4 confirms through 9");
    h.OnInbound(4000);
    CHECK(!h.Dead(4000 + p.idleMs) && h.Dead(4001 + p.idleMs), "idle watchdog");
}

static void TestPositionPacer() {
    takaro::PositionPacer p;
    p.Reset("positions-one", 100);
    CHECK(p.CanSend(100) && p.NextSeq() == 1, "a new position stream starts immediately at sequence one");
    p.Sent(100);
    CHECK(!p.CanSend(20000), "a delayed transport cannot queue a second position before receipt acknowledgement");
    CHECK(!p.Acknowledge("other-stream", 1, 20000), "another stream cannot release a position");
    CHECK(!p.Acknowledge("positions-one", 2, 20000), "a future sequence cannot release a position");
    CHECK(p.Acknowledge("positions-one", 1, 20000), "matching receipt acknowledgement releases position");
    CHECK(!p.CanSend(22999) && p.CanSend(23000), "interval starts at receipt acknowledgement, not the delayed write");
    CHECK(!p.Acknowledge("positions-one", 1, 23000) && p.CanSend(23000), "duplicate acknowledgement cannot postpone publication");
    p.Sent(23000);
    CHECK(!p.TimedOut(52999) && p.TimedOut(53000), "missing receipt acknowledgement has a bounded timeout");
    p.Reset("positions-two", 54000);
    CHECK(p.CanSend(54000) && p.NextSeq() == 1 && !p.TimedOut(90000), "reconnect clears pending receipt and resets sequence");
    CHECK(!p.Acknowledge("positions-one", 2, 54000), "late old-connection acknowledgement cannot affect new stream");
}

static void TestPins() {
    std::vector<int> pat;
    CHECK(pins::ParsePattern("48 8b ?? 05", pat) && pat.size() == 4 && pat[2] == -1 && pat[1] == 0x8b, "parse");
    CHECK(!pins::ParsePattern("?? 48", pat), "leading wildcard refused");
    CHECK(!pins::ParsePattern("4", pat) && !pins::ParsePattern("zz", pat) && !pins::ParsePattern("", pat), "bad");
    CHECK(!pins::ParsePattern("488B", pat), "tokens need spaces");

    // A synthetic image holding the three linux signatures at known places.
    std::vector<uint8_t> img(0x4000, 0x90);
    const uintptr_t base = 0x400000;
    auto put = [&](size_t off, const std::string& pattern, std::map<size_t, uint32_t> fields) {
        std::vector<int> p;
        pins::ParsePattern(pattern, p);
        for (size_t i = 0; i < p.size(); i++) img[off + i] = p[i] < 0 ? 0xEE : (uint8_t)p[i];
        for (auto& kv : fields) memcpy(&img[off + kv.first], &kv.second, 4);
    };
    const auto& sigs = pins::SignaturesFor("linux");
    CHECK(sigs.size() == 3, "3 linux signatures");
    put(0x100, sigs[0].pattern, {{43, (uint32_t)(0x700000 - (base + 0x100 + 43 + 4))}});
    put(0x2000, sigs[2].pattern, {{9, 0x6a0000}});
    std::vector<pins::Region> regions = {{img.data(), img.size(), base}};
    pins::Result r = pins::Resolve("linux", "unknown-build", regions, false);
    CHECK(!r.ok && r.reason.find("unsupported server build (unknown-build)") != std::string::npos, "%s", r.reason.c_str());
    CHECK(r.anchors.processEvent == base + 0x100 && r.anchors.objObjects == 0x700000 && r.anchors.nameBlocks == 0x6a0000,
          "anchors %llx %llx %llx", (unsigned long long)r.anchors.processEvent,
          (unsigned long long)r.anchors.objObjects, (unsigned long long)r.anchors.nameBlocks);
    r = pins::Resolve("linux", "unknown-build", regions, true);
    CHECK(r.ok, "allowUnpinned accepts a clean scan of an unpinned build");
    r = pins::Resolve("linux", pins::PinnedBuilds()[0].buildId, regions, false);
    CHECK(!r.ok && r.reason.find("disagrees") != std::string::npos, "pinned build with other addresses refused: %s",
          r.reason.c_str());
    put(0x3000, sigs[2].pattern, {{9, 0x6a0000}});  // a second match
    r = pins::Resolve("linux", "unknown-build", regions, true);
    CHECK(!r.ok && r.reason.find("more than one match") != std::string::npos, "%s", r.reason.c_str());
    std::vector<pins::Region> none;
    r = pins::Resolve("linux", "x", none, true);
    CHECK(!r.ok && r.reason.find("signature scan failed (processEvent: no match)") != std::string::npos, "%s",
          r.reason.c_str());
    r = pins::Resolve("linux", "x", none, false);
    CHECK(!r.ok && r.reason.find("unsupported server build (x)") == 0 && r.reason.find("no match") != std::string::npos,
          "%s", r.reason.c_str());
    r = pins::Resolve("freebsd", "x", regions, true);
    CHECK(!r.ok && r.reason.find("no signatures for platform freebsd") != std::string::npos, "%s", r.reason.c_str());

    // Windows: ASLR relocates the image, so the pinned anchors are RVAs. Three code sites of the pinned
    // build, placed at their real RVAs under two different bases, each with a rip32 capture.
    const auto& wsigs = pins::SignaturesFor("windows");
    CHECK(wsigs.size() == 3, "3 windows signatures");
    const pins::BuildPin* wpin = nullptr;
    for (auto& b : pins::PinnedBuilds())
        if (std::string(b.platform) == "windows" && std::string(b.build) == "25639945") wpin = &b;
    CHECK(wpin && std::string(wpin->buildId) == "a0e8d0c4-b619000", "windows build pinned by PE identity");
    for (uintptr_t wbase : {(uintptr_t)0x140000000ull, (uintptr_t)0x7ff7b2f10000ull}) {
        std::vector<std::vector<uint8_t>> bufs(3, std::vector<uint8_t>(0x100, 0xCC));
        const uintptr_t siteRva[3] = {0x16408d0, 0x15494c9, 0x145ff52};
        const uintptr_t target[3] = {0, 0xa92cdc0, 0xa85e010};
        std::vector<pins::Region> wregions;
        for (int i = 0; i < 3; i++) {
            std::vector<int> p;
            pins::ParsePattern(wsigs[i].pattern, p);
            for (size_t k = 0; k < p.size(); k++) bufs[i][0x40 + k] = p[k] < 0 ? 0xEE : (uint8_t)p[k];
            uintptr_t site = wbase + siteRva[i];
            if (wsigs[i].capture == pins::Capture::Rip32) {
                int32_t disp = (int32_t)((wbase + target[i]) - (site + wsigs[i].offset + 4));
                memcpy(&bufs[i][0x40 + wsigs[i].offset], &disp, 4);
            }
            wregions.push_back({bufs[i].data(), bufs[i].size(), site - 0x40});
        }
        r = pins::Resolve("windows", "a0e8d0c4-b619000", wregions, false, wbase);
        CHECK(r.ok && r.build == "25639945", "windows pinned build verified at base %llx: %s",
              (unsigned long long)wbase, r.reason.c_str());
        CHECK(r.anchors.processEvent == wbase + 0x16408d0 && r.anchors.objObjects == wbase + 0xa92cdc0 &&
                  r.anchors.nameBlocks == wbase + 0xa85e010,
              "windows anchors are absolute in the relocated image");
        r = pins::Resolve("windows", "a0e8d0c4-b619000", wregions, false, 0);
        CHECK(!r.ok && r.reason.find("disagrees") != std::string::npos, "unrelocated comparison refused");
        r = pins::Resolve("windows", "deadbeef-1000", wregions, false, wbase);
        CHECK(!r.ok && r.reason.find("unsupported server build (deadbeef-1000)") == 0, "%s", r.reason.c_str());
    }
    // A pattern straddling the end of a region must not read past it.
    std::vector<uint8_t> tail(10, 0x89);
    std::vector<pins::Region> small = {{tail.data(), tail.size(), 0x1000}};
    std::vector<int> p2;
    pins::ParsePattern(sigs[2].pattern, p2);
    CHECK(pins::FindMatches(small, p2, 2).empty(), "short region");
}

static void TestMaps() {
    std::string maps =
        "00400000-03ac8000 r--p 00000000 08:01 123 /srv/conan/ConanSandboxServer-Linux-Shipping\n"
        "03ac8000-0c106000 r-xp 036c7000 08:01 123 /srv/conan/ConanSandboxServer-Linux-Shipping\n"
        "0c10d000-0c228000 rw-p 0bf0b000 08:01 123 /srv/conan/ConanSandboxServer-Linux-Shipping\n"
        "7f0000000000-7f0000001000 r-xp 00000000 08:01 9 /usr/lib/libc.so.6\n"
        "7f0000002000-7f0000003000 r-xp 00000000 00:00 0 \n";
    auto r = linuxplat::ExecutableRegions("/srv/conan/ConanSandboxServer-Linux-Shipping", maps);
    CHECK(r.size() == 1 && r[0].address == 0x3ac8000 && r[0].size == 0x0c106000 - 0x3ac8000, "one text mapping");
    auto own = linuxplat::ExecutableRegions("/proc/self/exe");
    CHECK(own.empty(), "the path must be the real one, not /proc/self/exe");
    char buf[4096] = {0};
    ssize_t n = readlink("/proc/self/exe", buf, sizeof buf - 1);
    own = linuxplat::ExecutableRegions(std::string(buf, n > 0 ? (size_t)n : 0));
    CHECK(!own.empty(), "this test binary has an executable mapping");
}

static void TestAdapter() {
    ChatRequest req;
    std::string err;
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"opts\":{\"recipient\":{\"gameId\":\"76561198000000001\"},"
                             "\"senderNameOverride\":\" Bob \"}}"),
                           req, err),
          "%s", err.c_str());
    EQ(req.recipient, "76561198000000001");
    EQ(req.sender, "Bob");
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"player\":{\"platformId\":\"steam:76561198000000002\"}}"), req, err),
          "nested");
    EQ(req.recipient, "76561198000000002");
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"recipient\":\"werwerwer\"}"), req, err), "string recipient");
    EQ(req.recipient, "werwerwer");
    EQ(req.sender, "Takaro");
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"opts\":null,\"gameId\":null}"), req, err) && req.recipient.empty(),
          "explicit nulls mean global");
    CHECK(!ParseSendMessage(J("{\"message\":\"   \"}"), req, err), "blank message");
    CHECK(!ParseSendMessage(J("{}"), req, err), "missing message");

    AdapterOptions ok;
    ok.ready = true;
    int sent = 0;
    ok.chat = [&](const ChatRequest&) {
        ChatOutcome o;
        o.success = true;
        sent++;
        return o;
    };
    Adapter a(ok);
    std::vector<takaro::GameEvent> evs;
    a.DrainEvents(evs);
    CHECK(evs.empty(), "a ready adapter sends no notice");
    auto r = a.Execute("testReachability", J("{}"));
    CHECK(r.ok && takaro::JsonDump(r.payload) == "{\"connectable\":true,\"reason\":null}", "reachable");
    r = a.Execute("sendMessage", J("{\"message\":\"x\"}"));
    CHECK(r.ok && sent == 1 && r.payload.type == JsonValue::Null, "sendMessage ok answers {}");
    r = a.Execute("giveItem", J("{}"));  // no game backend in this adapter (savedDir unset): structured error
    CHECK(!r.ok && r.error.find("giveItem") == 0, "%s", r.error.c_str());
    r = a.Execute("getMapInfo", J("{}"));
    CHECK(r.ok && takaro::JsonDump(r.payload).find("\"enabled\":false") != std::string::npos, "map info");
    r = a.Execute("bogus", J("{}"));
    CHECK(!r.ok && r.error == "unknown action 'bogus'", "unknown");

    AdapterOptions no;
    no.refusal = "unsupported server build (abc)";
    Adapter b(no);
    b.DrainEvents(evs);
    CHECK(evs.size() == 1 && evs[0].type == "log" &&
              takaro::JsonDump(evs[0].data).find("CRITICAL: unsupported server build (abc)") != std::string::npos,
          "one critical notice");
    evs.clear();
    b.DrainEvents(evs);
    CHECK(evs.empty(), "only one");
    r = b.Execute("testReachability", J("{}"));
    CHECK(r.ok && takaro::JsonDump(r.payload).find("\"connectable\":false") != std::string::npos, "not reachable");
    for (int i = 0; i < takaro::kActionCount; i++) {
        std::string act = takaro::kActions[i];
        if (act == "testReachability") continue;
        r = b.Execute(act, J("{\"message\":\"x\"}"));
        CHECK(!r.ok && r.error.find("refused: unsupported server build") != std::string::npos, "%s: %s", act.c_str(),
              r.error.c_str());
    }
}

static void TestCoverage() {
    for (int i = 0; i < takaro::kActionCount; i++)
        CHECK(ActionCoverage(takaro::kActions[i]) != nullptr, "action %s covered", takaro::kActions[i]);
    for (int i = 0; i < takaro::kEventTypeCount; i++)
        if (std::string(takaro::kEventTypes[i]) != "player-positions")
            CHECK(EventCoverage(takaro::kEventTypes[i]) != nullptr, "event %s covered", takaro::kEventTypes[i]);
    CHECK(std::string(ActionCoverage("sendMessage")->implementation) == "native", "chat native");
    CHECK(std::string(ActionCoverage("getMapInfo")->status) == "schema-fallback", "map fallback");
    CHECK(std::string(ActionCoverage("getMapTile")->status) == "unsupported", "tile unsupported");
    for (auto* a : {"getPlayers", "getPlayer", "getPlayerLocation", "getPlayerInventory", "listItems", "listEntities",
                    "listLocations", "giveItem", "teleportPlayer", "executeConsoleCommand", "kickPlayer", "banPlayer",
                    "unbanPlayer", "listBans", "shutdown"})
        CHECK(std::string(ActionCoverage(a)->implementation) == "native", "%s native", a);
    JsonValue v;
    CHECK(JsonParse(RegistryJson(), v), "registry json");
}

static void TestRecipient() {
    CHECK(IsSteam64("76561198000000001"), "steam64");
    CHECK(!IsSteam64("7656119800000000"), "short");
    CHECK(!IsSteam64("86561198000000001"), "prefix");
    CHECK(!IsSteam64("7656119800000000a"), "digits");
    EQ(NormalizeRecipient("steam:76561198000000001"), "76561198000000001");
    EQ(NormalizeRecipient(" 76561198000000001 "), "76561198000000001");
    EQ(NormalizeRecipient("some:name"), "some:name");
    EQ(NormalizeRecipient(""), "");
    CHECK(EqualsIgnoreCase("WerWer", "werwer") && !EqualsIgnoreCase("werwer", "werwe"), "ignore case");
}

static void TestText() {
    CHECK(ChatText("hello") == u"hello", "ascii");
    CHECK(ChatText("h\xc3\xa9llo") == u"h\u00e9llo", "2-byte");
    CHECK(ChatText("\xe2\x82\xac") == u"\u20ac", "3-byte");
    CHECK(ChatText("\xf0\x9f\x98\x80") == u"\U0001F600", "4-byte -> surrogate pair");
    CHECK(ChatText("a\xffz") == u"a\uFFFDz", "invalid byte");
    CHECK(ChatText("a\xc3") == u"a\uFFFD", "truncated sequence");
    CHECK(ChatText("\xc0\xaf") == u"\uFFFD\uFFFD", "overlong");
    CHECK(ChatText("\xed\xa0\x80") == u"\uFFFD\uFFFD\uFFFD", "encoded surrogate");
    CHECK(ChatText("a\nb\tc\rd") == u"a b c d", "whitespace");
    CHECK(ChatText(std::string("a\x01" "b\x7f" "c")) == u"abc", "control chars dropped");
    CHECK(ChatText(std::string(5000, 'x')).size() == kMaxMessageChars, "capped");
    CHECK(ChatText("abc\xf0\x9f\x98\x80", 4) == u"abc", "no half surrogate at the cap");
    EQ(Utf16To8(u"h\u00e9\u20ac\U0001F600"), "h\xc3\xa9\xe2\x82\xac\xf0\x9f\x98\x80");
    EQ(Utf16To8(std::u16string(1, (char16_t)0xD800)), "\xef\xbf\xbd");
}

static void TestChatRpc() {
    CHECK(FileTimeTicks(0, 0) == 116444736000000000ULL, "unix epoch");
    CHECK(FileTimeTicks(1, 500) == 116444736000000000ULL + 10000000ULL + 5, "1s + 500ns");
    // The spike captured a real player message at 0x01dd529b80c4e16f on 2026-10-02 (UTC).
    uint64_t real = 0x01dd529b80c4e16fULL;
    int64_t sec = (int64_t)((real - FileTimeTicks(0, 0)) / 10000000ULL);
    CHECK(sec >= 1790899200 && sec < 1790985600, "captured timestamp is 2026-10-02: %lld", (long long)sec);

    std::u16string user = u"Takaro", channel = u"Global", msg = u"hello";
    alignas(16) uint8_t buf[ChatRpc::kSize];
    memset(buf, 0xAB, sizeof buf);
    PackChatRpc(buf, 0x1122334455667788ULL, user, channel, msg);
    uint64_t ts;
    memcpy(&ts, buf, 8);
    CHECK(ts == 0x1122334455667788ULL, "timestamp");
    for (size_t i = 8; i < ChatRpc::kUserName; i++) CHECK(buf[i] == 0, "ids zeroed at %zu", i);
    struct { size_t off; const std::u16string* s; } fields[] = {
        {ChatRpc::kUserName, &user}, {ChatRpc::kChannel, &channel}, {ChatRpc::kMessage, &msg}};
    for (auto& f : fields) {
        const char16_t* p;
        int32_t num, max;
        memcpy(&p, buf + f.off, 8);
        memcpy(&num, buf + f.off + 8, 4);
        memcpy(&max, buf + f.off + 12, 4);
        CHECK(p == f.s->c_str(), "FString data at %zx", f.off);
        CHECK(num == (int32_t)f.s->size() + 1 && max == num, "FString Num/Max include NUL at %zx", f.off);
        CHECK(p[num - 1] == 0, "NUL terminated");
    }
    CHECK(buf[ChatRpc::kGenerated] == 0, "generated false");
    for (size_t i = ChatRpc::kGenerated + 1; i < ChatRpc::kSize; i++) CHECK(buf[i] == 0, "tail zeroed");
}

static void TestBuildId() {
    std::string id = linuxplat::ReadElfBuildId("/proc/self/exe");
    CHECK(id.size() == 40 && id.find_first_not_of("0123456789abcdef") == std::string::npos, "own build-id '%s'",
          id.c_str());
    CHECK(linuxplat::ReadElfBuildId("/nonexistent").empty(), "missing file");
    CHECK(linuxplat::ReadElfBuildId("/proc/self/status").empty(), "not ELF");
}

static void TestGtStats() {
    using namespace GtStats;
    ResetForTests();
    // No sample yet: both windows null, the sampler not started.
    JsonValue v;
    CHECK(JsonParse(HealthJson(), v), "gt health json");
    CHECK(v.get("window") && v.get("window")->type == JsonValue::Null, "no window before samples");
    CHECK(v.get("sinceStart") && v.get("sinceStart")->type == JsonValue::Null, "no totals before samples");

    // Pure window math.
    Snap a, b;
    a.monoNs = 1000000000ULL;
    a.frames = 1000;
    a.detourCalls = 1024 * 10;
    a.detourSamples = 10;
    a.detourSampleNs = 10 * 50;  // 50 ns per call
    a.drainNs = 100000;
    b = a;
    b.monoNs = a.monoNs + 10000000000ULL;  // 10 s
    b.frames = a.frames + 300;             // 30 ticks/s
    b.detourCalls = a.detourCalls + 1024 * 100;
    b.detourSamples = a.detourSamples + 100;
    b.detourSampleNs = a.detourSampleNs + 100 * 100;  // 100 ns per call in this window
    b.drainNs = a.drainNs + 600000;                   // 600 us
    b.drainJobs = 12;
    b.hookNs = 300000;  // 300 us
    b.hookCalls = 7;
    b.maxDrainNs = 250000;
    Window w = Compute(a, b);
    CHECK(w.frames == 300, "frames %lld", (long long)w.frames);
    CHECK(w.seconds > 9.99 && w.seconds < 10.01, "seconds %f", w.seconds);
    CHECK(w.detourCalls == 102400, "calls");
    CHECK(w.hotPathUs > 10239 && w.hotPathUs < 10241, "hot path %f", w.hotPathUs);  // 102400 x 100 ns
    CHECK(w.drainUs > 599.9 && w.drainUs < 600.1, "drain %f", w.drainUs);
    CHECK(w.hookUs > 299.9 && w.hookUs < 300.1, "hook %f", w.hookUs);
    CHECK(w.totalUs > 11139 && w.totalUs < 11141, "total %f", w.totalUs);
    CHECK(w.usPerTick > 37.13 && w.usPerTick < 37.14, "us per tick %f", w.usPerTick);
    CHECK(w.ticksPerSecond > 29.99 && w.ticksPerSecond < 30.01, "tps %f", w.ticksPerSecond);
    CHECK(w.maxDrainUs > 249.9 && w.maxDrainUs < 250.1, "max drain %f", w.maxDrainUs);
    // Unknown frame count: usPerTick unknown, written as null.
    Snap c = b;
    c.frames = -1;
    Window wu = Compute(a, c);
    CHECK(wu.frames == -1 && wu.usPerTick < 0, "unknown frames");
    CHECK(JsonParse(WindowJson(wu), v) && v.get("usPerTick")->type == JsonValue::Null &&
              v.get("frames")->type == JsonValue::Null,
          "null usPerTick json");
    // Since start (zero baseline): frames = the engine's own count.
    Window ws = Compute(Snap(), b);
    CHECK(ws.frames == 1300 && ws.usPerTick > 0, "since start frames %lld", (long long)ws.frames);

    // The counters through RecordSample: two samples make a window with exactly the added cost.
    AddDetourCalls(2048);
    AddDetourSample(80);
    AddDetourSample(120);  // 100 ns per call
    AddDrain(40000, 2);
    AddDrain(10000, 1);
    AddHook(5000);
    RecordSample(500, 1000000000ULL);
    AddDetourCalls(1024);
    AddDetourSample(100);
    AddDrain(20000, 1);
    AddHook(1000);
    AddHook(2000);
    RecordSample(530, 11000000000ULL);
    CHECK(JsonParse(HealthJson(), v), "gt health json 2");
    const JsonValue* win = v.get("window");
    CHECK(win && win->type == JsonValue::Object, "window object");
    if (win && win->type == JsonValue::Object) {
        CHECK(win->get("frames")->num == 30, "window frames");
        CHECK(win->get("drainUs")->num == 20, "window drain %f", win->get("drainUs")->num);
        CHECK(win->get("drainJobs")->num == 1, "window jobs");
        CHECK(win->get("hookUs")->num == 3, "window hook");
        CHECK(win->get("hookCalls")->num == 2, "window hook calls");
        CHECK(win->get("maxDrainUs")->num == 20, "window max drain (reset per window)");
        CHECK(win->get("detourCalls")->num == 1024, "window calls");
        // 1024 calls x 100 ns = 102.4 us, + 20 + 3 = 125.4 us over 30 ticks
        CHECK(win->get("usPerTick")->num > 4.17 && win->get("usPerTick")->num < 4.19, "window us/tick %f",
              win->get("usPerTick")->num);
    }
    const JsonValue* tot = v.get("sinceStart");
    CHECK(tot && tot->type == JsonValue::Object && tot->get("frames")->num == 530 &&
              tot->get("drainJobs")->num == 4 && tot->get("maxDrainUs")->num == 40,
          "since start totals");
    // Since start counts from the library load (here: the first sample's own clock), not from boot.
    CHECK(tot && tot->get("seconds") && tot->get("seconds")->num > 9.99 && tot->get("seconds")->num < 10.01,
          "since start seconds %f", tot && tot->get("seconds") ? tot->get("seconds")->num : -1.0);
    CHECK(v.get("maxDrainUs")->num == 40 && v.get("samples")->num == 2, "overall max and samples");
    ResetForTests();
}


// Protocol 1: wire shapes, the outbox streams and acks, the map calibration and the manifest.
static void TestProtocolV1() {
    using namespace takaro;
    JsonValue v;
    CHECK(JsonParse(CreateIdentify("i", "r", "n", "[{\"name\":\"players.list\"}]"), v), "v1 identify json");
    EQ(JsonDump(v), "{\"type\":\"identify\",\"payload\":{\"identityToken\":\"i\",\"registrationToken\":\"r\",\"name\":\"n\","
                    "\"protocolVersions\":[0,1],\"capabilities\":[{\"name\":\"players.list\"}]}}");
    CHECK(JsonParse(CreateIdentify("i", "r", "n", "[]", {"conan-exiles", "takaro-conan-exiles", "3.4.0"}), v), "identity json");
    EQ(JsonDump(v), "{\"type\":\"identify\",\"payload\":{\"identityToken\":\"i\",\"registrationToken\":\"r\",\"name\":\"n\","
                    "\"game\":\"conan-exiles\",\"connector\":{\"name\":\"takaro-conan-exiles\",\"version\":\"3.4.0\"},"
                    "\"protocolVersions\":[0,1],\"capabilities\":[]}}");
    EQ(CreateResponseV1("r1", JsonValue()), "{\"type\":\"response\",\"requestId\":\"r1\",\"payload\":null}");
    EQ(CreateResponseV1("r1", J("{\"x\":1}")), "{\"type\":\"response\",\"requestId\":\"r1\",\"payload\":{\"x\":1}}");
    EQ(CreateErrorResponseV1("r2", "not_found", "gone"),
       "{\"type\":\"response\",\"requestId\":\"r2\",\"error\":{\"code\":\"not_found\",\"message\":\"gone\"}}");
    EQ(CreateErrorResponseV1("r3", "weird", ""),
       "{\"type\":\"response\",\"requestId\":\"r3\",\"error\":{\"code\":\"game_error\",\"message\":\"Conan connector error\"}}");
    EQ(CreateCapabilities("c1", "[]"), "{\"type\":\"capabilities\",\"requestId\":\"c1\",\"payload\":{\"capabilities\":[]}}");
    std::string ev = CreateGameEvent("log", J("{\"msg\":\"}}\"}"));
    EQ(WithStream(ev, "abc_1", 42),
       "{\"type\":\"gameEvent\",\"payload\":{\"type\":\"log\",\"data\":{\"msg\":\"}}\"},\"streamId\":\"abc_1\",\"seq\":42}}");
    CHECK(JsonParse(WithStream(ev, "abc_1", 42), v), "stream frame is JSON");
    // Not a gameEvent frame, or no valid position: empty, so protocol 1 never sends an unstamped event.
    EQ(WithStream("{}", "s", 1), "");
    EQ(WithStream(ev, "", 1), "");
    EQ(WithStream(ev, "a b", 1), "");
    EQ(WithStream(ev, "abc_1", 0), "");
    CHECK(IsStreamId("4f0e9a1c-6c2b_X") && !IsStreamId("") && !IsStreamId("a b") && !IsStreamId(std::string(129, 'a')),
          "stream id rule");
    std::string a = NewStreamId(), b = NewStreamId();
    CHECK(a.size() == 32 && IsStreamId(a) && a != b, "random stream ids %s %s", a.c_str(), b.c_str());

    char tmpl[] = "/tmp/conan-outbox-v1-XXXXXX";
    std::string dir = mkdtemp(tmpl);
    {
        Store s(dir + "/state", "streamA");
        s.Load();
        for (int i = 1; i <= 4; i++) s.Admit("chat-message", CreateGameEvent("chat-message", J("{\"msg\":\"m\"}")));
        CHECK(s.Outbox().pending[0].stream == "streamA" && s.Outbox().pending[0].seq == 1 &&
                  s.Outbox().pending[3].seq == 4,
              "seq 1.. in this process's stream");
        CHECK(s.Acknowledge("other", 9) == 0, "another stream's ack confirms nothing");
        CHECK(s.Acknowledge("streamA", 2) == 2 && s.Outbox().pending.size() == 2 && s.Outbox().pending[0].seq == 3,
              "cumulative ack");
        CHECK(s.Acknowledge("streamA", 2) == 0, "ack is idempotent");
        CHECK(s.SaveOutbox(), "save");
    }
    {
        // A restart: the replayed tail keeps stream A and its seqs; new events start stream B at 1.
        Store s(dir + "/state", "streamB");
        s.Load();
        s.Admit("log", CreateGameEvent("log", J("{\"msg\":\"new\"}")));
        auto& p = s.Outbox().pending;
        CHECK(p.size() == 3 && p[0].stream == "streamA" && p[0].seq == 3 && p[1].seq == 4 && p[2].stream == "streamB" &&
                  p[2].seq == 1,
              "replay keeps its stream, the new process starts its own");
        CHECK(s.Acknowledge("streamB", 1) == 1 && p.size() == 2, "ack of the new stream leaves the old tail");
        CHECK(s.Acknowledge("streamA", 4) == 2 && p.empty(), "old stream acked");
    }
    {
        // An outbox written before protocol 1 (no stream/seq): its events join this process's stream.
        std::string err;
        CHECK(EnsureDirectory(dir + "/legacy", err) &&
                  AtomicWriteFile(dir + "/legacy/event-outbox.json",
                                  "{\"version\":1,\"nextId\":8,\"losses\":0,\"confirmedTotal\":5,\"pending\":["
                                  "{\"id\":6,\"type\":\"log\",\"frame\":\"{}\"},{\"id\":7,\"type\":\"log\",\"frame\":\"{}\"}]}",
                                  err),
              "%s", err.c_str());
        Store s(dir + "/legacy", "streamC");
        s.Load();
        s.Admit("log", "{}");
        auto& p = s.Outbox().pending;
        CHECK(s.OutboxUsable() && p.size() == 3 && p[0].stream == "streamC" && p[0].seq == 1 && p[1].seq == 2 &&
                  p[2].seq == 3 && p[2].id == 8,
              "legacy events get seq 1, 2 and new ones follow");
    }
    OutboxState o;
    std::string err;
    CHECK(!ParseOutbox("{\"version\":1,\"nextId\":3,\"pending\":[{\"id\":2,\"type\":\"log\",\"frame\":\"{}\","
                       "\"stream\":\"bad id\",\"seq\":1}]}",
                       o, err),
          "a malformed stream fences");
    CHECK(!ParseOutbox("{\"version\":1,\"nextId\":3,\"pending\":[{\"id\":2,\"type\":\"log\",\"frame\":\"{}\","
                       "\"stream\":\"s\",\"seq\":0}]}",
                       o, err),
          "seq 0 fences");

    // Map calibration: the server's RegionDataTable rows give the full texture frame.
    const MapCalibration* el = MapForRegion("ExiledLands");
    const MapCalibration* sip = MapForRegion("IsleOfSiptah");
    CHECK(el && sip && !MapForRegion("") && !MapForRegion("Moon"), "regions");
    MapBounds eb = BoundsOf(*el), sb = BoundsOf(*sip);
    CHECK(eb.minX == -342832.9 && eb.maxX == 474770.0 && eb.minY == -445357.3 && eb.maxY == 368713.7,
          "exiled lands bounds %f %f %f %f", eb.minX, eb.maxX, eb.minY, eb.maxY);
    CHECK(sb.minX == 1109298.9 && sb.maxX == 2014173.4 && sb.minY == -400051.5 && sb.maxY == 500990.5,
          "siptah bounds %f %f %f %f", sb.minX, sb.maxX, sb.minY, sb.maxY);
    EQ(DimensionJson(*el),
       "{\"id\":\"exiled_lands\",\"name\":\"The Exiled Lands\",\"axes\":{\"horizontal\":{\"field\":\"x\",\"direction\":"
       "\"right\"},\"vertical\":{\"field\":\"y\",\"direction\":\"down\"}},\"bounds\":{\"horizontal\":{\"min\":-342832.9,"
       "\"max\":474770},\"vertical\":{\"min\":-445357.3,\"max\":368713.7}},\"source\":{\"type\":\"none\"}}");
    // A reference point maps back onto its own pixel of the 4000 px texture.
    double px = (el->neWorld[0] - eb.minX) / (eb.maxX - eb.minX) * 4000, py = (el->neWorld[1] - eb.minY) / (eb.maxY - eb.minY) * 4000;
    CHECK(px > 2347.99 && px < 2348.01 && py > 3057.99 && py < 3058.01, "round trip %f %f", px, py);

    // Manifest and protocol 1 answers of the adapter.
    std::string region;
    AdapterOptions opts;
    opts.ready = true;
    opts.region = [&] { return region; };
    opts.positions = [](JsonValue& out) { out = takaro::JArr(); return true; };
    opts.reads = [](const std::string& action, const JsonValue& args, ActionResult& out) {
        if (action != "getPlayerLocation") return false;
        if (Str(args.get("gameId")).value_or("") == "1") {
            out.ok = true;
            out.payload = J("{\"x\":1,\"y\":2,\"z\":3}");
        } else {
            out.error = "getPlayerLocation: player 2 is not online";
            out.code = kNotFound;
        }
        return true;
    };
    Adapter ad(opts);
    std::string m = ad.CapabilityManifest();
    CHECK(JsonParse(m, v) && v.type == JsonValue::Array, "manifest is an array: %s", m.c_str());
    std::vector<std::string> names;
    for (auto& e : v.arr) names.push_back(Str(e.get("name")).value_or("?"));
    std::string joined;
    for (auto& n : names) joined += n + " ";
    EQ(joined,
       "game.profile players.get players.list players.location players.inventory items.give items.list entities.list "
       "locations.list console.execute chat.send players.progression players.teleport moderation.kick moderation.ban moderation.unban "
       "moderation.listBans server.shutdown players.characters events.player-connected events.player-disconnected events.chat-message "
       "events.player-death events.entity-killed events.log events.player-positions ");
    CHECK(m.find("{\"name\":\"events.player-positions\",\"parameters\":{\"intervalSeconds\":3}}") != std::string::npos,
          "position interval declared: %s", m.c_str());
    region = "ExiledLands";
    m = ad.CapabilityManifest();
    CHECK(m.find("{\"name\":\"map\",\"parameters\":{\"dimensions\":[{\"id\":\"exiled_lands\"") != std::string::npos,
          "map declared once the world is known: %s", m.c_str());
    for (auto& n : names) {
        std::string pattern = "^[a-z][a-zA-Z0-9]*(\\.[a-z][a-zA-Z0-9-]*)*$";  // the spec's rule, checked by hand
        bool okName = !n.empty() && n[0] >= 'a' && n[0] <= 'z' && n.size() <= 128;
        CHECK(okName, "capability name %s (%s)", n.c_str(), pattern.c_str());
    }
    auto r = ad.Execute("getPlayerLocation", J("{\"gameId\":\"1\"}"), 1);
    EQ(JsonDump(r.payload), "{\"x\":1,\"y\":2,\"z\":3,\"dimension\":\"exiled_lands\"}");
    r = ad.Execute("getPlayerLocation", J("{\"gameId\":\"1\"}"), 0);
    EQ(JsonDump(r.payload), "{\"x\":1,\"y\":2,\"z\":3}");
    r = ad.Execute("getPlayerLocation", J("{\"gameId\":\"2\"}"), 1);
    CHECK(r.ok && r.payload.type == JsonValue::Null, "protocol 1: unknown player location is null");
    r = ad.Execute("getPlayerLocation", J("{\"gameId\":\"2\"}"), 0);
    CHECK(!r.ok, "protocol 0 keeps the error");
    r = ad.Execute("bogus", J("{}"), 1);
    CHECK(!r.ok && r.code == kUnsupported, "unknown action is unsupported");
    region = "IsleOfSiptah";
    r = ad.Execute("getPlayerLocation", J("{\"gameId\":\"1\"}"), 1);
    CHECK(Str(r.payload.get("dimension")).value_or("") == "isle_of_siptah", "siptah dimension");

    AdapterOptions refused;
    refused.refusal = "unsupported server build (abc)";
    refused.region = [] { return std::string("ExiledLands"); };
    Adapter rf(refused);
    EQ(rf.CapabilityManifest(), "[" + GameProfileCapability("") + "]");
    r = rf.Execute("getGameIcon", J("{}"), 1);
    CHECK(r.ok, "a refused build still serves the icon");

    Config c = LoadConfig("/nonexistent", [](const char* n) { return std::string(!strcmp(n, "TAKARO_PROTOCOL") ? "0" : ""); },
                          "{}", true);
    CHECK(c.protocol == 0, "TAKARO_PROTOCOL=0");
    c = LoadConfig("/nonexistent", [](const char*) { return std::string(); }, "{\"protocol\": 0}", true);
    CHECK(c.protocol == 0 && c.warnings.empty(), "takaro.json protocol 0");
    c = LoadConfig("/nonexistent", [](const char*) { return std::string(); }, "{}", true);
    CHECK(c.protocol == 1, "default offers protocol 1");
    c = LoadConfig("/nonexistent", [](const char*) { return std::string(); }, "{\"protocol\": 7}", true);
    CHECK(c.protocol == 1 && !c.warnings.empty(), "out of range warns");
}

static std::string ReadFile(const std::string& path) {
    std::string out;
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) return out;
    char buf[4096];
    size_t n;
    while ((n = fread(buf, 1, sizeof buf, f)) > 0) out.append(buf, n);
    fclose(f);
    return out;
}

// Game Profile: identity, the game.profile capability and getGameIcon (tests run in native/).
static void TestGameProfile() {
    using namespace takaro;
    EQ(Sha256Hex(""), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    EQ(Sha256Hex("abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    EQ(Sha256Hex(std::string(1000, 'a')), "41edece42d63e8d9bf515a9ba6932e1c20cbc9f5a5d134645adb5db1b9737ea3");
    EQ(Base64(""), "");
    EQ(Base64("f"), "Zg==");
    EQ(Base64("fo"), "Zm8=");
    EQ(Base64("foo"), "Zm9v");
    EQ(Base64(std::string("\xff\x00\x10", 3)), "/wAQ");

    std::string version = Trim(ReadFile("../version.txt"));
    CHECK(!version.empty(), "../version.txt readable");
    AdapterOptions opts;
    opts.ready = true;
    opts.build = "25792439";
    Adapter ad(opts);
    ConnectorIdentity id = ad.Identity();
    EQ(id.game, "conan-exiles");
    EQ(id.name, "takaro-conan-exiles");
    EQ(id.version, version);  // release-please keeps common.h and version.txt equal

    std::string png = ReadFile("../assets/icon-256.png");
    CHECK(png.size() > 24 && png.size() <= 128 * 1024, "assets/icon-256.png at most 128 KiB (%zu)", png.size());
    CHECK(png == GameIconPng(), "the compiled-in icon is assets/icon-256.png (run tools/gen_game_icon.py)");
    CHECK(png.compare(0, 8, "\x89PNG\r\n\x1a\n") == 0 && png.compare(12, 4, "IHDR") == 0, "PNG signature + IHDR");
    auto be32 = [&](size_t at) {
        return (uint32_t)(unsigned char)png[at] << 24 | (uint32_t)(unsigned char)png[at + 1] << 16 |
               (uint32_t)(unsigned char)png[at + 2] << 8 | (unsigned char)png[at + 3];
    };
    CHECK(be32(16) == 256 && be32(20) == 256, "icon is 256x256");
    EQ(GameIconRevision(), Sha256Hex(png).substr(0, 12));

    JsonValue m;
    CHECK(JsonParse(ad.CapabilityManifest(), m) && m.type == JsonValue::Array && !m.arr.empty(), "manifest");
    const JsonValue& profile = m.arr[0];
    EQ(Str(profile.get("name")).value_or(""), "game.profile");
    EQ(JsonDump(*profile.get("parameters")), "{\"name\":\"Conan Exiles\",\"version\":\"25792439\",\"icon\":{\"revision\":\"" +
                                                 GameIconRevision() + "\",\"size\":" + std::to_string(png.size()) + "}}");
    // version: trimmed, 1-32 printable ASCII, else omitted
    JsonValue p;
    CHECK(JsonParse(GameProfileCapability("  1.2 "), p) && Str(p.get("parameters")->get("version")).value_or("") == "1.2",
          "version trimmed");
    for (const std::string bad : {std::string(""), std::string(33, '1'), std::string("1\x01"), std::string("\xc3\xa9")}) {
        CHECK(JsonParse(GameProfileCapability(bad), p) && !p.get("parameters")->get("version"), "bad version omitted");
    }

    ActionResult r = ad.Execute("getGameIcon", J("{}"), 1);
    CHECK(r.ok && Str(r.payload.get("revision")).value_or("") == GameIconRevision(), "getGameIcon revision");
    EQ(Str(r.payload.get("data")).value_or(""), Base64(png));
    r = ad.Execute("getGameIcon", J("{}"), 0);
    CHECK(!r.ok, "protocol 0 has no getGameIcon");
}

static void TestServerChatName() {
    using namespace takaro;
    // Resolution: the override wins, then the configured name, then Takaro; blank counts as unset.
    EQ(ResolveSender(" Admin ", "Hub"), "Admin");
    EQ(ResolveSender("", " Hub "), "Hub");
    EQ(ResolveSender(" \t ", "Hub"), "Hub");
    EQ(ResolveSender("", "  "), "Takaro");
    EQ(ResolveSender("", ""), "Takaro");
    std::string from;
    ResolveSender("Admin", "Hub", &from);
    EQ(from, "override");
    ResolveSender(" ", "Hub", &from);
    EQ(from, "config");
    ResolveSender("", " ", &from);
    EQ(from, "default");

    ChatRequest req;
    std::string err;
    CHECK(ParseSendMessage(J("{\"message\":\"hi\"}"), req, err, "Hub") && req.sender == "Hub", "config fallback");
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"opts\":{\"senderNameOverride\":\"Admin\"}}"), req, err, "Hub") &&
              req.sender == "Admin",
          "override wins over config");
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"opts\":{\"senderNameOverride\":\"   \"}}"), req, err, "Hub") &&
              req.sender == "Hub",
          "blank override falls back: %s", req.sender.c_str());
    CHECK(ParseSendMessage(J("{\"message\":\"hi\",\"opts\":{\"senderNameOverride\":null}}"), req, err, "") &&
              req.sender == "Takaro",
          "nothing set: Takaro as before");

    // Every send path (global and directed) gets the same sender as the chat user name; the text is
    // never prefixed. The configured name is read per message, so a change applies to the next one.
    std::string configured = "Hub";
    std::vector<ChatRequest> sent;
    AdapterOptions ao;
    ao.ready = true;
    ao.serverChatName = [&] { return configured; };
    ao.chat = [&](const ChatRequest& r) {
        sent.push_back(r);
        ChatOutcome o;
        o.success = true;
        return o;
    };
    Adapter a(ao);
    CHECK(a.Execute("sendMessage", J("{\"message\":\"global\"}")).ok, "global");
    CHECK(a.Execute("sendMessage", J("{\"message\":\"dm\",\"opts\":{\"recipient\":{\"gameId\":\"76561198000000001\"}}}"))
              .ok,
          "directed");
    configured = "Hub 2";
    CHECK(a.Execute("sendMessage", J("{\"message\":\"after\"}")).ok, "after change");
    CHECK(a.Execute("sendMessage", J("{\"message\":\"o\",\"opts\":{\"senderNameOverride\":\"Admin\",\"recipient\":"
                                     "{\"gameId\":\"76561198000000001\"}}}"))
              .ok,
          "override");
    configured = "";
    CHECK(a.Execute("sendMessage", J("{\"message\":\"plain\"}")).ok, "unset");
    CHECK(sent.size() == 5, "%zu sends", sent.size());
    if (sent.size() == 5) {
        EQ(sent[0].sender, "Hub");
        CHECK(sent[0].recipient.empty() && sent[0].message == "global", "global text unchanged");
        EQ(sent[1].sender, "Hub");
        CHECK(sent[1].recipient == "76561198000000001" && sent[1].message == "dm", "directed text unchanged");
        EQ(sent[2].sender, "Hub 2");
        EQ(sent[3].sender, "Admin");
        EQ(sent[0].senderFrom, "config");
        EQ(sent[3].senderFrom, "override");
        EQ(sent[4].sender, "Takaro");
        EQ(sent[4].senderFrom, "default");
        EQ(sent[4].message, "plain");
    }

    // Config: the environment wins over takaro.json; blank is unset.
    std::map<std::string, std::string> envs;
    EnvFn env = [&](const char* n) { return envs.count(n) ? envs[n] : std::string(); };
    Config c = LoadConfig("/nonexistent", env, "{\"serverChatName\": \" File Name \"}", true);
    EQ(c.serverChatName, "File Name");
    CHECK(c.warnings.empty(), "serverChatName is a known key (%zu warnings)", c.warnings.size());
    CHECK(ConfigSummaryJson(c).find("\"serverChatName\":\"takaro.json serverChatName\"") != std::string::npos,
          "source named: %s", ConfigSummaryJson(c).c_str());
    c = LoadConfig("/nonexistent", env, "{\"serverChatName\": \"   \"}", true);
    EQ(c.serverChatName, "");
    envs["TAKARO_SERVER_CHAT_NAME"] = "Env Name";
    c = LoadConfig("/nonexistent", env, "{\"serverChatName\": \"File Name\"}", true);
    EQ(c.serverChatName, "Env Name");
    envs.clear();

    // Live: a saved serverChatName applies without a reconnect, and emptying it clears it.
    char tmpl[] = "/tmp/conan-chatname-XXXXXX";
    std::string root = mkdtemp(tmpl);
    ConfigWatcher::Options o;
    o.savedDir = root + "/Saved";
    o.env = env;
    o.pollMs = 10;
    o.settleMs = 5;
    CHECK(EnsureDirectory(o.savedDir + "/Config/Takaro", err), "%s", err.c_str());
    const std::string file = o.savedDir + "/Config/Takaro/takaro.json";
    const std::string base = "{\"registrationToken\": \"reg\", \"identityToken\": \"id-1\", \"name\": \"N\"";
    CHECK(ReplaceUserFile(file, base + "}", 0600, err), "%s", err.c_str());
    ConfigWatcher w(o);
    c = w.Load();
    CHECK(c.enabled && w.ServerChatName().empty(), "starts unset");
    Config next;
    CHECK(ReplaceUserFile(file, base + ", \"serverChatName\": \"Hub\"}", 0600, err), "%s", err.c_str());
    CHECK(!w.Poll(100, next) && !w.Poll(105, next), "a chat name change does not reconnect");
    EQ(w.ServerChatName(), "Hub");
    CHECK(ReplaceUserFile(file, base + ", \"serverChatName\": \"\"}", 0600, err), "%s", err.c_str());
    CHECK(!w.Poll(200, next) && !w.Poll(205, next), "no reconnect");
    EQ(w.ServerChatName(), "");
}

// Reconnect policy (gettakaro/connectors#858): fast jittered retry after a stable session, jittered
// streak backoff to a 60 s cap, streak cleared only by a stable identified session.
static void TestReconnectPolicy() {
    using namespace takaro;
    using P = ReconnectPolicy;
    P::Params d = P::FromConfig(2000, 60000);  // the defaults
    CHECK(d.fastMinMs == 500 && d.fastJitterMs == 750 && d.baseMs == 2000 && d.maxMs == 60000 && d.stableMs == 10000,
          "default policy: fast 0.5-1.25 s, base 2 s, cap 60 s, stable after 10 s");

    // First retry after a stable session: within [500, 1250] ms, and actually jittered.
    {
        P p(d, 42);
        int64_t lo = 1 << 30, hi = 0, t = 0;
        bool allFast = true;
        for (int i = 0; i < 200; i++) {
            p.OnIdentified(t);
            t += 10000;  // exactly stableMs
            P::Delay r = p.OnEnded(t);
            allFast = allFast && r.fast && r.streak == 0 && p.Streak() == 0;
            lo = std::min(lo, r.ms);
            hi = std::max(hi, r.ms);
            t += r.ms;
        }
        CHECK(allFast, "a stable identified session that drops gets the fast retry");
        CHECK(lo >= 500 && hi <= 1250, "fast retry within 0.5-1.25 s (max 2 s)");
        CHECK(hi - lo >= 500, "fast retry is jittered across the window");
    }
    // Identified but dropped before stable: a failure step, not a fast retry.
    {
        P p(d, 7);
        p.OnIdentified(0);
        P::Delay r = p.OnEnded(9999);
        CHECK(!r.fast && r.streak == 1 && r.ms >= 1000 && r.ms <= 2000, "drop before 10 s is streak step 1 (1-2 s)");
    }
    // Consecutive failures: step n in [step/2, step], step = 2 s * 2^(n-1), capped at 60 s; jittered.
    {
        P p(d, 99);
        bool ok = true;
        for (unsigned n = 1; n <= 12; n++) {
            P::Delay r = p.OnEnded(0);
            int64_t step = std::min<int64_t>(60000, 2000LL << (n - 1));
            ok = ok && !r.fast && r.streak == n && r.ms >= step / 2 && r.ms <= step;
        }
        CHECK(ok, "failure streak doubles from 2 s with half-step jitter");
        int64_t lo = 1 << 30, hi = 0;
        for (int i = 0; i < 200; i++) {
            P::Delay r = p.OnEnded(0);
            lo = std::min(lo, r.ms);
            hi = std::max(hi, r.ms);
        }
        CHECK(hi <= 60000 && lo >= 30000, "backoff capped at 60 s (30-60 s band)");
        CHECK(hi - lo >= 10000, "capped backoff is still jittered");
        // A socket that opens but never identifies does not reset the streak.
        unsigned before = p.Streak();
        CHECK(p.OnEnded(5).streak == before + 1, "an attempt without identify extends the streak");
        // Recovery: a stable session clears it.
        p.OnIdentified(100);
        P::Delay r = p.OnEnded(100 + 10000);
        CHECK(r.fast && p.Streak() == 0, "a stable session resets the streak");
        r = p.OnEnded(200000);
        CHECK(r.streak == 1 && r.ms <= 2000, "after the reset the next failure starts again at step 1");
    }
    // Retarget clears the streak and a pending identify.
    {
        P p(d, 1);
        p.OnEnded(0);
        p.OnEnded(0);
        p.OnIdentified(0);
        p.Reset();
        P::Delay r = p.OnEnded(20000);
        CHECK(p.Streak() == 1 && !r.fast, "Reset clears streak and identify");
    }
    // Operator overrides keep working: TAKARO_RECONNECT_BASE_MS / _MAX_MS drive the streak, and a small
    // base also bounds the fast window.
    {
        P::Params o = P::FromConfig(30000, 120000);
        P p(o, 3);
        p.OnIdentified(0);
        P::Delay r = p.OnEnded(60000);
        CHECK(r.fast && r.ms <= 1250, "an operator's old 30 s base keeps the fast first retry");
        r = p.OnEnded(60000);
        CHECK(r.streak == 1 && r.ms >= 15000 && r.ms <= 30000, "an operator's base drives the streak");
        for (int i = 0; i < 10; i++) r = p.OnEnded(60000);
        CHECK(r.ms <= 120000 && r.ms >= 60000, "an operator's cap holds");
        P::Params t = P::FromConfig(200, 4000);
        CHECK(t.fastMinMs == 200 && t.fastJitterMs == 200, "a test base below 500 ms shrinks the fast window");
        P::Params bad = P::FromConfig(5000, 1000);
        CHECK(bad.maxMs == 5000, "a cap below the base is raised to the base");
    }
}

// A log backlog (boot or outage) goes out at most logBudget per logWindowMs, in order.
struct PaceGame : takaro::Game {
    takaro::ActionResult Execute(const std::string&, const JsonValue&) override { return {}; }
    void DrainEvents(std::vector<takaro::GameEvent>&) override {}
    std::string HealthJson() override { return "{}"; }
};
struct PaceTransport : takaro::ITransport {
    std::mutex mu;
    takaro::NoticeSink sink;
    std::vector<std::string> events;  // event types in queue order
    bool Start(takaro::NoticeSink s) override {
        sink = std::move(s);
        return true;
    }
    void Stop() override {}
    takaro::QueueStatus Queue(takaro::OutFrame f) override {
        if (f.kind == takaro::FrameKind::Event) {
            std::lock_guard<std::mutex> g(mu);
            events.push_back(f.text->find("\"type\":\"log\"") != std::string::npos ? "log" : "other");
        }
        return takaro::QueueStatus::Accepted;
    }
    void RequestClose(uint64_t, const std::string&) override {}
    void MarkIdentified(uint64_t) override {}
    void Retarget(const std::string&, bool) override {}
    std::string StatsJson() override { return "{}"; }
    size_t Count(const char* type) {
        std::lock_guard<std::mutex> g(mu);
        return (size_t)std::count(events.begin(), events.end(), std::string(type));
    }
};
static bool WaitCount(PaceTransport& t, const char* type, size_t n) {
    for (int i = 0; i < 300 && t.Count(type) < n; i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    std::this_thread::sleep_for(std::chrono::milliseconds(150));  // and no more than that
    return t.Count(type) == n;
}
static void TestLogPacing() {
    char dir[] = "/tmp/pace-test-XXXXXX";
    CHECK(mkdtemp(dir) != nullptr, "mkdtemp");
    std::atomic<int64_t> clock{1000};
    PaceGame game;
    PaceTransport transport;
    takaro::Store store(dir, "pace");
    store.Admit("chat-message", takaro::CreateGameEvent("chat-message", J("{\"msg\":\"first\"}")));
    for (int i = 0; i < 200; i++)
        store.Admit("log", takaro::CreateGameEvent("log", J("{\"msg\":\"boot " + std::to_string(i) + "\"}")));
    store.Admit("player-death", takaro::CreateGameEvent("player-death", J("{}")));
    takaro::BridgeOptions bo;
    bo.config.enabled = true;
    bo.game = &game;
    bo.transport = &transport;
    bo.store = &store;
    bo.steadyMs = [&] { return clock.load(); };
    takaro::Bridge bridge(bo);
    bridge.Start();
    takaro::Notice open;
    open.type = takaro::NoticeType::Open;
    open.epoch = 1;
    transport.sink(std::move(open));
    takaro::Notice id;
    id.type = takaro::NoticeType::Frame;
    id.epoch = 1;
    id.text = "{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs\"}}";
    transport.sink(std::move(id));
    auto confirm = [&](uint64_t through) {  // protocol 0: Takaro confirmed every event up to this outbox id
        takaro::Notice c;
        c.type = takaro::NoticeType::Confirmed;
        c.epoch = 1;
        c.outboxId = through;
        transport.sink(std::move(c));
        std::this_thread::sleep_for(std::chrono::milliseconds(200));  // the bridge stamps it at this clock
    };
    // Outbox ids: chat 1, logs 2..201, death 202.
    CHECK(WaitCount(transport, "log", 80), "first window: 80 log events, got %zu", transport.Count("log"));
    CHECK(transport.Count("other") == 1, "the event ahead of the backlog went out, the one behind waits");
    clock += 60000;  // a send stall: nothing confirmed, so no slot frees up however long it takes
    CHECK(WaitCount(transport, "log", 80), "unconfirmed logs keep their slots: %zu", transport.Count("log"));
    confirm(81);
    clock += 4999;
    CHECK(WaitCount(transport, "log", 80), "confirmed, still inside the window: %zu", transport.Count("log"));
    clock += 1;
    CHECK(WaitCount(transport, "log", 160), "next window after the confirmation: 160, got %zu", transport.Count("log"));
    confirm(161);
    clock += 5000;
    CHECK(WaitCount(transport, "log", 200), "rest of the backlog: %zu", transport.Count("log"));
    CHECK(WaitCount(transport, "other", 2), "the event behind the backlog follows it in order");
    {
        std::lock_guard<std::mutex> g(transport.mu);
        CHECK(!transport.events.empty() && transport.events.back() == "other", "order kept");
    }
    bridge.Stop();
}

// The bridge dials only when the game can answer Takaro's one-off catalogue sync, or after the limit.
struct HoldGame : takaro::Game {
    std::atomic<bool> ready{false};
    takaro::ActionResult Execute(const std::string&, const JsonValue&) override { return {}; }
    bool ReadyToConnect() override { return ready; }
    void DrainEvents(std::vector<takaro::GameEvent>&) override {}
    std::string HealthJson() override { return "{}"; }
};
struct HoldTransport : takaro::ITransport {
    std::atomic<int> dials{0}, idle{0};
    bool Start(takaro::NoticeSink) override { return true; }
    void Stop() override {}
    takaro::QueueStatus Queue(takaro::OutFrame) override { return takaro::QueueStatus::Accepted; }
    void RequestClose(uint64_t, const std::string&) override {}
    void MarkIdentified(uint64_t) override {}
    void Retarget(const std::string&, bool connect) override { (connect ? dials : idle)++; }
    std::string StatsJson() override { return "{}"; }
};
static bool WaitDial(HoldTransport& t) {
    for (int i = 0; i < 200 && t.dials == 0; i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    return t.dials == 1;
}
static void TestConnectHold() {
    std::atomic<int64_t> clock{1000};
    auto run = [&](const char* name, const std::function<void(HoldGame&, HoldTransport&)>& body) {
        char dir[] = "/tmp/hold-test-XXXXXX";
        CHECK(mkdtemp(dir) != nullptr, "mkdtemp");
        HoldGame game;
        HoldTransport transport;
        takaro::Store store(dir, "hold");
        takaro::BridgeOptions bo;
        bo.config.enabled = true;
        bo.game = &game;
        bo.transport = &transport;
        bo.store = &store;
        bo.steadyMs = [&] { return clock.load(); };
        bo.holdConnectMs = 5000;
        takaro::Bridge bridge(bo);
        bridge.Start();
        std::this_thread::sleep_for(std::chrono::milliseconds(150));
        CHECK(transport.dials == 0, "%s: dialled while the catalogues were not ready", name);
        body(game, transport);
        bridge.Stop();
    };
    run("ready", [&](HoldGame& g, HoldTransport& t) {
        g.ready = true;
        CHECK(WaitDial(t), "no single dial once ready");
    });
    run("limit", [&](HoldGame&, HoldTransport& t) {
        clock += 5001;
        CHECK(WaitDial(t), "no single dial at the limit");
    });
}

// Events belong to one Takaro account: none are collected without a registration token, and an
// outbox written for another account (or by a version that did not record it) is never replayed.
struct EmitGame : takaro::Game {
    std::mutex mu;
    std::vector<takaro::GameEvent> queue;
    takaro::ActionResult Execute(const std::string&, const JsonValue&) override { return {}; }
    void DrainEvents(std::vector<takaro::GameEvent>& out) override {
        std::lock_guard<std::mutex> g(mu);
        for (auto& e : queue) out.push_back(std::move(e));
        queue.clear();
    }
    void Emit(const std::string& msg) {
        std::lock_guard<std::mutex> g(mu);
        takaro::GameEvent e;
        e.type = "chat-message";
        e.data = J("{\"msg\":\"" + msg + "\"}");
        queue.push_back(std::move(e));
    }
    std::string HealthJson() override { return "{}"; }
};
static void TestAccountBinding() {
    using namespace takaro;
    char tmpl[] = "/tmp/conan-account-XXXXXX";
    std::string dir = mkdtemp(tmpl);
    const std::string a = AccountKey("wss://a", "id", "tokA"), b = AccountKey("wss://a", "id", "tokB");
    CHECK(a != b && a == AccountKey("wss://a", "id", "tokA") && AccountKey("ab", "c", "") != AccountKey("a", "bc", ""),
          "account keys");
    auto runBridge = [&](const std::string& state, bool enabled, const char* token,
                         const std::function<void(EmitGame&)>& body) {
        EmitGame game;
        HoldTransport transport;
        Store store(state);
        BridgeOptions bo;
        bo.config.enabled = enabled;
        bo.config.url = "wss://a";
        bo.config.identityToken = "id";
        bo.config.registrationToken = token;
        bo.game = &game;
        bo.transport = &transport;
        bo.store = &store;
        bo.eventPollMs = 1;
        Bridge bridge(bo);
        bridge.Start();
        body(game);
        std::this_thread::sleep_for(std::chrono::milliseconds(150));
        bridge.Stop();
        Store check(state);
        check.Load();
        return check.Outbox();
    };
    // no registration token: player events are not collected at all
    OutboxState o = runBridge(dir + "/s1", false, "", [](EmitGame& g) { g.Emit("before-token"); });
    CHECK(o.pending.empty(), "no token: %zu event(s) collected", o.pending.size());
    // account A collects; the same account later replays them
    o = runBridge(dir + "/s2", true, "tokA", [](EmitGame& g) { g.Emit("for-A"); });
    CHECK(o.pending.size() == 1 && o.account == a, "account A outbox: %zu %s", o.pending.size(), o.account.c_str());
    o = runBridge(dir + "/s2", true, "tokA", [](EmitGame&) {});
    CHECK(o.pending.size() == 1, "same account keeps its unconfirmed tail");
    // account B never receives A's events
    o = runBridge(dir + "/s2", true, "tokB", [](EmitGame& g) { g.Emit("for-B"); });
    CHECK(o.pending.size() == 1 && o.account == b && o.pending[0].frame.find("for-B") != std::string::npos,
          "token change drops A's events: %zu", o.pending.size());
    // an outbox from before the account was recorded is not replayed either
    {
        std::string err;
        EnsureDirectory(dir + "/s3", err);
        AtomicWriteFile(dir + "/s3/event-outbox.json",
                        "{\"version\":1,\"nextId\":2,\"pending\":[{\"id\":1,\"type\":\"chat-message\","
                        "\"frame\":\"{\\\"type\\\":\\\"gameEvent\\\"}\"}]}",
                        err);
    }
    o = runBridge(dir + "/s3", true, "tokA", [](EmitGame&) {});
    CHECK(o.pending.empty() && o.account == a, "legacy outbox dropped: %zu", o.pending.size());
}

int main() {
    TestProtocol();
    TestProtocolV1();
    TestGameProfile();
    TestConfig();
    TestSetJsonString();
    TestConfigWatcher();
    TestOutbox();
    TestQueuesAndHeartbeat();
    TestPositionPacer();
    TestReconnectPolicy();
    TestPins();
    TestMaps();
    TestAdapter();
    TestLogPacing();
    TestConnectHold();
    TestAccountBinding();
    TestServerChatName();
    TestCoverage();
    TestRecipient();
    TestText();
    TestChatRpc();
    TestBuildId();
    TestGtStats();
    printf("unit tests: %d/%d checks passed\n", g_ran - g_failed, g_ran);
    return g_failed ? 1 : 0;
}
