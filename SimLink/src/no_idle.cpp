// The inactive-window idle. Addresses and bytes come from a disassembly of the Steam 1.67.2.024037 TS3W.exe (image
// base 0x400000, no ASLR). The row's bytes are checked before anything is written. The row and why: no_idle_logic.h.
//
// Opt-in (SIMLINK_NOIDLE=1) until rides say what it does to tick evenness and to the machine's load: without the
// sleep a game whose window is not in front runs its main loop as fast as the one in front. Checked and installed on
// its own: a byte mismatch writes nothing. The tier 3 kill switch (SIMLINK_NOPATCH, SimLink.nopatch) covers it too.
// Written at load, before the main loop first runs.
#include "no_idle.h"

#include <cstring>

#include "no_idle_logic.h"
#include "sacs_patch.h"

namespace simlink
{
bool RegistrarBytesMatch();  // sidecar.cpp: pins the build

namespace noidle
{
namespace
{
volatile LONG g_state = sacs::PatchNotAttempted;
volatile LONG g_detail = 0;
volatile LONG g_sites = 0;

void SetState(sacs::PatchState state, LONG detail)
{
    InterlockedExchange(&g_detail, detail);
    InterlockedExchange(&g_state, state);
}

bool Wanted()
{
    wchar_t value[8];
    const DWORD length = GetEnvironmentVariableW(L"SIMLINK_NOIDLE", value, 8);
    return NoIdleWanted(value, length);
}

// Writes `bytes` over the row's window; false when its page could not be made writable.
bool WriteRow(const ByteReplace& row, const unsigned char* bytes)
{
    void* at = reinterpret_cast<void*>(row.va);
    DWORD old = 0;
    if (!VirtualProtect(at, row.length, PAGE_EXECUTE_READWRITE, &old))
    {
        return false;
    }

    std::memcpy(at, bytes, row.length);
    DWORD unused = 0;
    VirtualProtect(at, row.length, old, &unused);
    FlushInstructionCache(GetCurrentProcess(), at, row.length);
    return true;
}

void InstallChecked()
{
    if (!RegistrarBytesMatch())
    {
        SetState(sacs::PatchBuildMismatch, 0);
        return;
    }

    for (size_t i = 0; i < kNoIdleCount; ++i)
    {
        const ByteReplace& row = kNoIdleReplaces[i];
        if (std::memcmp(reinterpret_cast<const void*>(row.va), row.original, row.length) != 0)
        {
            SetState(sacs::PatchSiteMismatch, static_cast<LONG>(i + 1));
            return;
        }
    }

    for (size_t i = 0; i < kNoIdleCount; ++i)
    {
        if (!WriteRow(kNoIdleReplaces[i], kNoIdleReplaces[i].replacement))
        {
            for (size_t j = i; j-- > 0;)
            {
                WriteRow(kNoIdleReplaces[j], kNoIdleReplaces[j].original);  // all or none
            }

            InterlockedExchange(&g_sites, 0);
            SetState(sacs::PatchProtectFailed, static_cast<LONG>(i + 1));
            return;
        }

        InterlockedIncrement(&g_sites);
    }

    SetState(sacs::PatchInstalled, 0);
}
}  // namespace

void Install(HMODULE)
{
    if (!Wanted())
    {
        return;  // state 0, not attempted: the game's own idle
    }

    if ((sacs::PatchStateWord() & 0xFF) == sacs::PatchKillSwitch)
    {
        SetState(sacs::PatchKillSwitch, 0);
        return;
    }

    __try
    {
        InstallChecked();
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        SetState(sacs::PatchException, 0);
    }
}

int __cdecl Counter(int which)
{
    switch (which)
    {
    case CounterState:
        return static_cast<int>(g_state) | (static_cast<int>(g_detail) << 8);
    case CounterSites:
        return static_cast<int>(g_sites);
    default:
        return 0;
    }
}
}  // namespace noidle
}  // namespace simlink
