#include "trampoline_window_guard.h"

#ifdef _WIN32
#include <windows.h>
#endif

namespace TakaroTrampolineWindow
{
namespace
{
Report g_report;

std::uint64_t AlignDown(std::uint64_t value)
{
    return value / AllocationGranularity * AllocationGranularity;
}

std::uint64_t AlignUp(std::uint64_t value)
{
    return AlignDown(value + AllocationGranularity - 1);
}
} // namespace

Range WindowBelowImage(std::uint64_t imageBase)
{
    const std::uint64_t low = imageBase > MaxRel32Distance ? AlignDown(imageBase - MaxRel32Distance) : 0;
    return {low, imageBase - low};
}

std::vector<Range> PlanReservations(std::uint64_t imageBase, const std::vector<Range>& freeRegions)
{
    const Range window = WindowBelowImage(imageBase);
    const std::uint64_t windowEnd = window.start + window.size;
    std::vector<Range> plan;
    for (const Range& region : freeRegions)
    {
        const std::uint64_t regionEnd = region.start + region.size;
        if (region.size == 0 || regionEnd <= window.start || region.start >= windowEnd)
        {
            continue;
        }
        const std::uint64_t start = AlignUp(region.start > window.start ? region.start : window.start);
        const std::uint64_t end = AlignDown(regionEnd < windowEnd ? regionEnd : windowEnd);
        if (end > start)
        {
            plan.push_back({start, end - start});
        }
    }
    return plan;
}

const Report& LastReport()
{
    return g_report;
}

#ifdef _WIN32
void ReserveBelowMainImage()
{
    const auto imageBase = reinterpret_cast<std::uint64_t>(GetModuleHandleW(nullptr));
    if (imageBase == 0)
    {
        return;
    }
    const Range window = WindowBelowImage(imageBase);
    const std::uint64_t windowEnd = window.start + window.size;

    Report report;
    report.ran = true;
    // Another thread can map memory between the query and the reservation, so walk
    // the window again until a pass finds nothing left to reserve.
    for (int pass = 0; pass < 4; ++pass)
    {
        std::vector<Range> freeRegions;
        unsigned executable = 0;
        std::uint64_t cursor = window.start;
        while (cursor < windowEnd)
        {
            MEMORY_BASIC_INFORMATION info{};
            if (VirtualQuery(reinterpret_cast<const void*>(cursor), &info, sizeof(info)) == 0)
            {
                break;
            }
            const auto base = reinterpret_cast<std::uint64_t>(info.BaseAddress);
            if (info.State == MEM_FREE)
            {
                freeRegions.push_back({base, info.RegionSize});
            }
            else if (info.State == MEM_COMMIT && info.Type == MEM_PRIVATE &&
                     (info.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE)) != 0)
            {
                ++executable;
            }
            const std::uint64_t next = base + info.RegionSize;
            if (next <= cursor)
            {
                break;
            }
            cursor = next;
        }
        if (pass == 0)
        {
            report.executableAllocationsInWindow = executable;
        }

        const std::vector<Range> plan = PlanReservations(imageBase, freeRegions);
        if (plan.empty())
        {
            report.windowCovered = true;
            break;
        }
        for (const Range& range : plan)
        {
            if (VirtualAlloc(reinterpret_cast<void*>(range.start), static_cast<SIZE_T>(range.size), MEM_RESERVE,
                             PAGE_NOACCESS) != nullptr)
            {
                ++report.reservedRegions;
                report.reservedBytes += range.size;
            }
            else
            {
                ++report.failedReservations;
            }
        }
    }
    g_report = report;
}
#endif
} // namespace TakaroTrampolineWindow
