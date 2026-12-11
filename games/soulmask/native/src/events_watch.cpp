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

std::atomic<bool> g_active{false};
std::atomic<uint64_t> g_name{0};
std::atomic<int> g_offA{0}, g_offB{8};
std::atomic<uint64_t> g_dropped{0};
std::once_flag g_registerOnce;
std::mutex g_mu;
std::vector<std::string> g_lines;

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

void Record(RC::Unreal::UObject* context, void* parms) {
    uint64_t a = 0, b = 0;
    if (parms) {
        ReadU64(static_cast<char*>(parms) + g_offA.load(std::memory_order_relaxed), &a);
        ReadU64(static_cast<char*>(parms) + g_offB.load(std::memory_order_relaxed), &b);
    }
    std::string line = PathOf(reinterpret_cast<uint64_t>(context));
    line += '\t';
    line += PathOf(a);
    line += '\t';
    line += PathOf(b);
    std::lock_guard<std::mutex> g(g_mu);
    if (g_lines.size() >= EVENT_WATCH_MAX) {
        g_dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_lines.push_back(std::move(line));
}

void OnProcessEvent(RC::Unreal::UObject* context, RC::Unreal::UFunction* fn, void* parms) {
    if (!g_active.load(std::memory_order_relaxed) || fn == nullptr) return;
    uint64_t name = 0;
    if (!ReadU64(reinterpret_cast<char*>(fn) + NAME_OFFSET, &name) || name != g_name.load(std::memory_order_relaxed)) {
        return;
    }
    Record(context, parms);
}

}  // namespace

bool EventWatchStart(uintptr_t fn, const std::wstring& path, int offA, int offB, std::string* why) {
    if (fn == 0) {
        *why = "no function address";
        return false;
    }
    if (offA < 0 || offB < 0 || offA > 4096 || offB > 4096) {
        *why = "parameter offsets out of range";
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
    g_offA.store(offA);
    g_offB.store(offB);
    g_name.store(name);
    std::call_once(g_registerOnce, [] { RC::Unreal::Hook::RegisterProcessEventPreCallback(&OnProcessEvent); });
    g_active.store(true);
    PluginLog("native: watching ProcessEvent for %s (parameters at %d and %d)", Utf8(path).c_str(), offA, offB);
    return true;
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
