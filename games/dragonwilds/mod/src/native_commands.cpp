#include "native_commands.h"

#include "common.h"

#include <nlohmann/json.hpp>

#include <algorithm>
#include <atomic>
#include <deque>

namespace NativeCommands {
namespace {
using Json = nlohmann::json;
constexpr size_t kMaxCommands = 1000, kMaxArgs = 32, kMaxArgUnits = 256, kMaxQueued = 64;

Mutex g_lock;
std::vector<std::string> g_prefixes;         // guarded by g_lock
std::shared_ptr<const Catalog> g_catalog;    // guarded by g_lock
std::deque<Line> g_queue;                    // guarded by g_lock
std::atomic<bool> g_enabled{false};
std::atomic<uint64_t> g_taken{0}, g_dropped{0}, g_late{0};
std::atomic<uint64_t> g_failures[6];

bool Space(char c) { return c == ' ' || (c >= '\t' && c <= '\r'); }

std::string Lower(std::string s) {
    for (auto& c : s)
        if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
    return s;
}

// Takaro counts UTF-16 units.
size_t Utf16Units(const std::string& s) {
    size_t n = 0;
    for (unsigned char c : s) n += (c & 0xC0) == 0x80 ? 0 : c >= 0xF0 ? 2 : 1;
    return n;
}

struct Token { std::string value; size_t start; };
std::vector<Token> Tokenize(const std::string& s) {
    std::vector<Token> out;
    size_t i = 0;
    while (i < s.size()) {
        if (Space(s[i])) { ++i; continue; }
        const size_t start = i;
        if (s[i] == '"' || s[i] == '\'') {
            size_t close = i + 1;
            while (close < s.size() && !(s[close] == s[i] && (close + 1 == s.size() || Space(s[close + 1])))) ++close;
            if (close < s.size()) {
                out.push_back({s.substr(i + 1, close - i - 1), start});
                i = close + 1;
                continue;
            }
        }
        while (i < s.size() && !Space(s[i])) ++i;
        out.push_back({s.substr(start, i - start), start});
    }
    return out;
}

bool Name(const Json& v, std::string& out) {
    if (!v.is_string()) return false;
    out = Lower(v.get<std::string>());
    return !out.empty() && out.size() <= 512 && std::none_of(out.begin(), out.end(), Space);
}
}  // namespace

std::vector<std::string> ParsePrefixes(const std::string& setting) {
    std::vector<std::string> out;
    for (const auto& token : Tokenize(setting)) {
        if (Lower(token.value) == "none") return {};
        if (!token.value.empty() && token.value.size() <= 8 &&
            std::find(out.begin(), out.end(), token.value) == out.end())
            out.push_back(token.value);
    }
    if (out.empty()) out.push_back("/");
    // The longest prefix first, so "//" is not read as "/" followed by "/name".
    std::stable_sort(out.begin(), out.end(), [](const std::string& a, const std::string& b) { return a.size() > b.size(); });
    return out;
}

std::shared_ptr<const Catalog> ParseCatalog(const std::string& argsJson, std::string& error) {
    const Json j = Json::parse(argsJson, nullptr, false);
    if (!j.is_object() || !j.contains("revision") || !j["revision"].is_string() || !j.contains("commands") ||
        !j["commands"].is_array() || j["commands"].size() > kMaxCommands) {
        error = "syncCommandCatalog requires 'revision' and at most 1000 'commands'";
        return nullptr;
    }
    auto catalog = std::make_shared<Catalog>();
    catalog->revision = j["revision"].get<std::string>();
    std::vector<std::pair<std::string, std::shared_ptr<const Command>>> aliases;
    for (const Json& row : j["commands"]) {
        auto command = std::make_shared<Command>();
        if (!row.is_object() || !row.contains("trigger") || !Name(row["trigger"], command->trigger)) {
            error = "syncCommandCatalog requires a 'trigger' without spaces for every command";
            return nullptr;
        }
        if (row.contains("arguments") && row["arguments"].is_array()) {
            command->arguments = row["arguments"].size();
            int64_t last = -1;
            for (const Json& argument : row["arguments"]) {
                if (!argument.is_object() || !argument.contains("position") || !argument["position"].is_number_integer())
                    continue;
                const int64_t position = argument["position"].get<int64_t>();
                if (position < last) continue;
                last = position;
                const std::string type = argument.contains("type") && argument["type"].is_string()
                                             ? argument["type"].get<std::string>() : std::string();
                command->trailingText = type == "string" || type == "player" || type == "onlinePlayer";
            }
        }
        if (row.contains("aliases") && row["aliases"].is_array())
            for (const Json& raw : row["aliases"])
                if (std::string alias; Name(raw, alias)) aliases.emplace_back(alias, command);
        catalog->names[command->trigger] = command;
        ++catalog->commands;
    }
    for (auto& alias : aliases) catalog->names.emplace(alias.first, alias.second);  // a trigger wins over an alias
    return catalog;
}

bool MatchLine(const std::vector<std::string>& prefixes, const Catalog& catalog, const std::string& line, Match& out) {
    for (const auto& prefix : prefixes) {
        if (line.compare(0, prefix.size(), prefix) != 0) continue;
        size_t end = prefix.size();
        while (end < line.size() && !Space(line[end])) ++end;
        const std::string trigger = line.substr(prefix.size(), end - prefix.size());
        const auto found = catalog.names.find(Lower(trigger));
        if (found == catalog.names.end()) continue;
        out.command = found->second;
        out.trigger = trigger;
        out.arguments = line.substr(end);
        return true;
    }
    return false;
}

std::vector<std::string> Arguments(const std::string& text, const Command& command) {
    const auto tokens = Tokenize(text);
    std::vector<std::string> out;
    for (size_t i = 0; i < tokens.size(); ++i) {
        if (command.trailingText && command.arguments == i + 1 && i + 1 < tokens.size()) {
            size_t end = text.size();
            while (end > tokens[i].start && Space(text[end - 1])) --end;
            const std::string rest = text.substr(tokens[i].start, end - tokens[i].start);
            // Over the limit for one argument: Takaro joins separate tokens with a space itself.
            if (Utf16Units(rest) <= kMaxArgUnits) {
                out.push_back(rest);
                return out;
            }
        }
        out.push_back(tokens[i].value);
    }
    return out;
}

bool ArgumentsFit(const std::vector<std::string>& args) {
    return args.size() <= kMaxArgs && std::all_of(args.begin(), args.end(), [](const std::string& a) {
        return Utf16Units(a) <= kMaxArgUnits;
    });
}

void Configure(std::vector<std::string> prefixes) {
    Guard g(g_lock);
    g_enabled = !prefixes.empty();
    g_prefixes = std::move(prefixes);
    g_catalog.reset();
    g_queue.clear();
    g_taken = g_dropped = g_late = 0;
    for (auto& f : g_failures) f = 0;
}

bool Enabled() { return g_enabled; }

void SetCatalog(std::shared_ptr<const Catalog> catalog) {
    Guard g(g_lock);
    g_catalog = std::move(catalog);
}

bool TakeLine(const std::string& line, const std::string& gameId, std::function<std::string()> player) {
    if (!g_enabled) return false;
    Guard g(g_lock);
    Line taken;
    if (!g_catalog || !MatchLine(g_prefixes, *g_catalog, line, taken.match)) return false;
    // From here on the line is Takaro's: whatever fails below, it never reaches public chat.
    ++g_taken;
    if (gameId.empty() || g_queue.size() >= kMaxQueued) {
        ++g_dropped;
        PluginLog("commands: '%s' taken but not sent (%s)", taken.match.command->trigger.c_str(),
                  gameId.empty() ? "sender not readable" : "queue full");
        return true;
    }
    taken.gameId = gameId;
    taken.revision = g_catalog->revision;
    taken.player = std::move(player);
    taken.takenMs = NowMs();
    g_queue.push_back(std::move(taken));
    return true;
}

std::vector<Line> Drain() {
    Guard g(g_lock);
    std::vector<Line> out(std::make_move_iterator(g_queue.begin()), std::make_move_iterator(g_queue.end()));
    g_queue.clear();
    return out;
}

bool Pending::HasRoom(const std::string& gameId) const {
    if (entries_.size() >= kMax) return false;
    return (size_t)std::count_if(entries_.begin(), entries_.end(), [&](const auto& kv) {
               return kv.second.gameId == gameId;
           }) < kMaxPerPlayer;
}

void Pending::Add(Entry entry) {
    std::string id = entry.requestId;
    entries_[id] = std::move(entry);
}

bool Pending::Settle(const std::string& requestId, Entry& out) {
    const auto it = entries_.find(requestId);
    if (it == entries_.end()) return false;
    out = std::move(it->second);
    entries_.erase(it);
    return true;
}

std::vector<Pending::Entry> Pending::TakeExpired(uint64_t nowMs) {
    std::vector<Entry> out;
    for (auto it = entries_.begin(); it != entries_.end();) {
        if (it->second.deadlineMs > nowMs) { ++it; continue; }
        out.push_back(std::move(it->second));
        it = entries_.erase(it);
    }
    return out;
}

std::vector<Pending::Entry> Pending::TakeAll() { return TakeExpired(UINT64_MAX); }

std::string FailureText(Failure failure, const std::string& trigger) {
    switch (failure) {
        case Failure::Unavailable: return "Takaro is offline right now, so '" + trigger + "' was not run. Try again later.";
        case Failure::Busy: return "Too many commands at once, so '" + trigger + "' was not run. Wait a moment and try again.";
        case Failure::TooLong: return "That command is too long, so '" + trigger + "' was not run.";
        case Failure::Refused: return "Takaro could not run '" + trigger + "'.";
        case Failure::ConnectionLost: return "The connection to Takaro dropped while sending '" + trigger + "'. Check whether it ran before you repeat it.";
        case Failure::Timeout: return "Takaro did not answer '" + trigger + "' in time. Check whether it ran before you repeat it.";
    }
    return {};
}

void CountFailure(Failure failure) { ++g_failures[(size_t)failure]; }
void CountLate() { ++g_late; }

std::string HealthJson() {
    Guard g(g_lock);
    auto failed = [](Failure f) { return g_failures[(size_t)f].load(); };
    return Json{{"enabled", g_enabled.load()}, {"prefixes", g_prefixes},
                {"catalogRevision", g_catalog ? Json(g_catalog->revision) : Json(nullptr)},
                {"catalogCommands", g_catalog ? g_catalog->commands : 0},
                {"taken", g_taken.load()}, {"dropped", g_dropped.load()}, {"lateAnswers", g_late.load()},
                {"unavailable", failed(Failure::Unavailable)}, {"busy", failed(Failure::Busy)},
                {"tooLong", failed(Failure::TooLong)}, {"refused", failed(Failure::Refused)},
                {"connectionLost", failed(Failure::ConnectionLost)}, {"timeout", failed(Failure::Timeout)}}
        .dump();
}
}  // namespace NativeCommands
