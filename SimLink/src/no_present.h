// The main loop's UI draw and Present (native version 20, opt-in, server only). With SIMLINK_NOPRESENT=1 in the
// process's environment SimLink rewrites one instruction window of the game's main loop at load, after checking its
// bytes, so the loop no longer draws its window tree or presents a frame. Without the variable nothing is written.
// The row and why: no_present_logic.h. See no_present.cpp.
#pragma once

#include <windows.h>

namespace simlink
{
namespace nopresent
{
enum CounterId : int
{
    CounterState = 0,  // install state | detail << 8 (sacs::PatchState values; detail = row index + 1)
    CounterSites = 1,  // rows written (1 when installed)
    CounterIds = 2,
};

// Called once from DllMain (process attach, TS3W.exe only), after sacs::Install. Off by default: only
// SIMLINK_NOPRESENT=1 turns it on; the kill switch sacs::Install found (SIMLINK_NOPATCH, SimLink.nopatch) covers it
// too. Never throws.
void Install(HMODULE self);

// ---- internal call (cdecl) ----
int __cdecl Counter(int which);
}  // namespace nopresent
}  // namespace simlink
