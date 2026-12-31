#include "takaro/outbox.h"

#include "common.h"
#include "takaro/fileio.h"
#include "takaro/json_util.h"

#include "takaro/protocol.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <random>

namespace takaro {

namespace {
bool U64(const JsonValue* v, uint64_t& out) {
    if (!v || v->type != JsonValue::Number || v->num < 0) return false;
    out = strtoull(v->str.c_str(), nullptr, 10);
    return true;
}
}  // namespace

std::string NewStreamId() {
    std::random_device rd;
    std::seed_seq seed{rd(), rd(), rd(), rd(),
                       (unsigned)std::chrono::high_resolution_clock::now().time_since_epoch().count()};
    std::mt19937_64 gen(seed);
    char b[33];
    snprintf(b, sizeof b, "%016llx%016llx", (unsigned long long)gen(), (unsigned long long)gen());
    return b;
}

std::string AccountKey(const std::string& url, const std::string& identityToken, const std::string& registrationToken) {
    uint64_t h = 1469598103934665603ULL;  // FNV-1a 64
    for (const std::string* part : {&url, &identityToken, &registrationToken}) {
        for (unsigned char c : *part) h = (h ^ c) * 1099511628211ULL;
        h = (h ^ 0xff) * 1099511628211ULL;  // separator: ("ab","c") != ("a","bc")
    }
    char b[17];
    snprintf(b, sizeof b, "%016llx", (unsigned long long)h);
    return b;
}

std::string OutboxJson(const OutboxState& o) {
    std::string pending = "[";
    bool first = true;
    for (auto& e : o.pending) {
        ObjBuilder b;
        b.Raw("id", std::to_string(e.id)).S("type", e.type).S("frame", e.frame);
        if (!e.stream.empty()) b.S("stream", e.stream).Raw("seq", std::to_string(e.seq));
        pending += (first ? "" : ",") + b.Done();
        first = false;
    }
    pending += "]";
    return ObjBuilder()
        .Raw("version", "1")
        .S("account", o.account)
        .Raw("nextId", std::to_string(o.nextId))
        .Raw("losses", std::to_string(o.losses))
        .Raw("confirmedTotal", std::to_string(o.confirmedTotal))
        .Raw("pending", pending)
        .Done();
}

bool ParseOutbox(const std::string& text, OutboxState& o, std::string& err) {
    JsonValue v;
    if (!ParseJson(text, v) || v.type != JsonValue::Object) return err = "not a JSON object", false;
    const JsonValue* ver = v.get("version");
    if (!ver || ver->type != JsonValue::Number || ver->num != 1) return err = "unsupported version", false;
    OutboxState n;
    if (!U64(v.get("nextId"), n.nextId) || n.nextId == 0) return err = "missing nextId", false;
    U64(v.get("losses"), n.losses);
    U64(v.get("confirmedTotal"), n.confirmedTotal);
    const JsonValue* acc = v.get("account");
    if (acc && acc->type == JsonValue::String) n.account = acc->str;
    else n.legacy = true;
    const JsonValue* pend = v.get("pending");
    if (!pend || pend->type != JsonValue::Array) return err = "missing pending[]", false;
    uint64_t last = 0;
    for (auto& e : pend->arr) {
        PendingEvent pe;
        const JsonValue* t = e.get("type");
        const JsonValue* f = e.get("frame");
        if (!U64(e.get("id"), pe.id) || !t || t->type != JsonValue::String || !f || f->type != JsonValue::String)
            return err = "malformed pending event", false;
        if (pe.id <= last || pe.id >= n.nextId) return err = "pending ids out of order", false;
        JsonValue frame;
        if (!ParseJson(f->str, frame) || frame.type != JsonValue::Object) return err = "pending frame is not JSON", false;
        // stream/seq are absent in an outbox written before protocol 1; Store::Load assigns them.
        const JsonValue* st = e.get("stream");
        if (st) {
            if (st->type != JsonValue::String || !IsStreamId(st->str) || !U64(e.get("seq"), pe.seq) || pe.seq == 0)
                return err = "malformed pending event stream", false;
            pe.stream = st->str;
        }
        last = pe.id;
        pe.type = t->str;
        pe.frame = f->str;
        n.pendingBytes += pe.frame.size();
        n.pending.push_back(std::move(pe));
    }
    o = std::move(n);
    return true;
}

Store::Store(std::string dir, std::string streamId)
    : dir_(std::move(dir)), outboxPath_(JoinPath(dir_, "event-outbox.json")), streamId_(std::move(streamId)) {
    if (streamId_.empty()) streamId_ = NewStreamId();
}

std::string Store::Load() {
    std::string notes, err;
    if (!EnsureDirectory(dir_, err)) {
        errors_["dir"] = err;  // not fenced: every write retries until the directory is creatable
        notes += err;
    }
    std::string text;
    bool exists = false;
    if (!ReadWholeFile(outboxPath_, text, exists, err)) {
        errors_["outbox"] = err;
        fenced_["outbox"] = true;
        notes += (notes.empty() ? "" : "; ") + std::string("outbox unreadable, left untouched: ") + err;
    } else if (exists) {
        if (!ParseOutbox(text, outbox_, err)) {
            errors_["outbox"] = outboxPath_ + ": corrupt (" + err + ")";
            fenced_["outbox"] = true;
            notes += (notes.empty() ? "" : "; ") + errors_["outbox"] + ", left untouched";
        } else {
            // Events from an outbox written before protocol 1 join this process's stream, in order.
            for (auto& e : outbox_.pending)
                if (e.stream.empty()) {
                    e.stream = streamId_;
                    e.seq = nextSeq_++;
                }
            notes += (notes.empty() ? "" : "; ") + std::string("outbox loaded: ") +
                     std::to_string(outbox_.pending.size()) + " unconfirmed event(s) to replay";
        }
    } else {
        SaveOutbox();
        notes += (notes.empty() ? "" : "; ") + std::string("outbox created at ") + outboxPath_;
    }
    return notes;
}

bool Store::Write(const std::string& area, const std::string& path, const std::string& text) {
    if (Fenced(area)) return false;
    std::string err;
    if (!EnsureDirectory(DirName(path), err) || !AtomicWriteFile(path, text, err)) {
        if (errors_[area] != err) NativeLog("state: persisting %s failed: %s", area.c_str(), err.c_str());
        errors_[area] = err;
        return false;
    }
    errors_.erase(area);
    errors_.erase("dir");
    writes_++;
    return true;
}

uint64_t Store::Admit(const std::string& type, std::string frame) {
    PendingEvent ev;
    ev.id = outbox_.nextId++;
    ev.type = type;
    ev.frame = std::move(frame);
    ev.stream = streamId_;
    ev.seq = nextSeq_++;
    outbox_.pendingBytes += ev.frame.size();
    uint64_t id = ev.id;
    outbox_.pending.push_back(std::move(ev));
    while (outbox_.pending.size() > kMaxPendingEvents || outbox_.pendingBytes > kMaxPendingBytes) {
        // Log lines are the least valuable and the most numerous: they go first.
        auto victim = std::find_if(outbox_.pending.begin(), outbox_.pending.end(),
                                   [](const PendingEvent& e) { return e.type == "log"; });
        if (victim == outbox_.pending.end()) victim = outbox_.pending.begin();
        outbox_.pendingBytes -= victim->frame.size();
        outbox_.pending.erase(victim);
        outbox_.losses++;
    }
    return id;
}

size_t Store::ConfirmThrough(uint64_t outboxId) {
    size_t n = 0;
    while (!outbox_.pending.empty() && outbox_.pending.front().id <= outboxId) {
        outbox_.pendingBytes -= outbox_.pending.front().frame.size();
        outbox_.pending.pop_front();
        n++;
    }
    outbox_.confirmedTotal += n;
    return n;
}

size_t Store::Acknowledge(const std::string& stream, uint64_t upTo) {
    size_t n = 0;
    for (auto it = outbox_.pending.begin(); it != outbox_.pending.end();) {
        if (it->stream == stream && it->seq <= upTo) {
            outbox_.pendingBytes -= it->frame.size();
            it = outbox_.pending.erase(it);
            n++;
        } else {
            ++it;
        }
    }
    outbox_.confirmedTotal += n;
    return n;
}

size_t Store::DiscardType(const std::string& type) {
    size_t n = 0;
    for (auto it = outbox_.pending.begin(); it != outbox_.pending.end();) {
        if (it->type == type) {
            outbox_.pendingBytes -= it->frame.size();
            it = outbox_.pending.erase(it);
            n++;
        } else {
            ++it;
        }
    }
    return n;
}

bool Store::SaveOutbox() { return Write("outbox", outboxPath_, OutboxJson(outbox_)); }

size_t Store::BindAccount(const std::string& account, bool& changed) {
    changed = outbox_.account != account;
    size_t dropped = 0;
    if (changed && (!outbox_.account.empty() || outbox_.legacy)) {
        dropped = outbox_.pending.size();
        outbox_.pending.clear();
        outbox_.pendingBytes = 0;
        streamId_ = NewStreamId();
        nextSeq_ = 1;
    }
    outbox_.account = account;
    outbox_.legacy = false;
    return dropped;
}

}  // namespace takaro
