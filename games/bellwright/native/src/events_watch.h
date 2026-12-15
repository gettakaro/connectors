// Watches UE4SS's ProcessEvent hook for a few game functions that no Lua hook can see.
//
// A BlueprintImplementableEvent (such as MistCharacter:ReceiveStateChanged) is called through ProcessEvent, which a
// Lua RegisterHook on the native function does not see. UE4SS's C++ ProcessEvent pre-callback does. The callback
// costs up to WATCH_MAX 8-byte compares per ProcessEvent call; only a match does more: an optional one-byte filter
// on a parameter, then it records the path names of the context object and up to two object parameters for the
// Lua side.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

namespace native {

// fn: the function's address (UE4SS GetAddress); path: its expected path name (checked against fn); offA, offB:
// the offsets of two object parameters in the parameter block, or -1 for none; tag: names the watch in the
// recorded lines; filterOff, filterValue: when filterOff >= 0, only calls whose parameter byte at filterOff equals
// filterValue are recorded (an enum parameter such as a new state). Matching is by the function's FName, so a
// Blueprint override matches as well. Watching the same tag again with the same function keeps that watch.
bool EventWatchStart(uintptr_t fn, const std::wstring& path, int offA, int offB, const std::string& tag,
                     int filterOff, int filterValue, std::string* why);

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
// UObjectBase::NamePrivate in UE 4.27 and UE 5.x: vtable, ObjectFlags, InternalIndex, ClassPrivate, then the FName.
constexpr size_t NAME_OFFSET = 0x18;

}  // namespace native
