// The stall watch. What it records and why: stall_watch_logic.h. Nothing of the game is written: the two watch threads
// read a beat the mod stamps and send the game's window a WM_NULL, and at a stall they suspend one thread for the time
// of one copy of its registers and the top of its stack.
//
// While a thread is suspended the watch calls only SuspendThread's partners (GetThreadContext, VirtualQuery, a memcpy
// from the thread's own stack, ResumeThread): no heap, no loader, no log, so a thread stopped while it holds one of
// those locks cannot stop the watch. Module names are looked up after the resume.
#include "stall_watch.h"

#include <cstdint>
#include <cstring>

#include "gc_heap.h"
#include "sacs_patch.h"
#include "stall_watch_logic.h"

namespace simlink
{
bool RegistrarBytesMatch();  // sidecar.cpp: pins the build

namespace stallwatch
{
namespace
{
constexpr DWORD kSimPollMs = 20;
constexpr DWORD kMainPollMs = 100;
constexpr size_t kStackWords = 4096;  // 16 KB of the thread's stack from esp up

volatile LONG g_state = 0;
volatile LONG g_thresholdMs = 0;
volatile LONG g_beats = 0;
volatile LONG g_beatTick = 0;
volatile LONG g_simThread = 0;
volatile LONG g_mainThread = 0;
volatile LONG g_records = 0;
volatile LONG g_simStalls = 0;
volatile LONG g_mainStalls = 0;
volatile LONG g_simMaxMs = 0;
volatile LONG g_mainMaxMs = 0;
volatile LONG g_mainLatencyMaxMs = 0;
volatile LONG g_sampleFailures = 0;
volatile LONG g_watcherLate = 0;
volatile LONG g_mainProbes = 0;
volatile LONG g_windowFound = 0;
bool g_buildKnown = false;

int32_t g_words[kRecords][WordCount];

// TS3W.exe's executable sections, read once from its headers.
struct Range
{
    uintptr_t lo;
    uintptr_t hi;
};
Range g_code[8];
int g_codeCount = 0;

void ReadCodeRanges()
{
    __try
    {
        const unsigned char* base = reinterpret_cast<const unsigned char*>(GetModuleHandleW(nullptr));
        const IMAGE_DOS_HEADER* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (base == nullptr || dos->e_magic != IMAGE_DOS_SIGNATURE)
        {
            return;
        }

        const IMAGE_NT_HEADERS32* nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(base + dos->e_lfanew);
        if (nt->Signature != IMAGE_NT_SIGNATURE)
        {
            return;
        }

        const IMAGE_SECTION_HEADER* section = IMAGE_FIRST_SECTION(nt);
        for (WORD i = 0; i < nt->FileHeader.NumberOfSections && g_codeCount < 8; ++i)
        {
            if ((section[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) != 0)
            {
                const uintptr_t lo = reinterpret_cast<uintptr_t>(base) + section[i].VirtualAddress;
                g_code[g_codeCount].lo = lo + 8;  // AfterCall reads 7 bytes before the address
                g_code[g_codeCount].hi = lo + section[i].Misc.VirtualSize;
                ++g_codeCount;
            }
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        g_codeCount = 0;
    }
}

bool IsReturnAddress(uintptr_t value)
{
    for (int i = 0; i < g_codeCount; ++i)
    {
        if (value >= g_code[i].lo && value < g_code[i].hi)
        {
            return AfterCall(reinterpret_cast<const unsigned char*>(value));
        }
    }

    return false;
}

struct Sample
{
    bool taken;
    DWORD eip;
    int frames;
    DWORD frame[kFrames];
    bool inSimulate;
    ULONGLONG cpu100ns;  // the thread's kernel + user time at the sample
};

ULONGLONG ThreadCpu(HANDLE thread)
{
    FILETIME created, exited, kernel, user;
    if (!GetThreadTimes(thread, &created, &exited, &kernel, &user))
    {
        return 0;
    }

    return ((static_cast<ULONGLONG>(kernel.dwHighDateTime) << 32) | kernel.dwLowDateTime) +
           ((static_cast<ULONGLONG>(user.dwHighDateTime) << 32) | user.dwLowDateTime);
}

// eip and the return addresses on thread `tid`'s stack. `stack` is the caller's own buffer of kStackWords words (one
// per watch thread). The thread is suspended only between SuspendThread and ResumeThread below.
void Take(DWORD tid, DWORD* stack, Sample* out)
{
    std::memset(out, 0, sizeof(*out));
    if (tid == 0 || tid == GetCurrentThreadId())
    {
        return;
    }

    HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION, FALSE, tid);
    if (thread == nullptr)
    {
        InterlockedIncrement(&g_sampleFailures);
        return;
    }

    CONTEXT context = {};
    context.ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;
    size_t words = 0;
    bool got = false;
    if (SuspendThread(thread) != static_cast<DWORD>(-1))
    {
        if (GetThreadContext(thread, &context))
        {
            got = true;
            MEMORY_BASIC_INFORMATION info;
            if (VirtualQuery(reinterpret_cast<const void*>(static_cast<uintptr_t>(context.Esp)), &info, sizeof(info)) != 0 &&
                info.State == MEM_COMMIT && (info.Protect & (PAGE_GUARD | PAGE_NOACCESS)) == 0)
            {
                const uintptr_t end = reinterpret_cast<uintptr_t>(info.BaseAddress) + info.RegionSize;
                words = (end - context.Esp) / 4;
                if (words > kStackWords)
                {
                    words = kStackWords;
                }

                std::memcpy(stack, reinterpret_cast<const void*>(static_cast<uintptr_t>(context.Esp)), words * 4);
            }
        }

        ResumeThread(thread);
    }

    out->cpu100ns = ThreadCpu(thread);
    CloseHandle(thread);
    if (!got)
    {
        InterlockedIncrement(&g_sampleFailures);
        return;
    }

    out->taken = true;
    out->eip = context.Eip;
    for (size_t i = 0; i < words; ++i)
    {
        if (!IsReturnAddress(stack[i]))
        {
            continue;
        }

        if (g_buildKnown && InSimulate(stack[i]))
        {
            out->inSimulate = true;
        }

        if (out->frames < kFrames)
        {
            out->frame[out->frames++] = stack[i];
        }
    }
}

// The module that holds `address`: its base and the first 8 characters of its file name, lower case.
void ModuleOf(DWORD address, int32_t* rva, int32_t* name)
{
    *rva = 0;
    name[0] = 0;
    name[1] = 0;
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(static_cast<uintptr_t>(address)), &module) ||
        module == nullptr)
    {
        return;
    }

