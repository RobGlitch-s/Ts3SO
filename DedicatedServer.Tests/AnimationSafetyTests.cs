#if !CARD55_PURE
using System;
using NUnit.Framework;
using SimsOnlineServerHost;

namespace DedicatedServer.Tests;

[TestFixture]
public sealed class AnimationSafetyTests
{
    [Test]
    public void ClampTimeScale_ReplacesNonFiniteWithUnitSpeed()
    {
        Assert.That(AnimationSafety.ClampTimeScale(float.NaN), Is.EqualTo(1.0f));
        Assert.That(AnimationSafety.ClampTimeScale(float.PositiveInfinity), Is.EqualTo(1.0f));
        Assert.That(AnimationSafety.ClampTimeScale(float.NegativeInfinity), Is.EqualTo(1.0f));
    }

    [Test]
    public void ClampTimeScale_ClampsExtremeValuesToSafeBounds()
    {
        Assert.That(AnimationSafety.ClampTimeScale(-5.0f), Is.EqualTo(0.01f));
        Assert.That(AnimationSafety.ClampTimeScale(-0.0f), Is.EqualTo(0.01f));
        Assert.That(AnimationSafety.ClampTimeScale(0.0f), Is.EqualTo(0.01f));
        Assert.That(AnimationSafety.ClampTimeScale(0.0099f), Is.EqualTo(0.01f));
        Assert.That(AnimationSafety.ClampTimeScale(float.MinValue), Is.EqualTo(0.01f));
        Assert.That(AnimationSafety.ClampTimeScale(0.01f), Is.EqualTo(0.01f));

        Assert.That(AnimationSafety.ClampTimeScale(100.0f), Is.EqualTo(100.0f));
        Assert.That(AnimationSafety.ClampTimeScale(100.01f), Is.EqualTo(100.0f));
        Assert.That(AnimationSafety.ClampTimeScale(10000.0f), Is.EqualTo(100.0f));
        Assert.That(AnimationSafety.ClampTimeScale(float.MaxValue), Is.EqualTo(100.0f));
    }

    [Test]
    public void ClampTimeScale_PreservesNormalPlaybackSpeeds()
    {
        float[] validSpeeds = new float[] { 0.25f, 0.5f, 1.0f, 1.5f, 2.0f, 3.0f, 8.0f, 50.0f };
        for (int i = 0; i < validSpeeds.Length; i++)
        {
            Assert.That(AnimationSafety.ClampTimeScale(validSpeeds[i]), Is.EqualTo(validSpeeds[i]));
        }
    }

    [Test]
    public void StopAllGuard_RejectsZeroAndInvalidHandles()
    {
        AnimationSafety.StopAllGuard guard = new AnimationSafety.StopAllGuard(50L, 16);
        bool validFlag = false;
        AnimationSafety.ObjectValidityCheck probe = delegate(ulong id) { return validFlag && id != 0uL; };

        Assert.That(guard.ShouldForward(0uL, 1000L, probe), Is.False);
        Assert.That(guard.ShouldForward(42uL, 1000L, probe), Is.False);
        Assert.That(guard.SuppressedInvalidCount, Is.EqualTo(2L));
        Assert.That(guard.AllowedCount, Is.EqualTo(0L));

        // Throwing validity probe fails closed rather than throwing into callers.
        AnimationSafety.ObjectValidityCheck throwingProbe = delegate(ulong id)
        {
            throw new ObjectDisposedException("sim");
        };
        Assert.That(guard.ShouldForward(42uL, 1001L, throwingProbe), Is.False);
        Assert.That(guard.SuppressedInvalidCount, Is.EqualTo(3L));

        // Once the handle becomes valid, prior invalid rejections did not arm a debounce block.
        validFlag = true;
        Assert.That(guard.ShouldForward(42uL, 1002L, probe), Is.True);
        Assert.That(guard.AllowedCount, Is.EqualTo(1L));
    }

