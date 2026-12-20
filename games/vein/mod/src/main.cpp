// Entry point: a library constructor kicks off one init thread and returns immediately, so the
// server's own startup is never blocked or delayed by us.
#include "actions.h"
#include "admin.h"
#include "common.h"
#include "events.h"
#include "gamethread.h"
#include "hooks.h"
#include "http.h"
#include "reflect.h"
#include "state.h"
#include "resolve.h"
#include "native_bridge.h"
#include "config_file.h"
#include "instance_guard.h"

#include <dlfcn.h>
#include <unistd.h>

#include <atomic>
#include <chrono>
#include <cstdlib>
#include <mutex>

namespace {

std::atomic<bool> g_stop{false};
std::atomic<bool> g_shutdownStarted{false};
std::mutex g_lifecycle;
pthread_t g_initThread{};
bool g_initStarted = false;
bool g_secondCopy = false;  // another connector copy owns this process; this one stays idle

void ShutdownPlugin() {
    if (g_shutdownStarted.exchange(true)) return;
    g_stop = true;
    if (g_initStarted && !pthread_equal(pthread_self(), g_initThread)) pthread_join(g_initThread, nullptr);
    { std::lock_guard<std::mutex> lifecycle(g_lifecycle); NativeBridge::Stop(); }
    FlushPluginLogs();
    Hooks::RestoreAll();
}

void Sleep(unsigned ms) {
    struct timespec ts{(time_t)(ms / 1000), (long)(ms % 1000) * 1000000L};
    nanosleep(&ts, nullptr);
}

void* InitThread(void*) {
    // Populate immutable configuration before hooks can run on the game thread.
    (void)DebugEnabled();
    PluginState::Get().SetCapability("gameThread", "degraded", "starting");
    PluginLog("takaro vein plugin %s starting (pid %d, bootId %s)", TAKARO_PLUGIN_VERSION, getpid(),
              BootId().c_str());
    PluginLog("maps: %s", MemMapsSelfSoLine().c_str());
    const ConfigFile::Loaded& cfg = ConfigFile::Current();
    if (!cfg.note.empty()) ConsoleLine("%s", cfg.note.c_str());
    if (cfg.found) {
        ConsoleLine("VEIN connector %s loaded; settings from %s", TAKARO_PLUGIN_VERSION, cfg.path.c_str());
        for (const auto& kv : cfg.values) {
            const char* env = getenv(kv.first.c_str());
            if (env && *env) PluginLog("config: %s from the environment overrides %s", kv.first.c_str(), cfg.path.c_str());
        }
        for (const auto& w : cfg.warnings)
            ConsoleLine("WARNING: %s %s", cfg.path.c_str(), w.c_str());
    } else {
        ConsoleLine("VEIN connector %s loaded (settings from the environment only)", TAKARO_PLUGIN_VERSION);
    }

    try {
        Resolve::Init();
    } catch (...) {
        PluginLog("sym: init threw; continuing with whatever resolved");
    }
    try {
        Reflect::Init();
    } catch (...) {
        PluginLog("reflect: init threw");
    }
    GameThread::SetExitHandler([] {
        Actions::NoteEngineExit();
        if (!NativeBridge::DisconnectPlayersForExit(2000))
            PluginLog("shutdown: Takaro did not confirm the last events in time; the next start resends what is stored");
    });
    try {
        GameThread::Init();
    } catch (...) {
        PluginLog("gamethread: init threw");
    }

    Events::Init();
    Actions::Init();
    Admin::Init();  // lane L3b: TAKARO_ADMIN_STEAMIDS
    Http::Start(); // optional authenticated loopback diagnostics only
    // Register before the bounded readiness wait as well as after C++ global
    // construction: an early process exit must join this thread before the
    // plugin's process-lifetime state is destroyed.
    std::atexit(ShutdownPlugin);

    // Takaro may request a player immediately after identify. Do not open its
    // socket until the game-thread pump has produced a player snapshot. Empty
    // [] is valid on a new server; a 503 means the pump has not served it.
    const auto readyBy = std::chrono::steady_clock::now() + std::chrono::minutes(5);
    while (!g_stop && GameThread::TickCount() == 0 && std::chrono::steady_clock::now() < readyBy) {
        GameThread::RetryInstall();
        FlushPluginLogs();
        Sleep(500);
    }
    // A slow boot (a busy host) can tick for the first time well after this wait. Validation is then
    // run on the first tick from the housekeeping loop below; without it no game hook ever binds.
    bool validationDeferred = false;
    if (GameThread::TickCount() == 0) {
        validationDeferred = true;
        PluginState::Get().SetCapability("reflection", "degraded", "no engine tick yet; boot validation waits for it");
        PluginLog("gamethread: no tick after 5 minutes - reflection validation deferred to the first tick");
    } else {
        if (!GameThread::Run([] { Reflect::Validate(); }, 20000))
            PluginState::Get().SetCapability("reflection", "degraded", "boot validation job timed out");
        unsigned attempts = 0;
        bool snapshotReady = false;
        while (!g_stop && GameThread::Alive() && std::chrono::steady_clock::now() < readyBy) {
            ++attempts;
            if (Actions::Players().status == 200 && GameThread::Alive()) {
                snapshotReady = true;
                break;
            }
            FlushPluginLogs();
            Sleep(500);
        }
        if (snapshotReady) {
            PluginLog("native: first player snapshot ready after %u attempt(s); Takaro transport may start", attempts);
        } else if (!g_stop) {
            PluginLog("native: player snapshot unavailable after %u attempt(s); starting degraded", attempts);
        }
    }
    {
        std::lock_guard<std::mutex> lifecycle(g_lifecycle);
        if (!g_stop) NativeBridge::Start();
    }

    while (!g_stop) {
        Sleep(2000);
        GameThread::RetryInstall();
        if (validationDeferred && GameThread::TickCount() > 0) {
            validationDeferred = false;
            PluginLog("gamethread: first tick arrived; running the deferred reflection validation");
            if (!GameThread::Run([] { Reflect::Validate(); }, 20000))
                PluginState::Get().SetCapability("reflection", "degraded", "boot validation job timed out");
        }
        try {
            Events::Housekeep();
            Actions::Housekeep();
            Admin::Housekeep();
            FlushPluginLogs();
        } catch (...) {
        }
    }
    return nullptr;
}

}  // namespace

