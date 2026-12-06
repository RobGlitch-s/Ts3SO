// The stall watch's switch, record layout and pure checks. stall_watch.cpp runs it with SIMLINK_STALLWATCH=<ms>;
// selftest.cpp (`simlink_selftest stallwatch`) checks what is here. Nothing here reads game memory.
//
// The question it answers (the whole-game freezes of 1 s and more on one client, the server's stalls): which thread
// stopped, and inside what. The game has two threads that matter. The sim thread runs MonoScriptHost_Simulate
// (0xD81840): scripts, routes, animation, and it publishes the frame the renderer shows. The main thread runs MainLoop
// (0xECA960): the message pump, services, render and Present. A freeze of the picture with the sim still ticking is
// the main thread; Sims standing still with the camera free is the sim thread; both at once is the process (a
// collection that stops the world, the machine).
//
// Two heartbeats, no code of the game changed:
//   sim:  the mod's pump tick calls SimLinkNative.StallBeat once a tick; no beat for <ms> is a sim stall.
//   main: a WM_NULL sent to the game's window with a timeout of <ms>; no answer is a main stall.
// At a stall the watch suspends the thread for the time of one copy (its registers and the top of its stack, no lock,
// heap or log while it is suspended), resumes it, and keeps eip and the return addresses found on the stack that lie in
// TS3W.exe's code after a call. It samples the stalled thread a second time 250 ms later, with the CPU time the thread
// used in between: a thread that used none was waiting, one that used all of it was working. Records are read
// through SimLinkNative.StallCounter / StallWord (scripts/stall_report.py names the addresses).
//
// The design follows the sims3-modernization project's stall sampler (native/ts3native/stallwatch.cpp, MIT License,
// Copyright (c) 2026 Rodney Pantonial and contributors, https://github.com/rodneypantonial/sims3-modernization): the
// suspend, copy, resume, scan order is theirs. Theirs watches the sim thread at 5 s from a hook in the Simulate loop;
// this one has a millisecond limit, a main-thread twin, a second sample and no hook. The code is ours.
#pragma once

#include <cstddef>
#include <cstdint>

