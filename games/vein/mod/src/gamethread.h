// Game-thread pump.
//
// The engine object's Tick is hooked through its class vtable (exported as _ZTV14UJgxGameEngine /
// _ZTV11UGameEngine). The detour calls the original first, then drains at most kJobsPerTick queued
// jobs. UObject work runs there; native action and diagnostic workers enqueue owned jobs.
// Networking, JSON, filesystem work and regex matching stay on background workers.
#pragma once
#include "common.h"

#include <functional>

namespace GameThread {

static const size_t kJobsPerTick = 16;

// Installs the Tick hook through exported vtables. Safe to call before the engine exists. When the
// binary exports no vtables, the live GEngine object is the only route: RetryInstall binds it once
// the engine exists (call it from a background loop until it returns true).
void Init();
bool RetryInstall();
bool Installed();

// Runs `fn` on the game thread and waits. Returns false on timeout or when the pump is unavailable;
// on timeout the job is cancelled if it has not started, otherwise it is left to finish.
bool Run(std::function<void()> fn, uint32_t timeoutMs = 5000);
// Convenience for handlers that produce a JSON string.
bool RunJson(std::function<std::string()> fn, std::string& out, uint32_t timeoutMs = 5000);

bool Alive();          // a tick was seen in the last 5 s
uint64_t TickCount();

// Runs once on the game thread when the engine starts to exit, before the world and its
// connections are torn down. Every stop passes there: SIGTERM, /saveandexit, a console quit. The
// engine waits for the handler, so it must be bounded. Set it before Init().
void SetExitHandler(std::function<void()> fn);
// No tick comes after this point: waiting Run calls return false and later ones fail at once.
bool Exiting();
std::string StatsJson();

#ifdef TAKARO_GAMETHREAD_TEST
// Test harness runs the same production queue without a VEIN engine binary.
void TestEnable();
void TestPumpOnce();
size_t TestQueued();
void TestEngineExit();
#endif

}  // namespace GameThread
