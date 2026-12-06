// The initobj size (native version 18, opt-in). With SIMLINK_INITOBJFIX=1 in the process's environment SimLink
// retargets the one call that sizes the interpreter's `initobj` at load, after checking its bytes, so `initobj` of a
// long, ulong, double (or an enum over one) zeroes its 8-byte slot and not 12 bytes: the store that zeroes a stack
// chunk's GC descriptor when the slot is the chunk's last. With SIMLINK_INITOBJFIX=w the call is
// retargeted, the sites that would change are counted and nothing changes. Without the variable nothing is written.
// The rule and the checks: initobj_fix_logic.h. See initobj_fix.cpp.
#pragma once

#include <windows.h>

namespace simlink
{
namespace initobj
{
enum CounterId : int
{
    CounterState = 0,    // install state | detail << 8 (sacs::PatchState values; detail = check index + 1)
    CounterMode = 1,     // 0 off, 1 fix, 2 watch
    CounterCalls = 2,    // `initobj` sites the transform sized through the retargeted call
    CounterOverwide = 3, // those whose EA size is larger than the slot (clamped when fixing, only counted watching)
    CounterTypes = 4,    // distinct classes among them, at most kTypesMax
    CounterIds = 5,
    // from kTypeWordBase (16): the type record's words, kTypeWords a class
};

// Called once from DllMain (process attach, TS3W.exe only), after sacs::Install and before the script host transforms
// a method. Off by default; the kill switch sacs::Install found (SIMLINK_NOPATCH, SimLink.nopatch) covers it too.
// Never throws.
void Install(HMODULE self);

// ---- internal call (cdecl) ----
int __cdecl Counter(int which);
}  // namespace initobj
}  // namespace simlink
