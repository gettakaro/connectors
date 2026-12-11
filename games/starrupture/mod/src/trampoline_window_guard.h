#pragma once

#include <cstdint>
#include <vector>

// Keeps ModLoader hook trampolines out of the address window below the game exe.
//
// ModLoader (1.22.1 through 1.28.1) places each hook trampoline in the lowest free region it finds
// at or above (hook target - 2 GiB). When something has split the free space below
// the exe, that region sits almost 2 GiB below the target, so a RIP-relative
// instruction in the stolen prologue that points into the exe's data sections
// (for example the stack-cookie load in UWorld::EndPlay) can no longer be
// relocated. ModLoader logs that only at Debug level and installs the hook anyway,
// so the first call through the trampoline reads a wild address and the server
// crashes inside FEngineLoop::Init. Reserving every free region in that window
// before ModLoader installs its plugin event hooks leaves it the free space right
// above the image, where every RIP-relative reference stays in range.
namespace TakaroTrampolineWindow
{
constexpr std::uint64_t AllocationGranularity = 0x10000;
constexpr std::uint64_t MaxRel32Distance = 0x7FFFFFFF;

struct Range
{
    std::uint64_t start = 0;
    std::uint64_t size = 0;
};

// The window ModLoader may pick a trampoline from for any hook target inside the
// image: [align_down(imageBase - 2 GiB), imageBase).
Range WindowBelowImage(std::uint64_t imageBase);

// The granularity-aligned parts of the given free regions that lie inside the
// window below the image. Pure, so it can be tested off Windows.
std::vector<Range> PlanReservations(std::uint64_t imageBase, const std::vector<Range>& freeRegions);

struct Report
{
    bool ran = false;
    unsigned reservedRegions = 0;
    std::uint64_t reservedBytes = 0;
    unsigned failedReservations = 0;
    // True once a pass found no free space left in the window.
    bool windowCovered = false;
    // Executable private allocations already inside the window when the guard ran:
    // trampolines ModLoader placed there before this plugin was loaded.
    unsigned executableAllocationsInWindow = 0;
};

#ifdef _WIN32
// Reserves the window for the life of the process. Safe to call from DllMain.
void ReserveBelowMainImage();
#endif

const Report& LastReport();
} // namespace TakaroTrampolineWindow
