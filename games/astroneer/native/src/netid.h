// The engine's net id of a connected player (APlayerState::UniqueId, an FUniqueNetIdRepl), read as text.
// Astroneer keeps it out of reflection's reach (no UFUNCTION converts it), and for a Steam player it is the
// SteamID64 that Takaro matches players on. Every read goes through ReadProcessMemory on this process, so a
// layout that does not match answers "" instead of faulting; the caller validates the text it gets.
#pragma once
#include <cstdint>
#include <string>

namespace native {

// replAddress = PlayerState address + the UniqueId property offset (from reflection). "" when unreadable.
std::string ReadUniqueNetIdText(uint64_t replAddress);

}  // namespace native
