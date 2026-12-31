// Plugin contract router (mod/docs/API.md) and the diagnostic HTTP/1.1 server on 127.0.0.1:18890 (one
// short-lived thread per connection, Connection: close).
//
// The native Takaro connector calls Route in-process (PluginCall). Over the socket, only the diagnostics
// (GET /health, GET /events, GET /debug/perf) are served by default; TAKARO_LEGACY_HTTP=1 re-enables every
// action route for the legacy sidecar (cutover and rollback, one release).
#include <winsock2.h>
#include <ws2tcpip.h>

#include "common.h"
#include "hooks.h"
#include "perf.h"
#include "plugin_api.h"
#include "state.h"
#include "world.h"

#include <cstdio>
#include <cstdlib>
#include <cctype>
#include <cstring>
#include <ctime>

const std::string& BootId() {
    static const std::string id = [] {
        LARGE_INTEGER qpc;
        QueryPerformanceCounter(&qpc);
        FILETIME ft;
        GetSystemTimeAsFileTime(&ft);
        uint64_t v = (uint64_t)qpc.QuadPart ^ ((uint64_t)ft.dwHighDateTime << 32 | ft.dwLowDateTime) ^
                     ((uint64_t)GetCurrentProcessId() << 17);
        v ^= v >> 33; v *= 0xff51afd7ed558ccdULL; v ^= v >> 33; v *= 0xc4ceb9fe1a85ec53ULL; v ^= v >> 33;
        char b[17];
        snprintf(b, sizeof b, "%016llx", (unsigned long long)v);
        return std::string(b);
    }();
    return id;
}


void HttpStart();

