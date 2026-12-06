// The initobj size. Addresses and site digests correspond to Steam 1.67.2.024037 TS3W.exe (image base
// 0x400000, no ASLR). Every check row's digest is compared before anything is written; one call's rel32 is the only
// write. The rule and why: initobj_fix_logic.h.
//
// Opt-in until a series says what it does to the zeroed-descriptor rate with the chunk reserve off:
// SIMLINK_INITOBJFIX=1 fixes, =w only counts. The transform writes an `initobj` size once a method, the first time
// the method runs, so the call is retargeted at load, before the script host transforms anything; a method
// transformed earlier would keep EA's size. The tier 3 kill switch (SIMLINK_NOPATCH, SimLink.nopatch) covers it.
//
// SizeThunk below is a port of AtInitobjSize from the sims3-modernization project:
//
//     https://github.com/rodneypantonial/sims3-modernization  native/ts3native/arenatail.cpp
//     commit c351463c (2026-11-16)
//
//     MIT License. Copyright (c) 2026 Rodney Pantonial and contributors.
//     Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
//     documentation files (the "Software"), to deal in the Software without restriction, including without limitation
//     the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and
//     to permit persons to whom the Software is furnished to do so, subject to the above copyright notice and this
//     permission notice being included. THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND.
//
// The byte checks, the watch mode, the type record and the install path are ours. Their second layer (TailPad) is
// not taken: it rewrites the arena sites our chunk reserve already owns.
#include "initobj_fix.h"

#include <cstdint>
#include <cstring>

#include "initobj_fix_logic.h"
#include "sacs_patch.h"
#include "site_digest.h"

