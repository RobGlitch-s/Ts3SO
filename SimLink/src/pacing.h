// The pacing switches (native version 19, both opt-in, set in the game's environment at boot). Neither changes the
// game's code.
//   SIMLINK_TIMERQOS=1: the process opts out of Windows power throttling (execution speed and timer resolution), and
//     SimLink holds its own timeBeginPeriod(1) for the life of the process, so a covered, hidden or muted game keeps
//     its 1 ms timer.
//   SIMLINK_PACEPROBE=1: a thread times Sleep(1) and Sleep(10) once a second (QPC) with the window's state, so the
//     status shows the process's effective timer in each window state (focused, covered, hidden, minimized).
//   SIMLINK_RENDERPROBE=1: a thread reads the game's frame database and render clock about every millisecond (no code
//     written, no lock taken): the intervals between the sim's published frames, and each late episode (the render
//     clock held at the newest frame: every Sim on screen frozen until the next publish), with their lengths.
// The values and why: pacing_logic.h. See pacing.cpp.
#pragma once

#include <windows.h>

namespace simlink
{
namespace pacing
{
enum CounterId : int
{
    CounterQos = 0,          // QosState
    CounterQosError = 1,     // GetLastError when the request was refused, else 0
    CounterTimer = 2,        // 1: SimLink holds timeBeginPeriod(1); 0: not asked; negative: the call's error
    CounterProbe = 3,        // 0 off; 1 running; 2 its thread could not start
    CounterSamples = 4,      // probe samples taken
    CounterWindow = 5,       // the newest sample's WindowBits
    CounterSleep1P50 = 6,    // microseconds, over the newest kWindow samples
    CounterSleep1Max = 7,
    CounterSleep10P50 = 8,
    CounterSleep10Max = 9,
    CounterForegroundSamples = 10,  // of the newest kWindow samples, how many were in the foreground
    CounterRender = 11,             // RenderState
    CounterPublishes = 12,          // publishes seen (write index steps)
    CounterPublishP50 = 13,         // microseconds between publishes, over the newest kPublishRing
    CounterPublishP99 = 14,
    CounterPublishMax = 15,
    CounterLateEpisodes = 16,       // late episodes seen
    CounterLateP50 = 17,            // microseconds each lasted, over the newest kLateRing
    CounterLateP99 = 18,
    CounterLateMax = 19,
    CounterLatePerMille = 20,       // share of the probe's run spent late, per mille
    CounterPolls = 21,              // polls made
    CounterPollP99 = 22,            // microseconds between polls (the probe's own resolution), over kPollRing
    CounterIds = 23,
};

// Called once from DllMain (process attach, TS3W.exe only). Starts one thread when either switch is on; the calls
// that may load a DLL run on it, not under the loader lock. Never throws.
void Install(HMODULE self);

// ---- internal call (cdecl) ----
int __cdecl Counter(int which);
}  // namespace pacing
}  // namespace simlink
