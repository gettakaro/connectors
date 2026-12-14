#include "events_watch.h"

#include <windows.h>

#include <atomic>
#include <functional>
#include <mutex>
#include <vector>

#include "log.h"
#include "ue4ss_abi.hpp"

namespace RC::Unreal::Hook {
// UE4SS.dll export (UEPseudo Hooks.hpp): the callback runs before every UObject::ProcessEvent, on the calling thread.
void RegisterProcessEventPreCallback(std::function<void(UObject*, UFunction*, void*)> callback);
}  // namespace RC::Unreal::Hook

namespace native {
namespace {

// A slot is filled before its name is published, and a published name never changes, so the callback reads the
// slot without a lock once it has matched the name.
struct Watch {
    std::atomic<uint64_t> name{0};
    int offA = -1, offB = -1;
    int filterOff = -1, filterValue = 0;
    std::string tag;
    bool filtered = false;              // guarded by g_ctxLock
    std::vector<uintptr_t> contexts;    // guarded by g_ctxLock
};
SRWLOCK g_ctxLock = SRWLOCK_INIT;

bool ContextAllowed(const Watch& w, uintptr_t context) {
    AcquireSRWLockShared(&g_ctxLock);
    bool ok = !w.filtered;
    if (!ok) {
        for (uintptr_t c : w.contexts) {
            if (c == context) {
                ok = true;
                break;
            }
        }
    }
    ReleaseSRWLockShared(&g_ctxLock);
    return ok;
}
Watch g_watch[WATCH_MAX];
std::atomic<size_t> g_count{0};
std::atomic<uint64_t> g_dropped{0};
std::once_flag g_registerOnce;
std::mutex g_mu;  // g_lines, and slot setup
std::vector<std::string> g_lines;

bool ReadU8(const void* p, uint8_t* out) {
    __try {
        *out = *reinterpret_cast<const volatile uint8_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool FilterPasses(const Watch& w, void* parms) {
    if (w.filterOff < 0) return true;
    uint8_t v = 0;
    if (!parms || !ReadU8(static_cast<char*>(parms) + w.filterOff, &v)) return false;
    return v == (uint8_t)w.filterValue;
}

bool ReadU64(const void* p, uint64_t* out) {
    __try {
        *out = *reinterpret_cast<const volatile uint64_t*>(p);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

std::string Utf8(const std::wstring& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string out(n > 0 ? n : 0, '\0');
    if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), &out[0], n, nullptr, nullptr);
    return out;
}

std::string PathOf(uint64_t object) {
    if (object == 0) return {};
    try {
        return Utf8(reinterpret_cast<RC::Unreal::UObject*>(object)->GetPathName(nullptr));
    } catch (...) {
        return {};
    }
}

uint64_t Param(void* parms, int off) {
    uint64_t v = 0;
    if (parms && off >= 0) ReadU64(static_cast<char*>(parms) + off, &v);
    return v;
}

void Record(const Watch& w, RC::Unreal::UObject* context, void* parms) {
    {
        std::lock_guard<std::mutex> g(g_mu);
        if (g_lines.size() >= EVENT_WATCH_MAX) {
            g_dropped.fetch_add(1, std::memory_order_relaxed);
            return;
        }
    }
    std::string line = w.tag;
    line += '\t';
    line += PathOf(reinterpret_cast<uint64_t>(context));
    line += '\t';
    line += PathOf(Param(parms, w.offA));
    line += '\t';
    line += PathOf(Param(parms, w.offB));
    std::lock_guard<std::mutex> g(g_mu);
    g_lines.push_back(std::move(line));
}

void OnProcessEvent(RC::Unreal::UObject* context, RC::Unreal::UFunction* fn, void* parms) {
    size_t n = g_count.load(std::memory_order_acquire);
    if (n == 0 || fn == nullptr) return;
    uint64_t name = 0;
    if (!ReadU64(reinterpret_cast<char*>(fn) + NAME_OFFSET, &name)) return;
    for (size_t i = 0; i < n; i++) {
        if (g_watch[i].name.load(std::memory_order_acquire) == name) {
            if (FilterPasses(g_watch[i], parms) && ContextAllowed(g_watch[i], reinterpret_cast<uintptr_t>(context)))
                Record(g_watch[i], context, parms);
            return;
        }
    }
}

}  // namespace

bool EventWatchStart(uintptr_t fn, const std::wstring& path, int offA, int offB, const std::string& tag,
                     int filterOff, int filterValue, std::string* why) {
    if (fn == 0) {
        *why = "no function address";
        return false;
    }
    if (offA < -1 || offB < -1 || offA > 4096 || offB > 4096 || filterOff < -1 || filterOff > 4096 ||
        filterValue < 0 || filterValue > 255) {
        *why = "parameter offsets out of range";
        return false;
    }
    if (tag.empty() || tag.find_first_of("\t\n") != std::string::npos) {
        *why = "bad tag";
        return false;
    }
    std::wstring got;
    try {
        got = reinterpret_cast<RC::Unreal::UObject*>(fn)->GetPathName(nullptr);
    } catch (...) {
        got.clear();
    }
    if (got != path) {
        *why = "the address is not " + Utf8(path) + " (it is '" + Utf8(got) + "')";
        return false;
    }
    uint64_t name = 0;
    if (!ReadU64(reinterpret_cast<char*>(fn) + NAME_OFFSET, &name) || name == 0) {
        *why = "could not read the function's name";
        return false;
    }
    {
        std::lock_guard<std::mutex> g(g_mu);
        size_t n = g_count.load();
        size_t slot = n;
        for (size_t i = 0; i < n; i++) {
            if (g_watch[i].tag == tag) slot = i;
        }
        if (slot < n) {
            if (g_watch[slot].name.load() != name || g_watch[slot].offA != offA || g_watch[slot].offB != offB ||
                g_watch[slot].filterOff != filterOff || g_watch[slot].filterValue != filterValue) {
                *why = "the watch '" + tag + "' already exists with another function";
                return false;
            }
        } else {
            if (n >= WATCH_MAX) {
                *why = "too many watches";
                return false;
            }
            g_watch[n].offA = offA;
            g_watch[n].offB = offB;
            g_watch[n].filterOff = filterOff;
            g_watch[n].filterValue = filterValue;
            g_watch[n].tag = tag;
            g_watch[n].name.store(name, std::memory_order_release);
            g_count.store(n + 1, std::memory_order_release);
        }
    }
    std::call_once(g_registerOnce, [] { RC::Unreal::Hook::RegisterProcessEventPreCallback(&OnProcessEvent); });
    PluginLog("native: watching ProcessEvent for %s as '%s' (parameters at %d and %d, filter byte %d = %d)",
              Utf8(path).c_str(), tag.c_str(), offA, offB, filterOff, filterValue);
    return true;
}

bool EventWatchContexts(const std::string& tag, const std::vector<uintptr_t>& contexts, std::string* why) {
    if (contexts.size() > CONTEXT_MAX) {
        *why = "too many contexts";
        return false;
    }
    std::lock_guard<std::mutex> g(g_mu);
    size_t n = g_count.load();
    for (size_t i = 0; i < n; i++) {
        if (g_watch[i].tag != tag) continue;
        AcquireSRWLockExclusive(&g_ctxLock);
        g_watch[i].filtered = true;
        g_watch[i].contexts = contexts;
        ReleaseSRWLockExclusive(&g_ctxLock);
        return true;
    }
    *why = "no watch '" + tag + "'";
    return false;
}

std::string EventWatchTake() {
    std::vector<std::string> lines;
    {
        std::lock_guard<std::mutex> g(g_mu);
        if (g_lines.empty()) return {};
        lines.swap(g_lines);
    }
    std::string out;
    for (const std::string& l : lines) {
        out += l;
        out += '\n';
    }
    return out;
}

uint64_t EventWatchDropped() { return g_dropped.load(); }

}  // namespace native
