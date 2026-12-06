using System.Globalization;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// The fence clock of piece 2 (internal documentation, bounded native-task recovery): a copy whose lines wait behind
/// an attachment fence with no walk run (RouteSlotCoordinator.HoldFence) gets a CopyRecovery record at the route hold,
/// is Stuck with its fence id after HoldLimitMs, has its held backlog collapsed while stuck, and is Idle again when the
/// fence clears. Report-only: no stop, no retire, no release of its own. Live gap 2026-11-18: four copies held 155 to
/// 217 lines with recovery all zero.
/// </summary>
internal static partial class Program
{
    private const ulong FenceSim = 9201uL;

    [Test("CopyRecoveryFence.AFenceHoldStartsAClock")]
    private static void CopyRecoveryFenceAFenceHoldStartsAClock()
    {
        CopyRecovery recovery = new CopyRecovery();
        Assert(recovery.WantsFence(FenceSim), "A Sim with no record may start a fence clock.");
        recovery.NoteFence(FenceSim, "4097", 1000);
        Assert(recovery.StateOf(FenceSim) == CopyRecoveryState.Running, "A fence hold is clocked (Running, no run).");
        Assert(recovery.FenceOf(FenceSim) == "4097" && recovery.CauseOf(FenceSim) == "fence", "Its cause is the fence.");
        Assert(recovery.LiveRuns == 0, "It has no walk run.");
        Assert(recovery.Counts().StartsWith("running:1/stopRequested:0/stuck:0/"), "Counted: " + recovery.Counts());
        Assert(recovery.Update(FenceSim, 1000 + CopyRecoveryLimits.DefaultHoldLimitMs - 1) == CopyRecoveryAction.None
            && recovery.StateOf(FenceSim) == CopyRecoveryState.Running, "Not stuck at HoldLimitMs - 1.");
        recovery.NoteFence(FenceSim, "4098", 5000);
        Assert(recovery.FenceOf(FenceSim) == "4098", "A later id is noted.");
        Assert(recovery.Update(FenceSim, 1000 + CopyRecoveryLimits.DefaultHoldLimitMs) == CopyRecoveryAction.None
            && recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck, "A later id keeps the first clock.");
    }

