// Loopback HTTP client for the Palworld dedicated server's own REST API (PalRESTAPISubsystem). Lua starts a request
// with takaro_http_request and collects the answer later with takaro_http_poll; the call never blocks the game
// thread. Only http://127.0.0.1 and http://localhost are accepted: the REST API is the game's, on the same host.
// No Takaro symbols here.
#pragma once
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace native {

struct HttpRequest {
    uint64_t id = 0;
    std::string method;    // GET | POST
    std::string url;       // http://127.0.0.1:<port>/path
    std::string authUser;  // basic auth, may be empty
    std::string authPass;
    std::string body;      // JSON body for POST, may be empty
    uint32_t timeoutMs = 5000;
};

struct HttpResult {
    uint64_t id = 0;
    int status = 0;     // HTTP status, 0 = transport error
    std::string body;   // response body, or the error text when status is 0
};

// Parses http://host[:port]/path for a loopback host. Returns false for anything else.
bool ParseLoopbackUrl(const std::string& url, std::string* host, int* port, std::string* path);

std::string Base64(const std::string& in);

class HttpClient {
public:
    static HttpClient& Get();
    // Queues a request; returns its id (> 0), or 0 when the URL is not loopback or the queue is full.
    uint64_t Request(HttpRequest r);
    bool Poll(HttpResult& out);
    void Stop();

    static constexpr size_t kMaxQueued = 64;
    static constexpr size_t kMaxResults = 256;
    static constexpr size_t kWorkers = 2;
    static constexpr size_t kMaxBody = 4u << 20;

private:
    void Worker();
    void EnsureStarted();
    HttpResult Execute(const HttpRequest& r);

    std::mutex mu_;
    std::condition_variable cv_;
    std::deque<HttpRequest> queue_;
    std::deque<HttpResult> results_;
    std::vector<std::thread> workers_;
    uint64_t nextId_ = 0;
    bool stopping_ = false;
};

}  // namespace native