    *rva = static_cast<int32_t>(address - reinterpret_cast<uintptr_t>(module));
    wchar_t path[MAX_PATH];
    const DWORD length = GetModuleFileNameW(module, path, MAX_PATH);
    DWORD start = 0;
    for (DWORD i = 0; i < length; ++i)
    {
        if (path[i] == L'\\' || path[i] == L'/')
        {
            start = i + 1;
        }
    }

    char text[8] = {};
    for (DWORD i = 0; i < 8 && start + i < length; ++i)
    {
        const wchar_t c = path[start + i];
        text[i] = c >= L'A' && c <= L'Z' ? static_cast<char>(c - L'A' + 'a') : c < 128 ? static_cast<char>(c) : '?';
    }

    std::memcpy(name, text, sizeof(text));
}

void StoreSample(int32_t* record, int block, const Sample& sample)
{
    if (!sample.taken)
    {
        return;
    }

    record[block + kSampleEip] = static_cast<int32_t>(sample.eip);
    ModuleOf(sample.eip, &record[block + kSampleRva], &record[block + kSampleModule]);
    record[block + kSampleFrames] = sample.frames;
    for (int i = 0; i < sample.frames; ++i)
    {
        record[block + kSampleFrames + 1 + i] = static_cast<int32_t>(sample.frame[i]);
    }
}

void Max(volatile LONG* slot, LONG value)
{
    LONG seen = *slot;
    while (value > seen)
    {
        const LONG was = InterlockedCompareExchange(slot, value, seen);
        if (was == seen)
        {
            break;
        }

        seen = was;
    }
}

// A new record with both threads' first samples; returns its words. `stalled` is the thread the stall is about.
int32_t* Open(Kind kind, DWORD ageMs, bool watcherLate, DWORD* stack, Sample* stalled)
{
    const LONG seq = InterlockedIncrement(&g_records) - 1;
    int32_t* record = g_words[seq % kRecords];
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&record[WordSeq]), 0);
    std::memset(record, 0, sizeof(g_words[0]));

