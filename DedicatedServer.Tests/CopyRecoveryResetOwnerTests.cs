using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Leak B (suite 20261205-204954): Iliana's client route run began at 10:31:16, its runner never returned, and the next
/// session reset retired her CopyRecovery record. The retired record kept the run but nothing moved its clock, so the
/// copy read Idle, the reconcile never saw it Faulted, and every later Pz stayed Deferred/attachment-run. A record a
/// reset retires with runs out keeps an owner now: its stop clock runs on (StopRequested, Stuck, Faulted) and its state
/// reads through, so the reconcile's needs-rebuild still takes the copy.
/// </summary>
internal static partial class Program
{
    private const ulong ResetOwnerSim = 14167198646267834864uL;

    [Test("CopyRecovery.AResetRetiredRunKeepsAnOwnerUntilItReturns")]
    private static void CopyRecoveryAResetRetiredRunKeepsAnOwnerUntilItReturns()
    {
        var session = new PresentationSession();
        var recovery = new CopyRecovery();
        session.Register(recovery);
        var order = new RouteAttachmentOrder();
        RouteAttachmentOrder.Run run = order.Begin(ResetOwnerSim, 1)!;
        recovery.WalkStarted(ResetOwnerSim, 11uL, 0);

        session.Begin("reset");
        Assert(order.HasRuns(ResetOwnerSim) && recovery.RetiredRunsFor(ResetOwnerSim) == 1, "The reset leaves the run out and retires the record.");
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Idle, "Straight after the reset the copy reads as a new session's.");
        Assert(System.Array.IndexOf(recovery.Sims(), ResetOwnerSim) >= 0, "The retired run is still in the per-update loop: it has an owner.");

        long confirm = recovery.Limits.ConfirmLimitMs;
        long stuck = recovery.Limits.StuckLimitMs;
        Assert(recovery.Update(ResetOwnerSim, 1000) == CopyRecoveryAction.None, "The first update starts its clock and asks nothing (the reset sent the stop).");
        Assert(recovery.ClockedStateOf(ResetOwnerSim) == CopyRecoveryState.StopRequested, "It waits for the return of the reset's stop.");
        Assert(recovery.ResetRunsList(1000) == ResetOwnerSim + "@stopRequested:0:11:0", "The report names it: " + recovery.ResetRunsList(1000));

        recovery.Update(ResetOwnerSim, 1000 + confirm);
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Stuck, "No return within the confirm limit: Stuck, and it reads through.");
        recovery.Update(ResetOwnerSim, 1000 + confirm + stuck);
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Faulted, "Still none: Faulted, which the reconcile reads as needs-rebuild.");

        recovery.WalkStarted(ResetOwnerSim, 12uL, 1000 + confirm + stuck + 1);
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Faulted, "A new session's walk does not hide the old run that never returned.");
        int listed = 0;
        foreach (ulong sim in recovery.Sims()) if (sim == ResetOwnerSim) listed++;
        Assert(listed == 1, "The Sim is updated once.");

        Assert(recovery.RunnerReturned(ResetOwnerSim, 11uL, 200000) == CopyRecoveryReturn.Retired && order.Finish(run),
            "When it does return, its retired record ends and applies nothing.");
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Running && recovery.ResetRunsList(200000) == "-",
            "The copy reads its own walk again, and nothing is left on the report.");
    }

    [Test("CopyRecovery.AResetKeepsAStuckClockAndLeavesARebuildRetireAlone")]
    private static void CopyRecoveryAResetKeepsAStuckClockAndLeavesARebuildRetireAlone()
    {
        var recovery = new CopyRecovery();
        recovery.WalkStarted(ResetOwnerSim, 11uL, 0);
        recovery.Update(ResetOwnerSim, recovery.Limits.HoldLimitMs);           // RequestStop
        recovery.Update(ResetOwnerSim, recovery.Limits.HoldLimitMs + recovery.Limits.ConfirmLimitMs); // Stuck
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Stuck, "Stuck before the reset.");
        long stuckAt = recovery.Limits.HoldLimitMs + recovery.Limits.ConfirmLimitMs;
        recovery.Retire(1);
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Stuck, "The reset keeps the Stuck and its clock.");
        recovery.Update(ResetOwnerSim, stuckAt + recovery.Limits.StuckLimitMs);
        Assert(recovery.StateOf(ResetOwnerSim) == CopyRecoveryState.Faulted, "The clock runs on from where it was.");

        var rebuilt = new CopyRecovery();
        rebuilt.WalkStarted(ResetOwnerSim, 21uL, 0);
        rebuilt.RetireOne(ResetOwnerSim);
        Assert(rebuilt.Sims().Length == 0 && rebuilt.ResetRunsList(0) == "-" && rebuilt.StateOf(ResetOwnerSim) == CopyRecoveryState.Idle,
            "A rebuild's retire (the old instance, left alone) gets no clock.");
    }
}
