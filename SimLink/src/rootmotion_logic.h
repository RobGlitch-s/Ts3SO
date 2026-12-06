// The root-motion switch's rows and pins (native version 21, ). rootmotion.cpp writes and calls them;
// selftest.cpp (`simlink_selftest rootmotion`) checks them. Nothing here reads game memory.
//
// Why: a display client's copy of a Sim is placed by the server's record (Rm, walk.track 1), yet the copy's own clips
// still move and turn it through root motion, so the two fight: client-only jitter, 4-14 reversals a second at a
// crossing. The engine already has a per-object motion scale (the animation component's motion block, +0xb8, 1.0
// from its constructor 0x93e550; setter 0x93e710 through the component's interface at +0xc), but the scale multiplies
// only the translation; rotation is applied regardless. Live spike 2026-12-05: with the step's root-motion apply and
// publish skipped on a client, the jitter was gone.
//
// The step: RigPose_Update (0x940430) holds the component in edi and reads its motion block from [edi + 0x24]
// (0x940bbc). At 0x940c2f, `test ebx, ebx; je 0x941193` decides whether the root-motion delta is applied and
// published (Transform_Publish, 0x959670); 0x941193 is the join after it. The row turns those 8 bytes into a jmp to
// StepThunk, which jumps to the join when the object's motion block is in SimLink's switched set and otherwise runs
// the original test. Only an object the mod switched (RootMotion, mode 1) skips; every other is unchanged.
//
// Why not the engine's scale: it was the first build (12-05). Live, the engine set a walking Sim's scale back to 1.0
// within seconds of a switch, and the scale never covered rotation. SimLink's own set has no other writer.
//
// The switch: RootMotion resolves an object id exactly as the engine's own animation internal calls do
// (IC_Animation_EnableDisableScubaDivingMode, 0x73b190: ObjectService_Get 0x938b50, ObjectService_FindById 0x939560
// with the id's two halves, a reference held at object + 4, Object_GetComponent 0x935770 with the animation
// component's type id at 0x11dc484) and records its motion block (component + 0x24, the pointer the step reads).
#pragma once

#include <cstddef>
#include <cstdint>

#include "chunk_reserve_logic.h"