    FILETIME now;
    GetSystemTimeAsFileTime(&now);
    const ULONGLONG ticks = (static_cast<ULONGLONG>(now.dwHighDateTime) << 32) | now.dwLowDateTime;
    const ULONGLONG unixMs = (ticks - 116444736000000000ull) / 10000ull;
    record[WordKind] = kind;
    record[WordUnixSeconds] = static_cast<int32_t>(unixMs / 1000ull);
    record[WordMillis] = static_cast<int32_t>(unixMs % 1000ull);
    record[WordMs] = static_cast<int32_t>(ageMs);
    record[WordGcBefore] = gcheap::Counter(gcheap::CounterGcNo);
    record[WordGcAfter] = record[WordGcBefore];
    record[WordBusyMs] = -1;

    Sample sim;
    Sample main;
    Take(static_cast<DWORD>(g_simThread), stack, &sim);
    Take(static_cast<DWORD>(g_mainThread), stack, &main);
    StoreSample(record, WordSim, sim);
    StoreSample(record, WordMain, main);
    record[WordFlags] = FlagOpen | (sim.taken ? FlagSimSampled : 0) | (main.taken ? FlagMainSampled : 0) |
                        (sim.inSimulate ? FlagInSimulate : 0) | (watcherLate ? FlagWatcherLate : 0);
    *stalled = kind == KindSim ? sim : main;
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&record[WordSeq]), seq + 1);
    InterlockedIncrement(kind == KindSim ? &g_simStalls : &g_mainStalls);
    return record;
}

// The stalled thread's second sample, and the CPU time it used since the first.
void Second(int32_t* record, Kind kind, DWORD* stack, const Sample& first)
{
    Sample second;
    Take(static_cast<DWORD>(kind == KindSim ? g_simThread : g_mainThread), stack, &second);
    if (!second.taken)
    {
        return;
    }

    record[WordSecondEip] = static_cast<int32_t>(second.eip);
    const int frames = second.frames < kSecondFrames ? second.frames : kSecondFrames;
    record[WordSecondFrames] = frames;
    for (int i = 0; i < frames; ++i)
    {
        record[WordSecondFrames + 1 + i] = static_cast<int32_t>(second.frame[i]);
    }

    if (first.taken && second.cpu100ns >= first.cpu100ns)
    {
        record[WordBusyMs] = static_cast<int32_t>((second.cpu100ns - first.cpu100ns) / 10000ull);
    }

    record[WordFlags] |= FlagSecondSample;
}

void Close(int32_t* record, Kind kind, DWORD ms, bool gaveUp)
{
    record[WordMs] = static_cast<int32_t>(ms);
    record[WordGcAfter] = gcheap::Counter(gcheap::CounterGcNo);
    record[WordFlags] = (record[WordFlags] & ~FlagOpen) | (gaveUp ? FlagGaveUp : 0);
    Max(kind == KindSim ? &g_simMaxMs : &g_mainMaxMs, static_cast<LONG>(ms));
}

