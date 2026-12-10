#include <windows.h>

#include "trampoline_window_guard.h"

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(module);
        // ModLoader installs its plugin event hooks right after it loads plugin DLLs,
        // so this is the last point before those trampolines are placed.
        TakaroTrampolineWindow::ReserveBelowMainImage();
    }
    return TRUE;
}
