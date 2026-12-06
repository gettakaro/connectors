#include "conan/logtail.h"

#include "common.h"
#include "takaro/fileio.h"
#include "takaro/json_util.h"

#include <chrono>

namespace conan {

namespace {
constexpr uint64_t kSummaryEveryMs = 10000;
std::atomic<bool> gWorldReady{false};
}

bool ServerWorldReady() { return gWorldReady.load(); }

void ResetServerWorldReadyForTest() { gWorldReady = false; }

void ObserveServerLogLine(const std::string& line) {
    if (gWorldReady.load()) return;
    // Anchored on the engine's category prefix, so a chat line quoting the text does not match.
    if (line.find("]LogFuncomUtils: Display: Entered application state 'WorldPersistenceDone'") != std::string::npos ||
        line.find("]LogServerStats: Startup report") != std::string::npos) {
        gWorldReady = true;
        NativeLog("logtail: the server finished loading its world");
    }
}

LogTail::LogTail(LogTailOptions o) : o_(std::move(o)), split_(2000), rate_(o_.shortMs, o_.shortMax, o_.longMs, o_.longMax) {}

LogTail::~LogTail() { Stop(); }

void LogTail::Start() {
    if (o_.path.empty()) return;
    thread_ = std::thread([this] {
        std::unique_lock<std::mutex> l(mu_);
        while (!stopping_) {
            l.unlock();
            Step(NowMs());
            l.lock();
            cv_.wait_for(l, std::chrono::milliseconds(o_.pollMs), [this] { return stopping_; });
        }
    });
}

void LogTail::Stop() {
    {
        std::lock_guard<std::mutex> g(mu_);
        stopping_ = true;
    }
    cv_.notify_all();
    if (thread_.joinable()) thread_.join();
}

void LogTail::Step(uint64_t now) {
    takaro::FileStat st = takaro::StatFile(o_.path);
    if (!st.exists) {
        // Nothing there yet: whatever appears later is new, so read it from the start.
        first_ = false;
        known_ = false;
        return;
    }
    if (!known_) {
        known_ = true;
        identity_ = st.identity;
        offset_ = first_ ? st.size : 0;  // the previous run's file at load: skip its backlog
        first_ = false;
        split_.Reset();
    } else if (st.identity != identity_ || st.size < offset_) {
        identity_ = st.identity;
        offset_ = 0;
        split_.Reset();
        rotations_++;
        NativeLog("logtail: %s was rotated; following the new file from the start", o_.path.c_str());
    }
    if (st.size > offset_) {
        std::string bytes;
        uint64_t want = st.size - offset_;
        if (want > o_.maxReadBytes) want = o_.maxReadBytes;
        if (!takaro::ReadFileRange(o_.path, offset_, want, bytes)) {
            readErrors_++;
            return;
        }
        offset_ += bytes.size();
        for (auto& line : split_.Feed(bytes)) {
            lines_++;
            ObserveServerLogLine(line);
            if (!o_.emit || !rate_.Allow(now)) continue;
            emitted_++;
            o_.emit(events::RedactLine(line, o_.secrets));
        }
    }
    if (o_.emit && now - lastSummaryMs_ >= kSummaryEveryMs && rate_.PendingDropped() && rate_.Allow(now, false)) {
        lastSummaryMs_ = now;
        uint64_t dropped = rate_.TakeDroppedSinceLast();
        char buf[200];
        snprintf(buf, sizeof buf,
                 "[Takaro Conan native] %llu server log line(s) were not forwarded (rate limit %zu per %llu s, %zu per "
                 "%llu s)",
                 (unsigned long long)dropped, o_.shortMax, (unsigned long long)(o_.shortMs / 1000), o_.longMax,
                 (unsigned long long)(o_.longMs / 1000));
        o_.emit(buf);
        NativeLog("logtail: %s", buf);
    }
}

std::string LogTail::HealthJson() {
    return takaro::ObjBuilder()
        .S("path", o_.path)
        .N("offset", (double)offset_.load())
        .N("lines", (double)lines_.load())
        .N("forwarded", (double)emitted_.load())
        .N("rateLimited", (double)rate_.Dropped())
        .N("rotations", (double)rotations_.load())
        .N("readErrors", (double)readErrors_.load())
        .Done();
}

std::string ServerLogPath(const std::string& savedDir) {
    return EnvOr("TAKARO_CONAN_SERVER_LOG", savedDir.empty() ? "" : savedDir + "/Logs/ConanSandbox.log");
}

uint64_t ServerLogSize(const std::string& path) { return takaro::StatFile(path).size; }

}  // namespace conan