namespace {

const int kPort = 18890;
std::string g_token;
bool g_legacyHttp = false;

struct Request {
    std::string method, path, query, body;
    std::map<std::string, std::string> headers;  // lower-case keys
};
struct Response {
    int status = 200;
    std::string body;
};

std::string Lower(std::string s) {
    for (auto& c : s) c = (char)tolower((unsigned char)c);
    return s;
}

std::string UrlDecode(const std::string& s) {
    std::string o;
    for (size_t i = 0; i < s.size(); i++) {
        if (s[i] == '%' && i + 2 < s.size()) {
            o += (char)strtol(s.substr(i + 1, 2).c_str(), nullptr, 16);
            i += 2;
        } else if (s[i] == '+') {
            o += ' ';
        } else {
            o += s[i];
        }
    }
    return o;
}

std::string QueryParam(const std::string& q, const std::string& name) {
    size_t pos = 0;
    while (pos <= q.size()) {
        size_t amp = q.find('&', pos);
        std::string kv = q.substr(pos, amp == std::string::npos ? std::string::npos : amp - pos);
        size_t eq = kv.find('=');
        if (UrlDecode(kv.substr(0, eq)) == name) return eq == std::string::npos ? "" : UrlDecode(kv.substr(eq + 1));
        if (amp == std::string::npos) break;
        pos = amp + 1;
    }
    return "";
}

const char* Reason(int s) {
    switch (s) {
        case 200: return "OK";
        case 400: return "Bad Request";
        case 401: return "Unauthorized";
        case 404: return "Not Found";
        case 405: return "Method Not Allowed";
        case 413: return "Payload Too Large";
        case 501: return "Not Implemented";
        case 503: return "Service Unavailable";
        default: return "OK";
    }
}

bool ReadRequest(SOCKET c, Request& r, int& errStatus) {
    std::string buf;
    char tmp[4096];
    size_t headerEnd = std::string::npos;
    while (headerEnd == std::string::npos) {
        int n = recv(c, tmp, sizeof tmp, 0);
        if (n <= 0) return false;
        buf.append(tmp, n);
        headerEnd = buf.find("\r\n\r\n");
        if (buf.size() > 64 * 1024 && headerEnd == std::string::npos) {
            errStatus = 413;
            return false;
        }
    }
    std::string head = buf.substr(0, headerEnd);
    size_t lineEnd = head.find("\r\n");
    std::string reqLine = head.substr(0, lineEnd);
    size_t s1 = reqLine.find(' '), s2 = reqLine.rfind(' ');
    if (s1 == std::string::npos || s2 == s1) {
        errStatus = 400;
        return false;
    }
    r.method = reqLine.substr(0, s1);
    std::string target = reqLine.substr(s1 + 1, s2 - s1 - 1);
    size_t q = target.find('?');
    r.path = target.substr(0, q);
    if (q != std::string::npos) r.query = target.substr(q + 1);
    size_t pos = lineEnd == std::string::npos ? head.size() : lineEnd + 2;
    while (pos < head.size()) {
        size_t e = head.find("\r\n", pos);
        std::string line = head.substr(pos, e == std::string::npos ? std::string::npos : e - pos);
        size_t colon = line.find(':');
        if (colon != std::string::npos) {
            size_t vs = colon + 1;
            while (vs < line.size() && line[vs] == ' ') vs++;
            r.headers[Lower(line.substr(0, colon))] = line.substr(vs);
        }
        if (e == std::string::npos) break;
        pos = e + 2;
    }
    size_t contentLength = 0;
    auto it = r.headers.find("content-length");
    if (it != r.headers.end()) contentLength = (size_t)strtoull(it->second.c_str(), nullptr, 10);
    if (contentLength > 1024 * 1024) {
        errStatus = 413;
        return false;
    }
    r.body = buf.substr(headerEnd + 4);
    while (r.body.size() < contentLength) {
        int n = recv(c, tmp, sizeof tmp, 0);
        if (n <= 0) return false;
        r.body.append(tmp, n);
    }
    if (r.body.size() > contentLength) r.body.resize(contentLength);
    return true;
}

void Send(SOCKET c, const Response& resp) {
    std::string out = "HTTP/1.1 " + std::to_string(resp.status) + " " + Reason(resp.status) +
                      "\r\nContent-Type: application/json\r\nContent-Length: " + std::to_string(resp.body.size()) +
                      "\r\nConnection: close\r\n\r\n" + resp.body;
    size_t sent = 0;
    while (sent < out.size()) {
        int n = send(c, out.data() + sent, (int)(out.size() - sent), 0);
        if (n <= 0) break;
        sent += n;
    }
}

bool TokenOk(const Request& r) {
    if (g_token.empty()) return false;
    auto it = r.headers.find("authorization");
    if (it == r.headers.end()) return false;
    const std::string& v = it->second;
    if (v.size() < 7 || Lower(v.substr(0, 7)) != "bearer ") return false;
    std::string t = v.substr(7);
    if (t.size() != g_token.size()) return false;
    unsigned char diff = 0;
    for (size_t i = 0; i < t.size(); i++) diff |= (unsigned char)(t[i] ^ g_token[i]);
    return diff == 0;
}

Response Err(int status, const std::string& msg) { return {status, "{\"error\":" + JsonStr(msg) + "}"}; }
Response Unimplemented() { return Err(501, "unimplemented"); }

std::vector<std::string> Split(const std::string& path) {
    std::vector<std::string> parts;
    size_t pos = 0;
    while (pos < path.size()) {
        size_t s = path.find('/', pos);
        std::string seg = path.substr(pos, s == std::string::npos ? std::string::npos : s - pos);
        if (!seg.empty()) parts.push_back(UrlDecode(seg));
        if (s == std::string::npos) break;
        pos = s + 1;
    }
    return parts;
}

// Validates a JSON object body and required string/number fields; fills err on failure.
bool Body(const Request& r, JsonValue& v, std::initializer_list<const char*> strFields,
          std::initializer_list<const char*> numFields, Response& err) {
    if (!JsonParse(r.body, v) || v.type != JsonValue::Object) {
        err = Err(400, "body must be a JSON object");
        return false;
    }
    for (auto* f : strFields) {
        auto* x = v.get(f);
        if (!x || !x->isStr() || x->str.empty()) {
            err = Err(400, std::string("missing string field '") + f + "'");
            return false;
        }
    }
    for (auto* f : numFields) {
        auto* x = v.get(f);
        if (!x || !x->isNum()) {
            err = Err(400, std::string("missing numeric field '") + f + "'");
            return false;
        }
    }
    return true;
}

bool ParseAccountId(const std::string& id, uint64_t& out) {
    if (id.empty() || id.size() > 20) return false;
    out = 0;
    for (char ch : id) {
        if (ch < '0' || ch > '9') return false;
        out = out * 10 + (uint64_t)(ch - '0');
    }
    return out != 0;
}

// ---- account hash resolution ----
// handleAccountAction takes the game's accountIdHash (HashKey64), not the SteamID64. Online players are resolved
// from the session machine table: mgr=[server+0x10]; active copy mgr+0x48+[mgr+0x3c]*0x2578; 64 records of 0x140:
// handle@+0x188, machine handle@+0x190 (low 7 bits = machine index "M" of "[server] Machine 'M'"), hash@+0x198.
// Resolved hashes are cached in <server>\takaro\accounts.json so offline unban keeps working across restarts.
SrwLock g_accLock;
std::map<std::string, uint64_t> g_accounts;  // steamId -> accountIdHash
bool g_accLoaded = false;
// Set when accounts.json exists but cannot be read: the file is copied aside and never overwritten, and ban, unban and
// listBans answer an error until an operator restores or removes it (an empty cache would list every ban under the
// game's account hash, so Takaro would drop the real players' bans).
std::string g_accError;

std::string AccountsPath() { return PluginBaseDir() + "\\takaro\\accounts.json"; }

void AccountsUnreadable(const std::string& path, const std::string& why) {
    if (!g_accError.empty()) return;  // still the same broken file: already copied aside
    std::string aside = path + ".unreadable-" + std::to_string((long long)time(nullptr));
    bool copied = CopyFileA(path.c_str(), aside.c_str(), TRUE) != 0;
    std::string name = aside.substr(aside.find_last_of("\\/") + 1);
    g_accError = "takaro\\accounts.json is unreadable (" + why + "); " +
                 (copied ? "a copy is in takaro\\" + name : std::string("it could not be copied aside")) +
                 ". Restore or remove it; until then ban, unban and listBans are refused";
    PluginLog("accounts: %s", g_accError.c_str());
}

// Loads the cache once; while it is unreadable, every call looks again, so restoring or removing the file is enough.
void LoadAccountsLocked() {
    if (g_accLoaded && g_accError.empty()) return;
    g_accLoaded = true;
    std::string path = AccountsPath();
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) {
        if (GetFileAttributesA(path.c_str()) == INVALID_FILE_ATTRIBUTES) {  // none (any more)
            if (!g_accError.empty()) PluginLog("accounts: takaro\\accounts.json is gone; starting an empty cache");
            g_accError.clear();
            return;
        }
        if (g_accError.empty()) {
            g_accError = "takaro\\accounts.json exists but cannot be opened; until it can, ban, unban and listBans are refused";
            PluginLog("accounts: %s", g_accError.c_str());
        }
        return;
    }
    std::string text;
    char buf[4096];
    size_t k;
    while ((k = fread(buf, 1, sizeof buf, f)) > 0) text.append(buf, k);
    bool readError = ferror(f) != 0;
    fclose(f);
    if (readError) return AccountsUnreadable(path, "read error");
    JsonValue v;
    if (!JsonParse(text, v) || v.type != JsonValue::Object) return AccountsUnreadable(path, "not a JSON object");
    std::map<std::string, uint64_t> accounts;
    for (auto& kv : v.obj) {
        uint64_t hash = 0;
        if (!kv.second.isStr() || !ParseAccountId(kv.second.str, hash)) return AccountsUnreadable(path, "bad entry");
        accounts[kv.first] = hash;
    }
    if (!g_accError.empty()) PluginLog("accounts: takaro\\accounts.json is readable again");
    g_accError.clear();
    g_accounts = std::move(accounts);
}