namespace simlink
{
namespace rootmotion
{
using chunkreserve::ByteReplace;

constexpr uintptr_t kStepSiteVa = 0x00940C2F;
constexpr uintptr_t kStepJoinVa = 0x00941193;   // after the root-motion apply and publish
constexpr uintptr_t kStepGoOnVa = 0x00940C37;   // the original's fall-through (ebx != 0)
constexpr size_t kStepSiteLength = 8;
constexpr unsigned char kStepSiteBytes[kStepSiteLength] = {0x85, 0xDB, 0x0F, 0x84, 0x5C, 0x05, 0x00, 0x00};

constexpr uintptr_t kObjectServiceGetVa = 0x00938B50;
constexpr uintptr_t kFindByIdVa = 0x00939560;
constexpr uintptr_t kGetComponentVa = 0x00935770;
constexpr uintptr_t kAnimationTypeAt = 0x011DC484;  // the animation component's type id (a dword the engine reads)
constexpr uintptr_t kScaleSetterVa = 0x0093E710;
constexpr uint32_t kInterfaceOffset = 0x0C;   // the component's interface whose slot 3 is the setter
constexpr uint32_t kMotionBlockOffset = 0x24;  // the component's motion block, as the step reads it
constexpr uint32_t kScaleOffset = 0xB8;        // the block's motion scale (the step's read, pinned)
constexpr size_t kMaxSwitched = 512;          // blocks switched off at once (a client's Sims and more)

// Exact-byte pins: every address above is read from code these bytes are.
struct Pin
{
    uintptr_t va;
    const unsigned char* bytes;
    size_t length;
};

// RigPose_Update: mov ecx, [edi + 0x24] / movss xmm0, [ecx + 0xb8] (the step reads the component's block and scale).
constexpr unsigned char kStepScaleRead[] = {0x8B, 0x4F, 0x24, 0xF3, 0x0F, 0x10, 0x81, 0xB8, 0x00, 0x00, 0x00};
// IC_Animation_EnableDisableScubaDivingMode from its first call to its GetComponent call: the three calls' rel32s and
// the type id's address are in these bytes.
constexpr unsigned char kResolveSequence[] = {
    0xE8, 0xB9, 0xD9, 0x1F, 0x00, 0x8B, 0x4C, 0x24, 0x10, 0x8B, 0x54, 0x24, 0x0C, 0x51, 0x52, 0x8B, 0xC8, 0xE8, 0xB8,
    0xE3, 0x1F, 0x00, 0x8B, 0xF0, 0x85, 0xF6, 0x74, 0x56, 0x57, 0x8D, 0x7E, 0x04, 0x8B, 0xC7, 0xB9, 0x01, 0x00, 0x00,
    0x00, 0xF0, 0x0F, 0xC1, 0x08, 0x8B, 0x15, 0x84, 0xC4, 0x1D, 0x01, 0x52, 0x8B, 0xCE, 0xE8, 0xA5, 0xA5, 0x1F, 0x00};
// The setter: mov eax, [ecx + 0x18]; test; je; movss xmm0, [esp + 4]; movss [eax + 0xb8], xmm0; ret 4.
constexpr unsigned char kScaleSetter[] = {0x8B, 0x41, 0x18, 0x85, 0xC0, 0x74, 0x0E, 0xF3, 0x0F, 0x10, 0x44, 0x24,
                                          0x04, 0xF3, 0x0F, 0x11, 0x80, 0xB8, 0x00, 0x00, 0x00, 0xC2, 0x04, 0x00};
// The interface's vtable slot 3 holds the setter.
constexpr unsigned char kSetterSlot[] = {0x10, 0xE7, 0x93, 0x00};
// The component's constructor (0x93e5c0): mov dword [esi + 0xc], 0x10433d4 (that vtable at +0xc) ...
constexpr unsigned char kCtorInterface[] = {0xC7, 0x46, 0x0C, 0xD4, 0x33, 0x04, 0x01};
// ... and mov [esi + 0x24], eax (the block pointer the setter reaches as [interface + 0x18]).
constexpr unsigned char kCtorBlock[] = {0x89, 0x46, 0x24};

constexpr Pin kPins[] = {
    {kStepSiteVa, kStepSiteBytes, sizeof(kStepSiteBytes)},
    {0x00940BBC, kStepScaleRead, sizeof(kStepScaleRead)},
    {0x0073B192, kResolveSequence, sizeof(kResolveSequence)},
    {kScaleSetterVa, kScaleSetter, sizeof(kScaleSetter)},
    {0x010433E0, kSetterSlot, sizeof(kSetterSlot)},
    {0x0093E5F1, kCtorInterface, sizeof(kCtorInterface)},
    {0x0093E602, kCtorBlock, sizeof(kCtorBlock)},
};
constexpr size_t kPinCount = sizeof(kPins) / sizeof(kPins[0]);

static_assert(kInterfaceOffset + 0x18 == kMotionBlockOffset, "the setter's [ecx + 0x18] is the step's [edi + 0x24]");

// RootMotion's modes and answers.
enum Mode : int
{
    ModeOn = 0,       // the engine's own root motion (answers 1000)
    ModeOff = 1,      // the step neither applies nor publishes root motion for this object (answers 0)
    ModeRead = 2,     // 0 when switched off, 1000 when not
    ModeState = 3,    // install state | detail << 8 (the id is ignored)
    ModeVersion = 4,  // the native version (the id is ignored)
    ModeSwitched = 5, // objects switched off so far (the id is ignored)
    ModeSkips = 6,    // steps that skipped root motion for a switched object (the id is ignored)
    ModeCount = 7,    // objects switched off now (the id is ignored)
};

enum Answer : int
{
    AnswerNotInstalled = -1,  // the step row is not written: an off object would still move
    AnswerNoObject = -2,
    AnswerNoComponent = -3,
    AnswerNoBlock = -4,
    AnswerException = -5,
    AnswerBadMode = -6,
    AnswerFull = -7,  // kMaxSwitched objects are already off
};

// On by default (a no-op for every object until one is switched): only SIMLINK_ROOTMOTION=0 turns it off. `length`
// is what GetEnvironmentVariableW returned for the value.
inline bool RootMotionWanted(const wchar_t* value, unsigned long length)
{
    return !(length == 1 && value[0] == L'0');
}
}  // namespace rootmotion
}  // namespace simlink
