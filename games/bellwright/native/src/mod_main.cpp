// UE4SS C++ mod entry for TakaroBellwright: holds the Takaro WebSocket (Bridge + WinHTTP transport) and exposes it
// to the Lua mod of the same name (Mods/TakaroBellwright/Scripts) as global functions. No game symbols here.
#include "bridge.h"
#include "admin.h"
#include "events_watch.h"
#include "log.h"
#include "ue4ss_abi.hpp"
#include "version.h"

#include <mutex>
#include <set>
#include <string>

using RC::LuaMadeSimple::Lua;

namespace {

std::string Utf8(const std::wstring& w) {
    if (w.empty()) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

// <...>/Mods/TakaroBellwright (the folder above dlls/main.dll), UTF-8, no trailing separator.
std::string ModDir() {
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                       reinterpret_cast<LPCWSTR>(&ModDir), &self);
    wchar_t buf[MAX_PATH * 2] = {0};
    DWORD n = GetModuleFileNameW(self, buf, (DWORD)(sizeof buf / sizeof buf[0]));
    std::wstring p(buf, n);
    for (int i = 0; i < 2; i++) {
        size_t s = p.find_last_of(L"\\/");
        if (s == std::wstring::npos) break;
        p.resize(s);
    }
    return Utf8(p);
}

// Arguments are read in order: every UE4SS get_* pops index 1, so the next argument moves to index 1.
struct Args {
    const Lua& L;
    bool Has() const { return L.get_stack_size() >= 1; }
    std::string Str(bool* ok = nullptr) {
        if (Has() && L.is_string(1)) {
            std::string_view v = L.get_string(1);
            if (ok) *ok = true;
            return std::string(v.data(), v.size());  // copy before anything can collect the popped string
        }
        if (Has()) L.discard_value(1);
        if (ok) *ok = false;
        return std::string();
    }
    int64_t Int(int64_t def) {
        if (!Has()) return def;
        if (L.is_integer(1)) return L.get_integer(1);
        if (L.is_number(1)) return (int64_t)L.get_number(1);
        L.discard_value(1);
        return def;
    }
};

const char* StatusName(native::QueueStatus s) { return native::QueueStatusName(s); }

// takaro_connect(url [, caFile]) -> bool
int LuaConnect(const Lua& L) {
    try {
        Args a{L};
        std::string url = a.Str(), ca = a.Str();
        L.set_bool(native::Bridge::Get().Connect(url, ca));
    } catch (...) {
        L.set_bool(false);
    }
    return 1;
}

// takaro_disconnect()
int LuaDisconnect(const Lua&) {
    try {
        native::Bridge::Get().Disconnect();
    } catch (...) {
    }
    return 0;
}

// takaro_send(text, kind, epoch) -> status, outboxId
//   status: "accepted" | "disconnected" | "stale-epoch" | "full" | "too-large"; outboxId: events only, else 0
int LuaSend(const Lua& L) {
    try {
        Args a{L};
        bool ok = false;
        std::string text = a.Str(&ok);
        std::string kind = a.Str();
        int64_t epoch = a.Int(0);
        if (!ok) {
            L.set_string("too-large");
            L.set_integer(0);
            return 2;
        }
        uint64_t outbox = 0;
        L.set_string(StatusName(native::Bridge::Get().Send(text, kind, (uint64_t)(epoch < 0 ? 0 : epoch), &outbox)));
        L.set_integer((int64_t)outbox);
    } catch (...) {
        L.set_string("disconnected");
        L.set_integer(0);
    }
    return 2;
}

// takaro_poll() -> kind, epoch, text   (nil when the inbox is empty)
int LuaPoll(const Lua& L) {
    try {
        native::InboxItem it;
        if (!native::Bridge::Get().Poll(it)) {
            L.set_nil();
            return 1;
        }
        L.set_string(it.kind);
        L.set_integer((int64_t)it.epoch);
        L.set_string(it.text);
        return 3;
    } catch (...) {
        L.set_nil();
        return 1;
    }
}

// takaro_close(epoch, reason)
int LuaClose(const Lua& L) {
    try {
        Args a{L};
        int64_t epoch = a.Int(0);
        std::string reason = a.Str();
        native::Bridge::Get().Close((uint64_t)epoch, reason);
    } catch (...) {
    }
    return 0;
}

// takaro_identified(epoch): identify succeeded; a drop after it has been stable retries at once
int LuaIdentified(const Lua& L) {
    try {
        Args a{L};
        native::Bridge::Get().MarkIdentified((uint64_t)a.Int(0));
    } catch (...) {
    }
    return 0;
}

// takaro_status() -> JSON text
int LuaStatus(const Lua& L) {
    try {
        L.set_string(native::Bridge::Get().StatusJson());
    } catch (...) {
        L.set_string("{}");
    }
    return 1;
}

// takaro_log(line): append to <mod>/takaro.log (the Lua side redacts before calling)
int LuaLog(const Lua& L) {
    try {
        Args a{L};
        LogLine(a.Str());
    } catch (...) {
    }
    return 0;
}

// takaro_now_ms() -> monotonic milliseconds
int LuaNowMs(const Lua& L) {
    L.set_integer((int64_t)GetTickCount64());
    return 1;
}

// takaro_mod_dir() -> UTF-8 path of the mod folder
int LuaModDir(const Lua& L) {
    try {
        L.set_string(ModDir());
    } catch (...) {
        L.set_nil();
    }
    return 1;
}

// UTF-8 -> UTF-16 for Win32 paths.
std::wstring Wide(const std::string& s) {
    if (s.empty()) return std::wstring();
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring w((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), &w[0], n);
    return w;
}

// takaro_list_dir(path) -> "name\nname\n..." (regular files only) or nil when the folder cannot be read.
// FindFirstFileW costs microseconds for a log folder; UE4SS IterateGameDirectories walks the whole game tree (~300 ms).
int LuaListDir(const Lua& L) {
    try {
        Args a{L};
        std::wstring pattern = Wide(a.Str()) + L"\\*";
        WIN32_FIND_DATAW fd;
        HANDLE h = FindFirstFileExW(pattern.c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch, nullptr, 0);
        if (h == INVALID_HANDLE_VALUE) {
            L.set_nil();
            return 1;
        }
        std::string out;
        do {
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) continue;
            out += Utf8(fd.cFileName);
            out += '\n';
        } while (FindNextFileW(h, &fd));
        FindClose(h);
        L.set_string(out);
    } catch (...) {
        L.set_nil();
    }
    return 1;
}

