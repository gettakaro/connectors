#include "http.h"

#ifndef _WIN32
// Host builds (tests) only use the URL and base64 helpers.
#else
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <winhttp.h>
#endif

#include <cctype>

namespace native {

bool ParseLoopbackUrl(const std::string& url, std::string* host, int* port, std::string* path) {
    const std::string scheme = "http://";
    if (url.compare(0, scheme.size(), scheme) != 0) return false;
    size_t start = scheme.size();
    size_t slash = url.find('/', start);
    std::string hostport = url.substr(start, slash == std::string::npos ? std::string::npos : slash - start);
    std::string p = slash == std::string::npos ? "/" : url.substr(slash);
    std::string h = hostport;
    int prt = 80;
    size_t colon = hostport.rfind(':');
    if (colon != std::string::npos) {
        h = hostport.substr(0, colon);
        std::string ps = hostport.substr(colon + 1);
        if (ps.empty() || ps.size() > 5) return false;
        for (char c : ps)
            if (!std::isdigit((unsigned char)c)) return false;
        prt = std::stoi(ps);
        if (prt < 1 || prt > 65535) return false;
    }
    for (auto& c : h) c = (char)std::tolower((unsigned char)c);
    if (h != "127.0.0.1" && h != "localhost") return false;
    for (char c : p)
        if ((unsigned char)c < 0x21 || (unsigned char)c > 0x7e) return false;
    if (host) *host = h;
    if (port) *port = prt;
    if (path) *path = p;
    return true;
}

std::string Base64(const std::string& in) {
    static const char* t = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    size_t i = 0;
    while (i + 2 < in.size()) {
        uint32_t v = ((uint8_t)in[i] << 16) | ((uint8_t)in[i + 1] << 8) | (uint8_t)in[i + 2];
        out += t[(v >> 18) & 63];
        out += t[(v >> 12) & 63];
        out += t[(v >> 6) & 63];
        out += t[v & 63];
        i += 3;
    }
    if (i + 1 == in.size()) {
        uint32_t v = (uint8_t)in[i] << 16;
        out += t[(v >> 18) & 63];
        out += t[(v >> 12) & 63];
        out += "==";
    } else if (i + 2 == in.size()) {
        uint32_t v = ((uint8_t)in[i] << 16) | ((uint8_t)in[i + 1] << 8);
        out += t[(v >> 18) & 63];
        out += t[(v >> 12) & 63];
        out += t[(v >> 6) & 63];
        out += '=';
    }
    return out;
}

#ifdef _WIN32

HttpClient& HttpClient::Get() {
    static HttpClient c;
    return c;
}

void HttpClient::EnsureStarted() {
    // mu_ held by the caller
    if (!workers_.empty() || stopping_) return;
    for (size_t i = 0; i < kWorkers; i++) workers_.emplace_back([this] { Worker(); });
}

uint64_t HttpClient::Request(HttpRequest r) {
    if (!ParseLoopbackUrl(r.url, nullptr, nullptr, nullptr)) return 0;
    if (r.method != "GET" && r.method != "POST") return 0;
    std::lock_guard<std::mutex> g(mu_);
    if (stopping_ || queue_.size() >= kMaxQueued) return 0;
    EnsureStarted();
    r.id = ++nextId_;
    uint64_t id = r.id;
    queue_.push_back(std::move(r));
    cv_.notify_one();
    return id;
}

bool HttpClient::Poll(HttpResult& out) {
    std::lock_guard<std::mutex> g(mu_);
    if (results_.empty()) return false;
    out = std::move(results_.front());
    results_.pop_front();
    return true;
}

void HttpClient::Stop() {
    std::vector<std::thread> ws;
    {
        std::lock_guard<std::mutex> g(mu_);
        stopping_ = true;
        queue_.clear();
        ws.swap(workers_);
    }
    cv_.notify_all();
    for (auto& t : ws)
        if (t.joinable()) t.join();
}

void HttpClient::Worker() {
    for (;;) {
        HttpRequest r;
        {
            std::unique_lock<std::mutex> lk(mu_);
            cv_.wait(lk, [this] { return stopping_ || !queue_.empty(); });
            if (stopping_) return;
            r = std::move(queue_.front());
            queue_.pop_front();
        }
        HttpResult res = Execute(r);
        std::lock_guard<std::mutex> g(mu_);
        if (results_.size() >= kMaxResults) results_.pop_front();  // Lua stopped polling; keep the newest
        results_.push_back(std::move(res));
    }
}

static std::wstring Widen(const std::string& s) {
    if (s.empty()) return std::wstring();
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring w((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), &w[0], n);
    return w;
}

HttpResult HttpClient::Execute(const HttpRequest& r) {
    HttpResult res;
    res.id = r.id;
    std::string host, path;
    int port = 0;
    if (!ParseLoopbackUrl(r.url, &host, &port, &path)) {
        res.body = "not a loopback URL";
        return res;
    }
    auto fail = [&](const char* stage) {
        res.status = 0;
        res.body = std::string(stage) + " failed (" + std::to_string(GetLastError()) + ")";
    };
    HINTERNET s = WinHttpOpen(L"Takaro-Palworld", WINHTTP_ACCESS_TYPE_NO_PROXY, WINHTTP_NO_PROXY_NAME,
                              WINHTTP_NO_PROXY_BYPASS, 0);
    if (!s) {
        fail("WinHttpOpen");
        return res;
    }
    int t = (int)r.timeoutMs;
    WinHttpSetTimeouts(s, t, t, t, t);
    HINTERNET c = WinHttpConnect(s, Widen(host).c_str(), (INTERNET_PORT)port, 0);
    HINTERNET q = c ? WinHttpOpenRequest(c, Widen(r.method).c_str(), Widen(path).c_str(), nullptr, WINHTTP_NO_REFERER,
                                         WINHTTP_DEFAULT_ACCEPT_TYPES, 0)
                    : nullptr;
    if (!q) {
        fail(c ? "WinHttpOpenRequest" : "WinHttpConnect");
    } else {
        std::wstring headers = L"Accept: application/json\r\n";
        if (!r.authUser.empty() || !r.authPass.empty())
            headers += L"Authorization: Basic " + Widen(Base64(r.authUser + ":" + r.authPass)) + L"\r\n";
        if (!r.body.empty()) headers += L"Content-Type: application/json\r\n";
        BOOL ok = WinHttpSendRequest(q, headers.c_str(), (DWORD)-1L,
                                     r.body.empty() ? WINHTTP_NO_REQUEST_DATA : (LPVOID)r.body.data(),
                                     (DWORD)r.body.size(), (DWORD)r.body.size(), 0) &&
                  WinHttpReceiveResponse(q, nullptr);
        if (!ok) {
            fail("request");
        } else {
            DWORD code = 0, len = sizeof code;
            WinHttpQueryHeaders(q, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX,
                                &code, &len, WINHTTP_NO_HEADER_INDEX);
            std::string body;
            for (;;) {
                DWORD avail = 0;
                if (!WinHttpQueryDataAvailable(q, &avail) || avail == 0) break;
                size_t old = body.size();
                if (old + avail > kMaxBody) break;
                body.resize(old + avail);
                DWORD got = 0;
                if (!WinHttpReadData(q, &body[old], avail, &got)) {
                    body.resize(old);
                    break;
                }
                body.resize(old + got);
            }
            res.status = (int)code;
            res.body = std::move(body);
        }
    }
    if (q) WinHttpCloseHandle(q);
    if (c) WinHttpCloseHandle(c);
    WinHttpCloseHandle(s);
    return res;
}

#endif  // _WIN32

}  // namespace native
