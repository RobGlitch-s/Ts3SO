// The root-motion switch (native version 21, ). Addresses and bytes come from a disassembly of the Steam
// 1.67.2.024037 TS3W.exe (image base 0x400000, no ASLR); every one is pinned by exact bytes before anything is written
// or called. The rows and why: rootmotion_logic.h.
//
// On by default in every game: the step row changes nothing until RootMotion (mode 1) switches an object off. SIMLINK_ROOTMOTION=0 turns the row off (RootMotion then answers -1 and switches nothing); the tier 3
// kill switch (SIMLINK_NOPATCH, SimLink.nopatch) covers it too. Written at load, before the game animates anything.
#include "rootmotion.h"

#include <cstring>

#include "rootmotion_logic.h"
#include "sacs_patch.h"
#include "simlink_layout.h"

namespace simlink
{
bool RegistrarBytesMatch();  // sidecar.cpp: pins the build

namespace rootmotion
{
namespace
{
volatile LONG g_state = sacs::PatchNotAttempted;
volatile LONG g_detail = 0;
volatile LONG g_switched = 0;
volatile LONG g_registered = 0;
volatile LONG g_skips = 0;
// The motion blocks switched off (the pointer the step reads as [edi + 0x24]); 0 is a free slot. Written by RootMotion
// on the script thread, read by the step on whichever thread animates: pointer-sized, so each read is whole.
volatile LONG g_offBlocks[kMaxSwitched];
volatile LONG g_offCount = 0;
uintptr_t g_registrarVa = 0;
uintptr_t g_icallTableVa = 0;

typedef void*(__cdecl* ObjectServiceGetFn)();
// thiscall functions called as fastcall with an unused edx: both pass `this` in ecx and pop their stack arguments.
typedef void*(__fastcall* FindByIdFn)(void* service, void* unused, uint32_t idLow, uint32_t idHigh);
typedef unsigned char*(__fastcall* GetComponentFn)(void* object, void* unused, uint32_t type);
typedef void(__fastcall* DestroyFn)(void* object, void* unused, int flags);
typedef void(__cdecl* AddInternalCallFn)(const char* name, const void* method);

void SetState(sacs::PatchState state, LONG detail)
{
    InterlockedExchange(&g_detail, detail);
    InterlockedExchange(&g_state, state);
}

bool Wanted()
{
    wchar_t value[8];
    const DWORD length = GetEnvironmentVariableW(L"SIMLINK_ROOTMOTION", value, 8);
    return RootMotionWanted(value, length);
}

// 0 when every pin matches, else the first one's index + 1.
LONG FirstBadPin()
{
    for (size_t i = 0; i < kPinCount; ++i)
    {
        if (std::memcmp(reinterpret_cast<const void*>(kPins[i].va), kPins[i].bytes, kPins[i].length) != 0)
        {
            return static_cast<LONG>(i + 1);
        }
    }

    return 0;
}

// True when the step's motion block is switched off. Called from StepThunk for every animated object each step, so
// it returns at once while nothing is switched.
extern "C" int __cdecl RootMotionIsOff(const unsigned char* component)
{
    if (g_offCount == 0)
    {
        return 0;
    }

    const LONG block = *reinterpret_cast<const LONG*>(component + kMotionBlockOffset);
    for (size_t i = 0; i < kMaxSwitched; ++i)
    {
        if (g_offBlocks[i] == block && block != 0)
        {
            InterlockedIncrement(&g_skips);
            return 1;
        }
    }

    return 0;
}

// Entered by the jmp written over `test ebx, ebx; je 0x941193` (0x940c2f). edi is the animation component (the
// step's `this`, its motion block at [edi + 0x24]). A switched-off block goes to the join, past the root-motion apply
// and publish; any other runs the original test. pushad/popad keep every register, and popad keeps the flags that
// the test of RootMotionIsOff's answer set.
__declspec(naked) void StepThunk()
{
    __asm {
        pushad
        push edi
        call RootMotionIsOff
        add esp, 4
        test eax, eax
        popad
        jnz join
        test ebx, ebx   // the original two instructions
        jz join
        push 00940C37h  // kStepGoOnVa
        ret
    join:
        push 00941193h  // kStepJoinVa: no root-motion apply, no publish
        ret
    }
}

bool WriteSite(const unsigned char* bytes)
{
    void* at = reinterpret_cast<void*>(kStepSiteVa);
    DWORD old = 0;
    if (!VirtualProtect(at, kStepSiteLength, PAGE_EXECUTE_READWRITE, &old))
    {
        return false;
    }

    std::memcpy(at, bytes, kStepSiteLength);
    DWORD unused = 0;
    VirtualProtect(at, kStepSiteLength, old, &unused);
    FlushInstructionCache(GetCurrentProcess(), at, kStepSiteLength);
    return true;
}

void InstallChecked()
{
    if (!RegistrarBytesMatch())
    {
        SetState(sacs::PatchBuildMismatch, 0);
        return;
    }

    const LONG bad = FirstBadPin();
    if (bad != 0)
    {
        SetState(sacs::PatchSiteMismatch, bad);
        return;
    }

    unsigned char jump[kStepSiteLength] = {0xE9, 0, 0, 0, 0, 0x90, 0x90, 0x90};
    const int32_t rel = static_cast<int32_t>(reinterpret_cast<uintptr_t>(&StepThunk) - (kStepSiteVa + 5));
    std::memcpy(jump + 1, &rel, 4);
    if (!WriteSite(jump))
    {
        SetState(sacs::PatchProtectFailed, 1);
        return;
    }

    SetState(sacs::PatchInstalled, 0);
}

// The object's animation component, with a reference held on the object (released by Release). Null when either is
// missing.
unsigned char* Resolve(uint64_t id, unsigned char** object)
{
    *object = nullptr;
    void* service = reinterpret_cast<ObjectServiceGetFn>(kObjectServiceGetVa)();
    if (service == nullptr)
    {
        return nullptr;
    }

    unsigned char* found = static_cast<unsigned char*>(reinterpret_cast<FindByIdFn>(kFindByIdVa)(
        service, nullptr, static_cast<uint32_t>(id), static_cast<uint32_t>(id >> 32)));
    if (found == nullptr)
    {
        return nullptr;
    }

    InterlockedIncrement(reinterpret_cast<volatile LONG*>(found + 4));
    *object = found;
    const uint32_t type = *reinterpret_cast<const uint32_t*>(kAnimationTypeAt);
    return reinterpret_cast<GetComponentFn>(kGetComponentVa)(found, nullptr, type);
}

// The engine's own release (IC_Animation_EnableDisableScubaDivingMode's tail): the last reference destroys.
void Release(unsigned char* object)
{
    volatile LONG* count = reinterpret_cast<volatile LONG*>(object + 4);
    if (InterlockedDecrement(count) == 0)
    {
        InterlockedExchange(count, 1);
        void** vtable = *reinterpret_cast<void***>(object);
        reinterpret_cast<DestroyFn>(vtable[0])(object, nullptr, 1);
    }
}

// Adds (off) or removes (on) `block` in the switched set: 0 when it is off after the call, 1000 when it is not, or
// AnswerFull.
int Mark(LONG block, bool off)
{
    for (size_t i = 0; i < kMaxSwitched; ++i)
    {
        if (g_offBlocks[i] == block)
        {
            if (!off)
            {
                InterlockedExchange(&g_offBlocks[i], 0);
                InterlockedDecrement(&g_offCount);
            }

            return off ? 0 : 1000;
        }
    }

    if (!off)
    {
        return 1000;
    }

    for (size_t i = 0; i < kMaxSwitched; ++i)
    {
        if (InterlockedCompareExchange(&g_offBlocks[i], block, 0) == 0)
        {
            InterlockedIncrement(&g_offCount);
            InterlockedIncrement(&g_switched);
            return 0;
        }
    }

    return AnswerFull;
}

bool IsMarked(LONG block)
{
    for (size_t i = 0; i < kMaxSwitched; ++i)
    {
        if (g_offBlocks[i] == block)
        {
            return true;
        }
    }

    return false;
}

int Switch(uint64_t id, int mode)
{
    unsigned char* object = nullptr;
    int answer = AnswerNoObject;
    __try
    {
        unsigned char* component = Resolve(id, &object);
        if (object == nullptr)
        {
            return AnswerNoObject;
        }

        if (component == nullptr)
        {
            answer = AnswerNoComponent;
        }
        else
        {
            const LONG block = *reinterpret_cast<const LONG*>(component + kMotionBlockOffset);
            if (block == 0)
            {
                answer = AnswerNoBlock;
            }
            else if (mode == ModeRead)
            {
                answer = IsMarked(block) ? 0 : 1000;
            }
            else
            {
                answer = Mark(block, mode == ModeOff);
            }
        }

        Release(object);
        return answer;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return AnswerException;
    }
}

DWORD WINAPI RegistrarMain(LPVOID)
{
    // Mono creates its internal-call table during start-up; the game's own scripts start well after. Poll for it
    // (4 a second, up to 30 minutes), then add this one call. mono_add_internal_call takes Mono's loader lock, as the
    // controller-requested registration (sidecar.cpp) relies on too.
    for (int i = 0; i < 4 * 60 * 30; ++i)
    {
        __try
        {
            if (*reinterpret_cast<void* volatile*>(g_icallTableVa) != nullptr)
            {
                Sleep(2000);  // let Mono finish its own registrations first
                reinterpret_cast<AddInternalCallFn>(g_registrarVa)("SimsOnlineServerHost.SimLinkNative::RootMotion",
                                                                   reinterpret_cast<const void*>(&RootMotion));
                InterlockedExchange(&g_registered, 1);
                return 0;
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            InterlockedExchange(&g_registered, -1);
            return 0;
        }

        Sleep(250);
    }

    return 0;
}
}  // namespace

void Install(HMODULE)
{
    if (!Wanted())
    {
        return;  // state 0, not attempted (SIMLINK_ROOTMOTION=0): the stock step
    }

    if ((sacs::PatchStateWord() & 0xFF) == sacs::PatchKillSwitch)
    {
        SetState(sacs::PatchKillSwitch, 0);
        return;
    }

    __try
    {
        InstallChecked();
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        SetState(sacs::PatchException, 0);
    }
}

void StartRegistrar(uintptr_t registrarVa, uintptr_t icallTableVa)
{
    if (!RegistrarBytesMatch())
    {
        return;
    }

    g_registrarVa = registrarVa;
    g_icallTableVa = icallTableVa;
    HANDLE thread = CreateThread(nullptr, 0, RegistrarMain, nullptr, 0, nullptr);
    if (thread != nullptr)
    {
        CloseHandle(thread);
    }
}

int __cdecl RootMotion(uint64_t id, int mode)
{
    switch (mode)
    {
    case ModeState:
        return static_cast<int>(g_state) | (static_cast<int>(g_detail) << 8);
    case ModeVersion:
        return kNativeVersion;
    case ModeSwitched:
        return static_cast<int>(g_switched);
    case ModeSkips:
        return static_cast<int>(g_skips);
    case ModeCount:
        return static_cast<int>(g_offCount);
    case ModeOn:
    case ModeOff:
    case ModeRead:
        break;
    default:
        return AnswerBadMode;
    }

    if (g_state != sacs::PatchInstalled && mode == ModeOff)
    {
        return AnswerNotInstalled;  // nothing would read the mark
    }

    return Switch(id, mode);
}
}  // namespace rootmotion
}  // namespace simlink
