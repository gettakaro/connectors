#include "trampoline_window_guard.h"

#include <cassert>
#include <cstdint>
#include <vector>

using TakaroTrampolineWindow::PlanReservations;
using TakaroTrampolineWindow::Range;
using TakaroTrampolineWindow::WindowBelowImage;

int main()
{
    // Exe base of the crashing 2026-11-09 boot.
    const std::uint64_t base = 0x7FF650350000ull;
    const Range window = WindowBelowImage(base);
    assert(window.start == 0x7FF5D0350000ull);
    assert(window.start + window.size == base);

    // One free region spanning the whole window and beyond: reserve exactly the window.
    {
        const auto plan = PlanReservations(base, {{0x7FF000000000ull, base - 0x7FF000000000ull}});
        assert(plan.size() == 1);
        assert(plan[0].start == window.start && plan[0].size == window.size);
    }

    // The split layout of the crashing boot: something mapped low, free space above it.
    {
        const std::uint64_t taken = 0x7FF5DC480000ull;
        const auto plan = PlanReservations(base, {
            {0x7FF000000000ull, taken - 0x7FF000000000ull},
            {taken + 0x20000, base - (taken + 0x20000)},
        });
        assert(plan.size() == 2);
        assert(plan[0].start == window.start && plan[0].start + plan[0].size == taken);
        // The region the crashing trampoline (0x7FF5DC4A0000) came from is reserved.
        assert(plan[1].start == taken + 0x20000 && plan[1].start + plan[1].size == base);
    }

    // Unaligned free regions are trimmed to whole allocation-granularity blocks.
    {
        const auto plan = PlanReservations(base, {{0x7FF600001000ull, 0x2F000}});
        assert(plan.size() == 1);
        assert(plan[0].start == 0x7FF600010000ull && plan[0].size == 0x20000);
    }

    // Free space above the image or below the window is left alone, as are empty regions.
    {
        const auto plan = PlanReservations(base, {
            {base + 0x20000000, 0x100000},
            {0x7FF000000000ull, 0x100000},
            {0x7FF600000000ull, 0},
            {0x7FF600000000ull, 0x8000},
        });
        assert(plan.empty());
    }

    // An image that sits below 2 GiB gets a window starting at zero.
    {
        const Range low = WindowBelowImage(0x60000000ull);
        assert(low.start == 0 && low.size == 0x60000000ull);
        const Range classic = WindowBelowImage(0x140000000ull);
        assert(classic.start == 0xC0000000ull && classic.size == 0x80000000ull);
    }
    return 0;
}
