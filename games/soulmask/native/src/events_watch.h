// Watches UE4SS's ProcessEvent hook for a few game functions that no Lua hook can see.
//
// A Blueprint override of an event (such as BP_PlayerBase_C:OnHandleDamageOnServer) and a NetMulticast RPC are
// called through ProcessEvent, but UE4SS's Lua RegisterHook can only hook them through its script-VM hooks, which
// crash this engine build and are turned off. UE4SS's C++ ProcessEvent pre-callback does see the calls. The
// callback costs up to WATCH_MAX 8-byte compares per ProcessEvent call; only a match does more: it records the
// path names of the context object and up to two object parameters for the Lua side.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

namespace native {

// fn: the function's address (UE4SS GetAddress); path: its expected path name (checked against fn); offA, offB:
// the offsets of two object parameters in the parameter block, or -1 for none; tag: names the watch in the
// recorded lines. Matching is by the function's FName, so a Blueprint override matches as well. Watching the same
// tag again replaces that watch.
bool EventWatchStart(uintptr_t fn, const std::wstring& path, int offA, int offB, const std::string& tag,
                     std::string* why);

// Restricts a watch to calls whose context object is one of these addresses (at most CONTEXT_MAX; an empty list
// records nothing). A watch starts unrestricted. Used to record damage to player characters only.
bool EventWatchContexts(const std::string& tag, const std::vector<uintptr_t>& contexts, std::string* why);

// The calls recorded since the last take: one line each, "tag\tcontext\tparamA\tparamB" (UTF-8 path names,
// empty for a null object). At most EVENT_WATCH_MAX lines are kept; the rest are counted in EventWatchDropped().
std::string EventWatchTake();
uint64_t EventWatchDropped();

constexpr size_t EVENT_WATCH_MAX = 256;
constexpr size_t WATCH_MAX = 4;
constexpr size_t CONTEXT_MAX = 128;
// UObjectBase::NamePrivate in UE 4.27: vtable, ObjectFlags, InternalIndex, ClassPrivate, then the FName.
constexpr size_t NAME_OFFSET = 0x18;

}  // namespace native