// Marks this file as a connector copy that takes the process lock (see InstanceGuard::IsGuardedCopy).
extern "C" __attribute__((visibility("default"), used)) const char takaro_vein_instance[] =
    "libtakaro-vein " TAKARO_PLUGIN_VERSION;

__attribute__((constructor)) static void TakaroPluginInit() {
    // Only attach to the dedicated server binary; steamcmd and helper processes must be untouched.
    const std::string& exe = ExePath();
    if (exe.find("VeinServer") == std::string::npos) return;
    Dl_info self{};
    std::string selfPath = dladdr(reinterpret_cast<void*>(&TakaroPluginInit), &self) && self.dli_fname
                               ? self.dli_fname : "";
    std::string maps, why;
    ReadFile("/proc/self/maps", maps);
    if (!InstanceGuard::ClaimProcess(&why)) {
        if (why.empty()) why = "another copy of the connector already runs in this process";
    } else {
        why.clear();  // claimed, or no lock available (fails open)
        // Copies preloaded together are all mapped before any constructor runs, so a mapped copy only
        // blocks this one when it is an older release that never takes the lock.
        for (const auto& other : InstanceGuard::OtherCopies(maps, selfPath))
            if (!InstanceGuard::IsGuardedCopy(other)) why = "an older connector (" + other + ") is already loaded";
    }
    if (!why.empty()) {
        g_secondCopy = true;
        // Plain write(): this runs before other files' static initialisers, so no PluginLog here.
        std::string line = "[Takaro] connector not started twice: " + why + " (" + selfPath +
                           " stays idle). Use either LD_PRELOAD or the libSDL3.so.0 panel loader, not both.\n";
        ssize_t ignored = write(STDOUT_FILENO, line.data(), line.size());
        (void)ignored;
        return;
    }
    // Panel installs load this library with dlopen after the game has started threads, so settings
    // are read through ConfigFile::Get, never copied into the environment. This also creates
    // takaro.cfg (with a new server identity) on the first start.
    (void)ConfigFile::Current();
    // Fallback for a process that exits before InitThread reaches its late
    // registration. ShutdownPlugin is idempotent across both registrations.
    std::atexit(ShutdownPlugin);
    g_initStarted = pthread_create(&g_initThread, nullptr, InitThread, nullptr) == 0;
}

__attribute__((destructor)) static void TakaroPluginShutdown() {
    if (g_secondCopy) return;
    ShutdownPlugin();
}
