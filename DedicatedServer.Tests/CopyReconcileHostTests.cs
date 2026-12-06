using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Piece 4's wiring that runs without the game (internal documentation, "per-copy reconciliation"): CopyRecovery's
/// latest-wins kinds, the unknown-kind count, rung 3's stop and the shared repair budget; CopyReconcileHost's server
/// view (stamp guard, Pz/Po/Ou/slot/route lines), its step hand-out and report, the ledger's unbound hook and the
/// session reset; and the slot coordinator's fence settle (RouteSlotCoordinator.SettleFence).
/// </summary>
internal static partial class Program
{
    private const ulong RchSim = 5001uL;

    // ---- CopyRecovery: latest-wins kinds and unknown kinds -----------------------------------------------------------

    [Test("CopyRecovery.LatestWinsKindsKeepOnlyTheNewestPerSimAndTask")]
    private static void CopyRecoveryLatestWinsKindsKeepOnlyTheNewestPerSimAndTask()
    {
        List<string> backlog = new List<string>();
        backlog.Add(CopyLine(1, "Po", "5001|Standing"));    // superseded by 4
        backlog.Add(CopyLine(2, "Po", "5002|Sitting"));     // the other Sim's only one
        backlog.Add(CopyLine(3, "Lk|5001", "e|7"));         // superseded by 6 (same task)
        backlog.Add(CopyLine(4, "Po", "5001|Sitting"));
        backlog.Add(CopyLine(5, "Lk|5001", "e|8"));         // another task: kept
        backlog.Add(CopyLine(6, "Lk|5001", "x|7"));
        backlog.Add(CopyLine(7, "Ou", "5001|2|0"));         // superseded by 9
        backlog.Add(CopyLine(8, "Qq", "5001|x"));           // unknown: kept whole
        backlog.Add(CopyLine(9, "Ou", "5001|2|1"));
        backlog.Add(CopyLine(10, "Hd", "5001|1"));
        backlog.Add(CopyLine(11, "Hd", "5001|0"));

        int dropped;
        List<string> kept = CopyRecovery.Collapse(backlog, out dropped);
        List<string> want = new List<string>(backlog);
        want.RemoveAt(9);
        want.RemoveAt(6);
        want.RemoveAt(2);
        want.RemoveAt(0);
        Assert(dropped == 4, "Four superseded latest-wins lines go, got " + dropped + ".");
        Assert(string.Join(" ; ", kept) == string.Join(" ; ", want), "The newest per key, in order: " + string.Join(" ; ", kept));
        Assert(CopyRecovery.RoleOf("Po") == "latest" && CopyRecovery.RoleOf("Lk") == "latest", "The role table names them.");
    }

    [Test("CopyRecovery.UnknownKindsHeldWhileWaitingAreCounted")]
    private static void CopyRecoveryUnknownKindsHeldWhileWaitingAreCounted()
    {
        CopyRecovery recovery = new CopyRecovery();
        Assert(recovery.UnknownKinds() == "-", "None yet.");
        recovery.NoteWaitingLine("1|Qq|5001|a");
        recovery.NoteWaitingLine("2|Qq|5001|b");
        recovery.NoteWaitingLine("3|Zz");
        recovery.NoteWaitingLine("4|Po|5001|Standing"); // known
        recovery.NoteWaitingLine("not a line");
        recovery.NoteWaitingLine(null!);
        Assert(recovery.UnknownKinds() == "Qq:2+Zz:1", "Counted by kind: " + recovery.UnknownKinds());
    }

    // ---- CopyRecovery: rung 3 and the shared budget ------------------------------------------------------------------