// The sim thread's watch: the beat's age against the limit.
DWORD WINAPI SimWatch(LPVOID)
{
    static DWORD stack[kStackWords];
    const DWORD limit = static_cast<DWORD>(g_thresholdMs);
    int32_t* record = nullptr;
    Sample first = {};
    bool second = false;
    bool waitForBeat = false;  // after a give-up: no new record until the beat moves
    DWORD stalledBeat = 0;
    DWORD openedAt = 0;
    DWORD previous = GetTickCount();
    for (;;)
    {
        Sleep(kSimPollMs);
        const DWORD now = GetTickCount();
        const bool late = now - previous >= limit / 2;
        previous = now;
        if (late)
        {
            InterlockedIncrement(&g_watcherLate);
        }

        if (g_beats == 0)
        {
            continue;
        }

        const DWORD beat = static_cast<DWORD>(g_beatTick);
        const DWORD age = now - beat;
        if (record == nullptr)
        {
            if (waitForBeat)
            {
                waitForBeat = beat == stalledBeat;
                continue;
            }

            if (static_cast<LONG>(age) >= static_cast<LONG>(limit))
            {
                stalledBeat = beat;
                openedAt = now;
                second = false;
                record = Open(KindSim, age, late, stack, &first);
            }

            continue;
        }

        if (beat != stalledBeat)
        {
            Close(record, KindSim, beat - stalledBeat, false);
            record = nullptr;
            continue;
        }

        record[WordMs] = static_cast<int32_t>(age);
        if (!second && now - openedAt >= kSecondSampleMs)
        {
            second = true;
            Second(record, KindSim, stack, first);
        }

        if (age >= kGiveUpMs)
        {
            Close(record, KindSim, age, true);
            record = nullptr;
            waitForBeat = true;
        }
    }
}

struct WindowSearch
{
    DWORD process;
    HWND visible;
    HWND any;
};

BOOL CALLBACK EachWindow(HWND window, LPARAM parameter)
{
    WindowSearch* search = reinterpret_cast<WindowSearch*>(parameter);
    DWORD process = 0;
    GetWindowThreadProcessId(window, &process);
    if (process != search->process || GetWindow(window, GW_OWNER) != nullptr)
    {
        return TRUE;
    }

    if (search->any == nullptr)
    {
        search->any = window;
    }

    if (IsWindowVisible(window))
    {
        search->visible = window;
        return FALSE;
    }

    return TRUE;
}

// The game's top-level window (a visible one first), and its thread as the main thread.
HWND FindGameWindow()
{
    WindowSearch search = {GetCurrentProcessId(), nullptr, nullptr};
    EnumWindows(&EachWindow, reinterpret_cast<LPARAM>(&search));
    const HWND window = search.visible != nullptr ? search.visible : search.any;
    if (window != nullptr)
    {
        const DWORD thread = GetWindowThreadProcessId(window, nullptr);
        if (thread != 0)
        {
            InterlockedExchange(&g_mainThread, static_cast<LONG>(thread));
        }
    }

    InterlockedExchange(&g_windowFound, window != nullptr ? 1 : 0);
    return window;
}

// The main thread's watch: a WM_NULL its message pump answers.
DWORD WINAPI MainWatch(LPVOID)
{
    static DWORD stack[kStackWords];
    const DWORD limit = static_cast<DWORD>(g_thresholdMs);
    HWND window = nullptr;
    DWORD previous = GetTickCount();
    for (;;)
    {
        Sleep(kMainPollMs);
        const DWORD began = GetTickCount();
        const bool late = began - previous >= limit / 2 + kMainPollMs;
        previous = began;
        if (window == nullptr || !IsWindow(window))
        {
            window = FindGameWindow();
            if (window == nullptr)
            {
                continue;
            }
        }

        DWORD_PTR answer = 0;
        InterlockedIncrement(&g_mainProbes);
        if (SendMessageTimeoutW(window, WM_NULL, 0, 0, SMTO_NORMAL, limit, &answer) != 0)
        {
            Max(&g_mainLatencyMaxMs, static_cast<LONG>(GetTickCount() - began));
            previous = GetTickCount();
            continue;
        }

        if (GetLastError() != ERROR_TIMEOUT)
        {
            window = nullptr;  // the window went away: look again
            previous = GetTickCount();
            continue;
        }

        Sample first = {};
        int32_t* record = Open(KindMain, GetTickCount() - began, late, stack, &first);
        bool second = false;
        bool answered = false;
        while (!answered && GetTickCount() - began < kGiveUpMs)
        {
            answered = SendMessageTimeoutW(window, WM_NULL, 0, 0, SMTO_NORMAL, kSecondSampleMs, &answer) != 0;
            if (!answered && GetLastError() != ERROR_TIMEOUT)
            {
                break;  // the window went away
            }

            record[WordMs] = static_cast<int32_t>(GetTickCount() - began);
            if (!answered && !second)
            {
                second = true;
                Second(record, KindMain, stack, first);
            }
        }

        Close(record, KindMain, GetTickCount() - began, !answered);
        previous = GetTickCount();
    }
}

