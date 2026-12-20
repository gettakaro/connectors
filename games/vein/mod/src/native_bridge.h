#pragma once

#include <functional>
#include <string>

namespace NativeBridge {
// Direct native Takaro connection is the default. TAKARO_NATIVE_GATE=1 retains
// the isolated experimental gate for transport regression tests only.
// ActionHandler is a test override and runs on the action worker, never the
// socket or game thread. It receives normalized owned JSON arguments.
using ActionHandler = std::function<std::string(const std::string&, const std::string&)>;
void SetActionHandler(ActionHandler handler);
bool Start();
void Stop();
// The server is stopping: reports every player still online as disconnected and waits until Takaro
// confirmed it, at most `timeoutMs`. Without a Takaro connection it returns once the events are
// stored, and the next start delivers them. Call from any thread but the bridge's own.
bool DisconnectPlayersForExit(unsigned timeoutMs);
std::string HealthJson();
#ifdef TAKARO_BRIDGE_TEST
void TestPauseCompletions(bool pause);
void TestNoteLocationWindow(const std::string& id);
std::string TestGateAction(const std::string& action, const std::string& args);
#endif
} // namespace NativeBridge
