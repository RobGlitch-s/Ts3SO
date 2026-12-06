// The inactive-window idle's byte replacement. no_idle.cpp writes it at load with SIMLINK_NOIDLE=1 only;
// selftest.cpp (`simlink_selftest noidle`) checks the row and the switch. Nothing here reads game memory.
//
// The game's main loop (MainLoop 0xECA960, one thread: services, the frame the sim published, render, Present and
// the frame clock) calls App_IdleIfNotForeground 0x5887A0 once a pass. That function asks for the foreground window
// and, when another process owns it, sleeps 10 ms. A dev stack runs three games and at most one window is in front, so
// the server and at least one client always take the sleep. The sim thread takes its step count from the time the
// main thread posts (MonoScriptHost_Simulate 0xD81840: steps = game time x 30, truncated), so a main loop that wakes
// in lumps hands the sim its ticks in lumps: 0 to 3 a pass.
//
// The gate: cmp byte [esp + 0x13], 0 / je +9 (skip the idle) / test bl, bl / jne +5 (skip) / call 0x5887A0. The je
// becomes a jmp, so the idle is never called: what the game's own NoInactiveIdle config key does. The row is the whole
// window through the call, so its check covers the call it skips.
//
// Addresses and bytes correspond to Steam 1.67.2.024037 TS3W.exe. The site and the replacement were
// first published by the sims3-modernization project (native/ts3native/fgrender.cpp, MIT licence, Copyright (c) 2026
// Rodney Pantonial and contributors, https://github.com/rodneypantonial/sims3-modernization); the code here is our own.
#pragma once

#include <cstddef>
#include <cstdint>

#include "chunk_reserve_logic.h"

namespace simlink
{
namespace noidle
{
using chunkreserve::ByteReplace;

// 0xECA9DD: cmp byte [esp + 0x13], 0 / je 0xeca9ed / test bl, bl / jne 0xeca9ed / call 0x5887a0.
constexpr unsigned char kIdleGate[] = {0x80, 0x7C, 0x24, 0x13, 0x00, 0x74, 0x09, 0x84,
                                       0xDB, 0x75, 0x05, 0xE8, 0xB3, 0xDD, 0x6B, 0xFF};
constexpr unsigned char kIdleGateNever[] = {0x80, 0x7C, 0x24, 0x13, 0x00, 0xEB, 0x09, 0x84,
                                            0xDB, 0x75, 0x05, 0xE8, 0xB3, 0xDD, 0x6B, 0xFF};

constexpr ByteReplace kNoIdleReplaces[] = {
    {0x00ECA9DD, kIdleGate, kIdleGateNever, sizeof(kIdleGate)},
};
constexpr size_t kNoIdleCount = sizeof(kNoIdleReplaces) / sizeof(kNoIdleReplaces[0]);

static_assert(sizeof(kIdleGate) == sizeof(kIdleGateNever), "the replacement has its original's length");

// Opt-in: only SIMLINK_NOIDLE=1 turns it on. `length` is what GetEnvironmentVariableW returned for the value: 0 when
// the variable is not set or empty, the size it needs when the buffer is too small.
inline bool NoIdleWanted(const wchar_t* value, unsigned long length)
{
    return length == 1 && value[0] == L'1';
}
}  // namespace noidle
}  // namespace simlink