// takaro_process_event(objectAddress, functionAddress, paramsHex) -> params after the call as hex, or nil when refused.
// Calls a UFunction through UE4SS's exported UObject::ProcessEvent with a parameter buffer the Lua side built
// (string.pack at the UFunction's property offsets) and returns the buffer afterwards (out-params, return value).
// The buffer travels as hex: UE4SS's Lua string accessors stop at the first zero byte.
// It exists because UE4SS's own Lua call path crashes converting some enum return values (UEnum::ForEachName in
// call_ufunction_from_lua). Game thread only (the Lua mod runs there). The addresses come from UE4SS GetAddress().
bool FromHex(const std::string& hex, std::string* out) {
    if (hex.size() % 2 != 0) return false;
    auto nib = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };
    out->clear();
    for (size_t i = 0; i < hex.size(); i += 2) {
        int hi = nib(hex[i]), lo = nib(hex[i + 1]);
        if (hi < 0 || lo < 0) return false;
        out->push_back((char)(hi * 16 + lo));
    }
    return true;
}

std::string ToHex(const std::string& bytes) {
    static const char* d = "0123456789abcdef";
    std::string out;
    out.reserve(bytes.size() * 2);
    for (unsigned char c : bytes) {
        out.push_back(d[c >> 4]);
        out.push_back(d[c & 15]);
    }
    return out;
}

int LuaProcessEvent(const Lua& L) {
    try {
        Args a{L};
        int64_t obj = a.Int(0), fn = a.Int(0);
        bool ok = false;
        std::string hex = a.Str(&ok), params;
        if (!ok || obj == 0 || fn == 0 || hex.size() > 2048 || !FromHex(hex, &params) || params.empty()) {
            L.set_nil();
            return 1;
        }
        // UE copies parameters by property offset; a few spare zero bytes cover any trailing alignment.
        std::string buf = params;
        buf.resize(params.size() + 32, '\0');
        reinterpret_cast<RC::Unreal::UObject*>(obj)->ProcessEvent(reinterpret_cast<RC::Unreal::UFunction*>(fn), &buf[0]);
        buf.resize(params.size());
        L.set_string(ToHex(buf));
    } catch (...) {
        L.set_nil();
    }
    return 1;
}

