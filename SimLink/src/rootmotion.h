// The root-motion switch (native version 21, ). Unless the process is started with SIMLINK_ROOTMOTION=0,
// SimLink rewrites one branch of the animation step at load, after checking its bytes and pins, so that an object
// whose motion scale is 0 gets no root motion at all (translation and rotation); every other object is unchanged.
// RootMotion switches one object by id. The rows and why: rootmotion_logic.h. See rootmotion.cpp.
#pragma once

#include <windows.h>

#include <cstdint>

namespace simlink
{
namespace rootmotion
{
// Called once from DllMain (process attach, TS3W.exe only), after sacs::Install. The kill switch sacs::Install found
// (SIMLINK_NOPATCH, SimLink.nopatch) covers it too. Never throws.
void Install(HMODULE self);

// Started from DllMain after Install: registers RootMotion with Mono once its internal-call table exists, in every
// game, so a client (whose controller never asks for the full set) can switch its copies. Never throws.
void StartRegistrar(uintptr_t registrarVa, uintptr_t icallTableVa);

// ---- internal call (cdecl): SimsOnlineServerHost.SimLinkNative::RootMotion(ulong id, int mode) ----
int __cdecl RootMotion(uint64_t id, int mode);
}  // namespace rootmotion
}  // namespace simlink