    [Test("CopyRecovery.TheReconcilersStopIsTheOneStop")]
    private static void CopyRecoveryTheReconcilersStopIsTheOneStop()
    {
        CopyRecovery recovery = new CopyRecovery();
        Assert(!recovery.ReconcileStop(CopySim, 0), "No record: not run.");
        recovery.WalkStarted(CopySim, 11uL, 1000);
        Assert(recovery.ReconcileStop(CopySim, 1500), "A running walk: asked.");
        Assert(recovery.ReconcileStop(CopySim, 1501) && recovery.ReconcileStops == 1, "Asked once.");
        Assert(recovery.Update(CopySim, 1600) == CopyRecoveryAction.RequestStop, "The next update asks the stop.");
        Assert(recovery.ReconcileStop(CopySim, 1700), "Already asked: true.");
        Assert(recovery.Update(CopySim, 1800) == CopyRecoveryAction.None, "Once per walk.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 2000) == CopyRecoveryReturn.Confirmed, "The return confirms.");
        Assert(recovery.Update(CopySim, 2001) == CopyRecoveryAction.Rebaseline, "The rebaseline follows.");
        Assert(!recovery.ReconcileStop(CopySim, 2002), "No walk run holds it now: not run.");
    }

    [Test("CopyRecovery.ReconcileResyncsShareTheRepairBudget")]
    private static void CopyRecoveryReconcileResyncsShareTheRepairBudget()
    {
        CopyRecovery inside = new CopyRecovery();
        inside.NoteReconcileRepair(CopySim, 1000);
        inside.NoteReconcileRepair(CopySim, 2000);
        CopyRecoveryStopAndRecover(inside, 1uL, 3000);
        Assert(inside.StateOf(CopySim) == CopyRecoveryState.Idle && inside.RepairsOf(CopySim, 23004) == 1,
            "Two resyncs and one rebaseline are inside RepairLimit.");

        CopyRecovery over = new CopyRecovery();
        over.NoteReconcileRepair(CopySim, 1000);
        over.NoteReconcileRepair(CopySim, 2000);
        over.NoteReconcileRepair(CopySim, 2500);
        CopyRecoveryStopAndRecover(over, 1uL, 3000);
        Assert(over.StateOf(CopySim) == CopyRecoveryState.Faulted, "The fourth repair in the window faults.");

        CopyRecovery old = new CopyRecovery();
        old.NoteReconcileRepair(CopySim, 1000);
        old.NoteReconcileRepair(CopySim, 2000);
        old.NoteReconcileRepair(CopySim, 2500);
        CopyRecoveryStopAndRecover(old, 1uL, 200000);
        Assert(old.StateOf(CopySim) == CopyRecoveryState.Idle, "Resyncs outside the window do not count.");
    }

    // ---- CopyReconcileHost -------------------------------------------------------------------------------------------

    private static void HostLine(CopyReconcileHost host, string line, long nowMs)
    {
        host.NoteLine(line.Split('|'), nowMs);
    }

    [Test("CopyReconcileHost.TheServerViewFollowsTheLinesAndOlderStampsDoNotMoveIt")]
    private static void CopyReconcileHostTheServerViewFollowsTheLinesAndOlderStampsDoNotMoveIt()
    {
        CopyReconcileHost host = new CopyReconcileHost(null!, null!);
        double x, z, fx, fz;
        Assert(!host.Target(RchSim, out x, out z, out fx, out fz), "No Pz: no target.");
        HostLine(host, "10|Pz|5001|1.5|0|2.5|1|0|0", 1000);
        Assert(host.Target(RchSim, out x, out z, out fx, out fz) && x == 1.5 && z == 2.5 && fx == 1.0 && fz == 0.0,
            "The Pz is the target: " + x + "," + z + " facing " + fx + "," + fz);
        HostLine(host, "9|Pz|5001|9|0|9", 1100);
        Assert(host.Target(RchSim, out x, out z, out fx, out fz) && x == 1.5, "An older stamp does not move it back.");
        HostLine(host, "0|Pz|5001|3|0|4", 1200);
        Assert(host.Target(RchSim, out x, out z, out fx, out fz) && x == 3.0 && z == 4.0 && fx == 1.0,
            "A stamp of 0 (late-join history) moves it; a Pz with no facing keeps the old one.");

        HostLine(host, "11|Po|5001|Sitting", 1300);
        HostLine(host, "12|Ou|5001|2|3", 1300);
        Assert(host.NewestPosture(RchSim)![3] == "Sitting" && host.NewestOutfit(RchSim)![4] == "3", "Po and Ou kept.");
        Assert(CopyReconcileHost.OutfitKey("2", "3") == CopyReconcileHost.OutfitKey(2u, 3) && CopyReconcileHost.OutfitKey("x", "3") == -1,
            "The outfit key both sides compare.");

        string slot;
        HostLine(host, "13|T|5001|6001|7|1|0", 1400);
        Assert(host.ServerParent(RchSim, out slot) == 6001uL && slot == "7" && host.NewestSlot(RchSim)![1] == "T", "T parents.");
        HostLine(host, "14|U|5001", 1500);
        Assert(host.ServerParent(RchSim, out slot) == 0uL && slot == null, "U unparents.");
        HostLine(host, "13|T|5001|6002|8|1|0", 1600);
        Assert(host.ServerParent(RchSim, out slot) == 0uL, "An older slot line does not re-parent.");

        Assert(!host.ServerWalking(RchSim), "Not walking yet.");
        HostLine(host, "15|Rt|5001|1|2|3", 1700);
        Assert(host.ServerWalking(RchSim), "Rt: walking.");
        HostLine(host, "16|Rte|5001", 1800);
        Assert(!host.ServerWalking(RchSim), "Rte: the walk ended.");
        HostLine(host, "17|Zz|5001", 1900);
        HostLine(host, "x", 1900);
        Assert(host.Target(RchSim, out x, out z, out fx, out fz), "Lines it does not read change nothing.");
    }

    // Piece 5 (lane D): what the shell's rebuild executor and the absent-parent flag read from the host.
    [Test("CopyReconcileHost.PieceFiveKeepsTheNewestPzTheSlotAgeAndTheRebuildReport")]
    private static void CopyReconcileHostPieceFiveKeepsTheNewestPzTheSlotAgeAndTheRebuildReport()
    {
        PresentationSession session = new PresentationSession();
        CopyReconcileHost host = new CopyReconcileHost(new ApplyLedger(), session);
        Assert(host.NewestPosition(RchSim) == null && host.PzAgeMs(RchSim, 1000) == -1L && host.SlotAgeMs(RchSim, 1000) == -1L, "Nothing yet.");
        HostLine(host, "10|Pz|5001|1.5|0|2.5|1|0|0", 1000);
        HostLine(host, "9|Pz|5001|9|0|9", 1100);
        Assert(host.NewestPosition(RchSim)![0] == "10" && host.PzAgeMs(RchSim, 1500) == 500L, "The newest Pz line and its age.");
        HostLine(host, "11|T|5001|6001|7|1|0", 2000);
        Assert(host.SlotAgeMs(RchSim, 4600) == 2600L, "The slot line's age.");
        Assert(host.RebuildCandidates().Count == 0, "No Faulted copy, nothing in flight: no candidate.");
        Assert(host.Rebuild != null && !host.Rebuild.Gate && host.Reconcile.Rebuild == host.Rebuild, "The host owns the rebuild, gate off.");
        Assert(host.Report(5000).Contains(";rebuilds=made:0/"), host.Report(5000));

        CopyView copy = new CopyView();
        copy.Exists = true;
        copy.X = 1.5;
        copy.Z = 2.5;
        Assert(!host.Observe(RchSim, copy, 5000, 1, true, false, true, 0).Any, "An absent parent is a view flag, not a step by itself.");
        session.Begin("reset");
        Assert(host.NewestPosition(RchSim) == null && host.SlotAgeMs(RchSim, 6000) == -1L, "A reset drops the view.");
    }

    // Observe every 100 ms until a step comes, at most ms; the step (or none).
    private static ReconcileStep HostObserveUntilStep(CopyReconcileHost host, CopyView copy, ref long now, ref long tick, long ms, int binding)
    {
        ReconcileStep step = new ReconcileStep();
        for (long t = 0; t < ms; t += 100L)
        {
            now += 100L;
            tick++;
            step = host.Observe(RchSim, copy, now, tick, true, true, binding);
            if (step.Any)
            {
                return step;
            }
        }

        return step;
    }

    [Test("CopyReconcileHost.APositionMismatchIssuesAStepAndAFailedWalkMakesThePlacement")]
    private static void CopyReconcileHostAPositionMismatchIssuesAStepAndAFailedWalkMakesThePlacement()
    {
        ApplyLedger ledger = new ApplyLedger();
        CopyReconcileHost host = new CopyReconcileHost(ledger, new PresentationSession());
        HostLine(host, "10|Pz|5001|0|0|0", 1000);
        CopyView copy = new CopyView();
        copy.Exists = true;
        copy.X = 2.0;
        long now = 100000L;
        long tick = 1L;
        Assert(!host.Observe(9999uL, copy, now, tick, true, true, 0).Any, "A Sim with no view is not compared.");
        ReconcileStep step = HostObserveUntilStep(host, copy, ref now, ref tick, 4000L, 0);
        Assert(step.Any && step.Rung == ReconcileRung.Reapply && step.Field == ReconcileField.Position && !step.Place,
            "Rung 1 on position: " + step.Rung + " " + step.Field);
        ReconcileStep pending;
        Assert(host.Pending(RchSim, out pending) && pending.Rung == step.Rung, "It is pending.");
        Assert(host.Repaired(RchSim, false, now) && !host.Pending(RchSim, out pending), "Reported: no longer pending.");
        Assert(!host.Repaired(RchSim, true, now), "Nothing pending: false.");
        step = HostObserveUntilStep(host, copy, ref now, ref tick, 4000L, 0);
        Assert(step.Any && step.Rung == ReconcileRung.Reapply && step.Place, "The walk failed: the next step places.");
        Assert(host.Steps == 2 && host.NotRun == 1, "Counted: " + host.Steps + "/" + host.NotRun);
        Assert(host.Report(now).Contains(";reconcileSteps=issued:2/notRun:1"), host.Report(now));

        // A binding change drops the record and its pending step.
        step = HostObserveUntilStep(host, copy, ref now, ref tick, 100L, 1);
        Assert(!host.Pending(RchSim, out pending), "Rebound: nothing pending.");
    }

    // The live p4a series (rides 345-352, rig-348: client 2's Pablo 5 m short for seconds, nothing counted): the probe
    // runs once per replay batch, about 145 ms apart, and the game tick moves 4 between batches. Given the game tick, the
    // comparator called every frame a hitch and restarted every window. The host's probe frame makes the windows run.
    [Test("CopyReconcileHost.ABatchCadenceProbeStillCountsAndRepairsAFiveMetreGap")]
    private static void CopyReconcileHostABatchCadenceProbeStillCountsAndRepairsAFiveMetreGap()
    {
        ApplyLedger ledger = new ApplyLedger();
        CopyReconcileHost host = new CopyReconcileHost(ledger, new PresentationSession());
        host.Reconcile.Limits.HitchMs = 500; // reconcile.hitch-ms
        HostLine(host, "10|Pz|5001|1265.01|0|1206.32", 1000);
        HostLine(host, "11|Po|5001|-", 1000);
        CopyView copy = new CopyView();
        copy.Exists = true;
        copy.X = 1260.21;
        copy.Z = 1204.24;
        long now = 100000L;
        long tick = 670000L;
        ReconcileStep step = new ReconcileStep();
        for (int frame = 0; frame < 40 && !step.Any; frame++)
        {
            now += frame % 10 == 9 ? 300L : 145L; // a slower batch now and then, still no freeze
            tick += 4L;
            step = host.Observe(RchSim, copy, now, tick, true, true, 0);
            Assert(!host.Observe(RchSim, copy, now, tick, true, true, 0).Any || step.Any, "The same game tick is the same frame.");
        }

        Assert(step.Any && step.Rung == ReconcileRung.Reapply && step.Field == ReconcileField.Position,
            "A 5 m gap gets rung 1 within the window: " + step.Rung + " " + step.Field + " " + host.Reconcile.Report(now));
        Assert(host.Reconcile.Hitches == 0L, "No batch is a hitch: " + host.Reconcile.Hitches);
        Assert(host.Report(now).Contains("/tickGapMax:4/msGapMax:300"), host.Report(now));
        Assert(!host.Report(now).Contains("mismatch:posture") && !host.Report(now).Contains("posture:"),
            "A server posture of - is not compared: " + host.Report(now));

        // A real freeze still restarts the windows.
        now += 800L;
        tick += 20L;
        host.Observe(RchSim, copy, now, tick, true, true, 0);
        Assert(host.Reconcile.Hitches == 1L, "An 800 ms frame is a hitch.");
    }

    [Test("CopyReconcileHost.UnboundRejectionsReachTheTallyAndAResetDropsTheViews")]
    private static void CopyReconcileHostUnboundRejectionsReachTheTallyAndAResetDropsTheViews()
    {
        ApplyLedger ledger = new ApplyLedger();
        PresentationSession session = new PresentationSession();
        CopyReconcileHost host = new CopyReconcileHost(ledger, session);
        ledger.Settle("Pz", RchSim, 10, ApplyResult.Rejected(ApplyWhy.Unbound), 1000);
        ledger.Settle("Pz", RchSim, 11, ApplyResult.Rejected(ApplyWhy.ClientWalk), 5000);
        ledger.Settle("Pz", RchSim, 12, ApplyResult.Rejected(ApplyWhy.Unbound), 12000);
        Assert(host.Reconcile.UnboundPersistent(RchSim), "Unbound lines past UnboundPersistMs are tallied.");
        ledger.Settle("Pz", 0uL, 13, ApplyResult.Rejected(ApplyWhy.Unbound), 13000);
        Assert(!host.Reconcile.UnboundPersistent(0uL), "Entity 0 is not tallied.");

        HostLine(host, "20|Pz|5001|1|0|1", 14000);
        double x, z, fx, fz;
        Assert(host.Target(RchSim, out x, out z, out fx, out fz), "A view.");
        session.Begin("test");
        Assert(!host.Target(RchSim, out x, out z, out fx, out fz) && !host.Reconcile.UnboundPersistent(RchSim),
            "A presentation reset drops the views and the tally.");
    }

    // ---- RouteSlotCoordinator.SettleFence ----------------------------------------------------------------------------

    private static RouteSlotCoordinator FenceSettleFlow(RouteAttachmentOrder order, out RouteSlotReplay replay)
    {
        CollapsingReplayTestHost.Reset();
        replay = new RouteSlotReplay(typeof(CollapsingReplayTestHost));
        CollapsingReplayTestHost.Host = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add));
        return new RouteSlotCoordinator(order, replay, delegate (ulong wire) { return wire; },
            delegate (ulong local) { return local == 42; }, delegate (ulong local) { });
    }

    [Test("RouteSlotCoordinator.ALongFenceSettlesOnceAgainstTheServersNewestSlotLine")]
    private static void RouteSlotCoordinatorALongFenceSettlesOnceAgainstTheServersNewestSlotLine()
    {
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        RouteSlotReplay replay;
        RouteSlotCoordinator flow = FenceSettleFlow(order, out replay);
        const string first = "80|T|42|99|7|1|0";
        RouteAttachmentOrder.Run run = order.Begin(42, 1)!;
        Assert(flow.Replay(first.Split('|')), "The slot line is fenced under the walk.");
        Assert(replay.Hold(42, "81|E|5|900|s1"), "A driver line held.");
        Assert(flow.Replay("84|U|42".Split('|')), "A later slot line waits behind the fence.");
        List<string> superseded = new List<string>();
        Assert(flow.SettleFence(42, "85|T|42|100|3|1|0".Split('|'), true, new SlotLineDropped(superseded.Add)) == "native",
            "A run holds it: nothing changes.");
        Assert(order.Finish(run), "The walk returns.");
        Assert(flow.SettleFence(43, null!, false, null!) == "no-fence", "No fence: nothing.");
        Assert(flow.SettleFence(42, "85|E|42|1".Split('|'), true, null!) == "no-line", "Not a slot line.");
        Assert(flow.SettleFence(42, "85|T|77|100|3|1|0".Split('|'), true, null!) == "rebound", "Another object's line.");

        string outcome = flow.SettleFence(42, "85|T|42|100|3|1|0".Split('|'), true, new SlotLineDropped(superseded.Add));
        Assert(outcome == "applied", "Settled with the newest line: " + outcome);
        Assert(superseded.SequenceEqual(new[] { first, "84|U|42" }), "The backlog's slot lines are superseded: " + string.Join(" ", superseded));
        Assert(order.Pending(42) == null && !order.IsFaulted(42) && flow.FencesSettled == 1, "The fence went without a fault.");
        Assert(!CollapsingReplayTestHost.Holds(42) && CollapsingReplayTestHost.TakeReleased().SequenceEqual(new[] { "81|E|5|900|s1" }),
            "The owner's other lines are released in order.");
        Assert(flow.SettleFence(42, null!, false, null!) == "no-fence", "Once.");
        Assert(flow.Replay("86|U|42".Split('|')), "The next slot line goes straight through.");
    }

    [Test("RouteSlotCoordinator.AFenceReleaseDropsTheSlotBacklogWithoutApplying")]
    private static void RouteSlotCoordinatorAFenceReleaseDropsTheSlotBacklogWithoutApplying()
    {
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        RouteSlotReplay replay;
        RouteSlotCoordinator flow = FenceSettleFlow(order, out replay);
        const string first = "80|T|42|99|7|1|0";
        RouteAttachmentOrder.Run run = order.Begin(42, 1)!;
        Assert(flow.Replay(first.Split('|')), "Fenced.");
        Assert(order.Finish(run), "The walk returns.");
        replay.Release(42);
        Assert(replay.Hold(42, "81|E|5|900|s1"), "Held behind the fence.");
        List<string> superseded = new List<string>();
        Assert(flow.SettleFence(42, null!, false, new SlotLineDropped(superseded.Add)) == "released", "Released.");
        Assert(superseded.SequenceEqual(new[] { first }), "The first line left the released prefix: " + string.Join(" ", superseded));
        Assert(order.Pending(42) == null && !order.IsFaulted(42), "No fence, no fault.");
        Assert(CollapsingReplayTestHost.TakeReleased().SequenceEqual(new[] { "81|E|5|900|s1" }), "The rest released.");
    }
}
