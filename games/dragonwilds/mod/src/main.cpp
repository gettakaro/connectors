// Entry point: a library constructor kicks off one init thread and returns immediately, so the
// server's own startup is never blocked or delayed by us.
#include "actions.h"
#include "common.h"
#include "config_file.h"
#include "events.h"
#include "gamethread.h"
#include "hooks.h"
#include "http.h"
#include "native_bridge.h"
#include "reflect.h"
#include "state.h"
#include "sym.h"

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

// TAKARO_PLUGIN_IDLE=1: the library is mapped and logs one line,
// and that is all - no symbol scan, no hook, no game-thread job, no socket. It is the "plugin
// loaded but idle" arm of a game-thread A/B measurement (docs/gamethread-policy.md).
bool PluginIdle() {
    std::string v = ConfigValue("TAKARO_PLUGIN_IDLE", "");
    return v == "1" || v == "true";
}

uint64_t MonotonicMs() {
    return (uint64_t)std::chrono::duration_cast<std::chrono::milliseconds>(
               std::chrono::steady_clock::now().time_since_epoch()).count();
}

bool RunBootValidation() {
    if (GameThread::Run([] { Reflect::Validate(); }, 20000)) return true;
    PluginState::Get().SetCapability("reflection", "degraded", "boot validation job timed out");
    return false;
}

void* InitThread(void*) {
    // Create takaro.cfg, or give it an identity, before anything reads it; then populate the
    // immutable configuration before hooks can run on the game thread.
    const std::string configPath = ConfigFile::DefaultPath();
    (void)ConfigFile::EnsureIdentity(configPath, ConfigFile::ReadText(configPath), ConfigFile::NewIdentity);
    (void)ConfigFile::Current();
    (void)DebugEnabled();
    if (PluginIdle()) {
        PluginLog("takaro dragonwilds plugin %s loaded IDLE (TAKARO_PLUGIN_IDLE=1): no hooks, no game-thread "
                  "work, no Takaro connection", TAKARO_PLUGIN_VERSION);
        FlushPluginLogs();
        return nullptr;
    }
    PluginState::Get().SetCapability("gameThread", "degraded", "starting");
    PluginLog("takaro dragonwilds plugin %s starting (pid %d, bootId %s)", TAKARO_PLUGIN_VERSION, getpid(),
              BootId().c_str());
    PluginLog("maps: %s", MemMapsSelfSoLine().c_str());

    try {
        Sym::Init();
    } catch (...) {
        PluginLog("sym: init threw; continuing with whatever resolved");
    }
    try {
        Reflect::Init();
    } catch (...) {
        PluginLog("reflect: init threw");
    }
    try {
        GameThread::Init();
    } catch (...) {
        PluginLog("gamethread: init threw");
    }

    Events::Init();
    Actions::Init();
    Http::Start();  // optional authenticated loopback diagnostics only
    // Register before the bounded readiness wait as well as after C++ global construction: an
    // early process exit must join this thread before the plugin's process-lifetime state is
    // destroyed.
    std::atexit(ShutdownPlugin);

    // Takaro may request a player immediately after identify. Do not open its socket until the
    // game-thread pump has produced a player snapshot. Empty [] is valid on a new server; a 503
    // means the pump has not served it.
    const auto readyBy = std::chrono::steady_clock::now() + std::chrono::minutes(5);
    while (!g_stop && GameThread::TickCount() == 0 && std::chrono::steady_clock::now() < readyBy) {
        FlushPluginLogs();
        Sleep(500);
    }
    if (GameThread::TickCount() == 0) {
        PluginState::Get().SetCapability("reflection", "degraded", "no engine tick observed yet; boot validation pending");
        PluginLog("gamethread: no tick after 5 minutes - boot validation retried once the engine ticks");
    } else {
        RunBootValidation();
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
        if (snapshotReady)
            PluginLog("native: first player snapshot ready after %u attempt(s); Takaro transport may start", attempts);
        else if (!g_stop)
            PluginLog("native: player snapshot unavailable after %u attempt(s); starting degraded", attempts);
    }
    {
        std::lock_guard<std::mutex> lifecycle(g_lifecycle);
        if (!g_stop) NativeBridge::Start();
    }

    uint64_t lastValidationTry = 0;
    while (!g_stop) {
        Sleep(2000);
        try {
            // A slow host can boot the engine past the 5-minute wait above, or time the validation
            // job out. Events and actions stay off until the layout is validated, so keep trying.
            const uint64_t now = MonotonicMs();
            if (!Reflect::Validated() && GameThread::Alive() && now - lastValidationTry >= 30000) {
                lastValidationTry = now;
                if (RunBootValidation()) PluginLog("reflect: boot validation completed late");
            }
            Events::Housekeep();
            Actions::Housekeep();
            FlushPluginLogs();
        } catch (...) {
        }
    }
    return nullptr;
}

}  // namespace

// build.sh links main.o last, so this runs after every other file's static initializers and the
// init thread never sees an unconstructed global (tests/check-init-order.sh enforces it).
__attribute__((constructor)) static void TakaroPluginInit() {
    // Only attach to the dedicated server binary; steamcmd and helper processes must be untouched.
    const std::string& exe = ExePath();
    if (exe.find("RSDragonwildsServer") == std::string::npos) return;
    // Fallback for a process that exits before InitThread reaches its late registration.
    // ShutdownPlugin is idempotent across both registrations.
    std::atexit(ShutdownPlugin);
    g_initStarted = pthread_create(&g_initThread, nullptr, InitThread, nullptr) == 0;
}

__attribute__((destructor)) static void TakaroPluginShutdown() {
    ShutdownPlugin();
}
