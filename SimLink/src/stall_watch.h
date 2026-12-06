// The stall watch (native version 18, opt-in). With SIMLINK_STALLWATCH=<ms> in the process's environment SimLink
// starts two watch threads that record which of the game's threads stopped for that long and inside what: the sim
// thread by the mod's beat, the main thread by its window's answer. The game's code is not changed. Without the
// variable no thread is started. The record and why: stall_watch_logic.h. See stall_watch.cpp.
#pragma once

#include <windows.h>

namespace simlink
{
namespace stallwatch
{
// Called once from DllMain (process attach, TS3W.exe only), after sacs::Install: the calling thread is taken as the
// main thread until the game's window is found. Never throws.
void Install(HMODULE self);

// ---- internal calls (cdecl) ----
// The mod's pump tick, once a tick, on the sim thread: stamps the beat. Returns the state (CounterState).
int __cdecl Beat();
int __cdecl Counter(int which);
// One word of record `seq` (0 .. CounterRecords - 1; only the newest kRecords are kept): 0 for a record no longer
// kept, an unknown word, or a record whose WordSeq is not seq + 1 yet.
int __cdecl RecordWord(int seq, int word);
}  // namespace stallwatch
}  // namespace simlink
