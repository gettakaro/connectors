#include "starrupture_chat_sender.h"

#include <chrono>
#include <map>
#include <set>

std::string TakaroChatSenderName(const std::string& requested)
{
    std::string name;
    for (const char ch : requested)
        if (ch != '<' && ch != '>' && ch != '&' && static_cast<unsigned char>(ch) >= 0x20) name += ch;
    const auto first = name.find_first_not_of(' ');
    if (first == std::string::npos) return "Takaro";
    return name.substr(first, name.find_last_not_of(' ') - first + 1);
}

std::string TakaroEscapeChatText(const std::string& text)
{
    std::string escaped;
    escaped.reserve(text.size());
    for (const char ch : text)
    {
        if (ch == '<') escaped += "&lt;";
        else if (ch == '>') escaped += "&gt;";
        else if (ch == '&') escaped += "&amp;";
        else escaped += ch;
    }
    return escaped;
}

void TakaroChatQueue::Add(std::string sender, std::string body, Clock::time_point now)
{
    if (lines_.size() >= kMaxLines) lines_.pop_front();
    lines_.push_back(Line{std::move(sender), std::move(body), now});
}

const TakaroChatQueue::Line* TakaroChatQueue::Next(Clock::time_point now)
{
    while (!lines_.empty() && now - lines_.front().queued > kMaxAge) lines_.pop_front();
    return lines_.empty() ? nullptr : &lines_.front();
}

void TakaroChatQueue::Pop()
{
    if (!lines_.empty()) lines_.pop_front();
}

void TakaroChatQueue::Clear() { lines_.clear(); }

#if defined(TAKARO_STARRUPTURE_WITH_GAME_SDK)
#include <cstring>
#include <intrin.h>
#include "SDK.hpp"
#include "plugin_helpers.h"