    [Test("CopyRecoveryFence.PastTheLimitItIsStuckWithItsFenceIdInTheReport")]
    private static void CopyRecoveryFencePastTheLimitItIsStuckWithItsFenceIdInTheReport()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.NoteFence(FenceSim, "4097", 0);
        recovery.NoteHeld(FenceSim, 217);
        Assert(recovery.Update(FenceSim, 20000) == CopyRecoveryAction.None, "No stop is asked: there is no walk to stop.");
        Assert(recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck, "Stuck at HoldLimitMs.");
        string report = recovery.Report(25000, null);
        Assert(report == "recovery=running:0/stopRequested:0/stuck:1/faulted:0/confirmed:0/rebaselines:0/collapsed:0;faulted="
            + FenceSim.ToString(CultureInfo.InvariantCulture) + "@stuck:5000:fence-4097:217", "The report names the fence: " + report);
        Assert(recovery.FaultedList(25000, delegate (ulong sim) { return "?"; }).EndsWith(":fence-4097:?:217"),
            "With the stair flag: " + recovery.FaultedList(25000, delegate (ulong sim) { return "?"; }));
        Assert(recovery.Update(FenceSim, 20000 + CopyRecoveryLimits.DefaultStuckLimitMs + 1) == CopyRecoveryAction.None
            && recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck, "A fence stays Stuck: no escalation to Faulted.");
        Assert(recovery.ConfirmedTotal == 0 && recovery.Rebaselines == 0, "Nothing was confirmed or rebaselined.");
    }

    [Test("CopyRecoveryFence.TheHostReportsAStuckFenceWithoutCollapsingAndAClearReturnsItToIdle")]
    private static void CopyRecoveryFenceTheHostReportsAStuckFenceWithoutCollapsingAndAClearReturnsItToIdle()
    {
        string? fence = "4097";
        List<string> superseded = new List<string>();
        CopyRecoveryHost host = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(superseded.Add),
            delegate (ulong sim) { return sim == FenceSim ? fence : null; });
        List<string> held = new List<string>();
        Assert(host.BeforeHold(FenceSim, held, 0) == 0 && host.Recovery.FenceOf(FenceSim) == "4097",
            "The hold starts the fence clock.");
        Assert(host.HoldCause(FenceSim) == "fence" && host.HoldCause(FenceSim + 1) == "", "The cause for heldFor.");
        held.AddRange(new string[] { "1|E|5|900|s1", "2|T|42|99|7|1|0", "3|E|5|900|s2" });
        Assert(host.BeforeHold(FenceSim, held, 100) == 0 && held.Count == 3, "Not collapsed before the limit.");
        Assert(host.Update(FenceSim, 20000) == CopyRecoveryAction.None
            && host.Recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck && !host.Waits(FenceSim),
            "Stuck, reported, but a fence hold never waits for a collapse.");
        held.Add("4|E|5|900|s3");
        Assert(host.BeforeHold(FenceSim, held, 20001) == 0 && held.Count == 4, "Report-only: nothing collapses.");
        Assert(superseded.Count == 0 && host.Recovery.CollapsedTotal == 0, "Nothing counted as collapsed.");

        fence = null; // ready and transferred: the coordinator's own path releases the lines
        Assert(host.Update(FenceSim, 21000) == CopyRecoveryAction.None, "The clear asks nothing.");
        Assert(host.Recovery.StateOf(FenceSim) == CopyRecoveryState.Idle && !host.Waits(FenceSim)
            && host.Recovery.FenceOf(FenceSim) == null, "Back to Idle.");
        held.Add("5|E|5|900|s4");
        Assert(host.BeforeHold(FenceSim, held, 21001) == 0 && held.Count == 5, "No collapsing after the clear either.");
        Assert(host.Recovery.Report(21002, null).EndsWith(";faulted=-"), "Nothing listed: " + host.Recovery.Report(21002, null));
    }

    [Test("CopyRecoveryFence.AWalkRunJoiningAFenceHeldCopyKeepsWalkSemantics")]
    private static void CopyRecoveryFenceAWalkRunJoiningAFenceHeldCopyKeepsWalkSemantics()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.NoteFence(FenceSim, "4097", 0);
        recovery.Update(FenceSim, 25000);
        Assert(recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck, "Stuck on the fence first.");
        recovery.WalkStarted(FenceSim, 11uL, 26000);
        Assert(recovery.StateOf(FenceSim) == CopyRecoveryState.Running && recovery.FenceOf(FenceSim) == null
            && recovery.CauseOf(FenceSim) == "walk", "A walk takes the copy over: Running, the fence cause gone.");
        Assert(!recovery.WantsFence(FenceSim), "No fence clock while a walk runs.");
        recovery.NoteFence(FenceSim, "4097", 27000);
        Assert(recovery.FenceOf(FenceSim) == null, "A fence noted under a walk does not start a clock.");
        Assert(recovery.Update(FenceSim, 26000 + 19999) == CopyRecoveryAction.None, "The walk's clock started at the walk.");
        Assert(recovery.Update(FenceSim, 26000 + 20000) == CopyRecoveryAction.RequestStop, "The walk's stop at its HoldLimitMs.");
        Assert(recovery.RunnerReturned(FenceSim, 11uL, 47000) == CopyRecoveryReturn.Confirmed, "And its return confirms.");
    }

    [Test("CopyRecoveryFence.AnOwedRebaselineEndsTheFenceCauseAndBlocksANewOne")]
    private static void CopyRecoveryFenceAnOwedRebaselineEndsTheFenceCauseAndBlocksANewOne()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.NoteFence(FenceSim, "4097", 0);
        recovery.OwnerFaulted(FenceSim, 1000);
        Assert(recovery.FenceOf(FenceSim) == null && recovery.StateOf(FenceSim) == CopyRecoveryState.Idle,
            "A fault ends the fence cause.");
        recovery.NoteFence(FenceSim, "4097", 1001);
        Assert(recovery.FenceOf(FenceSim) == null, "No fence clock while a rebaseline is owed.");
        Assert(recovery.Update(FenceSim, 1002) == CopyRecoveryAction.Rebaseline, "The owed rebaseline runs as before.");
    }

    [Test("CopyRecoveryFence.AResetClearsFenceRecords")]
    private static void CopyRecoveryFenceAResetClearsFenceRecords()
    {
        PresentationSession session = new PresentationSession();
        CopyRecoveryHost host = new CopyRecoveryHost(session, new SessionLineSink(new List<string>().Add),
            delegate (ulong sim) { return "4097"; });
        host.BeforeHold(FenceSim, new List<string>(), 0);
        host.Update(FenceSim, 20000);
        Assert(host.Recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck, "Stuck before the reset.");
        session.Begin("reset");
        Assert(host.Recovery.Sims().Length == 0 && host.Recovery.FenceOf(FenceSim) == null
            && host.Recovery.StateOf(FenceSim) == CopyRecoveryState.Idle, "The reset ends the fence record.");
        Assert(host.Recovery.RetiredRuns == 0 && session.Report().Contains("retiredNative:0"),
            "A fence record has no run to retire: " + session.Report());
        Assert(session.Dropped(CopyRecoveryHost.OwnerName) == 1, "The session ended one record.");
    }

    [Test("CopyRecoveryFence.AHostWithoutTheModulesQueryNeverClocksAFence")]
    private static void CopyRecoveryFenceAHostWithoutTheModulesQueryNeverClocksAFence()
    {
        CopyRecoveryHost host = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add));
        host.BeforeHold(FenceSim, new List<string>(), 0);
        Assert(host.Recovery.Sims().Length == 0 && host.HoldCause(FenceSim) == "", "An older module: no clock, no tag.");
        CopyRecoveryHost throwing = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add),
            delegate (ulong sim) { throw new InvalidOperationException("module gone"); });
        throwing.BeforeHold(FenceSim, new List<string>(), 0);
        Assert(throwing.Recovery.Sims().Length == 0, "A query that throws starts nothing.");
    }

    // The real coordinator: a slot fence deferred under a walk, the walk returns, the first slot line waits in the
    // released prefix; lines held after that start the fence clock; it goes Stuck and collapses; the first slot applies,
    // the coordinator releases the rest and the record is Idle.
    [Test("CopyRecoveryFence.TheCoordinatorsPendingFenceIsClockedAndClears")]
    private static void CopyRecoveryFenceTheCoordinatorsPendingFenceIsClockedAndClears()
    {
        CollapsingReplayTestHost.Reset();
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        RouteSlotReplay replay = new RouteSlotReplay(typeof(CollapsingReplayTestHost));
        RouteSlotCoordinator flow = new RouteSlotCoordinator(order, replay, delegate (ulong wire) { return wire; },
            delegate (ulong local) { return local == 42; }, delegate (ulong local) { });
        List<string> superseded = new List<string>();
        CopyRecoveryHost host = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(superseded.Add),
            new CopyHoldFence(flow.HoldFence));
        CollapsingReplayTestHost.Host = host;

        const string first = "80|T|42|99|7|1|0";
        RouteAttachmentOrder.Run run = order.Begin(42, 1)!;
        host.Recovery.WalkStarted(42, 11uL, 0);
        CollapsingReplayTestHost.NowMs = 10;
        Assert(flow.Replay(first.Split('|')), "The slot line is held and fenced under the walk.");
        Assert(flow.HoldFence(42) == null && host.Recovery.FenceOf(42) == null, "A walk run holds it: no fence cause yet.");
        Assert(order.Finish(run) && !host.ReleaseCollapsed(42, 11uL, true, 1000), "The walk returns as an ordinary end.");
        replay.Release(42);
        Assert(flow.HoldingAnimations(42) && flow.HoldFence(42) == "42", "The first slot waits for transfer: a fence hold.");

        CollapsingReplayTestHost.NowMs = 2000;
        Assert(replay.Hold(42, "81|E|5|900|s1") && host.Recovery.FenceOf(42) == "42", "The next held line starts the clock.");
        CollapsingReplayTestHost.NowMs = 2001;
        Assert(replay.Hold(42, "82|E|5|900|s2"), "Held.");
        Assert(host.Update(42, 22000) == CopyRecoveryAction.None && host.Recovery.StateOf(42) == CopyRecoveryState.Stuck,
            "Stuck after HoldLimitMs.");
        Assert(host.Recovery.Report(22000, null).Contains("42@stuck:0:fence-42:2"), host.Recovery.Report(22000, null));
        CollapsingReplayTestHost.NowMs = 22001;
        Assert(replay.Hold(42, "83|E|5|900|s3"), "A collapsing hold is still an admission.");
        Assert(CollapsingReplayTestHost.Held(42).SequenceEqual(new[] { "81|E|5|900|s1", "82|E|5|900|s2", "83|E|5|900|s3" })
            && superseded.Count == 0, "A stuck fence's backlog is kept whole: " + string.Join(" ", CollapsingReplayTestHost.Held(42)));
        Assert(order.Pending(42) != null && !order.IsFaulted(42), "Report-only: the fence is neither retired nor faulted.");

        string[] work = CollapsingReplayTestHost.TakeReleased();
        Assert(work.SequenceEqual(new[] { first }), "The shell's replay reaches the first slot line.");
        Assert(flow.Replay(first.Split('|')) && order.Pending(42) == null, "It applies: the fence clears.");
        Assert(!CollapsingReplayTestHost.Holds(42)
            && CollapsingReplayTestHost.TakeReleased().SequenceEqual(new[] { "81|E|5|900|s1", "82|E|5|900|s2", "83|E|5|900|s3" }),
            "The coordinator released the rest, as always.");
        Assert(host.Update(42, 23000) == CopyRecoveryAction.None && host.Recovery.StateOf(42) == CopyRecoveryState.Idle
            && host.Recovery.FenceOf(42) == null, "The record is Idle again.");
    }

    // The switch (walk.recovery-fence-clock, default 0): off, a host given the module's fence query behaves exactly as one
    // built without it (the build with the module's OnHoldFence hook commented out), step by step.
    [Test("CopyRecoveryFence.TheSwitchOffIsTheBuildWithoutTheHook")]
    private static void CopyRecoveryFenceTheSwitchOffIsTheBuildWithoutTheHook()
    {
        List<string> supersededOff = new List<string>();
        List<string> supersededNone = new List<string>();
        int asked = 0;
        CopyRecoveryHost off = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(supersededOff.Add),
            delegate (ulong sim) { asked++; return "4097"; }, delegate { return false; });
        CopyRecoveryHost none = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(supersededNone.Add));
        CopyRecoveryHost[] hosts = new CopyRecoveryHost[] { off, none };
        List<string>[] helds = new List<string>[] { new List<string>(), new List<string>() };
        string[] lines = { "1|E|5|900|s1", "2|Po|5|1", "3|E|5|900|s2", "4|E|5|900|s3" };
        long now = 0;
        for (int step = 0; step < lines.Length; step++)
        {
            now += 7000;
            string[] seen = new string[2];
            for (int h = 0; h < 2; h++)
            {
                if (step == 1) hosts[h].Recovery.WalkStarted(FenceSim, 11uL, now);
                if (step == 2) hosts[h].ReleaseCollapsed(FenceSim, 11uL, true, now);
                int dropped = hosts[h].BeforeHold(FenceSim, helds[h], now);
                helds[h].Add(lines[step]);
                hosts[h].AfterHold(FenceSim, helds[h].Count);
                CopyRecoveryAction action = hosts[h].Update(FenceSim, now + 1);
                seen[h] = dropped + "/" + action + "/" + hosts[h].Recovery.StateOf(FenceSim) + "/" + (hosts[h].Recovery.FenceOf(FenceSim) ?? "-")
                    + "/" + hosts[h].HoldCause(FenceSim) + "/" + hosts[h].Waits(FenceSim) + "/" + string.Join(" ", helds[h])
                    + "/" + hosts[h].Recovery.Report(now + 1, null);
            }

            Assert(seen[0] == seen[1], "Step " + step + ": off " + seen[0] + " vs no hook " + seen[1]);
        }

        Assert(asked == 0 && supersededOff.Count == supersededNone.Count, "Off, the module's query is never even asked.");
        Assert(off.Recovery.FenceOf(FenceSim) == null && !off.FenceClockOn, "No fence clock while off.");
    }

    // On: the same query starts the clock with no rebuild (the switch is read at every use); back off, the next update
    // ends the fence cause and the copy is Idle, as when the fence clears.
    [Test("CopyRecoveryFence.TheSwitchOnStartsTheClockAndOffEndsIt")]
    private static void CopyRecoveryFenceTheSwitchOnStartsTheClockAndOffEndsIt()
    {
        bool on = false;
        CopyRecoveryHost host = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add),
            delegate (ulong sim) { return sim == FenceSim ? "4097" : null; }, delegate { return on; });
        List<string> held = new List<string>();
        host.BeforeHold(FenceSim, held, 0);
        Assert(host.Recovery.Sims().Length == 0 && host.HoldCause(FenceSim) == "", "Off: no record, no tag.");
        on = true;
        host.BeforeHold(FenceSim, held, 100);
        Assert(host.Recovery.FenceOf(FenceSim) == "4097" && host.HoldCause(FenceSim) == "fence", "On: the hold starts the clock.");
        Assert(host.Update(FenceSim, 100 + CopyRecoveryLimits.DefaultHoldLimitMs) == CopyRecoveryAction.None
            && host.Recovery.StateOf(FenceSim) == CopyRecoveryState.Stuck, "Stuck after HoldLimitMs, as before the switch.");
        on = false;
        Assert(host.Update(FenceSim, 30000) == CopyRecoveryAction.None && host.Recovery.FenceOf(FenceSim) == null
            && host.Recovery.StateOf(FenceSim) == CopyRecoveryState.Idle, "Off again: the fence cause ends at the next update.");
        CopyRecoveryHost throwing = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add),
            delegate (ulong sim) { return "4097"; }, delegate { throw new InvalidOperationException("tunables gone"); });
        throwing.BeforeHold(FenceSim, held, 0);
        Assert(throwing.Recovery.Sims().Length == 0, "A switch that throws reads as off.");
    }

    // The diagnostic notes (report-only): kept only for a watched Sim, and the record moves exactly as with no notes.
    [Test("CopyRecoveryFence.TheFenceNotesAreReportOnlyAndOnlyForAWatchedSim")]
    private static void CopyRecoveryFenceTheFenceNotesAreReportOnlyAndOnlyForAWatchedSim()
    {
        string? fence = "4097";
        List<string> notes = new List<string>();
        bool watched = true;
        CopyRecoveryHost noted = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add),
            delegate (ulong sim) { return fence; }, delegate { return true; });
        noted.Watch(delegate (ulong sim) { return watched && sim == FenceSim; }, delegate (ulong sim, string what) { notes.Add(sim + " " + what); });
        CopyRecoveryHost plain = new CopyRecoveryHost(new PresentationSession(), new SessionLineSink(new List<string>().Add),
            delegate (ulong sim) { return fence; }, delegate { return true; });
        CopyRecoveryHost[] hosts = new CopyRecoveryHost[] { noted, plain };
        for (int h = 0; h < 2; h++)
        {
            List<string> held = new List<string>();
            hosts[h].BeforeHold(FenceSim, held, 0);
            held.Add("1|E|5|900|s1");
            hosts[h].AfterHold(FenceSim, held.Count);
            hosts[h].BeforeHold(FenceSim, held, 10);
            hosts[h].BeforeHold(FenceSim + 1, held, 10);
            hosts[h].Update(FenceSim, 20000);
        }

        fence = null;
        for (int h = 0; h < 2; h++) hosts[h].Update(FenceSim, 21000);
        Assert(noted.Recovery.Report(21000, null) == plain.Recovery.Report(21000, null)
            && noted.Recovery.StateOf(FenceSim) == CopyRecoveryState.Idle, "Notes change nothing: " + noted.Recovery.Report(21000, null));
        string all = string.Join(" | ", notes);
        Assert(notes.Count == 4, "Start, the first hold (the second decides the same), stuck, end: " + all);
        Assert(notes[0] == FenceSim + " fence clock start: fence 4097, recovery Idle -> Running, held 0, runs 0", all);
        Assert(notes[1] == FenceSim + " hold kept 0 lines: recovery Running/waits 0/fence 4097, clock on", all);
        Assert(notes[2] == FenceSim + " fence clock stuck: fence 4097, age 20000 ms, held 1 (report-only: no stop)", all);
        Assert(notes[3] == FenceSim + " fence clock end (cleared): fence 4097, age 21000 ms, recovery Stuck -> Idle, held 1, runs 0", all);
        watched = false;
        fence = "4098";
        noted.BeforeHold(FenceSim, new List<string>(), 22000);
        Assert(notes.Count == 4 && noted.Recovery.FenceOf(FenceSim) == "4098", "Unwatched: the clock runs, nothing is noted.");
    }
}
