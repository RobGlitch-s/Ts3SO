// The pacing switches' pure parts (pacing.cpp): which values turn a switch on, the window-state bits, and the
// percentile the status reads. No Windows calls, so the selftest checks them.
//
// Why: Windows 11 may ignore a process's timer
// resolution request while its window is covered, minimized or hidden and it plays no sound. TS3W.exe's only request
// is timeBeginPeriod(1) on the audio mixer thread, and our client boxes mute an unfocused game (focusmute = 1), so an
// unfocused client's sleeps may round up to whole 15.6 ms ticks. The probe measures that; TIMERQOS opts out of it.
#pragma once

#include <algorithm>
#include <cstdint>

namespace simlink
{
namespace pacing
{
// The window the status reads over: the newest kWindow samples, one a second.
constexpr unsigned kWindow = 60;
// The render probe's rings (SIMLINK_RENDERPROBE): the newest publish intervals (about a minute at 30 a second), the
// newest late episodes, the newest poll intervals. Percentile copies at most kRing values.
constexpr unsigned kPublishRing = 2048;
constexpr unsigned kLateRing = 256;
constexpr unsigned kPollRing = 1024;
constexpr unsigned kRing = 2048;

// SetProcessInformation's ProcessPowerThrottling request (Windows SDK names, values fixed by the ABI): opt out of
// execution-speed throttling (EcoQoS) and of timer-resolution throttling. StateMask 0 means "never throttle these".
constexpr int kProcessPowerThrottling = 4;  // PROCESS_INFORMATION_CLASS::ProcessPowerThrottling
constexpr uint32_t kThrottlingVersion = 1;  // PROCESS_POWER_THROTTLING_CURRENT_VERSION
constexpr uint32_t kThrottleExecutionSpeed = 0x1;
constexpr uint32_t kThrottleIgnoreTimerResolution = 0x4;
constexpr uint32_t kQosControlMask = kThrottleExecutionSpeed | kThrottleIgnoreTimerResolution;
constexpr uint32_t kQosStateMask = 0;

// The TIMERQOS state (Counter 0).
enum QosState : int
{
    QosNotAttempted = 0,  // no SIMLINK_TIMERQOS=1
    QosInstalled = 1,     // SetProcessInformation took the request
    QosKillSwitch = 2,    // SIMLINK_NOPATCH / SimLink.nopatch: SimLink changes nothing
    QosMissing = 3,       // no SetProcessInformation in kernel32 (Wine, an old Windows)
    QosRefused = 4,       // the call failed: Counter 1 is GetLastError
};

// Window-state bits of one probe sample (Counter 5).
enum WindowBits : int
{
    WindowForeground = 1,  // the foreground window is this process's
    WindowVisible = 2,     // the game's window is visible (not hidden by --hide-clients)
    WindowIconic = 4,      // minimized
    WindowFound = 8,       // the game's top-level window was found
};

// The render probe's reading of the game (Steam 1.67 TS3W.exe, base 0x400000), each pinned by the bytes that use it
// (kRenderChecks in pacing.cpp): the FrameDatabase singleton [0x11CDD2C] and its publish write index +0x6C (mod 3, one
// step a publish); the service list [0x11CE3F4] (a ring of nodes, next at +0), whose RenderSystem service starts with
// vtable 0xFF7D84; that service's render clock at +0x25C, with the render time (float) at +4 and the late flag (byte) at
// +8. FrameDb_AdvanceRenderClock clears the flag on entry and sets it when the render time is clamped to the newest
// published frame: while it stays set, every Sim on screen holds still (a freeze, then a jump at the next publish).
constexpr uintptr_t kFrameDbGlobal = 0x011CDD2C;
constexpr uintptr_t kFrameDbWriteIndex = 0x6C;
constexpr uintptr_t kServiceListGlobal = 0x011CE3F4;
constexpr uint32_t kRenderServiceVtable = 0x00FF7D84;
constexpr uintptr_t kRenderClock = 0x25C;
constexpr uintptr_t kRenderClockTime = 0x4;
constexpr uintptr_t kRenderClockLate = 0x8;

// The render probe's state (Counter 11).
enum RenderState : int
{
    RenderOff = 0,
    RenderRunning = 1,
    RenderThreadFailed = 2,
    RenderBuildMismatch = 3,  // a pinned byte differs: another build, nothing read
    RenderWaiting = 4,        // the game's frame database or render service is not up yet
};

// "1" alone turns a switch on; anything else (unset, "0", longer values) leaves it off.
inline bool SwitchOn(const wchar_t* value, unsigned long length)
{
    return length == 1 && value[0] == L'1';
}

// The pct-th percentile (0..100, nearest rank, lower) of the first n values; 0 for none. Sorts a copy.
inline int32_t Percentile(const int32_t* values, unsigned n, unsigned pct)
{
    if (n == 0)
    {
        return 0;
    }

    static_assert(kWindow <= kRing && kPublishRing <= kRing && kLateRing <= kRing && kPollRing <= kRing, "ring");
    int32_t copy[kRing];
    const unsigned count = n < kRing ? n : kRing;
    std::copy(values, values + count, copy);
    std::sort(copy, copy + count);
    const unsigned rank = static_cast<unsigned>((static_cast<uint64_t>(count - 1) * (pct > 100 ? 100 : pct)) / 100);
    return copy[rank];
}
}  // namespace pacing
}  // namespace simlink