    [Test]
    public void StopAllGuard_DebouncesRapidRepeatBurstsPerObject()
    {
        AnimationSafety.StopAllGuard guard = new AnimationSafety.StopAllGuard(50L, 16);
        AnimationSafety.ObjectValidityCheck alwaysValid = delegate(ulong id) { return id != 0uL; };

        Assert.That(guard.ShouldForward(1001uL, 2000L, alwaysValid), Is.True);
        Assert.That(guard.ShouldForward(1001uL, 2000L, alwaysValid), Is.False);
        Assert.That(guard.ShouldForward(1001uL, 2010L, alwaysValid), Is.False);
        Assert.That(guard.ShouldForward(1001uL, 2049L, alwaysValid), Is.False);
        Assert.That(guard.SuppressedDebounceCount, Is.EqualTo(3L));

        // Distinct Sim/object guid is unaffected by another guid's debounce window.
        Assert.That(guard.ShouldForward(1002uL, 2015L, alwaysValid), Is.True);

        // Once the debounce window elapses, the next genuine stop passes.
        Assert.That(guard.ShouldForward(1001uL, 2050L, alwaysValid), Is.True);
        Assert.That(guard.AllowedCount, Is.EqualTo(3L));
    }

    [Test]
    public void StopAllGuard_PreservesGenuineTransitionsAfterAnimationActivity()
    {
        AnimationSafety.StopAllGuard guard = new AnimationSafety.StopAllGuard(50L, 16);
        AnimationSafety.ObjectValidityCheck alwaysValid = delegate(ulong id) { return id != 0uL; };

        Assert.That(guard.ShouldForward(500uL, 3000L, alwaysValid), Is.True);

        // Starting a new animation/pose/state clears the debounce so an immediate stop transition still runs.
        guard.NoteActivity(500uL);
        Assert.That(guard.ShouldForward(500uL, 3005L, alwaysValid), Is.True);

        // A second immediate stop with no intervening activity is still suppressed as redundant.
        Assert.That(guard.ShouldForward(500uL, 3006L, alwaysValid), Is.False);
        Assert.That(guard.AllowedCount, Is.EqualTo(2L));
        Assert.That(guard.SuppressedDebounceCount, Is.EqualTo(1L));
    }

    [Test]
    public void StopAllGuard_HandlesClockRollbackAndBoundedCapacity()
    {
        AnimationSafety.StopAllGuard guard = new AnimationSafety.StopAllGuard(50L, 4);
        AnimationSafety.ObjectValidityCheck alwaysValid = delegate(ulong id) { return id != 0uL; };

        Assert.That(guard.ShouldForward(1uL, 100L, alwaysValid), Is.True);
        Assert.That(guard.ShouldForward(2uL, 101L, alwaysValid), Is.True);
        Assert.That(guard.ShouldForward(3uL, 102L, alwaysValid), Is.True);
        Assert.That(guard.ShouldForward(4uL, 103L, alwaysValid), Is.True);
        Assert.That(guard.TrackedCount, Is.EqualTo(4));

        // Adding a 5th object while all 4 are active evicts the oldest so capacity stays bounded at 4.
        Assert.That(guard.ShouldForward(5uL, 104L, alwaysValid), Is.True);
        Assert.That(guard.TrackedCount, Is.EqualTo(4));

        // Advancing past expiry prunes expired entries before inserting.
        Assert.That(guard.ShouldForward(6uL, 200L, alwaysValid), Is.True);
        Assert.That(guard.TrackedCount, Is.EqualTo(1));

        // Clock rollback does not trap the object in an indefinite debounce lockout.
        Assert.That(guard.ShouldForward(6uL, 150L, alwaysValid), Is.True);
    }

    [Test]
    public void StopAllGuard_ClearResetsStateAndCounters()
    {
        AnimationSafety.StopAllGuard guard = new AnimationSafety.StopAllGuard(50L, 8);
        AnimationSafety.ObjectValidityCheck alwaysValid = delegate(ulong id) { return id != 0uL; };

        Assert.That(guard.ShouldForward(11uL, 500L, alwaysValid), Is.True);
        Assert.That(guard.ShouldForward(11uL, 505L, alwaysValid), Is.False);
        Assert.That(guard.ShouldForward(0uL, 506L, alwaysValid), Is.False);

        guard.Clear();

        Assert.That(guard.TrackedCount, Is.EqualTo(0));
        Assert.That(guard.AllowedCount, Is.EqualTo(0L));
        Assert.That(guard.SuppressedDebounceCount, Is.EqualTo(0L));
        Assert.That(guard.SuppressedInvalidCount, Is.EqualTo(0L));
        Assert.That(guard.ShouldForward(11uL, 507L, alwaysValid), Is.True);
    }
}
#endif
