// Watches UE4SS's ProcessEvent hook for one event function, for game events that no Lua hook can see.
//
// A Blueprint-implementable event (such as HCharacterBase:K2_OnBeforeRealDeadOnServer, which the server calls for
// every character that dies) is called by C++ through ProcessEvent, but UE4SS's Lua RegisterHook can only hook it
// through its script-VM hooks, which crash this engine build and are turned off. UE4SS's C++ ProcessEvent
// pre-callback does see the call. The callback costs one 8-byte compare per ProcessEvent call; only a match does
// more: it records the path names of the context object and two object parameters for the Lua side.
#pragma once
#include <cstdint>
#include <string>

namespace native {

// fn: the event function's address (UE4SS GetAddress); path: its expected path name (checked against fn);
// offA, offB: the offsets of the two object parameters in the parameter block. Matching is by the function's
// FName, so a Blueprint override of the event matches as well. Calling it again replaces the watch.
bool EventWatchStart(uintptr_t fn, const std::wstring& path, int offA, int offB, std::string* why);

// The calls recorded since the last take: one line each, "context\tparamA\tparamB" (UTF-8 path names, empty for
// a null object). At most EVENT_WATCH_MAX lines are kept; the rest are counted in EventWatchDropped().
std::string EventWatchTake();
uint64_t EventWatchDropped();

constexpr size_t EVENT_WATCH_MAX = 64;
// UObjectBase::NamePrivate in UE 4.27: vtable, ObjectFlags, InternalIndex, ClassPrivate, then the FName.
constexpr size_t NAME_OFFSET = 0x18;

}  // namespace native