// false when the cache could not be written (the caller reports it; the in-memory entry stays).
bool SaveAccountsLocked() {
    if (!g_accError.empty()) return false;
    std::string o = "{";
    bool first = true;
    for (auto& kv : g_accounts) {
        o += std::string(first ? "" : ",") + JsonStr(kv.first) + ":" + JsonStr(std::to_string(kv.second));
        first = false;
    }
    o += "}";
    std::string tmp = AccountsPath() + ".tmp";
    FILE* f = fopen(tmp.c_str(), "wb");
    bool ok = f != nullptr;
    if (f) {
        ok = fwrite(o.data(), 1, o.size(), f) == o.size();
        ok = fflush(f) == 0 && ok;
        ok = fclose(f) == 0 && ok;
    }
    ok = ok && MoveFileExA(tmp.c_str(), AccountsPath().c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
    if (!ok) PluginLog("accounts: saving takaro\\accounts.json failed (error %lu)", (unsigned long)GetLastError());
    return ok;
}

// The reason ban, unban and listBans cannot rely on the account cache, or "".
std::string AccountsError() {
    Guard g(g_accLock);
    LoadAccountsLocked();
    return g_accError;
}

bool CachedAccount(const std::string& steamId, uint64_t& hash) {
    Guard g(g_accLock);
    LoadAccountsLocked();
    auto it = g_accounts.find(steamId);
    if (it == g_accounts.end()) return false;
    hash = it->second;
    return true;
}

// Looks up the account hash of an online player's machine on the moderation thread. 0 when not found/ambiguous.
uint64_t LookupAccountHash(const std::string& machine) {
    if (machine.empty()) return 0;
    uint32_t idx = (uint32_t)strtoul(machine.c_str(), nullptr, 10);
    {
        uint64_t acc = 0;
        std::string err;
        if (WorldAccountForMachine(idx, acc, err)) return acc;  // 1.0+: gamedata session layout
    }
    std::string out;
    if (!RunOnModerationThread(
            [idx](uint64_t server) {
                uint64_t mgr = *(uint64_t*)(server + 0x10);
                if (!mgr) return std::string("0");
                uint32_t ver = *(uint32_t*)(mgr + 0x3c);
                if (ver > 1) return std::string("0");
                uint64_t base = mgr + 0x48 + (uint64_t)ver * 0x2578;
                uint64_t found = 0;
                int matches = 0;
                for (int i = 0; i < 64; i++) {
                    uint64_t rec = base + (uint64_t)i * 0x140;
                    uint32_t h = *(uint32_t*)(rec + 0x188);
                    if (!h || (h & 0x3f) != (uint32_t)i) continue;
                    uint32_t mh = *(uint32_t*)(rec + 0x190);
                    uint64_t acc = *(uint64_t*)(rec + 0x198);
                    if (acc && (mh & 0x7f) == idx) {
                        found = acc;
                        matches++;
                    }
                }
                return matches == 1 ? std::to_string(found) : std::string("0");
            },
            out))
        return 0;
    return strtoull(out.c_str(), nullptr, 10);
}

// Resolves (and caches) the account hash for a SteamID64: live table for online players, cache otherwise.
// cacheErr (optional) is set when the new hash could not be cached, which a ban or unban must not ignore.
bool ResolveAccount(const std::string& steamId, uint64_t& hash, std::string& how, std::string* cacheErr = nullptr) {
    auto& st = PluginState::Get();
    std::string machine;
    if (st.OnlineMachine(steamId, machine)) {
        uint64_t h = LookupAccountHash(machine);
        if (h) {
            Guard g(g_accLock);
            LoadAccountsLocked();
            if (!g_accError.empty()) {
                if (cacheErr) *cacheErr = g_accError;
            } else if (g_accounts[steamId] != h) {
                g_accounts[steamId] = h;
                if (!SaveAccountsLocked() && cacheErr)
                    *cacheErr = "takaro\\accounts.json could not be saved, so this ban could not be listed or lifted later";
            }
            hash = h;
            how = "machine " + machine;
            return true;
        }
    }
    if (CachedAccount(steamId, hash)) {
        how = "cache";
        return true;
    }
    return false;
}

// listBans: authoritative persisted ban list (bannedAccounts[] in enshrouded_server.json).
Response BansJson() {
    std::string path = PluginBaseDir() + "\\enshrouded_server.json";
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) return Err(503, "enshrouded_server.json not readable");
    std::string text;
    char buf[8192];
    size_t k;
    while ((k = fread(buf, 1, sizeof buf, f)) > 0) text.append(buf, k);
    fclose(f);
    JsonValue root;
    if (!JsonParse(text, root)) return Err(503, "enshrouded_server.json parse failed");
    // without the cache every ban would be listed under the game's account hash instead of the player's SteamID
    if (std::string accErr = AccountsError(); !accErr.empty()) return Err(503, accErr);
    std::string out = "[";
    auto* arr = root.get("bannedAccounts");
    if (arr && arr->type == JsonValue::Array) {
        bool first = true;
        for (auto& b : arr->arr) {
            auto* a = b.get("accountId");
            if (!a || (a->type != JsonValue::String && a->type != JsonValue::Number) || a->str.empty()) continue;
            auto field = [&](const char* key) {
                auto* x = b.get(key);
                return x && (x->isStr() || x->isNum()) ? x->str : std::string();
            };
            // the character name first, as getPlayers and the events report it: Takaro's ban sync renames the player
            // to the entry name, so the Steam name here would flip the player's name on every sync
            std::string name = field("characterName");
            if (name.empty()) name = field("displayName");
            std::string steam = a->str;  // the JSON may hold the account hash; map back to the SteamID when cached
            {
                Guard g(g_accLock);
                LoadAccountsLocked();
                for (auto& kv : g_accounts)
                    if (std::to_string(kv.second) == a->str) steam = kv.first;
            }
            out += std::string(first ? "" : ",") + "{\"gameId\":" + JsonStr(steam) + ",\"steamId\":" + JsonStr(steam) +
                   ",\"accountId\":" + JsonStr(a->str) +
                   ",\"name\":" + JsonStr(name.empty() ? a->str : name) + ",\"characterName\":" + JsonStr(field("characterName")) +
                   ",\"bannedAt\":" + JsonStr(field("banDate")) + ",\"reason\":\"\",\"expiresAt\":null}";
            first = false;
        }
    }
    return {200, out + "]"};
}

// ---- world actions (shared by the REST endpoints and the command set) ----
Response DoTeleport(const std::string& id, double x, double y, double z) {
    std::string steam, name, err;
    if (!PluginState::Get().FindOnline(id, steam, name)) return Err(404, "player not online");
    if (!WorldTeleport(name, Vec3{x, y, z}, err)) return Err(503, err);
    return {200, "{\"success\":true}"};
}

