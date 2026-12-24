#ifndef NOMINMAX
#define NOMINMAX
#endif
#include "netid.h"

#include <windows.h>

namespace native {

namespace {

bool Read(uint64_t addr, void* out, size_t n) {
    if (addr < 0x10000 || addr > 0x7FFFFFFFFFFFull) return false;
    SIZE_T got = 0;
    return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<LPCVOID>(addr), out, n, &got) && got == n;
}

}  // namespace

std::string ReadUniqueNetIdText(uint64_t replAddress) {
    // FUniqueNetIdRepl (UE 4.2x): { vtable, TSharedPtr<const FUniqueNetId> { Object, RefController }, ... }
    uint64_t repl[3] = {0, 0, 0};
    if (!Read(replAddress, repl, sizeof repl)) return std::string();
    const uint64_t object = repl[1];
    // FUniqueNetIdString: { vtable, TSharedFromThis { Object, RefController }, FString UniqueNetIdStr { Data, Num, Max } }
    struct {
        uint64_t vtable, weakObj, weakRef, data;
        int32_t num, max;
    } id{};
    if (!Read(object, &id, sizeof id)) return std::string();
    if (id.num < 2 || id.num > 128 || id.max < id.num) return std::string();
    std::wstring w((size_t)id.num, L'\0');
    if (!Read(id.data, &w[0], (size_t)id.num * sizeof(wchar_t))) return std::string();
    while (!w.empty() && w.back() == L'\0') w.pop_back();
    std::string out;
    for (wchar_t c : w) {
        if (c < 0x20 || c > 0x7E) return std::string();  // ids are printable ASCII
        out += (char)c;
    }
    return out;
}

}  // namespace native
