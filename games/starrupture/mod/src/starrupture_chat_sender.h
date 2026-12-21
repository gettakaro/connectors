#pragma once

#include <chrono>
#include <deque>
#include <string>

// The client draws every chat line as "<Player_N>name:</> message", where N is the sender's
// character. Without a sender it prints that tag as text. So the connector's lines are sent from a
// server-owned, inactive player state: it is in no player list, and carries the sender's name plus
// an online player's id so the client finds a chat colour for it.

// The name as it is shown. Never empty, and never able to open or close a style tag.
std::string TakaroChatSenderName(const std::string& requested);

// Keeps '<', '>' and '&' in a message as text for the client's rich text chat box.
std::string TakaroEscapeChatText(const std::string& text);

// Lines that no client could draw yet: a player has only just arrived, or nobody has picked a
// character. Kept in order, bounded, and dropped when they are too old to mean anything.
class TakaroChatQueue
{
public:
    using Clock = std::chrono::steady_clock;
    struct Line
    {
        std::string sender;
        std::string body;
        Clock::time_point queued;
    };
    static constexpr size_t kMaxLines = 32;
    static constexpr std::chrono::minutes kMaxAge{5};

    void Add(std::string sender, std::string body, Clock::time_point now);
    // The oldest line still worth sending, or null.
    const Line* Next(Clock::time_point now);
    void Pop();
    void Clear();

private:
    std::deque<Line> lines_;
};

// Game thread only.
// Sends a line as the named sender, now or as soon as every client can draw it.
// False when there is no StarRupture game state to send through.
bool SendTakaroChat(const std::string& senderName, const std::string& body);
// Creates the default sender ahead of the first message and sends what is queued.
void TickTakaroChat();
bool IsTakaroChatSender(const void* playerState);
// The world is going away and takes the actors with it.
void ResetTakaroChatSender();
