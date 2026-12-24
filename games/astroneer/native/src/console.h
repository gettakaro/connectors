// One-shot queries to the Astroneer server's own remote console (the TCP port AstroServerSettings.ConsolePort),
// run on a worker thread so the game thread never waits on a socket. The dedicated server keeps its player
// registry (PlayerGuid, name, category, in game) out of reflection on current builds; its console command
// DSListPlayers is the server's own answer, so the connector asks it there.
//
// One query at a time: Start refuses while one runs. Take hands the result over once and forgets it.
// The password is held only for the query and never logged.
#pragma once
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>

namespace native {

struct ConsoleResult {
    bool done = false;
    bool ok = false;
    std::string text;  // the console's first JSON line on success, the reason on failure
};

class ConsoleClient {
public:
    static ConsoleClient& Get();
    // host "" = the address the server's sockets are bound to: the -multihome=<ip> launch argument when present,
    // else 127.0.0.1. Returns the query id, or 0 when a query is still running.
    uint64_t Start(const std::string& host, int port, const std::string& password, const std::string& command,
                   int timeoutMs);
    // false while the query runs (or for an unknown id); true once, with the result.
    bool Take(uint64_t id, ConsoleResult& out);
    void Shutdown();  // joins the worker; later Starts are refused

    // The host a "" host resolves to (exposed for the smoke tool and logs).
    static std::string DefaultHost();
    // Blocking query, used by the worker and the smoke tool.
    static ConsoleResult Query(const std::string& host, int port, const std::string& password,
                               const std::string& command, int timeoutMs);

private:
    std::mutex mu_;
    std::thread worker_;
    bool running_ = false, stopped_ = false;
    uint64_t seq_ = 0, currentId_ = 0;
    ConsoleResult result_;
};

}  // namespace native