namespace
{
using Clock = std::chrono::steady_clock;

// Player states replicate about once a second; give every client time to receive a new one.
constexpr std::chrono::seconds kReplicationGrace{4};
// A server that sends under ever-changing names must not fill the world with actors.
constexpr size_t kMaxSenders = 8;

struct Sender
{
    SDK::ACrPlayerStateBase* actor = nullptr;
    int32_t objectIndex = -1;
    Clock::time_point created;
};

std::map<std::string, Sender> g_senders;
std::map<int32_t, Clock::time_point> g_firstSeen;
TakaroChatQueue g_queue;

bool Alive(const Sender& sender)
{
    return sender.actor && SDK::UObject::GObjects->GetByIndex(sender.objectIndex) == sender.actor;
}

SDK::ACrGameStateBase* GameState(SDK::UWorld* world)
{
    auto* state = world ? SDK::UGameplayStatics::GetGameState(world) : nullptr;
    if (!state || !state->IsA(SDK::ACrGameStateBase::StaticClass())) return nullptr;
    return static_cast<SDK::ACrGameStateBase*>(state);
}

bool HasCharacter(SDK::ACrGameStateBase* gameState, int32_t playerId)
{
    for (const auto& entry : gameState->PlayerProfessionStates)
        if (entry.PlayerId == playerId && static_cast<uint8_t>(entry.SelectedType) < 4) return true;
    return false;
}

// FUniqueNetIdWrapper is a vtable, then a shared pointer (object, reference controller) and the
// variant index at 0x18. The replication bytes behind it are rebuilt by the engine.
bool HasNetId(const SDK::APlayerState* state)
{
    const auto* raw = reinterpret_cast<const uint8_t*>(&state->UniqueID);
    return raw[0x18] == 0 && *reinterpret_cast<void* const*>(raw + 0x8) &&
        *reinterpret_cast<void* const*>(raw + 0x10);
}

void ShareNetId(SDK::APlayerState* target, const SDK::APlayerState* source)
{
    const auto* from = reinterpret_cast<const uint8_t*>(&source->UniqueID);
    auto* to = reinterpret_cast<uint8_t*>(&target->UniqueID);
    auto* controller = *reinterpret_cast<uint8_t* const*>(from + 0x10);
    _InterlockedIncrement(reinterpret_cast<volatile long*>(controller + 0x8));
    memcpy(to + 0x8, from + 0x8, 0x10);
    to[0x18] = from[0x18];
}

SDK::ACrPlayerStateBase* Spawn(SDK::UWorld* world, const std::string& name)
{
    SDK::FTransform origin{};
    origin.Rotation.W = 1.0;
    origin.Scale3D.X = origin.Scale3D.Y = origin.Scale3D.Z = 1.0;
    auto* actor = SDK::UGameplayStatics::BeginDeferredActorSpawnFromClass(world,
        SDK::ACrPlayerStateBase::StaticClass(), origin,
        SDK::ESpawnActorCollisionHandlingMethod::AlwaysSpawn, nullptr,
        SDK::ESpawnActorScaleMethod::MultiplyWithRoot);
    if (!actor) return nullptr;
    auto* state = static_cast<SDK::ACrPlayerStateBase*>(actor);
    // Set before the spawn finishes: the game state never adds an inactive player state.
    state->bIsInactive = true;
    SDK::UGameplayStatics::FinishSpawningActor(actor, origin, SDK::ESpawnActorScaleMethod::MultiplyWithRoot);
    // The engine frees this string with the actor, so the engine has to allocate it.
    const auto wide = UtfN::Utf8StringToUtf16String<std::wstring>(name);
    const SDK::FString ours(wide.c_str());
    const SDK::FString none(L"");
    state->PlayerNamePrivate = SDK::UKismetStringLibrary::Concat_StrStr(ours, none);
    return state;
}

// Returns the sender for this name, up to date, or null while there is nobody to borrow from.
Sender* Refresh(const std::string& name)
{
    auto* world = SDK::UWorld::GetWorld();
    auto* gameState = GameState(world);
    if (!gameState) return nullptr;

    const auto now = Clock::now();
    SDK::APlayerState* donor = nullptr;
    std::map<int32_t, Clock::time_point> seen;
    std::set<int32_t> drawable;
    for (auto* state : gameState->PlayerArray)
    {
        if (!state || !state->IsA(SDK::ACrPlayerStateBase::StaticClass())) continue;
        const auto found = g_firstSeen.find(state->PlayerId);
        seen.emplace(state->PlayerId, found == g_firstSeen.end() ? now : found->second);
        if (!HasNetId(state) || !HasCharacter(gameState, state->PlayerId)) continue;
        drawable.insert(state->PlayerId);
        if (!donor) donor = state;
    }
    g_firstSeen = std::move(seen);

    auto found = g_senders.find(name);
    if (found != g_senders.end() && !Alive(found->second))
    {
        g_senders.erase(found);
        found = g_senders.end();
    }
    if (!donor) return nullptr;
    // A client learns a player state's id only when the actor first reaches it, and a rejoining
    // player gets a new id. So a sender whose player left is replaced, never edited.
    if (found != g_senders.end() && !drawable.count(found->second.actor->PlayerId))
    {
        found->second.actor->K2_DestroyActor();
        g_senders.erase(found);
        found = g_senders.end();
    }
    if (found == g_senders.end())
    {
        if (g_senders.size() >= kMaxSenders) return nullptr;
        auto* actor = Spawn(world, name);
        if (!actor) return nullptr;
        ShareNetId(actor, donor);
        actor->PlayerId = donor->PlayerId;
        actor->ForceNetUpdate();
        found = g_senders.emplace(name, Sender{actor, actor->Index, now}).first;
        TAKARO_LOG_INFO("Chat sender created: %s, player id %d.", name.c_str(), donor->PlayerId);
    }
    return &found->second;
}

// The sender to use now, or null while some client could not draw its line.
SDK::ACrPlayerStateBase* ReadySender(const std::string& name)
{
    auto* sender = Refresh(name);
    if (!sender) return nullptr;
    const auto now = Clock::now();
    if (now - sender->created < kReplicationGrace) return nullptr;
    for (const auto& [playerId, firstSeen] : g_firstSeen)
        if (now - firstSeen < kReplicationGrace) return nullptr;
    return sender->actor;
}

void Flush(SDK::ACrGameStateBase* gameState)
{
    while (const auto* line = g_queue.Next(Clock::now()))
    {
        auto* sender = ReadySender(line->sender);
        if (!sender) return;
        const auto wide = UtfN::Utf8StringToUtf16String<std::wstring>(TakaroEscapeChatText(line->body));
        const SDK::FString message(wide.c_str());
        gameState->MulticastClientChatCommit(sender, message);
        g_queue.Pop();
    }
}
}

bool SendTakaroChat(const std::string& senderName, const std::string& body)
{
    auto* gameState = GameState(SDK::UWorld::GetWorld());
    if (!gameState) return false;
    // With nobody online there is nobody to show it to.
    if (gameState->PlayerArray.Num() == 0) return true;
    g_queue.Add(TakaroChatSenderName(senderName), body, Clock::now());
    Flush(gameState);
    return true;
}

void TickTakaroChat()
{
    auto* gameState = GameState(SDK::UWorld::GetWorld());
    if (!gameState) return;
    if (gameState->PlayerArray.Num() == 0) g_queue.Clear();
    Refresh("Takaro");
    Flush(gameState);
}

bool IsTakaroChatSender(const void* playerState)
{
    for (const auto& [name, sender] : g_senders)
        if (sender.actor == playerState) return true;
    return false;
}

void ResetTakaroChatSender()
{
    g_senders.clear();
    g_firstSeen.clear();
    g_queue.Clear();
}
#else
bool SendTakaroChat(const std::string&, const std::string&) { return false; }
void TickTakaroChat() {}
bool IsTakaroChatSender(const void*) { return false; }
void ResetTakaroChatSender() {}
#endif
