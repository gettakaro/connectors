#include "console.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <algorithm>
#include <chrono>
#include <cwctype>
#include <map>
#include <mutex>
#include <thread>

#include "log.h"

#pragma comment(lib, "ws2_32.lib")

namespace native {
namespace {

// The console sends its answer in one or a few writes; it is complete once the connection has been quiet for
// QUIET_MS after the first byte. A command that prints nothing ends at TOTAL_MS.
constexpr int CONNECT_MS = 3000;
constexpr int QUIET_MS = 600;
constexpr int TOTAL_MS = 15000;
constexpr size_t MAX_OUTPUT = 64 * 1024;

struct Job {
    ConsoleState state = ConsoleState::Pending;
    std::string text;
};

std::mutex g_mu;
std::map<int64_t, Job> g_jobs;
int64_t g_next = 1;

void Finish(int64_t id, ConsoleState state, std::string text) {
    std::lock_guard<std::mutex> g(g_mu);
    auto it = g_jobs.find(id);
    if (it == g_jobs.end()) return;
    it->second.state = state;
    it->second.text = std::move(text);
}

std::string Trim(std::string s) {
    size_t a = s.find_first_not_of(" \r\n\t");
    if (a == std::string::npos) return std::string();
    size_t b = s.find_last_not_of(" \r\n\t");
    return s.substr(a, b - a + 1);
}

void Run(int64_t id, int port, std::string command) {
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        Finish(id, ConsoleState::Failed, "the server console could not be reached (WSAStartup failed)");
        return;
    }
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    std::string error;
    std::string out;
    if (s == INVALID_SOCKET) {
        error = "the server console could not be reached (no socket)";
    } else {
        sockaddr_in a{};
        a.sin_family = AF_INET;
        a.sin_port = htons((u_short)port);
        a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        u_long nb = 1;
        ioctlsocket(s, FIONBIO, &nb);
        connect(s, (sockaddr*)&a, sizeof a);
        fd_set w, e;
        FD_ZERO(&w);
        FD_ZERO(&e);
        FD_SET(s, &w);
        FD_SET(s, &e);
        timeval tv{CONNECT_MS / 1000, (CONNECT_MS % 1000) * 1000};
        int r = select(0, nullptr, &w, &e, &tv);
        if (r <= 0 || FD_ISSET(s, &e)) {
            error = "the server console on 127.0.0.1:" + std::to_string(port) + " did not accept a connection";
        } else {
            nb = 0;
            ioctlsocket(s, FIONBIO, &nb);
            std::string line = command + "\r\n";
            if (send(s, line.data(), (int)line.size(), 0) != (int)line.size()) {
                error = "the command could not be sent to the server console";
            } else {
                {
                    std::lock_guard<std::mutex> g(g_mu);
                    auto it = g_jobs.find(id);
                    if (it != g_jobs.end()) it->second.state = ConsoleState::Sent;
                }
                auto start = std::chrono::steady_clock::now();
                bool any = false;
                for (;;) {
                    auto elapsed = (int)std::chrono::duration_cast<std::chrono::milliseconds>(
                                       std::chrono::steady_clock::now() - start)
                                       .count();
                    int left = TOTAL_MS - elapsed;
                    if (left <= 0) break;
                    int wait = any ? std::min(QUIET_MS, left) : left;
                    fd_set rd;
                    FD_ZERO(&rd);
                    FD_SET(s, &rd);
                    timeval t{wait / 1000, (wait % 1000) * 1000};
                    if (select(0, &rd, nullptr, nullptr, &t) <= 0) break;  // quiet (or error): the answer is complete
                    char buf[4096];
                    int n = recv(s, buf, sizeof buf, 0);
                    if (n <= 0) break;
                    any = true;
                    if (out.size() < MAX_OUTPUT) out.append(buf, (size_t)std::min<int>(n, (int)(MAX_OUTPUT - out.size())));
                }
            }
        }
        closesocket(s);
    }
    WSACleanup();
    if (!error.empty()) {
        PluginLog("console: %s", error.c_str());
        Finish(id, ConsoleState::Failed, error);
    } else {
        Finish(id, ConsoleState::Done, Trim(out));
    }
}

}  // namespace

int EchoConsolePort() {
    static const int port = ParseEchoPort(GetCommandLineW());
    return port;
}

int64_t ConsoleStart(const std::string& command, std::string* why) {
    int port = EchoConsolePort();
    if (port == 0) {
        if (why) *why = "the server was started without -EchoPort, so its console is not available";
        return 0;
    }
    if (command.empty() || command.find_first_of("\r\n") != std::string::npos) {
        if (why) *why = "a console command is one non-empty line";
        return 0;
    }
    int64_t id;
    {
        std::lock_guard<std::mutex> g(g_mu);
        id = g_next++;
        g_jobs[id] = Job{};
    }
    try {
        std::thread(Run, id, port, command).detach();
    } catch (...) {
        std::lock_guard<std::mutex> g(g_mu);
        g_jobs.erase(id);
        if (why) *why = "could not start the console worker";
        return 0;
    }
    return id;
}

ConsoleState ConsoleResult(int64_t id, std::string* text) {
    std::lock_guard<std::mutex> g(g_mu);
    auto it = g_jobs.find(id);
    if (it == g_jobs.end()) return ConsoleState::Unknown;
    if (it->second.state == ConsoleState::Pending || it->second.state == ConsoleState::Sent) return it->second.state;
    ConsoleState s = it->second.state;
    if (text) *text = std::move(it->second.text);
    g_jobs.erase(it);
    return s;
}

}  // namespace native