namespace simlink
{
namespace stallwatch
{
constexpr unsigned long kDefaultMs = 300;  // SIMLINK_STALLWATCH=1
constexpr unsigned long kMinMs = 100;
constexpr unsigned long kMaxMs = 60000;
constexpr unsigned long kSecondSampleMs = 250;  // after the first sample
constexpr unsigned long kGiveUpMs = 60000;      // a stall is closed at this age (a load, a travel, a paused game)

// The limit in ms, 0 when off. `length` is what GetEnvironmentVariableW returned for the value: 0 when the variable is
// not set or empty, the size it needs when the buffer is too small (off). The value is a whole number of ms; 1 means
// the default; other values are held between kMinMs and kMaxMs; anything else is off.
inline unsigned long ThresholdWanted(const wchar_t* value, unsigned long length)
{
    if (length == 0 || length > 6)
    {
        return 0;
    }

    unsigned long ms = 0;
    for (unsigned long i = 0; i < length; ++i)
    {
        if (value[i] < L'0' || value[i] > L'9')
        {
            return 0;
        }

        ms = ms * 10 + static_cast<unsigned long>(value[i] - L'0');
    }

    if (ms == 0)
    {
        return 0;
    }

    if (ms == 1)
    {
        return kDefaultMs;
    }

    return ms < kMinMs ? kMinMs : ms > kMaxMs ? kMaxMs : ms;
}

// True when the bytes before `at` are a call instruction that ends at `at`: what a return address has before it.
// `before` points at `at`; the 7 bytes before it must be readable. call rel32 (E8), and call r/m32 (FF /2) in its
// 2, 3, 4, 6 and 7 byte forms.
inline bool AfterCall(const unsigned char* before)
{
    if (before[-5] == 0xE8)
    {
        return true;
    }

    const int lengths[] = {2, 3, 4, 6, 7};
    for (int length : lengths)
    {
        if (before[-length] == 0xFF && ((before[-length + 1] >> 3) & 7) == 2)
        {
            return true;
        }
    }

    return false;
}

// MonoScriptHost_Simulate's body: a return address in it on the sim thread's stack means the thread is inside an
// iteration (a script, a route, a collection), not in a load or a travel.
constexpr uintptr_t kSimulateLo = 0x00D81840;
constexpr uintptr_t kSimulateHi = 0x00D82110;

inline bool InSimulate(uintptr_t returnAddress)
{
    return returnAddress > kSimulateLo && returnAddress < kSimulateHi;
}

constexpr int kRecords = 64;      // the newest are kept
constexpr int kFrames = 16;       // return addresses kept of a thread's first sample
constexpr int kSecondFrames = 8;  // and of the stalled thread's second sample

enum Kind : int
{
    KindSim = 1,   // no beat from the mod's pump tick
    KindMain = 2,  // the game's window did not answer
};

enum Flag : int
{
    FlagOpen = 1,          // the stall has not ended yet (WordMs is its age so far)
    FlagInSimulate = 2,    // the sim thread's stack holds a return address inside MonoScriptHost_Simulate
    FlagSimSampled = 4,
    FlagMainSampled = 8,
    FlagSecondSample = 16,
    FlagGaveUp = 32,       // closed at kGiveUpMs, the thread had still not come back
    FlagWatcherLate = 64,  // the watch's own thread was not run for half the limit or more just before: the whole
                           // process (or the machine) stood still, not one thread
};

enum Word : int
{
    WordKind = 0,
    WordUnixSeconds = 1,  // when the stall was noticed, UTC
    WordMillis = 2,       // its millisecond part
    WordMs = 3,           // sim: the gap between the two beats around it; main: the time without an answer
    WordFlags = 4,
    WordGcBefore = 5,     // GC_gc_no when noticed (-1 unknown)
    WordGcAfter = 6,      // and when it ended: a difference means a collection ran inside the stall
    WordSim = 7,          // the sim thread's sample: eip, eip - its module's base, the module's name (8 chars in two
                          // words), the count of return addresses, then kFrames of them
    WordMain = WordSim + 5 + kFrames,
    WordSecondEip = WordMain + 5 + kFrames,  // the stalled thread 250 ms later
    WordSecondFrames = WordSecondEip + 1,    // the count, then kSecondFrames return addresses
    WordBusyMs = WordSecondFrames + 1 + kSecondFrames,  // CPU time the stalled thread used between the samples, -1
                                                         // when there was no second sample
    WordSeq = WordBusyMs + 1,  // the record's number + 1 once its first sample is in (0: not whole yet)
    WordCount = WordSeq + 1,
};

// Offsets inside a thread's sample block (WordSim, WordMain).
constexpr int kSampleEip = 0;
constexpr int kSampleRva = 1;
constexpr int kSampleModule = 2;  // two words
constexpr int kSampleFrames = 4;  // the count, then the addresses

enum CounterId : int
{
    CounterState = 0,        // 0 off, 1 running, 2 kill switch, 6 a thread could not be started
    CounterThresholdMs = 1,
    CounterBeats = 2,        // beats from the mod's pump tick
    CounterRecords = 3,      // stalls recorded so far (the newest kRecords are kept)
    CounterSimStalls = 4,
    CounterMainStalls = 5,
    CounterSimMaxMs = 6,
    CounterMainMaxMs = 7,
    CounterBeatAgeMs = 8,    // since the last beat, now
    CounterMainLatencyMaxMs = 9,  // the longest answer that came inside the limit
    CounterSimThread = 10,
    CounterMainThread = 11,
    CounterSampleFailures = 12,
    CounterWatcherLate = 13,
    CounterMainProbes = 14,
    CounterWindowFound = 15,
    CounterIds = 16,
};
}  // namespace stallwatch
}  // namespace simlink