// takaro_now_us() -> monotonic microseconds (QueryPerformanceCounter), for game-thread budget measurements
int LuaNowUs(const Lua& L) {
    static LARGE_INTEGER freq = [] {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        return f;
    }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    L.set_integer((int64_t)(c.QuadPart / freq.QuadPart * 1000000 + (c.QuadPart % freq.QuadPart) * 1000000 / freq.QuadPart));
    return 1;
}

// takaro_admin_start(command) -> id | nil, reason   (the server's admin port, see admin.h)
int LuaAdminStart(const Lua& L) {
    try {
        Args a{L};
        bool ok = false;
        std::string cmd = a.Str(&ok);
        std::string why;
        int64_t id = ok ? native::AdminStart(cmd, &why) : 0;
        if (!ok) why = "command must be a string";
        if (id > 0) {
            L.set_integer(id);
            return 1;
        }
        L.set_nil();
        L.set_string(why);
        return 2;
    } catch (...) {
        L.set_nil();
        L.set_string("admin error");
        return 2;
    }
}

// takaro_admin_result(id) -> "pending" | "done", answer line | "failed", reason | "unknown"
int LuaAdminResult(const Lua& L) {
    try {
        Args a{L};
        int64_t id = a.Int(0);
        std::string text;
        native::AdminState st = native::AdminResult(id, &text);
        switch (st) {
            case native::AdminState::Pending: L.set_string("pending"); return 1;
            case native::AdminState::Done: L.set_string("done"); L.set_string(text); return 2;
            case native::AdminState::Failed: L.set_string("failed"); L.set_string(text); return 2;
            default: L.set_string("unknown"); return 1;
        }
    } catch (...) {
        L.set_string("unknown");
        return 1;
    }
}

std::mutex g_regMu;
std::set<const void*> g_registered;

// takaro_watch_event(functionAddress, path, offsetA, offsetB, tag[, filterOffset, filterValue]) -> true | nil, reason   (see events_watch.h)
int LuaWatchEvent(const Lua& L) {
    try {
        Args a{L};
        int64_t fn = a.Int(0);
        bool ok = false;
        std::string path = a.Str(&ok);
        int64_t offA = a.Int(-1), offB = a.Int(-1);
        bool tagOk = false;
        std::string tag = a.Str(&tagOk);
        int64_t filterOff = a.Int(-1), filterValue = a.Int(0);
        std::string why;
        if (!ok || !tagOk) why = "path and tag must be strings";
        if (ok && tagOk && native::EventWatchStart((uintptr_t)fn, Wide(path), (int)offA, (int)offB, tag, (int)filterOff,
                                                       (int)filterValue, &why)) {
            L.set_bool(true);
            return 1;
        }
        L.set_nil();
        L.set_string(why);
        return 2;
    } catch (...) {
        L.set_nil();
        L.set_string("watch error");
        return 2;
    }
}

// takaro_watch_contexts(tag, "address,address,...") -> true | nil, reason   (see events_watch.h)
int LuaWatchContexts(const Lua& L) {
    try {
        Args a{L};
        bool okTag = false, okList = false;
        std::string tag = a.Str(&okTag);
        std::string list = a.Str(&okList);
        std::vector<uintptr_t> contexts;
        size_t i = 0;
        while (okList && i < list.size()) {
            size_t j = list.find(',', i);
            if (j == std::string::npos) j = list.size();
            if (j > i) contexts.push_back((uintptr_t)_strtoui64(list.substr(i, j - i).c_str(), nullptr, 10));
            i = j + 1;
        }
        std::string why = (okTag && okList) ? "" : "tag and list must be strings";
        if (okTag && okList && native::EventWatchContexts(tag, contexts, &why)) {
            L.set_bool(true);
            return 1;
        }
        L.set_nil();
        L.set_string(why);
        return 2;
    } catch (...) {
        L.set_nil();
        L.set_string("watch error");
        return 2;
    }
}

// takaro_take_events() -> "tag\tcontext\tparamA\tparamB\n"... (empty when nothing happened), dropped count
int LuaTakeEvents(const Lua& L) {
    try {
        L.set_string(native::EventWatchTake());
        L.set_integer((int64_t)native::EventWatchDropped());
        return 2;
    } catch (...) {
        L.set_string("");
        L.set_integer(0);
        return 2;
    }
}

