using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyLeaving: a copy despawned while a walk run is out is hidden, not destroyed, and is destroyed exactly once when
/// its last run has returned. Driven with CopyRecovery as the shell drives it (RetireOne, then RetiredRunsFor).
/// </summary>
internal static partial class Program
{
    // The shell's sweep: every waiting copy is asked with its runs still out; the ones to destroy now, or null.
    private static List<ulong>? SweepAsTheShellDoes(CopyLeaving leaving, CopyRecovery recovery)
    {
        List<ulong>? returned = null;
        foreach (ulong copy in leaving.WaitingCopies())
        {
            if (leaving.Returned(copy, recovery.RetiredRunsFor(copy)))
            {
                (returned ??= new List<ulong>()).Add(copy);
            }
        }

        return returned;
    }

    private static bool LeaveAsTheShellDoes(CopyLeaving leaving, CopyRecovery recovery, ulong copy)
    {
        recovery.RetireOne(copy);
        return leaving.Leave(copy, recovery.RetiredRunsFor(copy));
    }

    [Test("CopyLeaving.ACopyWithNoRunOutIsDestroyedAtOnce")]
    private static void CopyLeavingACopyWithNoRunOutIsDestroyedAtOnce()
    {
        CopyLeaving leaving = new CopyLeaving();
        CopyRecovery recovery = new CopyRecovery();
        Assert(LeaveAsTheShellDoes(leaving, recovery, CopySim), "A copy that never walked goes now.");
        recovery.WalkStarted(CopySim, 11uL, 1000);
        recovery.RunnerReturned(CopySim, 11uL, 2000);
        Assert(LeaveAsTheShellDoes(leaving, recovery, CopySim), "A copy whose walk has returned goes now.");
        Assert(leaving.Count == 0 && SweepAsTheShellDoes(leaving, recovery) == null, "Nothing waits.");
    }

    [Test("CopyLeaving.ADespawnMidWalkWaitsForTheRunnerThenDestroysOnce")]
    private static void CopyLeavingADespawnMidWalkWaitsForTheRunnerThenDestroysOnce()
    {
        CopyLeaving leaving = new CopyLeaving();
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 1000);
        Assert(!LeaveAsTheShellDoes(leaving, recovery, CopySim), "A run is out: hidden, not destroyed.");
        Assert(leaving.Waiting(CopySim) && leaving.Count == 1, "It waits.");
        Assert(SweepAsTheShellDoes(leaving, recovery) == null, "Not while the run is out, however often the sweep asks.");
        Assert(!LeaveAsTheShellDoes(leaving, recovery, CopySim), "A second despawn while it waits does not destroy it either.");
        Assert(leaving.Count == 1, "Still one entry.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 5000) == CopyRecoveryReturn.Retired, "The return is a retired record's: nothing applied.");
        List<ulong>? returned = SweepAsTheShellDoes(leaving, recovery);
        Assert(returned != null && returned.Count == 1 && returned[0] == CopySim, "The run returned: destroy it now.");
        Assert(SweepAsTheShellDoes(leaving, recovery) == null && leaving.Count == 0 && !leaving.Waiting(CopySim), "Exactly once.");
    }

    [Test("CopyLeaving.TwoRunsOutWaitForBoth")]
    private static void CopyLeavingTwoRunsOutWaitForBoth()
    {
        CopyLeaving leaving = new CopyLeaving();
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 1000);
        recovery.WalkStarted(CopySim, 12uL, 1100);
        Assert(!LeaveAsTheShellDoes(leaving, recovery, CopySim), "Two runs out.");
        recovery.RunnerReturned(CopySim, 11uL, 2000);
        Assert(SweepAsTheShellDoes(leaving, recovery) == null, "One run is still out.");
        recovery.RunnerReturned(CopySim, 12uL, 2100);
        List<ulong>? returned = SweepAsTheShellDoes(leaving, recovery);
        Assert(returned != null && returned.Count == 1, "Both returned.");
    }

    [Test("CopyLeaving.ASimSpawnedAgainKeepsItsCopyAndOthersAreUntouched")]
    private static void CopyLeavingASimSpawnedAgainKeepsItsCopyAndOthersAreUntouched()
    {
        const ulong other = 9002uL;
        CopyLeaving leaving = new CopyLeaving();
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 1000);
        recovery.WalkStarted(other, 21uL, 1000);
        Assert(!LeaveAsTheShellDoes(leaving, recovery, CopySim), "Mid-walk: it waits.");
        Assert(recovery.StateOf(other) == CopyRecoveryState.Running, "Another copy's record is untouched.");
        Assert(leaving.CameBack(CopySim) && !leaving.CameBack(CopySim), "Spawned again: taken off the list, once.");
        recovery.RunnerReturned(CopySim, 11uL, 3000);
        Assert(SweepAsTheShellDoes(leaving, recovery) == null, "A copy that came back is never destroyed by the sweep.");
        leaving.Gone(other);
        Assert(leaving.Describe() == "waiting:0+waited:1+destroyedAfterReturn:0+cameBack:1+goneMeanwhile:0", leaving.Describe());
    }

    // DIAG_STATE leaving= (scenario despawn-mid-walk): one copy gone at once, one hidden while its run was out and
    // destroyed when the run returned.
    [Test("CopyLeaving.DiagReportCountsNowAndLate")]
    private static void CopyLeavingDiagReportCountsNowAndLate()
    {
        CopyLeaving leaving = new CopyLeaving();
        CopyRecovery recovery = new CopyRecovery();
        Assert(leaving.DiagReport() == "waiting:0/waited:0/destroyedNow:0/destroyedLate:0/cameBack:0/goneMeanwhile:0", leaving.DiagReport());

        const ulong standing = 900001uL;
        Assert(LeaveAsTheShellDoes(leaving, recovery, standing), "A standing copy goes now.");

        recovery.WalkStarted(CopySim, 11uL, 1000);
        Assert(!LeaveAsTheShellDoes(leaving, recovery, CopySim), "A walking copy waits for its run.");
        Assert(leaving.DiagReport() == "waiting:1/waited:1/destroyedNow:1/destroyedLate:0/cameBack:0/goneMeanwhile:0", leaving.DiagReport());

        recovery.RunnerReturned(CopySim, 11uL, 2000);
        List<ulong>? returned = SweepAsTheShellDoes(leaving, recovery);
        Assert(returned != null && returned.Count == 1 && returned[0] == CopySim, "Destroyed once its run returned.");
        Assert(leaving.DiagReport() == "waiting:0/waited:1/destroyedNow:1/destroyedLate:1/cameBack:0/goneMeanwhile:0", leaving.DiagReport());
    }
}