Response DoGive(const std::string& id, const std::string& code, double amount, uint8_t level = 0, int rarity = -1) {
    std::string steam, name, err, detail;
    if (!PluginState::Get().FindOnline(id, steam, name)) return Err(404, "player not online");
    if (!ItemTablesUsable()) return Err(503, "giveItem unavailable: " + ItemTablesReason());
    const ItemDef* item = FindItemByCode(code);
    if (!item) return Err(400, "unknown item code '" + code + "' (see GET /items)");
    if (!(amount >= 1) || amount > 100000 || amount != (double)(uint32_t)amount)
        return Err(400, "amount must be a whole number from 1 to 100000");
    GiveResult given = WorldGiveItem(name, *item, (uint32_t)amount, err, detail, level, rarity);
    if (given == GiveResult::NoRoom) return Err(409, err);
    if (given != GiveResult::Ok) return Err(503, err + (detail.empty() ? "" : " (" + detail + ")"));
    return {200, "{\"success\":true,\"code\":" + JsonStr(item->code) + ",\"detail\":" + JsonStr(detail) + "}"};
}

Response DoMessage(const JsonValue& v) {
    std::string machine, err;
    auto* rec = v.get("recipientGameId");
    if (rec && rec->isStr() && !rec->str.empty()) {
        std::string steam, name;
        if (!PluginState::Get().FindOnline(rec->str, steam, name)) return Err(404, "recipient not online");
        if (!PluginState::Get().OnlineMachine(steam, machine)) return Err(503, "recipient machine index unknown");
    }
    auto* t = v.get("type");
    auto* h = v.get("senderHandle");
    uint8_t type = t && t->isNum() ? (uint8_t)t->num : 0;
    uint32_t handle = h && h->isNum() ? (uint32_t)h->num : 0;
    if (!WorldSendMessage(v.get("text")->str, machine, type, handle, err)) return Err(503, err);
    return {200, "{\"success\":true}"};
}

std::string ErrText(const Response& r) {
    JsonValue v;
    if (JsonParse(r.body, v) && v.get("error") && v.get("error")->isStr()) return v.get("error")->str;
    return r.body;
}

bool Num(const std::string& s, double& out) {
    char* end = nullptr;
    out = strtod(s.c_str(), &end);
    return !s.empty() && end && *end == 0;
}