namespace simlink
{
bool RegistrarBytesMatch();  // sidecar.cpp: pins the build

namespace initobj
{
namespace
{
volatile LONG g_state = sacs::PatchNotAttempted;
volatile LONG g_detail = 0;
volatile LONG g_mode = ModeOff;
volatile LONG g_calls = 0;
volatile LONG g_overwide = 0;
volatile LONG g_types = 0;
volatile LONG g_typeLock = 0;
int32_t g_typeWords[kTypesMax][kTypeWords];

struct Check
{
    uintptr_t va;
    size_t length;
    SiteDigest digest;
};

struct Retarget
{
    uintptr_t call;  // the E8 byte
    const void* target;
};

typedef int(__cdecl* SizeFn)(void* classOrType, int* align);

void SetState(sacs::PatchState state, LONG detail)
{
    InterlockedExchange(&g_detail, detail);
    InterlockedExchange(&g_state, state);
}

// The class's name into the record's four name words; a class whose name cannot be read keeps zeros.
void ReadName(void* klass, int32_t* words)
{
    __try
    {
        const char* name = *reinterpret_cast<const char* const*>(reinterpret_cast<uintptr_t>(klass) + kClassName);
        if (name == nullptr)
        {
            return;
        }

        char text[16] = {};
        for (int i = 0; i < 15 && name[i] != 0; ++i)
        {
            text[i] = name[i];
        }

        std::memcpy(words, text, sizeof(text));
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
    }
}

// Adds one over-wide site to its class's record (the first kTypesMax distinct classes are kept).
void NoteType(void* klass, int valueSize, int typeSize)
{
    while (InterlockedCompareExchange(&g_typeLock, 1, 0) != 0)
    {
        YieldProcessor();
    }

    const LONG count = g_types;
    LONG at = 0;
    while (at < count && g_typeWords[at][0] != static_cast<int32_t>(reinterpret_cast<uintptr_t>(klass)))
    {
        ++at;
    }

    if (at < count)
    {
        ++g_typeWords[at][3];
    }
    else if (count < kTypesMax)
    {
        g_typeWords[count][0] = static_cast<int32_t>(reinterpret_cast<uintptr_t>(klass));
        g_typeWords[count][1] = valueSize;
        g_typeWords[count][2] = typeSize;
        g_typeWords[count][3] = 1;
        ReadName(klass, &g_typeWords[count][4]);
        InterlockedExchange(&g_types, count + 1);
    }

    InterlockedExchange(&g_typeLock, 0);
}

// What the transform's `initobj` case calls in place of mono_class_value_size: the same arguments and convention.
int __cdecl SizeThunk(void* klass, int* align)
{
    const int valueSize = reinterpret_cast<SizeFn>(kValueSizeFn)(klass, align);
    InterlockedIncrement(&g_calls);
    unsigned char* type = reinterpret_cast<unsigned char*>(klass) + kClassByvalArg;
    const int kind = type[kTypeKind];
    if (kind == kTypeVar || kind == kTypeMVar)
    {
        return valueSize;  // an open generic parameter: EA's size
    }

    int typeAlign = 0;
    const int typeSize = reinterpret_cast<SizeFn>(kTypeSizeFn)(type, &typeAlign);
    if (!Overwide(valueSize, kind, typeSize))
    {
        return valueSize;
    }

    InterlockedIncrement(&g_overwide);
    NoteType(klass, valueSize, typeSize);
    return g_mode == ModeFix ? InitobjSize(valueSize, kind, typeSize) : valueSize;
}

const Check kInitobjChecks[] = {
    {0x00E63416, 22, {0x95EBEB7C14198973ULL, 0xE7BE609A22B47501ULL}},  // transform initobj emit window
    {0x00E6F5A0, 30, {0xA9E5B274A0A0D3D6ULL, 0x7233A0B385F6D07BULL}},  // mono_class_value_size entry
    {0x00E9C3A0, 29, {0xEA1757BD7C40E779ULL, 0xA7F3C94455A272C6ULL}},  // mono_type_size entry
    {0x00E6339A, 6, {0xA5AA4A0CC0F1932AULL, 0x90845621AD6B2452ULL}},   // class byval_arg read
    {0x00E589F7, 18, {0xAD68E74F3D8D6095ULL, 0x86A14295EAFCAFDBULL}},  // interpreter initobj handler
};

const Retarget kInitobjRetargets[] = {
    {0x00E63427, reinterpret_cast<const void*>(&SizeThunk)},
};

void InstallChecked()
{
    if (!RegistrarBytesMatch())
    {
        SetState(sacs::PatchBuildMismatch, 0);
        return;
    }

    for (size_t i = 0; i < sizeof(kInitobjChecks) / sizeof(kInitobjChecks[0]); ++i)
    {
        if (!SiteDigestMatches(kInitobjChecks[i].va, kInitobjChecks[i].length, kInitobjChecks[i].digest))
        {
            SetState(sacs::PatchSiteMismatch, static_cast<LONG>(i + 1));
            return;
        }
    }

    for (size_t i = 0; i < sizeof(kInitobjRetargets) / sizeof(kInitobjRetargets[0]); ++i)
    {
        unsigned char* call = reinterpret_cast<unsigned char*>(kInitobjRetargets[i].call);
        DWORD old = 0;
        if (call[0] != 0xE8 || !VirtualProtect(call, 5, PAGE_EXECUTE_READWRITE, &old))
        {
            SetState(sacs::PatchProtectFailed, static_cast<LONG>(i + 1));
            return;
        }

        const int32_t rel = static_cast<int32_t>(reinterpret_cast<uintptr_t>(kInitobjRetargets[i].target) -
                                                 (kInitobjRetargets[i].call + 5));
        std::memcpy(call + 1, &rel, 4);
        DWORD unused = 0;
        VirtualProtect(call, 5, old, &unused);
        FlushInstructionCache(GetCurrentProcess(), call, 5);
    }

    SetState(sacs::PatchInstalled, 0);
}
}  // namespace

void Install(HMODULE)
{
    wchar_t value[8];
    const DWORD length = GetEnvironmentVariableW(L"SIMLINK_INITOBJFIX", value, 8);
    const Mode mode = ModeWanted(value, length);
    if (mode == ModeOff)
    {
        return;  // state 0, not attempted: EA's size
    }

    if ((sacs::PatchStateWord() & 0xFF) == sacs::PatchKillSwitch)
    {
        SetState(sacs::PatchKillSwitch, 0);
        return;
    }

    InterlockedExchange(&g_mode, mode);
    __try
    {
        InstallChecked();
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        SetState(sacs::PatchException, 0);
    }
}

int __cdecl Counter(int which)
{
    switch (which)
    {
    case CounterState:
        return static_cast<int>(g_state) | (static_cast<int>(g_detail) << 8);
    case CounterMode:
        return static_cast<int>(g_mode);
    case CounterCalls:
        return static_cast<int>(g_calls);
    case CounterOverwide:
        return static_cast<int>(g_overwide);
    case CounterTypes:
        return static_cast<int>(g_types);
    default:
        break;
    }

    const int word = which - kTypeWordBase;
    if (word >= 0 && word < kTypesMax * kTypeWords && word / kTypeWords < g_types)
    {
        return g_typeWords[word / kTypeWords][word % kTypeWords];
    }

    return 0;
}
}  // namespace initobj
}  // namespace simlink
