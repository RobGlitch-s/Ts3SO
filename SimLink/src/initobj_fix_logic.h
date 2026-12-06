// The initobj size: the rule and the switch. initobj_fix.cpp retargets one call of the interpreter's
// transform at load with SIMLINK_INITOBJFIX=1 (fix) or =w (watch: count, change nothing); selftest.cpp
// (`simlink_selftest initobj`) checks the rule and the switch. Nothing here reads game memory.
//
// What it is about (the zeroed stack-chunk descriptor). The interpreter's `initobj` handler (0xE589F7) is
// memset(address, 0, size), with the size a 32-bit word in the method's transformed code. The transform writes that
// word at 0xE63427 from mono_class_value_size 0xE6F5A0, which is the class's instance size minus 4 (EA's object
// header is one word). Int64, UInt64 and Double align their field to 8, so their instance size is 16 and the size
// written is 12, while the slot a local or an eval-stack value of those types has is 8 (mono_type_size 0xE9C3A0).
// So every `initobj` of such a type (default(T) and an `out T` reset in generic code over long, ulong or double, and
// enums over them) zeroes 4 bytes past its slot. Mid-chunk they are dead frame bytes or a neighbour's slot; in a
// chunk's last frame they are the chunk's typed GC descriptor, and Boehm then scans nothing in that chunk.
//
// The fix returns the smaller of the two sizes for that one call site: never more than EA's, and equal to it for
// every type whose two sizes agree. Open generic parameters (type kinds VAR 0x13 and MVAR 0x1E) keep EA's size:
// their storage size is not known at transform time.
//
// The mechanism, the site and the rule were found and published by the sims3-modernization project
// (native/ts3native/arenatail.cpp, InitobjFix; docs/67 section 22.9), where a write watch caught the store live:
// https://github.com/rodneypantonial/sims3-modernization, commit c351463c (2026-11-16), MIT License,
// Copyright (c) 2026 Rodney Pantonial and contributors. InitobjSize below is a port of their AtInitobjSize; the full
// permission notice is in initobj_fix.cpp. Addresses and site digests correspond to Steam 1.67.2.024037 TS3W.exe.
#pragma once

#include <cstddef>
#include <cstdint>

namespace simlink
{
namespace initobj
{
enum Mode : int
{
    ModeOff = 0,
    ModeFix = 1,    // SIMLINK_INITOBJFIX=1: the smaller size is written
    ModeWatch = 2,  // SIMLINK_INITOBJFIX=w: EA's size is written; the sites that would change are counted
};

// `length` is what GetEnvironmentVariableW returned for the value: 0 when the variable is not set or empty, the size
// it needs when the buffer is too small.
inline Mode ModeWanted(const wchar_t* value, unsigned long length)
{
    if (length != 1)
    {
        return ModeOff;
    }

    return value[0] == L'1' ? ModeFix : (value[0] == L'w' || value[0] == L'W') ? ModeWatch : ModeOff;
}

constexpr int kTypeVar = 0x13;   // MONO_TYPE_VAR: a generic type parameter
constexpr int kTypeMVar = 0x1E;  // MONO_TYPE_MVAR: a generic method parameter

// True when `initobj` of this type writes past its slot with EA's size: a closed type whose storage size is known and
// smaller than its value size.
inline bool Overwide(int valueSize, int typeKind, int typeSize)
{
    return typeKind != kTypeVar && typeKind != kTypeMVar && typeSize > 0 && typeSize < valueSize;
}

// The size the transform writes: the storage size where EA's is over-wide, else EA's.
inline int InitobjSize(int valueSize, int typeKind, int typeSize)
{
    return Overwide(valueSize, typeKind, typeSize) ? typeSize : valueSize;
}

constexpr uintptr_t kClassByvalArg = 0xA0;  // MonoClass -> its MonoType (the lea at 0xE6339A)
constexpr uintptr_t kTypeKind = 6;          // MonoType -> its kind byte (the movzx at 0xE9C3B9)
constexpr uintptr_t kClassName = 0x34;      // MonoClass -> name (char*); read for the record only, guarded

constexpr uintptr_t kInitobjCallAt = 0x00E63427;  // the E8 byte of `call 0xe6f5a0`
constexpr uintptr_t kValueSizeFn = 0x00E6F5A0;
constexpr uintptr_t kTypeSizeFn = 0x00E9C3A0;

// The record of types the rule changes (or, watching, would change): the first kTypesMax distinct classes.
constexpr int kTypesMax = 12;
constexpr int kTypeWords = 8;  // class, value size, storage size, sites, name (16 chars in 4 words)
constexpr int kTypeWordBase = 16;  // Counter(kTypeWordBase + record * kTypeWords + word)
}  // namespace initobj
}  // namespace simlink