// Plugin-defined console: Enshrouded's dedicated server has no command console of its own.
// A <player> is a SteamID64 or a name, quoted or bare; console_args.h resolves names with spaces.
bool RunCommand(const std::string& line, std::string& out) {
    using console::Arg;
    using console::Form;
    auto words = console::Tokenize(line);
    if (words.empty()) {
        out = "empty command; try 'help'";
        return false;
    }
    std::string cmd = words[0].text;
    for (auto& c : cmd) c = (char)tolower((unsigned char)c);
    std::vector<Arg> args(words.begin() + 1, words.end());
    auto& st = PluginState::Get();
    console::Parsed pa;
    // an open quote is reported before any arity check; only say's and whisper's message may hold one
    static const char* const kTakesArgs[] = {"level", "location", "teleport", "tp", "inventory", "give", "item", "kick", "whisper"};
    size_t textFrom = cmd == "say" || cmd == "broadcast" ? 0 : cmd == "whisper" ? 1 : (size_t)-1;
    bool takesArgs = textFrom != (size_t)-1;
    for (auto* c : kTakesArgs) takesArgs |= cmd == c;
    if (takesArgs) {
        std::string err = console::UnclosedQuoteError(args, textFrom);
        if (!err.empty()) return out = err, false;
    }
    // resolves the player argument(s); on failure `out` holds the reason, or the usage when the shape is wrong
    auto resolve = [&](const std::vector<Form>& forms, const char* usage) {
        std::string err;
        if (console::ResolveArgs(args, forms, st.OnlinePlayers(), pa, err)) return true;
        out = err.empty() ? std::string("usage: ") + usage : err;
        return false;
    };
    auto numbers = [](const std::vector<Arg>& r) {
        double d;
        for (auto& x : r)
            if (!Num(x.text, d)) return false;
        return true;
    };
    const size_t any = (size_t)-1;
    std::string notice = st.GameSupportNotice();
    if (cmd == "help") {
        out = (notice.empty() ? "" : "DEGRADED: " + notice + "\n") + "commands: help | version | players | say <text> | whisper <player> <text> | location <player> | "
              "teleport <player> <x> <y> <z> | tp <player> <toPlayer> | inventory <player> | give <player> <itemCode> [amount] [level] [rarity] | "
              "item <search> | kick <player> | levels | level <player> | save-and-shutdown. <player> = SteamID64 or name; "
              "a name with spaces may be quoted: level \"Character 1\".";
        return true;
    }
    if (cmd == "version") {
        out = "takaro enshrouded plugin " TAKARO_PLUGIN_VERSION ", game build " + GameBuild() +
              (notice.empty() ? std::string(" (supported)") : "\nDEGRADED: " + notice);
        return true;
    }
    if (cmd == "players") {
        JsonValue v;
        JsonParse(st.PlayersJson(), v);
        out = std::to_string(v.arr.size()) + " online";
        for (auto& p : v.arr)
            out += "\n" + (p.get("name") ? p.get("name")->str : "?") + " (" + (p.get("steamId") ? p.get("steamId")->str : "?") + ")";
        return true;
    }
    if (cmd == "levels" || (cmd == "level" && !args.empty())) {
        std::string want;
        if (cmd == "level") {
            if (!resolve({{1, 0, 0}}, "level <player>")) return false;
            want = pa.players[0].steamId;
        }
        JsonValue v;
        JsonParse(st.PlayersJson(), v);
        auto str = [](const JsonValue& p, const char* k) { return p.get(k) ? p.get(k)->str : std::string("?"); };
        std::string rows;
        int n = 0;
        for (auto& p : v.arr) {
            std::string id = str(p, "steamId");
            if (!want.empty() && want != id) continue;
            n++;
            rows += "\n" + str(p, "name") + " (" + id + "): " +
                    (p.get("level") ? "level " + str(p, "level") + ", experience " + str(p, "experience") + "/" +
                                          str(p, "experienceRequired")
                                    : std::string("level not read yet"));
        }
        out = want.empty() || rows.empty() ? std::to_string(n) + " online" + rows : rows.substr(1);
        return true;
    }
    if ((cmd == "say" || cmd == "broadcast") && !args.empty()) {
        std::string text = line.substr(args[0].begin);
        std::string err;
        if (!WorldSendMessage(text, "", 0, 0, err)) return out = err, false;
        out = "sent: " + text;
        return true;
    }
    if (cmd == "whisper" && args.size() >= 2) {
        Form f{1, 1, any};
        f.freeText = true;
        if (!resolve({f}, "whisper <player> <text>")) return false;
        std::string steam, name, machine, err;
        if (!st.FindOnline(pa.players[0].steamId, steam, name) || !st.OnlineMachine(steam, machine))
            return out = "player not online: " + pa.players[0].steamId, false;
        std::string text = line.substr(pa.rest[0].begin);  // the message as typed, quotes included
        text.erase(text.find_last_not_of(" \t\r\n") + 1);
        if (!WorldSendMessage(text, machine, 0, 0, err)) return out = err, false;
        out = "whispered to " + console::DisplayName(pa.players[0]) + ": " + text;
        return true;
    }
    if (cmd == "location" && !args.empty()) {
        if (!resolve({{1, 0, 0}}, "location <player>")) return false;
        std::string steam, name, err;
        if (!st.FindOnline(pa.players[0].steamId, steam, name)) return out = "player not online: " + pa.players[0].steamId, false;
        Vec3 v;
        if (!WorldGetLocation(name, v, err)) return out = err, false;
        char b[160];
        snprintf(b, sizeof b, " is at x=%.2f y=%.2f z=%.2f", v.x, v.y, v.z);
        out = console::DisplayName(pa.players[0]) + b;
        return true;
    }
    if ((cmd == "teleport" || cmd == "tp") && args.size() >= 2) {
        // form 0: <player> <x> <y> <z>; form 1: <player> <toPlayer>
        if (!resolve({{1, 3, 3, numbers}, {2, 0, 0}}, "teleport <player> <x> <y> <z> | tp <player> <toPlayer>")) return false;
        double x, y, z;
        if (pa.form == 1) {
            std::string steam, name, err;
            if (!st.FindOnline(pa.players[1].steamId, steam, name)) return out = "target player not online: " + pa.players[1].steamId, false;
            Vec3 v;
            if (!WorldGetLocation(name, v, err)) return out = err, false;
            x = v.x, y = v.y, z = v.z;
        } else {
            Num(pa.rest[0].text, x), Num(pa.rest[1].text, y), Num(pa.rest[2].text, z);
        }
        Response r = DoTeleport(pa.players[0].steamId, x, y, z);
        if (r.status != 200) return out = ErrText(r), false;
        char b[160];
        snprintf(b, sizeof b, "teleport queued to x=%.2f y=%.2f z=%.2f", x, y, z);
        out = b;
        return true;
    }
    if (cmd == "inventory" && !args.empty()) {
        if (!resolve({{1, 0, 0}}, "inventory <player>")) return false;
        std::string steam, name, err, json;
        if (!st.FindOnline(pa.players[0].steamId, steam, name)) return out = "player not online: " + pa.players[0].steamId, false;
        if (!WorldInventoryJson(name, json, err)) return out = err, false;
        JsonValue v;
        JsonParse(json, v);
        out = console::DisplayName(pa.players[0]) + ": " + std::to_string(v.arr.size()) + " stacks";
        for (auto& i : v.arr)
            out += "\n" + i.get("amount")->str + " x " + i.get("code")->str + " [" + i.get("inventory")->str + "]";
        return true;
    }
    if (cmd == "give" && args.size() >= 2) {
        // an item code is one word; amount and level are numbers and rarity is one of five words, so any other trailing
        // word can only be part of the name
        auto giveRest = [](const std::vector<Arg>& r) {
            double d;
            uint8_t l;
            int q;
            return (r.size() < 2 || Num(r[1].text, d)) && (r.size() < 3 || ParseItemLevel(r[2].text, l)) &&
                   (r.size() < 4 || ParseItemRarity(r[3].text, q));
        };
        if (!resolve({{1, 1, 4, giveRest}},
                     "give <player> <itemCode> [amount] [level 1-255] [common|uncommon|rare|epic|legendary]"))
            return false;
        double n = 1;
        uint8_t lvl = 0;
        int rarity = -1;
        if (pa.rest.size() >= 2) Num(pa.rest[1].text, n);
        if (pa.rest.size() >= 3) ParseItemLevel(pa.rest[2].text, lvl);
        if (pa.rest.size() == 4) ParseItemRarity(pa.rest[3].text, rarity);
        Response r = DoGive(pa.players[0].steamId, pa.rest[0].text, n, lvl, rarity);
        if (r.status != 200) return out = ErrText(r), false;
        out = "gave " + std::to_string((long long)n) + " x " + pa.rest[0].text;
        return true;
    }
    if (cmd == "item" && args.size() == 1) {
        std::string q = args[0].text;
        for (auto& c : q) c = (char)tolower((unsigned char)c);
        int n = 0;
        for (size_t i = 0; i < kItemCount && n < 25; i++) {
            std::string c = kItems[i].code;
            for (auto& ch : c) ch = (char)tolower((unsigned char)ch);
            if (c.find(q) == std::string::npos) continue;
            out += std::string(n ? "\n" : "") + kItems[i].code + " (" + kItems[i].category + ", max " + std::to_string(kItems[i].maxStack) + ")";
            n++;
        }
        if (!n) out = "no item matches '" + args[0].text + "'";
        return n > 0;
    }
    if (cmd == "kick" && !args.empty()) {
        if (!resolve({{1, 0, 0}}, "kick <player>")) return false;
        std::string steam, name, err, how;
        if (!st.FindOnline(pa.players[0].steamId, steam, name)) return out = "player not online: " + pa.players[0].steamId, false;
        uint64_t hash = 0;
        if (!ResolveAccount(steam, hash, how)) return out = "account hash unknown", false;
        if (!AccountAction(hash, 0, err)) return out = err, false;
        out = "kicked " + console::DisplayName(pa.players[0]);
        return true;
    }
    if (cmd == "save-and-shutdown") {
        std::string err;
        if (!RequestShutdown(err)) return out = err, false;
        out = "graceful shutdown started (save + quit)";
        return true;
    }
    out = "unknown command or wrong arguments: '" + words[0].text + "'; try 'help'";
    return false;
}

