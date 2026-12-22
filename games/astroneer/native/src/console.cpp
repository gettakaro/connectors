#ifndef NOMINMAX
#define NOMINMAX
#endif
#include "console.h"

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <algorithm>
#include <cwctype>

namespace native {

namespace {

bool WsaReady() {
    static bool ok = [] {
        WSADATA w;
        return WSAStartup(MAKEWORD(2, 2), &w) == 0;
    }();
    return ok;
}

ConsoleResult Fail(const std::string& why) {
    ConsoleResult r;
    r.done = true;
    r.ok = false;
    r.text = why;
    return r;
}

bool SendAll(SOCKET s, const std::string& data) {
    size_t sent = 0;
    while (sent < data.size()) {
        int n = send(s, data.data() + sent, (int)(data.size() - sent), 0);
        if (n == SOCKET_ERROR || n == 0) return false;
        sent += (size_t)n;
    }
    return true;
}

// The first complete line that starts with '{' (the console answers each command with one JSON line).
bool JsonLine(const std::string& buf, std::string& out) {
    size_t pos = 0;
    while (pos < buf.size()) {
        size_t nl = buf.find('\n', pos);
        if (nl == std::string::npos) return false;
        std::string line = buf.substr(pos, nl - pos);
        while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) line.pop_back();
        size_t first = line.find_first_not_of(" \t");
        if (first != std::string::npos && line[first] == '{') {
            out = line.substr(first);
            return true;
        }
        pos = nl + 1;
    }
    return false;
}

}  // namespace

ConsoleClient& ConsoleClient::Get() {
    static ConsoleClient c;
    return c;
}

std::string ConsoleClient::DefaultHost() {
    std::wstring cmd = GetCommandLineW();
    std::wstring lower = cmd;
    std::transform(lower.begin(), lower.end(), lower.begin(), [](wchar_t c) { return (wchar_t)std::towlower(c); });
    const std::wstring key = L"-multihome=";
    size_t p = lower.find(key);
    if (p == std::wstring::npos) return "127.0.0.1";
    p += key.size();
    std::string host;
    while (p < cmd.size() && cmd[p] != L' ' && cmd[p] != L'"' && cmd[p] != L'\t') {
        wchar_t c = cmd[p++];
        if (c > 127) return "127.0.0.1";
        host += (char)c;
    }
    return host.empty() ? "127.0.0.1" : host;
}

ConsoleResult ConsoleClient::Query(const std::string& hostIn, int port, const std::string& password,
                                   const std::string& command, int timeoutMs) {
    if (!WsaReady()) return Fail("winsock unavailable");
    if (port <= 0 || port > 65535) return Fail("no console port");
    std::string host = hostIn.empty() ? DefaultHost() : hostIn;
    addrinfo hints{}, *ai = nullptr;
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_flags = AI_NUMERICHOST;
    if (getaddrinfo(host.c_str(), std::to_string(port).c_str(), &hints, &ai) != 0 || !ai)
        return Fail("bad console address");
    SOCKET s = socket(ai->ai_family, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) {
        freeaddrinfo(ai);
        return Fail("socket failed");
    }
    const ULONGLONG deadline = GetTickCount64() + (ULONGLONG)std::max(timeoutMs, 200);
    auto left = [&]() -> long { ULONGLONG now = GetTickCount64(); return now >= deadline ? 0 : (long)(deadline - now); };

    u_long nb = 1;
    ioctlsocket(s, FIONBIO, &nb);
    int rc = connect(s, ai->ai_addr, (int)ai->ai_addrlen);
    freeaddrinfo(ai);
    if (rc == SOCKET_ERROR && WSAGetLastError() != WSAEWOULDBLOCK) {
        closesocket(s);
        return Fail("console refused the connection");
    }
    fd_set wf, ef;
    FD_ZERO(&wf);
    FD_ZERO(&ef);
    FD_SET(s, &wf);
    FD_SET(s, &ef);
    timeval tv{left() / 1000, (left() % 1000) * 1000};
    if (select(0, nullptr, &wf, &ef, &tv) <= 0 || FD_ISSET(s, &ef)) {
        closesocket(s);
        return Fail("console did not accept the connection");
    }
    nb = 0;
    ioctlsocket(s, FIONBIO, &nb);
    DWORD rcvTimeout = 200;
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&rcvTimeout, sizeof rcvTimeout);

    // The console takes the password as its first line, then one command per line.
    if (!SendAll(s, password + "\n")) {
        closesocket(s);
        return Fail("console send failed");
    }
    Sleep(150);
    if (!SendAll(s, command + "\n")) {
        closesocket(s);
        return Fail("console send failed");
    }
    std::string buf, line;
    char chunk[8192];
    while (left() > 0 && buf.size() < (4u << 20)) {
        int n = recv(s, chunk, sizeof chunk, 0);
        if (n > 0) {
            buf.append(chunk, (size_t)n);
            if (JsonLine(buf, line)) break;
        } else if (n == 0) {
            break;  // closed: a wrong password ends the connection
        } else if (WSAGetLastError() != WSAETIMEDOUT) {
            break;
        }
    }
    closesocket(s);
    if (line.empty() && !JsonLine(buf + "\n", line)) return Fail(buf.empty() ? "console sent no answer" : "console answer is not JSON");
    ConsoleResult r;
    r.done = true;
    r.ok = true;
    r.text = line;
    return r;
}

uint64_t ConsoleClient::Start(const std::string& host, int port, const std::string& password,
                              const std::string& command, int timeoutMs) {
    std::lock_guard<std::mutex> g(mu_);
    if (stopped_ || running_) return 0;
    if (worker_.joinable()) worker_.join();  // the previous query has finished (running_ is false)
    uint64_t id = ++seq_;
    currentId_ = id;
    result_ = ConsoleResult{};
    running_ = true;
    worker_ = std::thread([this, id, host, port, password, command, timeoutMs] {
        ConsoleResult r = Query(host, port, password, command, timeoutMs);
        std::lock_guard<std::mutex> g2(mu_);
        if (currentId_ == id) result_ = std::move(r);
        running_ = false;
    });
    return id;
}

bool ConsoleClient::Take(uint64_t id, ConsoleResult& out) {
    std::lock_guard<std::mutex> g(mu_);
    if (id != currentId_ || running_ || !result_.done) return false;
    out = std::move(result_);
    result_ = ConsoleResult{};
    currentId_ = 0;
    return true;
}

void ConsoleClient::Shutdown() {
    std::thread t;
    {
        std::lock_guard<std::mutex> g(mu_);
        stopped_ = true;
        t = std::move(worker_);
    }
    if (t.joinable()) t.join();  // bounded by the query timeout
}

}  // namespace native