bool Start(LPTHREAD_START_ROUTINE entry)
{
    HANDLE thread = CreateThread(nullptr, 64 * 1024, entry, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr);
    if (thread == nullptr)
    {
        return false;
    }

    SetThreadPriority(thread, THREAD_PRIORITY_ABOVE_NORMAL);  // it must run while the game's threads are busy
    CloseHandle(thread);
    return true;
}
}  // namespace

void Install(HMODULE)
{
    wchar_t value[8];
    const DWORD length = GetEnvironmentVariableW(L"SIMLINK_STALLWATCH", value, 8);
    const unsigned long limit = ThresholdWanted(value, length);
    if (limit == 0)
    {
        return;  // state 0: no thread
    }

    if ((sacs::PatchStateWord() & 0xFF) == sacs::PatchKillSwitch)
    {
        InterlockedExchange(&g_state, sacs::PatchKillSwitch);
        return;
    }

    InterlockedExchange(&g_thresholdMs, static_cast<LONG>(limit));
    InterlockedExchange(&g_mainThread, static_cast<LONG>(GetCurrentThreadId()));
    g_buildKnown = RegistrarBytesMatch();
    ReadCodeRanges();
    if (!Start(&SimWatch) || !Start(&MainWatch))
    {
        InterlockedExchange(&g_state, sacs::PatchException);
        return;
    }

    InterlockedExchange(&g_state, sacs::PatchInstalled);
}

int __cdecl Beat()
{
    if (g_state != sacs::PatchInstalled)
    {
        return static_cast<int>(g_state);
    }

    InterlockedExchange(&g_simThread, static_cast<LONG>(GetCurrentThreadId()));
    InterlockedExchange(&g_beatTick, static_cast<LONG>(GetTickCount()));
    InterlockedIncrement(&g_beats);
    return static_cast<int>(g_state);
}

int __cdecl Counter(int which)
{
    switch (which)
    {
    case CounterState:
        return static_cast<int>(g_state);
    case CounterThresholdMs:
        return static_cast<int>(g_thresholdMs);
    case CounterBeats:
        return static_cast<int>(g_beats);
    case CounterRecords:
        return static_cast<int>(g_records);
    case CounterSimStalls:
        return static_cast<int>(g_simStalls);
    case CounterMainStalls:
        return static_cast<int>(g_mainStalls);
    case CounterSimMaxMs:
        return static_cast<int>(g_simMaxMs);
    case CounterMainMaxMs:
        return static_cast<int>(g_mainMaxMs);
    case CounterBeatAgeMs:
        return g_beats == 0 ? -1 : static_cast<int>(GetTickCount() - static_cast<DWORD>(g_beatTick));
    case CounterMainLatencyMaxMs:
        return static_cast<int>(g_mainLatencyMaxMs);
    case CounterSimThread:
        return static_cast<int>(g_simThread);
    case CounterMainThread:
        return static_cast<int>(g_mainThread);
    case CounterSampleFailures:
        return static_cast<int>(g_sampleFailures);
    case CounterWatcherLate:
        return static_cast<int>(g_watcherLate);
    case CounterMainProbes:
        return static_cast<int>(g_mainProbes);
    case CounterWindowFound:
        return static_cast<int>(g_windowFound);
    default:
        return 0;
    }
}

int __cdecl RecordWord(int seq, int word)
{
    const LONG records = g_records;
    if (seq < 0 || seq >= records || seq < records - kRecords || word < 0 || word >= WordCount)
    {
        return 0;
    }

    const int32_t* record = g_words[seq % kRecords];
    return record[WordSeq] == seq + 1 ? record[word] : 0;
}
}  // namespace stallwatch
}  // namespace simlink
