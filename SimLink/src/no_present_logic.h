// The main loop's draw-and-present skip, as a byte replacement. no_present.cpp writes it at load with
// SIMLINK_NOPRESENT=1 only; selftest.cpp (`simlink_selftest nopresent`) checks the row and the switch.
// Nothing here reads game memory.
//
// For the server game only: nobody watches its window. The game's main loop (MainLoop 0xECA960) runs, each pass, the
// game-state machine, every main-thread service (the render-system service that takes the frames the sim thread
// published, the CAS Sim builds, thumbnails, lot streaming, the script-thread handshake), then a render block, then
// the frame clock that hands the sim thread its time. In the render block, between the renderer's begin-frame and
// end-frame calls, one call (Frame_RenderAndPresent 0xEC9F00) begins the device scene, draws the UI window tree (the
// 3D scene window draws inside it), draws the overlay and presents. A guard just before it skips the call when a
// global at 0x11D1530 equals a register the loop holds at zero.
//
// The row: that guard's conditional jump becomes an unconditional one with the same displacement, so the call is
// never made. Begin-frame and end-frame still run (end-frame resets renderer lists every pass), and so do every
// service and the clock: the sim keeps its time and its builds. Without the Present the main loop has no wait of its
// own except the inactive-window idle, so a server with this row must keep SIMLINK_NOIDLE unset or its main thread
// spins. Pair it with the mod's scene-draw switch (tunable server.scene-draw-off), which stops the 3D frame jobs the
// begin-frame call still submits. Study: native_norender.md (2026-11-18), Q4 row A.
//
// The row pins the whole window from the guard's compare through the call it skips, so its check covers both.
// Addresses and bytes correspond to Steam 1.67.2.024037 TS3W.exe.
#pragma once

#include <cstddef>
#include <cstdint>

#include "chunk_reserve_logic.h"

namespace simlink
{
namespace nopresent
{
using chunkreserve::ByteReplace;

// 0xECAAEE: cmp dword [0x11d1530], edi / je 0xecab01 / mov ecx, [esp + 0x14] / push 1 / call 0xec9f00.
constexpr unsigned char kPresentGate[] = {0x39, 0x3D, 0x30, 0x15, 0x1D, 0x01, 0x74, 0x0B, 0x8B, 0x4C,
                                          0x24, 0x14, 0x6A, 0x01, 0xE8, 0xFF, 0xF3, 0xFF, 0xFF};
constexpr unsigned char kPresentGateNever[] = {0x39, 0x3D, 0x30, 0x15, 0x1D, 0x01, 0xEB, 0x0B, 0x8B, 0x4C,
                                               0x24, 0x14, 0x6A, 0x01, 0xE8, 0xFF, 0xF3, 0xFF, 0xFF};

constexpr ByteReplace kNoPresentReplaces[] = {
    {0x00ECAAEE, kPresentGate, kPresentGateNever, sizeof(kPresentGate)},
};
constexpr size_t kNoPresentCount = sizeof(kNoPresentReplaces) / sizeof(kNoPresentReplaces[0]);

static_assert(sizeof(kPresentGate) == sizeof(kPresentGateNever), "the replacement has its original's length");

// Opt-in: only SIMLINK_NOPRESENT=1 turns it on. `length` is what GetEnvironmentVariableW returned for the value: 0
// when the variable is not set or empty, the size it needs when the buffer is too small.
inline bool NoPresentWanted(const wchar_t* value, unsigned long length)
{
    return length == 1 && value[0] == L'1';
}
}  // namespace nopresent
}  // namespace simlink