void RegisterLuaFunctions(Lua& lua) {
    {
        std::lock_guard<std::mutex> g(g_regMu);
        if (!g_registered.insert(&lua).second) return;  // both dispatch paths fire; register once per instance
    }
    struct Fn {
        const char* name;
        Lua::LuaFunction fn;
    };
    static const Fn fns[] = {
        {"takaro_connect", &LuaConnect},   {"takaro_disconnect", &LuaDisconnect},
        {"takaro_send", &LuaSend},         {"takaro_poll", &LuaPoll},
        {"takaro_close", &LuaClose},       {"takaro_identified", &LuaIdentified},
        {"takaro_status", &LuaStatus},     {"takaro_log", &LuaLog},
        {"takaro_now_ms", &LuaNowMs},      {"takaro_mod_dir", &LuaModDir},
        {"takaro_list_dir", &LuaListDir},  {"takaro_now_us", &LuaNowUs},
        {"takaro_process_event", &LuaProcessEvent},
        {"takaro_admin_start", &LuaAdminStart},     {"takaro_admin_result", &LuaAdminResult},
        {"takaro_watch_event", &LuaWatchEvent},     {"takaro_take_events", &LuaTakeEvents},
        {"takaro_watch_contexts", &LuaWatchContexts},
    };
    for (const Fn& f : fns) lua.register_function(f.name, f.fn);
    PluginLog("native: registered %zu Lua functions (TakaroBellwright native %s)", sizeof fns / sizeof fns[0],
              TAKARO_PLUGIN_VERSION);
}

void OnLuaStartSelf(RC::CppUserModBase*, Lua& lua, Lua&, Lua&, Lua*) { RegisterLuaFunctions(lua); }

class TakaroBellwrightMod final : public RC::CppUserModBase {
public:
    TakaroBellwrightMod() {
        ModName = L"TakaroBellwright";
        ModVersion = TAKARO_PLUGIN_VERSION_W;
        ModDescription = L"Takaro connector transport (WinHTTP WebSocket) for the TakaroBellwright Lua mod";
        ModAuthors = L"Takaro";
        LogSetFile(ModDir() + "\\takaro.log");
        PluginLog("native: TakaroBellwright native %s loaded", TAKARO_PLUGIN_VERSION);
        register_on_lua_start(&OnLuaStartSelf);
    }
    ~TakaroBellwrightMod() override {
        native::Bridge::Get().Disconnect();
        PluginLog("native: TakaroBellwright native unloaded");
    }

    auto on_update() -> void override {}
    auto on_unreal_init() -> void override {}
    auto on_ui_init() -> void override {}
    auto on_program_start() -> void override {}
    auto on_lua_start(RC::StringViewType, Lua&, Lua&, Lua&, std::vector<Lua*>&) -> void override {}
    auto on_lua_start(Lua&, Lua&, Lua&, std::vector<Lua*>&) -> void override {}
    auto on_lua_stop(RC::StringViewType, Lua&, Lua&, Lua&, std::vector<Lua*>&) -> void override {}
    auto on_lua_stop(Lua&, Lua&, Lua&, std::vector<Lua*>&) -> void override {}
    auto on_dll_load(RC::StringViewType) -> void override {}
    auto render_tab() -> void override {}
    auto on_lua_start(RC::StringViewType, Lua&, Lua&, Lua&, Lua*) -> void override {}
    // Legacy virtual path for the Lua mod of the same name; the dispatcher path above normally wins.
    auto on_lua_start(Lua& lua, Lua&, Lua&, Lua*) -> void override { RegisterLuaFunctions(lua); }
    auto on_lua_stop(RC::StringViewType, Lua&, Lua&, Lua&, Lua*) -> void override {}
    auto on_lua_stop(Lua& lua, Lua&, Lua&, Lua*) -> void override {
        // The Lua mod is stopping (hot reload or shutdown): forget its instance and drop the socket off-thread,
        // so the restarted Lua side opens a fresh connection and identifies again.
        {
            std::lock_guard<std::mutex> g(g_regMu);
            g_registered.erase(&lua);
        }
        native::Bridge::Get().DisconnectAsync();
    }
    auto on_cpp_mods_loaded() -> void override {}
};

}  // namespace

extern "C" __declspec(dllexport) RC::CppUserModBase* start_mod() { return new TakaroBellwrightMod(); }

extern "C" __declspec(dllexport) void uninstall_mod(RC::CppUserModBase* mod) { delete mod; }
