#include "admin.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <chrono>
#include <map>
#include <mutex>
#include <thread>

#include "log.h"

#pragma comment(lib, "ws2_32.lib")

namespace native {
namespace {

constexpr int CONNECT_MS = 3000;
constexpr int LINE_MS = 7000;
constexpr size_t MAX_LINE = 256 * 1024;

struct Job {
    AdminState state = AdminState::Pending;
    std::string text;
};

std::mutex g_mu;
std::map<int64_t, Job> g_jobs;
int64_t g_next = 1;

void Finish(int64_t id, AdminState state, std::string text) {
    std::lock_guard<std::mutex> g(g_mu);
    auto it = g_jobs.find(id);
    if (it == g_jobs.end()) return;
    it->second.state = state;
    it->second.text = std::move(text);
}

std::string Env(const wchar_t* name) {
    wchar_t buf[512];
    DWORD n = GetEnvironmentVariableW(name, buf, 512);
    if (n == 0 || n >= 512) return {};
    int len = WideCharToMultiByte(CP_UTF8, 0, buf, (int)n, nullptr, 0, nullptr, nullptr);
    std::string out(len > 0 ? len : 0, '\0');
    if (len > 0) WideCharToMultiByte(CP_UTF8, 0, buf, (int)n, &out[0], len, nullptr, nullptr);
    return out;
}

bool SendAll(SOCKET s, const std::string& data) {
    size_t sent = 0;
    while (sent < data.size()) {
        int n = send(s, data.data() + sent, (int)(data.size() - sent), 0);
        if (n <= 0) return false;
        sent += (size_t)n;
    }
    return true;
}

// Reads one line (without the newline) into *line; buf keeps what came after it. False on timeout or close.
bool ReadLine(SOCKET s, std::string* buf, std::string* line) {
    auto start = std::chrono::steady_clock::now();
    for (;;) {
        size_t nl = buf->find('\n');
        if (nl != std::string::npos) {
            *line = buf->substr(0, nl);
            if (!line->empty() && line->back() == '\r') line->pop_back();
            buf->erase(0, nl + 1);
            return true;
        }
        if (buf->size() > MAX_LINE) return false;
        int left = LINE_MS - (int)std::chrono::duration_cast<std::chrono::milliseconds>(
                                  std::chrono::steady_clock::now() - start)
                                  .count();
        if (left <= 0) return false;
        fd_set rd;
        FD_ZERO(&rd);
        FD_SET(s, &rd);
        timeval t{left / 1000, (left % 1000) * 1000};
        if (select(0, &rd, nullptr, nullptr, &t) <= 0) return false;
        char tmp[4096];
        int n = recv(s, tmp, sizeof tmp, 0);
        if (n <= 0) return false;
        buf->append(tmp, (size_t)n);
    }
}

void Run(int64_t id, int port, std::string secret, std::string cmd) {
    WSADATA wsa;
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        Finish(id, AdminState::Failed, "the admin port could not be reached (WSAStartup failed)");
        return;
    }
    std::string error, answer;
    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) {
        error = "the admin port could not be reached (no socket)";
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
        std::string buf, hello;
        if (r <= 0 || FD_ISSET(s, &e)) {
            error = "the admin port 127.0.0.1:" + std::to_string(port) + " did not accept a connection";
        } else {
            nb = 0;
            ioctlsocket(s, FIONBIO, &nb);
            if (!SendAll(s, AdminLoginLine(secret)) || !ReadLine(s, &buf, &hello)) {
                error = "the admin port did not answer the login";
            } else if (!AdminHelloOk(hello)) {
                error = "the admin port refused the login (MIST_ADMIN_SECRET)";
            } else if (!SendAll(s, AdminCommandLine(1, cmd))) {
                error = "the command could not be sent to the admin port";
            } else if (!ReadLine(s, &buf, &answer)) {
                error = "the admin port closed or did not answer '" + cmd + "'";
            }
        }
        closesocket(s);
    }
    WSACleanup();
    if (!error.empty()) {
        PluginLog("admin: %s", error.c_str());
        Finish(id, AdminState::Failed, error);
    } else {
        Finish(id, AdminState::Done, answer);
    }
}

}  // namespace

int AdminPort() { return ParsePort(Env(L"MIST_ADMIN_PORT")); }

int64_t AdminStart(const std::string& cmd, std::string* why) {
    int port = AdminPort();
    std::string secret = Env(L"MIST_ADMIN_SECRET");
    if (port == 0 || secret.empty()) {
        if (why) *why = "the server's admin port is off (start it with MIST_ADMIN_PORT and MIST_ADMIN_SECRET set)";
        return 0;
    }
    if (!AdminCommandValid(cmd)) {
        if (why) *why = "not an admin command";
        return 0;
    }
    int64_t id;
    {
        std::lock_guard<std::mutex> g(g_mu);
        id = g_next++;
        g_jobs[id] = Job{};
    }
    try {
        std::thread(Run, id, port, std::move(secret), cmd).detach();
    } catch (...) {
        std::lock_guard<std::mutex> g(g_mu);
        g_jobs.erase(id);
        if (why) *why = "could not start the admin worker";
        return 0;
    }
    return id;
}

AdminState AdminResult(int64_t id, std::string* text) {
    std::lock_guard<std::mutex> g(g_mu);
    auto it = g_jobs.find(id);
    if (it == g_jobs.end()) return AdminState::Unknown;
    if (it->second.state == AdminState::Pending) return AdminState::Pending;
    AdminState s = it->second.state;
    if (text) *text = std::move(it->second.text);
    g_jobs.erase(it);
    return s;
}

}  // namespace native
