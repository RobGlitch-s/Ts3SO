using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    // Models the observed storage and the stock setter gates, without engine code.
    private class MirrorMotiveFixture
    {
        private float mValue = 100;
        private float mUIValue = 80;
        internal bool Decay;
        internal bool Disabled;
        internal bool Insatiable;
        internal int GameplayWrites;
        internal float Value => mValue;
        internal float UI => mUIValue;
        internal void SetGameplay(float value)
        {
            GameplayWrites++;
            if (!Decay || Disabled || Insatiable) return;
            mValue = Math.Clamp(value, -100, 100);
        }
    }

    private sealed class DerivedMirrorMotiveFixture : MirrorMotiveFixture { }
    private sealed class MissingUIMotiveFixture { public float mValue = 5; }
    private sealed class WrongUIMotiveFixture { public float mValue = 5; public int mUIValue = 8; }

    [Test("MotiveStateMirror.FrozenAndDisabledValuesAndUI")]
    private static void MotiveMirrorFrozenAndDisabled()
    {
        MirrorMotiveFixture frozen = new();
        frozen.SetGameplay(-15);
        Assert(frozen.Value == 100 && frozen.UI == 80, "The normal gameplay setter cannot repair the observed frozen client.");
        MotiveStateMirror.Write(frozen, -15);
        Assert(frozen.Value == -15 && frozen.UI == -15 && !frozen.Decay && !frozen.Disabled && frozen.GameplayWrites == 1,
            "A mirror updates both displayed and stored values while preserving the local freeze and skipping gameplay.");
        MirrorMotiveFixture disabled = new() { Decay = true, Disabled = true, Insatiable = true };
        MotiveStateMirror.Write(disabled, 101);
        Assert(disabled.Value == 101 && disabled.UI == 101 && disabled.Decay && disabled.Disabled && disabled.Insatiable && disabled.GameplayWrites == 0,
            "Disabled/insatiable flags and local tuning cannot alter an authoritative state copy.");
    }

    [Test("MotiveStateMirror.AuthoritativeBoundsAndTypeCache")]
    private static void MotiveMirrorBoundsAndCache()
    {
        MirrorMotiveFixture ordinary = new() { Decay = true };
        ordinary.SetGameplay(101);
        Assert(ordinary.Value == 100, "Normal gameplay bounds would lose the observed server's 101 value.");
        MotiveStateMirror.Write(ordinary, 101);
        DerivedMirrorMotiveFixture derived = new();
        MotiveStateMirror.Write(derived, 11);
        MotiveStateMirror.Write(ordinary, -101);
        Assert(ordinary.Value == -101 && ordinary.UI == -101 && derived.Value == 11 && derived.UI == 11,
            "Finite authoritative values and private inherited storage survive type-cache changes without local clamping.");
    }

    [Test("MotiveStateMirror.InvalidInputAndStorageCannotPartiallyWrite")]
    private static void MotiveMirrorInvalidInput()
    {
        MirrorMotiveFixture motive = new();
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            bool rejected = false;
            try { MotiveStateMirror.Write(motive, invalid); } catch (ArgumentException) { rejected = true; }
            Assert(rejected && motive.Value == 100 && motive.UI == 80, "Non-finite input is rejected before either store changes.");
        }
        MissingUIMotiveFixture missing = new();
        WrongUIMotiveFixture wrong = new();
        foreach (object candidate in new object[] { missing, wrong })
        {
            bool rejected = false;
            try { MotiveStateMirror.Write(candidate, 25); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, "Missing or incompatible engine storage must be reported, not silently accepted.");
        }
        Assert(missing.mValue == 5 && wrong.mValue == 5 && wrong.mUIValue == 8, "Both field shapes are checked before any write.");
        bool nullRejected = false;
        try { MotiveStateMirror.Write(null!, 1); } catch (ArgumentNullException) { nullRejected = true; }
        Assert(nullRejected, "A missing motive cannot be reported as successfully mirrored.");
    }
}