Response Route(const Request& r) {
    auto parts = Split(r.path);
    bool get = r.method == "GET", post = r.method == "POST";
    auto& st = PluginState::Get();
    if (parts.empty()) return Err(404, "not found");
    const std::string& p0 = parts[0];

    if (p0 == "health" && parts.size() == 1 && get) {
        std::string diag = HookDiagnosticsJson();
        diag.pop_back();  // splice perf + native connector diagnostics into the object
        diag += ",\"perf\":" + PerfJson() + ",\"native\":" + NativeHealthJson() + "}";
        return {200, "{\"status\":\"ok\",\"version\":\"" TAKARO_PLUGIN_VERSION "\",\"bootId\":" + JsonStr(BootId()) + ",\"gameBuild\":" +
                         JsonStr(GameBuild()) + ",\"capabilities\":" + st.CapabilitiesJson() +
                         ",\"capabilityDetails\":" + st.CapabilityDetailsJson() +
                         ",\"starting\":" + st.StartingCapabilitiesJson() +
                         ",\"gameSupport\":" + JsonStr(st.GameSupportNotice()) + ",\"diagnostics\":" + diag + "}"};
    }
    if (p0 == "debug" && parts.size() == 2 && parts[1] == "perf" && get) {
        return {200, PerfJson(QueryParam(r.query, "reset") == "1")};
    }
    if (p0 == "players" && get) {
        if (parts.size() == 1) return {200, st.PlayersJson()};
        if (parts.size() == 2 && parts[1] == "positions") {
            auto listed = st.ListedPlayers();
            std::vector<std::string> names;
            for (auto& p : listed) names.push_back(p.second);
            std::map<size_t, Vec3> at;
            std::string err;
            if (!WorldGetLocations(names, at, err)) return Err(503, err);
            std::string o = "[";
            for (auto& kv : at) {
                char b[160];
                snprintf(b, sizeof b, ",\"x\":%.3f,\"y\":%.3f,\"z\":%.3f}", kv.second.x, kv.second.y, kv.second.z);
                o += (o.size() > 1 ? "," : "") + ("{\"gameId\":" + JsonStr(listed[kv.first].first)) + b;
            }
            return {200, o + "]"};
        }
        std::string pj;
        if (!st.PlayerJson(parts[1], pj)) return Err(404, "player not online");
        if (parts.size() == 2) return {200, pj};
        if (parts.size() == 3 && (parts[2] == "location" || parts[2] == "inventory")) {
            std::string steam, name, err;
            if (!st.FindOnline(parts[1], steam, name)) return Err(404, "player not online");
            if (parts[2] == "location") {
                Vec3 v;
                if (!WorldGetLocation(name, v, err)) return Err(503, err);
                char b[160];
                snprintf(b, sizeof b, "{\"x\":%.3f,\"y\":%.3f,\"z\":%.3f}", v.x, v.y, v.z);
                return {200, b};
            }
            std::string json;
            if (!WorldInventoryJson(name, json, err)) return Err(503, err);
            return {200, json};
        }
        return Err(404, "not found");
    }
    if (p0 == "events" && parts.size() == 1 && get) {
        std::string since = QueryParam(r.query, "since"), limit = QueryParam(r.query, "limit");
        uint64_t s = since.empty() ? 0 : strtoull(since.c_str(), nullptr, 10);
        size_t l = limit.empty() ? 5000 : (size_t)strtoull(limit.c_str(), nullptr, 10);
        if (l == 0 || l > 5000) l = 5000;
        return {200, "{\"bootId\":" + JsonStr(BootId()) + "," + st.EventsJson(s, l).substr(1)};
    }
    if (p0 == "debug" && parts.size() == 2 && parts[1] == "findu64" && get) {
        // Diagnostic: find a u64 (query v) inside the machine manager and server objects; reports offsets.
        uint64_t needle = strtoull(QueryParam(r.query, "v").c_str(), nullptr, 10);
        std::string out;
        if (!RunOnModerationThread(
                [needle](uint64_t server) {
                    std::string o = "{";
                    auto scanRange = [&](const char* name, uint64_t base, size_t len) {
                        o += std::string("\"") + name + "\":[";
                        MEMORY_BASIC_INFORMATION mbi;
                        bool first = true;
                        for (size_t off = 0; off + 8 <= len; off += 4) {
                            uint64_t a = base + off;
                            if ((off & 0xfff) == 0 || off == 0) {
                                if (!VirtualQuery((LPCVOID)a, &mbi, sizeof mbi) || mbi.State != MEM_COMMIT ||
                                    (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) {
                                    off = ((off + 0x1000) & ~(size_t)0xfff) - 4;
                                    continue;
                                }
                            }
                            if (*(uint64_t*)a == needle) {
                                char b[32];
                                snprintf(b, sizeof b, "%s\"0x%zx\"", first ? "" : ",", off);
                                o += b;
                                first = false;
                            }
                        }
                        o += "]";
                    };
                    scanRange("server", server, 0x2bc000);
                    o += ",";
                    uint64_t mgr = *(uint64_t*)(server + 0x10);
                    scanRange("mgr", mgr, 0x10000);
                    char b[80];
                    snprintf(b, sizeof b, ",\"mgrMinusServer\":\"%lld\"}", (long long)(mgr - server));
                    return o + b;
                },
                out, 10000))
            return Err(503, "moderation system unavailable");
        return {200, out};
    }
    if (p0 == "debug" && parts.size() == 2 && parts[1] == "machines" && get) {
        // Diagnostic: the session machine table the account-action handler matches against.
        // mgr=[server+0x10]; records at mgr+0x48+[mgr+0x3c]*0x2578, stride 0x140: handle@+0x188, account@+0x198.
        std::string out;
        if (!RunOnModerationThread(
                [](uint64_t server) {
                    std::string o = "[";
                    uint64_t mgr = *(uint64_t*)(server + 0x10);
                    if (!mgr) return std::string("[]");
                    uint32_t ver = *(uint32_t*)(mgr + 0x3c);
                    bool first = true;
                    char b[200];
                    snprintf(b, sizeof b, "{\"ver\":%u,\"records\":[", ver);
                    o = b;
                    for (uint32_t v = 0; v < 2; v++) {
                        uint64_t base = mgr + 0x48 + (uint64_t)v * 0x2578;
                        for (int i = 0; i < 64; i++) {
                            uint64_t rec = base + (uint64_t)i * 0x140;
                            uint32_t h = *(uint32_t*)(rec + 0x188);
                            if (!h || (h & 0x3f) != (uint32_t)i) continue;
                            uint64_t acc = *(uint64_t*)(rec + 0x198);
                            snprintf(b, sizeof b,
                                     "%s{\"v\":%u,\"slot\":%d,\"handle\":%u,\"account\":\"%llu\",\"a18c\":%u,\"a190\":%u,\"a194\":%u}",
                                     first ? "" : ",", v, i, h, (unsigned long long)acc, *(uint32_t*)(rec + 0x18c),
                                     *(uint32_t*)(rec + 0x190), *(uint32_t*)(rec + 0x194));
                            o += b;
                            first = false;
                        }
                    }
                    return o + "]}";
                },
                out))
            return Err(503, "moderation system unavailable");
        return {200, out};
    }
    if (p0 == "debug" && parts.size() == 2 && parts[1] == "nearby" && get) {
        std::string steam, name, json, err;
        if (!st.FindOnline(QueryParam(r.query, "player"), steam, name)) return Err(404, "player not online");
        std::string rad = QueryParam(r.query, "radius");
        if (!WorldNearbyJson(name, rad.empty() ? 80 : atof(rad.c_str()), json, err)) return Err(503, err);
        return {200, json};
    }
    if (p0 == "debug" && parts.size() == 2 && parts[1] == "slots" && get) {
        std::string json, err;
        if (!WorldSlotsJson(json, err)) return Err(503, err);
        return {200, json};
    }
    if (p0 == "debug" && parts.size() == 2 && parts[1] == "gamethread" && get) {
        uint64_t t0 = NowMs();
        DWORD httpTid = GetCurrentThreadId();
        std::string out;
        if (!RunOnGameThread([] { return std::to_string(GetCurrentThreadId()); }, out, 3000))
            return Err(503, "game thread did not run the task");
        return {200, "{\"ranOnThreadId\":" + out + ",\"httpThreadId\":" + std::to_string(httpTid) +
                         ",\"latencyMs\":" + std::to_string(NowMs() - t0) + "}"};
    }

    // Action endpoints: validate the body shape, then 501 until the capability is wired.
    if (post) {
        JsonValue v;
        Response e;
        if (p0 == "message" && parts.size() == 1) {
            if (!Body(r, v, {"text"}, {}, e)) return e;
            return DoMessage(v);
        }
        if (p0 == "teleport" && parts.size() == 1) {
            if (!Body(r, v, {"gameId"}, {"x", "y", "z"}, e)) return e;
            return DoTeleport(v.get("gameId")->str, v.get("x")->num, v.get("y")->num, v.get("z")->num);
        }
        if (p0 == "give" && parts.size() == 1) {
            if (!Body(r, v, {"gameId", "code"}, {"amount"}, e)) return e;
            uint8_t level = 0;
            int rarity = -1;
            const JsonValue* q = v.get("quality");
            if (!ParseItemQuality(q, level, rarity)) {
                std::string got = q->isStr() ? "'" + q->str + "'" : q->isNum() ? q->str
                                  : q->type == JsonValue::Bool ? (q->b ? "true" : "false") : "a JSON object or array";
                return Err(400, "quality must be an item level 1-255, a rarity (common, uncommon, rare, epic, legendary) "
                                "or both, like '5 legendary' (got " + got + ")");
            }
            return DoGive(v.get("gameId")->str, v.get("code")->str, v.get("amount")->num, level, rarity);
        }
        if ((p0 == "kick" || p0 == "ban" || p0 == "unban") && parts.size() == 1) {
            if (!Body(r, v, {"gameId"}, {}, e)) return e;
            const std::string& id = v.get("gameId")->str;
            uint64_t account = 0;
            if (!ParseAccountId(id, account)) return Err(400, "gameId must be a SteamID64 (decimal)");
            // the game's handler only acts on accounts connected to the server for kick and ban
            if (p0 != "unban" && !st.IsOnline(id)) return Err(404, "player not online");
            std::string err, how;
            uint8_t type = p0 == "kick" ? 0 : p0 == "ban" ? 1 : 2;
            uint64_t hash = 0;
            std::string cacheErr = p0 == "kick" ? std::string() : AccountsError();
            if (!cacheErr.empty()) return Err(503, cacheErr);
            if (!ResolveAccount(id, hash, how, p0 == "kick" ? nullptr : &cacheErr))
                return Err(p0 == "unban" ? 404 : 503, "account hash for this SteamID is unknown (player never seen online by the plugin)");
            if (!cacheErr.empty()) return Err(503, cacheErr);
            PluginLog("moderation: %s steam=%s accountHash=%llu (%s)", p0.c_str(), id.c_str(), (unsigned long long)hash, how.c_str());
            int status = 503;
            bool bypass = false;
            if (!AccountAction(hash, type, err, 5000, &status, &bypass)) return Err(status, err);
            return {200, std::string("{\"success\":true") + (bypass ? ",\"adminProtectionBypassed\":true" : "") + "}"};
        }
        if (p0 == "command" && parts.size() == 1) {
            if (!Body(r, v, {"command"}, {}, e)) return e;
            std::string out;
            bool ok = RunCommand(v.get("command")->str, out);
            return {200, "{\"success\":" + std::string(ok ? "true" : "false") + ",\"output\":" + JsonStr(out) + "}"};
        }
        if (p0 == "shutdown" && parts.size() == 1) {
            std::string err;
            if (!RequestShutdown(err)) return Err(503, err);
            return {200, "{\"success\":true}"};
        }
    }
    if (get && parts.size() == 1 && p0 == "bans") return BansJson();
    if (get && parts.size() == 1 && (p0 == "items" || p0 == "entities") && !ItemTablesUsable())
        return Err(503, "catalog unavailable: " + ItemTablesReason());
    if (get && parts.size() == 1 && p0 == "items") return {200, ItemsJson()};
    if (get && parts.size() == 1 && p0 == "entities") return {200, EntitiesJson()};
    if (get && parts.size() == 1 && p0 == "locations") return {200, LocationsJson()};

    static const char* known[] = {"health", "players", "events", "message", "teleport", "give", "kick", "ban",
                                  "unban", "bans", "items", "entities", "locations", "command", "shutdown", "debug"};
    for (auto* k : known)
        if (p0 == k) return Err(405, "method not allowed");
    return Err(404, "not found");
}

// The routes the socket serves when the legacy sidecar routes are off: read-only diagnostics.
bool DiagnosticRoute(const Request& r) {
    if (r.method != "GET") return false;
    auto parts = Split(r.path);
    if (parts.size() == 1 && (parts[0] == "health" || parts[0] == "events")) return true;
    return parts.size() == 2 && parts[0] == "debug" && parts[1] == "perf";
}

DWORD WINAPI ConnThread(LPVOID arg) {
    SOCKET c = (SOCKET)(uintptr_t)arg;
    DWORD to = 10000;
    setsockopt(c, SOL_SOCKET, SO_RCVTIMEO, (const char*)&to, sizeof to);
    setsockopt(c, SOL_SOCKET, SO_SNDTIMEO, (const char*)&to, sizeof to);
    Request r;
    int errStatus = 0;
    if (ReadRequest(c, r, errStatus)) {
        Response resp;
        if (!TokenOk(r)) resp = Err(401, g_token.empty() ? "plugin token not configured" : "unauthorized");
        else if (!g_legacyHttp && !DiagnosticRoute(r))
            resp = Err(404, "not served over HTTP: the plugin talks to Takaro directly (set TAKARO_LEGACY_HTTP=1 for the "
                            "legacy sidecar routes)");
        else resp = Route(r);
        Send(c, resp);
    } else if (errStatus) {
        Send(c, Err(errStatus, "bad request"));
    }
    shutdown(c, SD_BOTH);
    closesocket(c);
    return 0;
}

void LoadToken() {
    char env[512];
    DWORD n = GetEnvironmentVariableA("TAKARO_PLUGIN_TOKEN", env, sizeof env);
    if (n > 0 && n < sizeof env) {
        g_token = env;
        PluginLog("http: token from env TAKARO_PLUGIN_TOKEN");
        return;
    }
    std::string path = PluginBaseDir() + "\\takaro\\plugin.json";
    FILE* f = fopen(path.c_str(), "rb");
    if (f) {
        std::string text;
        char buf[4096];
        size_t k;
        while ((k = fread(buf, 1, sizeof buf, f)) > 0) text.append(buf, k);
        fclose(f);
        JsonValue v;
        if (JsonParse(text, v)) {
            auto* t = v.get("token");
            if (t && t->isStr() && !t->str.empty()) {
                g_token = t->str;
                PluginLog("http: token from takaro\\plugin.json");
                return;
            }
        }
        PluginLog("http: takaro\\plugin.json has no usable \"token\"");
    }
    PluginLog("http: WARNING no token configured; all requests will be rejected with 401");
}

DWORD WINAPI ListenThread(LPVOID) {
    WSADATA w;
    if (WSAStartup(MAKEWORD(2, 2), &w)) {
        PluginLog("http: WSAStartup failed");
        return 1;
    }
    SOCKET s = INVALID_SOCKET;
    for (int attempt = 0;; attempt++) {
        s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in a{};
        a.sin_family = AF_INET;
        a.sin_port = htons(kPort);
        a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        if (s != INVALID_SOCKET && bind(s, (sockaddr*)&a, sizeof a) == 0 && listen(s, 32) == 0) break;
        PluginLog("http: bind/listen failed err=%d (attempt %d), retrying", WSAGetLastError(), attempt);
        if (s != INVALID_SOCKET) closesocket(s);
        Sleep(5000);
    }
    PluginLog("http: listening on 127.0.0.1:%d", kPort);
    for (;;) {
        SOCKET c = accept(s, nullptr, nullptr);
        if (c == INVALID_SOCKET) {
            Sleep(10);
            continue;
        }
        HANDLE h = CreateThread(nullptr, 0, ConnThread, (LPVOID)(uintptr_t)c, 0, nullptr);
        if (h) CloseHandle(h);
        else closesocket(c);
    }
}

}  // namespace

