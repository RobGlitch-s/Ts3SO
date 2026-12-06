// The pacing switches: SIMLINK_TIMERQOS=1 (timer and power-throttling opt-out) and SIMLINK_PACEPROBE=1 (the
// effective timer in each window state). The values and why: pacing_logic.h.
//
// Both are looked up by name at run time (GetProcAddress), so a host without them (Wine on the rig, an old Windows)
// reports "missing" instead of failing to load SimLink. The kill switch (SIMLINK_NOPATCH, SimLink.nopatch) covers
// TIMERQOS; the probe only reads.
#include "pacing.h"

#include <cstring>

#include "pacing_logic.h"
#include "sacs_patch.h"
#include "site_digest.h"

namespace simlink
{
bool RegistrarBytesMatch();  // sidecar.cpp: pins the build

namespace pacing
{
namespace
{
volatile LONG g_qos = QosNotAttempted;
volatile LONG g_qosError = 0;
volatile LONG g_timer = 0;
volatile LONG g_probe = 0;
volatile LONG g_samples = 0;
volatile LONG g_window = 0;
// The newest kWindow samples (slot = sample % kWindow). A reader may see one slot mid-write: a diagnostic, not a gate.
int32_t g_sleep1[kWindow];
int32_t g_sleep10[kWindow];
int32_t g_states[kWindow];
bool g_wantQos = false;
bool g_wantProbe = false;
bool g_wantRender = false;

volatile LONG g_render = RenderOff;
volatile LONG g_publishes = 0;
volatile LONG g_lateEpisodes = 0;
volatile LONG g_latePerMille = 0;
volatile LONG g_polls = 0;
int32_t g_publishGaps[kPublishRing];
int32_t g_lateLengths[kLateRing];
int32_t g_pollGaps[kPollRing];

// Pinned build verification digests (128-bit SiteDigest) for each value the render probe reads (pacing_logic.h);
// all must match before it reads anything.
struct Pin
{
    uintptr_t va;
    size_t length;
    SiteDigest digest;
};

const Pin kRenderChecks[] = {
    {0x005934C0, 6, {0xB535AE66E1FFE2D5ULL, 0x55B4D3DFA165EE87ULL}},  // FrameDb_Get: mov eax, [0x11CDD2C]; ret
    {0x00593633, 3, {0x91B1BAE67ED263E7ULL, 0x6DD4BB29E7328485ULL}},  // FrameDb_PublishFrame: mov [esi+0x6C], eax
    {0x006E3C61, 6, {0xD911E9E4727D6FD4ULL, 0xAE89843DC1402679ULL}},  // RenderSystemService_Create: mov edi, [0x11CE3F4]
    {0x006E3CA9, 6, {0xF19484907FE78824ULL, 0x9ECB9688825F3512ULL}},  // the service's vtable 0xFF7D84
    {0x006E364A, 6, {0xA9BEC3EFF0DE985DULL, 0xDF2DB161CD6CF615ULL}},  // RenderSystemService_Update: lea ecx, [edi+0x25C]
    {0x006936A3, 5, {0x5DFE739C2D8298A2ULL, 0x2C00317236178BA2ULL}},  // AdvanceRenderClock: movss [ecx+4], xmm0 (render time)
    {0x00693671, 4, {0x6BB7A49E19C0D229ULL, 0x7868F07E2890037CULL}},  // AdvanceRenderClock: mov byte [ecx+8], 0 (late cleared)
    {0x0069371C, 4, {0xA66CEAEDE8C3DEA7ULL, 0x7868F17E2890052FULL}},  // AdvanceRenderClock: mov byte [ecx+8], 1 (late set)
};

struct ThrottlingState
{
    ULONG Version;
    ULONG ControlMask;
    ULONG StateMask;
};

typedef BOOL(WINAPI* SetProcessInformationFn)(HANDLE, int, LPVOID, DWORD);
typedef UINT(WINAPI* TimeBeginPeriodFn)(UINT);

bool Wanted(const wchar_t* name)
{
    wchar_t value[8];
    const DWORD length = GetEnvironmentVariableW(name, value, 8);
    return SwitchOn(value, length);
}

void ApplyQos()
{
    if ((sacs::PatchStateWord() & 0xFF) == sacs::PatchKillSwitch)
    {
        InterlockedExchange(&g_qos, QosKillSwitch);
        return;
    }

    HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
    SetProcessInformationFn set =
        kernel == nullptr ? nullptr
                          : reinterpret_cast<SetProcessInformationFn>(GetProcAddress(kernel, "SetProcessInformation"));
    if (set == nullptr)
    {
        InterlockedExchange(&g_qos, QosMissing);
    }
    else
    {
        ThrottlingState state = {kThrottlingVersion, kQosControlMask, kQosStateMask};
        if (set(GetCurrentProcess(), kProcessPowerThrottling, &state, sizeof(state)))
        {
            InterlockedExchange(&g_qos, QosInstalled);
        }
        else
        {
            InterlockedExchange(&g_qosError, static_cast<LONG>(GetLastError()));
            InterlockedExchange(&g_qos, QosRefused);
        }
    }

    // Held for the life of the process (never timeEndPeriod): the game's own request lives on the audio thread.
    HMODULE winmm = LoadLibraryW(L"winmm.dll");
    TimeBeginPeriodFn begin =
        winmm == nullptr ? nullptr : reinterpret_cast<TimeBeginPeriodFn>(GetProcAddress(winmm, "timeBeginPeriod"));
    if (begin == nullptr)
    {
        InterlockedExchange(&g_timer, -1000);
        return;
    }

    const UINT result = begin(1);
    InterlockedExchange(&g_timer, result == 0 ? 1 : -static_cast<LONG>(result));
}

struct FindArg
{
    DWORD pid;
    HWND found;
};

// The game's top-level, unowned window; a visible one is preferred over a hidden helper window.
BOOL CALLBACK FindMain(HWND window, LPARAM param)
{
    FindArg* arg = reinterpret_cast<FindArg*>(param);
    DWORD pid = 0;
    GetWindowThreadProcessId(window, &pid);
    if (pid != arg->pid || GetWindow(window, GW_OWNER) != nullptr)
    {
        return TRUE;
    }

    arg->found = window;
    return IsWindowVisible(window) ? FALSE : TRUE;
}

int32_t TimedSleepMicros(DWORD ms, const LARGE_INTEGER& frequency)
{
    LARGE_INTEGER start;
    LARGE_INTEGER end;
    QueryPerformanceCounter(&start);
    Sleep(ms);
    QueryPerformanceCounter(&end);
    return static_cast<int32_t>(((end.QuadPart - start.QuadPart) * 1000000LL) / frequency.QuadPart);
}

int32_t WindowState(HWND& window, DWORD pid)
{
    if (window == nullptr || !IsWindow(window))
    {
        FindArg arg = {pid, nullptr};
        EnumWindows(FindMain, reinterpret_cast<LPARAM>(&arg));
        window = arg.found;
    }

    int32_t state = 0;
    HWND foreground = GetForegroundWindow();
    DWORD foregroundPid = 0;
    if (foreground != nullptr)
    {
        GetWindowThreadProcessId(foreground, &foregroundPid);
    }

    if (foregroundPid == pid)
    {
        state |= WindowForeground;
    }

    if (window != nullptr)
    {
        state |= WindowFound;
        state |= IsWindowVisible(window) ? WindowVisible : 0;
        state |= IsIconic(window) ? WindowIconic : 0;
    }

    return state;
}

void Probe()
{
    LARGE_INTEGER frequency;
    if (!QueryPerformanceFrequency(&frequency) || frequency.QuadPart == 0)
    {
        InterlockedExchange(&g_probe, 2);
        return;
    }

    const DWORD pid = GetCurrentProcessId();
    HWND window = nullptr;
    unsigned sample = 0;
    for (;;)
    {
        Sleep(1000);
        const int32_t state = WindowState(window, pid);
        const int32_t sleep1 = TimedSleepMicros(1, frequency);
        const int32_t sleep10 = TimedSleepMicros(10, frequency);
        const unsigned slot = sample % kWindow;
        g_sleep1[slot] = sleep1;
        g_sleep10[slot] = sleep10;
        g_states[slot] = state;
        ++sample;
        InterlockedExchange(&g_window, state);
        InterlockedIncrement(&g_samples);
    }
}

DWORD WINAPI Worker(LPVOID)
{
    __try
    {
        if (g_wantQos)
        {
            ApplyQos();
        }

        if (g_wantProbe)
        {
            Probe();
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        InterlockedExchange(&g_probe, 2);
    }

    return 0;
}

bool RenderPinsMatch()
{
    if (!RegistrarBytesMatch())
    {
        return false;
    }

    for (const Pin& pin : kRenderChecks)
    {
        if (!SiteDigestMatches(pin.va, pin.length, pin.digest))
        {
            return false;
        }
    }

    return true;
}

// The RenderSystem service: the service list's node whose pointer fields include an object starting with its vtable.
// 0 while the list or the service is not built yet. Reads only; a fault reads as not found.
// One guarded 32-bit read: false when the address faults. Each read has its own guard, so one bad word (a node's hash
// key looks like a pointer) does not end a whole search.
bool ReadWord(uintptr_t address, uintptr_t& value)
{
    __try
    {
        value = *reinterpret_cast<const volatile uintptr_t*>(address);
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return false;
    }
}

// The service list is a ring of nodes: next at +0, previous at +4, the service at +8, its key (a hash) at +0xC. The
// RenderSystem service is the one whose first word is kRenderServiceVtable. +8 is tried first; the other words up to
// +0x20 only in case another build moves the slot. 0 when the list is not up or holds no such service.
uintptr_t FindRenderService()
{
    uintptr_t list = 0;
    if (!ReadWord(kServiceListGlobal, list) || list == 0)
    {
        return 0;
    }

    uintptr_t node = 0;
    if (!ReadWord(list, node))
    {
        return 0;
    }

    static const uintptr_t kOffsets[] = {8, 4, 0xC, 0x10, 0x14, 0x18, 0x1C, 0x20};
    for (int hops = 0; node != 0 && node != list && hops < 512; ++hops)
    {
        for (uintptr_t off : kOffsets)
        {
            uintptr_t candidate = 0;
            uintptr_t vtable = 0;
            if (ReadWord(node + off, candidate) && candidate > 0x10000 && ReadWord(candidate, vtable)
                && static_cast<uint32_t>(vtable) == kRenderServiceVtable)
            {
                return candidate;
            }
        }

        if (!ReadWord(node, node))
        {
            return 0;
        }
    }

    return 0;
}

// One read of the frame database's write index and the render clock's late flag; false on a fault.
bool ReadFrame(uintptr_t service, LONG& writeIndex, bool& late)
{
    __try
    {
        const uintptr_t db = *reinterpret_cast<const uintptr_t*>(kFrameDbGlobal);
        if (db == 0)
        {
            return false;
        }

        writeIndex = *reinterpret_cast<const volatile LONG*>(db + kFrameDbWriteIndex);
        late = *reinterpret_cast<const volatile unsigned char*>(service + kRenderClock + kRenderClockLate) != 0;
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return false;
    }
}

int32_t Micros(LONGLONG ticks, const LARGE_INTEGER& frequency)
{
    const LONGLONG us = (ticks * 1000000LL) / frequency.QuadPart;
    return us > 0x7FFFFFFF ? 0x7FFFFFFF : static_cast<int32_t>(us);
}

bool FrameDbUp()
{
    __try
    {
        return *reinterpret_cast<const uintptr_t*>(kFrameDbGlobal) != 0;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return false;
    }
}

// About every millisecond on a high-resolution waitable timer (its own wait is not coarsened with the process timer):
// a publish is a step of the write index (each publish moves it by one; a missed step would need three publishes in
// one poll), a late episode runs from the flag's rise to its fall.
DWORD WINAPI RenderWorker(LPVOID)
{
    LARGE_INTEGER frequency;
    if (!QueryPerformanceFrequency(&frequency) || frequency.QuadPart == 0)
    {
        InterlockedExchange(&g_render, RenderThreadFailed);
        return 0;
    }

    if (!RenderPinsMatch())
    {
        InterlockedExchange(&g_render, RenderBuildMismatch);
        return 0;
    }

    // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION (Windows 10 1803+); a plain timer where it is refused (Wine).
    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, 0x00000002, TIMER_ALL_ACCESS);
    if (timer == nullptr)
    {
        timer = CreateWaitableTimerExW(nullptr, nullptr, 0, TIMER_ALL_ACCESS);
    }

    InterlockedExchange(&g_render, RenderWaiting);
    uintptr_t service = 0;
    while (service == 0)
    {
        Sleep(1000);
        if (FrameDbUp())
        {
            service = FindRenderService();
        }
    }

    InterlockedExchange(&g_render, RenderRunning);
    LARGE_INTEGER start;
    LARGE_INTEGER last;
    QueryPerformanceCounter(&start);
    last = start;
    LONGLONG lastPublish = 0;
    LONGLONG lateSince = 0;
    LONGLONG lateTotal = 0;
    LONG lastIndex = -1;
    unsigned publishes = 0;
    unsigned episodes = 0;
    unsigned polls = 0;
    for (;;)
    {
        if (timer != nullptr)
        {
            LARGE_INTEGER due;
            due.QuadPart = -10000LL;  // 1 ms, relative, in 100 ns units
            SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE);
            WaitForSingleObject(timer, 50);
        }
        else
        {
            Sleep(1);
        }

        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        g_pollGaps[polls % kPollRing] = Micros(now.QuadPart - last.QuadPart, frequency);
        last = now;
        ++polls;
        InterlockedExchange(&g_polls, static_cast<LONG>(polls));

        LONG index = 0;
        bool late = false;
        if (!ReadFrame(service, index, late))
        {
            continue;
        }

        if (index != lastIndex)
        {
            if (lastIndex >= 0 && lastPublish != 0)
            {
                g_publishGaps[publishes % kPublishRing] = Micros(now.QuadPart - lastPublish, frequency);
                ++publishes;
                InterlockedExchange(&g_publishes, static_cast<LONG>(publishes));
            }

            lastPublish = now.QuadPart;
            lastIndex = index;
        }

        if (late && lateSince == 0)
        {
            lateSince = now.QuadPart;
        }
        else if (!late && lateSince != 0)
        {
            lateTotal += now.QuadPart - lateSince;
            g_lateLengths[episodes % kLateRing] = Micros(now.QuadPart - lateSince, frequency);
            ++episodes;
            InterlockedExchange(&g_lateEpisodes, static_cast<LONG>(episodes));
            lateSince = 0;
        }

        const LONGLONG run = now.QuadPart - start.QuadPart;
        if (run > 0)
        {
            InterlockedExchange(&g_latePerMille, static_cast<LONG>((lateTotal * 1000LL) / run));
        }
    }
}

unsigned HeldOf(volatile LONG& count, unsigned ring)
{
    const LONG n = count;
    return n <= 0 ? 0u : (static_cast<unsigned>(n) < ring ? static_cast<unsigned>(n) : ring);
}

unsigned Held()
{
    const LONG samples = g_samples;
    return samples <= 0 ? 0u : (static_cast<unsigned>(samples) < kWindow ? static_cast<unsigned>(samples) : kWindow);
}
}  // namespace

void Install(HMODULE)
{
    g_wantQos = Wanted(L"SIMLINK_TIMERQOS");
    g_wantProbe = Wanted(L"SIMLINK_PACEPROBE");
    g_wantRender = Wanted(L"SIMLINK_RENDERPROBE");
    if (g_wantRender)
    {
        HANDLE render =
            CreateThread(nullptr, 64 * 1024, RenderWorker, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr);
        if (render == nullptr)
        {
            InterlockedExchange(&g_render, RenderThreadFailed);
        }
        else
        {
            CloseHandle(render);
        }
    }

    if (!g_wantQos && !g_wantProbe)
    {
        return;  // no thread, nothing asked of Windows
    }

    if (g_wantProbe)
    {
        InterlockedExchange(&g_probe, 1);
    }

    HANDLE thread = CreateThread(nullptr, 64 * 1024, Worker, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr);
    if (thread == nullptr)
    {
        InterlockedExchange(&g_probe, g_wantProbe ? 2 : 0);
        return;
    }

    CloseHandle(thread);
}

int __cdecl Counter(int which)
{
    switch (which)
    {
    case CounterQos:
        return static_cast<int>(g_qos);
    case CounterQosError:
        return static_cast<int>(g_qosError);
    case CounterTimer:
        return static_cast<int>(g_timer);
    case CounterProbe:
        return static_cast<int>(g_probe);
    case CounterSamples:
        return static_cast<int>(g_samples);
    case CounterWindow:
        return static_cast<int>(g_window);
    case CounterSleep1P50:
        return Percentile(g_sleep1, Held(), 50);
    case CounterSleep1Max:
        return Percentile(g_sleep1, Held(), 100);
    case CounterSleep10P50:
        return Percentile(g_sleep10, Held(), 50);
    case CounterSleep10Max:
        return Percentile(g_sleep10, Held(), 100);
    case CounterForegroundSamples:
    {
        const unsigned held = Held();
        int count = 0;
        for (unsigned i = 0; i < held; ++i)
        {
            count += (g_states[i] & WindowForeground) != 0 ? 1 : 0;
        }

        return count;
    }
    case CounterRender:
        return static_cast<int>(g_render);
    case CounterPublishes:
        return static_cast<int>(g_publishes);
    case CounterPublishP50:
        return Percentile(g_publishGaps, HeldOf(g_publishes, kPublishRing), 50);
    case CounterPublishP99:
        return Percentile(g_publishGaps, HeldOf(g_publishes, kPublishRing), 99);
    case CounterPublishMax:
        return Percentile(g_publishGaps, HeldOf(g_publishes, kPublishRing), 100);
    case CounterLateEpisodes:
        return static_cast<int>(g_lateEpisodes);
    case CounterLateP50:
        return Percentile(g_lateLengths, HeldOf(g_lateEpisodes, kLateRing), 50);
    case CounterLateP99:
        return Percentile(g_lateLengths, HeldOf(g_lateEpisodes, kLateRing), 99);
    case CounterLateMax:
        return Percentile(g_lateLengths, HeldOf(g_lateEpisodes, kLateRing), 100);
    case CounterLatePerMille:
        return static_cast<int>(g_latePerMille);
    case CounterPolls:
        return static_cast<int>(g_polls);
    case CounterPollP99:
        return Percentile(g_pollGaps, HeldOf(g_polls, kPollRing), 99);
    default:
        return 0;
    }
}
}  // namespace pacing
}  // namespace simlink
