// Silent native commands (Takaro capability `commands.native`): a chat line that starts with a
// configured prefix and names a command of the live Takaro catalog is taken out of the chat RPC and
// sent to Takaro as a structured `commandInvocation`. Nobody else sees it and no `chat-message` is
// emitted; every answer is a private message.
//
// The chat hook (game thread) only matches and queues. Parsing, the Takaro round trip, deadlines
// and answers belong to the bridge thread. No engine calls and no JSON library in this header.
#pragma once
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <unordered_map>
#include <vector>

namespace NativeCommands {

// TAKARO_COMMAND_PREFIXES: prefixes separated by spaces, "/" when unset, "none" turns the feature off.
std::vector<std::string> ParsePrefixes(const std::string& setting);

struct Command {
    std::string trigger;          // lower case
    size_t arguments = 0;
    bool trailingText = false;    // the last argument takes the rest of the line
};

// One immutable snapshot of the Takaro catalog, shared with the game thread.
struct Catalog {
    std::string revision;
    size_t commands = 0;
    std::unordered_map<std::string, std::shared_ptr<const Command>> names;  // triggers and aliases, lower case
};
// Parses `syncCommandCatalog` arguments. Null with `error` set when the snapshot is malformed.
std::shared_ptr<const Catalog> ParseCatalog(const std::string& argsJson, std::string& error);

struct Match {
    std::shared_ptr<const Command> command;
    std::string trigger;    // as typed
    std::string arguments;  // the line after the trigger
};
// A line is taken only when it starts with a prefix directly followed by a catalog name.
bool MatchLine(const std::vector<std::string>& prefixes, const Catalog& catalog, const std::string& line, Match& out);

// Splits like Takaro's own chat parser: on whitespace, and a token that starts with a quote runs to
// the matching quote that ends a word. A trailing free-text argument keeps its text verbatim.
std::vector<std::string> Arguments(const std::string& text, const Command& command);
// Takaro accepts at most 32 arguments of 256 characters.
bool ArgumentsFit(const std::vector<std::string>& args);

// A taken line waiting for the bridge thread. `player` renders the sender's JSON off the game thread.
struct Line {
    Match match;
    std::string gameId;
    std::string revision;
    std::function<std::string()> player;
    uint64_t takenMs = 0;
};

// ---- state shared by the chat hook and the bridge ----
void Configure(std::vector<std::string> prefixes);  // also forgets the catalog, queue and counters
bool Enabled();
void SetCatalog(std::shared_ptr<const Catalog> catalog);  // null: every line is chat again
// Chat hook, before the original runs. True: the line is Takaro's, so skip the original and emit
// no event. `gameId` comes from the chat component's owner, never from the message.
bool TakeLine(const std::string& line, const std::string& gameId, std::function<std::string()> player);
std::vector<Line> Drain();

// Invocations waiting for Takaro's answer. Each settles exactly once; whatever comes later is late.
class Pending {
public:
    static constexpr size_t kMax = 32, kMaxPerPlayer = 4;
    struct Entry {
        std::string requestId, gameId, trigger;
        uint64_t epoch = 0, deadlineMs = 0;
    };
    bool HasRoom(const std::string& gameId) const;
    void Add(Entry entry);
    bool Settle(const std::string& requestId, Entry& out);
    std::vector<Entry> TakeExpired(uint64_t nowMs);
    std::vector<Entry> TakeAll();
    size_t Size() const { return entries_.size(); }

private:
    std::map<std::string, Entry> entries_;
};

enum class Failure { Unavailable, Busy, TooLong, Refused, ConnectionLost, Timeout };
std::string FailureText(Failure failure, const std::string& trigger);
void CountFailure(Failure failure);
void CountLate();
std::string HealthJson();
}  // namespace NativeCommands