#ifdef TAKARO_COMMAND_PROBE
// research/command-probe (#202): read-only access to the SteamID64 -> accountIdHash cache
bool ProbeCachedAccount(const std::string& steamId, uint64_t& hash) { return CachedAccount(steamId, hash); }
#endif

void AccountsHousekeep() {
    for (auto& sm : PluginState::Get().OnlineMachines()) {
        uint64_t h;
        if (CachedAccount(sm.first, h)) continue;
        std::string how;
        if (ResolveAccount(sm.first, h, how))
            PluginLog("accounts: cached steam=%s accountHash=%llu (%s)", sm.first.c_str(), (unsigned long long)h, how.c_str());
    }
}

PluginResponse PluginCall(const std::string& method, const std::string& target, const std::string& body) {
    Request r;
    r.method = method;
    size_t q = target.find('?');
    r.path = target.substr(0, q);
    if (q != std::string::npos) r.query = target.substr(q + 1);
    r.body = body;
    Response resp = Route(r);
    return {resp.status, resp.body};
}

void HttpStart() {
    char legacy[8] = {0};
    DWORD n = GetEnvironmentVariableA("TAKARO_LEGACY_HTTP", legacy, sizeof legacy);
    g_legacyHttp = n > 0 && n < sizeof legacy && strcmp(legacy, "1") == 0;
    PluginLog("http: %s", g_legacyHttp ? "TAKARO_LEGACY_HTTP=1: serving every contract route (legacy sidecar mode)"
                                        : "serving diagnostics only (/health, /events, /debug/perf)");
    LoadToken();
    HANDLE h = CreateThread(nullptr, 0, ListenThread, nullptr, 0, nullptr);
    if (h) CloseHandle(h);
}
