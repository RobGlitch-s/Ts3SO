using System;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyRebuild (internal documentation, piece 5, part 2: rebuilding a Faulted copy): the engine gate, eligibility,
/// the bounds, the phases and their time limits, the bind's hand-off, DESPAWN_SIM and a reset. Spec tests 12 to 16.
/// </summary>
internal static partial class Program
{
    private const ulong RbSim = 18031288061648153200uL;

    private static RebuildCandidate RbCandidate(ulong sim)
    {
        RebuildCandidate c = new RebuildCandidate();
        c.Sim = sim;
        c.NeedsRebuild = true;
        c.FaultedMs = 6000L;
        c.Bound = true;
        c.PzAgeMs = 100L;
        return c;
    }

    private static CopyRebuild RbOpen()
    {
        CopyRebuild rebuild = new CopyRebuild();
        rebuild.Gate = true;
        return rebuild;
    }

    // Make, Bind, Baseline, Retire, each reported done at once; the old instance stays alive (its task runs).
    private static void RbComplete(CopyRebuild rebuild, ulong sim, ulong oldLocal, long nowMs)
    {
        RebuildStep step = rebuild.Next(RbCandidate(sim), nowMs);
        Assert(step.Phase == RebuildPhase.Make, "starts at make: " + step.Phase + " " + step.Refused);
        rebuild.Phase(sim, RebuildPhase.Make, true, 0, nowMs);
        rebuild.Phase(sim, RebuildPhase.Bind, true, 0, nowMs);
        rebuild.Phase(sim, RebuildPhase.Baseline, true, 0, nowMs);
        rebuild.Retired(sim, oldLocal, true, nowMs);
        Assert(rebuild.Phase(sim, RebuildPhase.Retire, true, 0, nowMs).Phase == RebuildPhase.Done, "done");
    }

    [Test("CopyRebuild.EligibilityAndTheEngineGate")]
    private static void CopyRebuildEligibilityAndTheEngineGate()
    {
        CopyRebuild off = new CopyRebuild();
        Assert(!off.Gate && off.Refusal(RbCandidate(RbSim), 0L) == "gate", "off until lane B's engine check says yes");
        Assert(!off.Next(RbCandidate(RbSim), 0L).Any && off.Started == 0, "nothing starts with the gate off");

        CopyRebuild rebuild = RbOpen();
        Assert(rebuild.Refusal(RbCandidate(RbSim), 0L) == null, "eligible");
        RebuildCandidate c = RbCandidate(RbSim);
        c.NeedsRebuild = false;
        Assert(rebuild.Refusal(c, 0L) == "not-faulted", "Faulted only");
        c = RbCandidate(RbSim);
        c.FaultedMs = 4999L;
        Assert(rebuild.Refusal(c, 0L) == "wait", "Faulted for 5 s first");
        c = RbCandidate(RbSim);
        c.Bound = false;
        Assert(rebuild.Refusal(c, 0L) == "unbound", "bound");
        c = RbCandidate(RbSim);
        c.PzAgeMs = 15001L;
        Assert(rebuild.Refusal(c, 0L) == "not-streamed", "a Pz within 15 s");
        c.PzAgeMs = -1L;
        Assert(rebuild.Refusal(c, 0L) == "not-streamed", "never streamed");
        c = RbCandidate(RbSim);
        c.Selectable = true;
        Assert(rebuild.Refusal(c, 0L) == "selectable", "never a selectable copy");
        c = RbCandidate(RbSim);
        c.AuthorityOwned = true;
        Assert(rebuild.Refusal(c, 0L) == "authority", "never an authority-owned one");
        c = RbCandidate(RbSim);
        c.Resetting = true;
        Assert(rebuild.Refusal(c, 0L) == "reset", "never during a reset");
    }

    [Test("CopyRebuild.TheBoundsEachNameTheirRefusal")]
    private static void CopyRebuildTheBoundsEachNameTheirRefusal()
    {
        CopyRebuild rebuild = RbOpen();
        Assert(rebuild.Next(RbCandidate(1uL), 0L).Phase == RebuildPhase.Make, "the first starts");
        RebuildStep second = rebuild.Next(RbCandidate(2uL), 0L);
        Assert(!second.Any && second.Refused == "in-flight", "one in flight per client");
        Assert(rebuild.PhaseOf(2uL) == "in-flight", "listed with its reason");
        rebuild.Phase(1uL, RebuildPhase.Make, true, 0, 0L);
        rebuild.Phase(1uL, RebuildPhase.Bind, true, 0, 0L);
        rebuild.Phase(1uL, RebuildPhase.Baseline, true, 0, 0L);
        rebuild.Retired(1uL, 9001uL, true, 0L);
        rebuild.Phase(1uL, RebuildPhase.Retire, true, 0, 0L);
        Assert(rebuild.OldAlive == 1 && rebuild.OldAliveOf(1uL) == 1, "the old instance is alive until its task returns");

        RebuildStep again = rebuild.Next(RbCandidate(1uL), 1000L);
        Assert(again.Refused == "cooldown", "one rebuild per server id per 10 minutes");
        RbComplete(rebuild, 2uL, 9002uL, 1000L);
        RebuildStep third = rebuild.Next(RbCandidate(3uL), 2000L);
        Assert(third.Refused == "old-alive" && rebuild.PhaseOf(3uL) == "old-alive", "two old instances at most");
        Assert(rebuild.OldReturned(9001uL) && !rebuild.OldReturned(9001uL), "the old instance's last run returned: destroy it, once");
        RbComplete(rebuild, 3uL, 9003uL, 3000L);
        rebuild.OldReturned(9002uL);
        rebuild.OldReturned(9003uL);
        RbComplete(rebuild, 1uL, 9004uL, 700000L); // past the cooldown: the fourth rebuild
        RebuildStep fifth = rebuild.Next(RbCandidate(4uL), 700000L);
        Assert(fifth.Refused == "budget" && rebuild.Started == 4, "rebuild.limit 4 per session");
        string report = rebuild.Report(700000L);
        Assert(report == "made:4/failed:-/dropped:0/oldAlive:1/budget:0/inFlight:0/refused:budget:1+cooldown:1+in-flight:1+old-alive:1", report);
        Assert(report.IndexOfAny(new[] { ';', '|', ',', '=' }) < 0, "nests as one field");
    }

    [Test("CopyRebuild.PhasesHaveTimeLimitsAndAFailureLeavesTheOldCopyBound")]
    private static void CopyRebuildPhasesHaveTimeLimitsAndAFailureLeavesTheOldCopyBound()
    {
        CopyRebuild rebuild = RbOpen();
        RebuildStep make = rebuild.Next(RbCandidate(RbSim), 0L);
        Assert(make.Phase == RebuildPhase.Make && make.DeadlineMs == 5000L, "make: 5 s");
        Assert(rebuild.Next(RbCandidate(RbSim), 5000L).Phase == RebuildPhase.Make, "still within its limit");
        RebuildStep late = rebuild.Next(RbCandidate(RbSim), 5001L);
        Assert(late.Phase == RebuildPhase.Failed && late.FailedPhase == RebuildPhase.Make && !late.DestroyNew && !late.Unbind,
            "the limit passed: failed:make, nothing made, nothing to unbind");
        Assert(rebuild.FailedOf(RebuildPhase.Make) == 1L && !rebuild.Overrides(RbSim) && rebuild.InFlight == 0, "the old copy stays bound");
        Assert(rebuild.PhaseOf(RbSim) == "faulted", "and Faulted");

        CopyRebuild later = RbOpen();
        later.Next(RbCandidate(RbSim), 0L);
        Assert(later.Phase(RbSim, RebuildPhase.Bind, true, 0, 0L).Phase == RebuildPhase.Make, "a report for another phase changes nothing");
        Assert(later.Phase(RbSim, RebuildPhase.Make, true, 0, 100L).Phase == RebuildPhase.Bind, "make done: bind");
        Assert(later.Phase(RbSim, RebuildPhase.Bind, true, 0, 200L).Phase == RebuildPhase.Baseline, "bind done: baseline");
        Assert(later.Overrides(RbSim), "the override is set at bind");
        RebuildStep failed = later.Phase(RbSim, RebuildPhase.Baseline, false, 0, 300L);
        Assert(failed.Phase == RebuildPhase.Failed && failed.FailedPhase == RebuildPhase.Baseline && failed.DestroyNew && failed.Unbind,
            "failed:baseline destroys the new Sim and rebinds the old");
        Assert(!later.Overrides(RbSim) && later.FailedOf(RebuildPhase.Baseline) == 1L, "the override is gone");
        Assert(later.Report(300L).Contains("/failed:baseline:1/", StringComparison.Ordinal), later.Report(300L));
    }

    [Test("CopyRebuild.AtBindQueuedWorkIsStaleHeldLinesAreDroppedAndAppliedLaterWaitsForThePlacement")]
    private static void CopyRebuildAtBindQueuedWorkIsStaleHeldLinesAreDroppedAndAppliedLaterWaitsForThePlacement()
    {
        PresentationSession session = new PresentationSession();
        ApplyLedger ledger = new ApplyLedger();
        CopyReconcile reconcile = new CopyReconcile();
        CopyRebuild rebuild = RbOpen();
        reconcile.Rebuild = rebuild;
        session.Register(ledger);
        session.Register(reconcile);
        session.Register(rebuild);

        int generation = session.Generation;
        int binding = session.BindingGeneration(RbSim);
        ledger.Settle("Pz", RbSim, 40, ApplyResult.Deferred(ApplyWhy.AttachmentFault), 0);
        RebuildStep step = rebuild.Next(RbCandidate(RbSim), 0L);
        Assert(!step.AppliedLater, "no AppliedLater at make");
        step = rebuild.Phase(RbSim, RebuildPhase.Make, true, 0, 100L);
        Assert(step.Phase == RebuildPhase.Bind && !step.AppliedLater, "nor at bind");

        session.Rebound(RbSim); // the executor's bind: the generation bump
        Assert(!session.BindingCurrent(RbSim, generation, binding), "work queued for the old binding is rejected");
        step = rebuild.Phase(RbSim, RebuildPhase.Bind, true, 344, 200L);
        Assert(step.Phase == RebuildPhase.Baseline && !step.AppliedLater, "baseline next, still no AppliedLater");
        Assert(ledger.Watermark("Pz", RbSim).HasGap, "the gap waits for the placement");
        Assert(rebuild.Report(200L).Contains("/dropped:344/", StringComparison.Ordinal), "held lines dropped and counted");
        Assert(reconcile.RebuildList(200L) == RbSim + "@baseline:0:0:0", reconcile.RebuildList(200L));

        step = rebuild.Phase(RbSim, RebuildPhase.Baseline, true, 0, 300L);
        Assert(step.Phase == RebuildPhase.Retire && step.AppliedLater, "AppliedLater only after the placement");
        ledger.AppliedLater("Pz", RbSim, ledger.Watermark("Pz", RbSim).Received);
        Assert(!ledger.Watermark("Pz", RbSim).HasGap, "the gap closes");
    }

    [Test("CopyRebuild.DespawnDestroysTheNewSimAndAResetKeepsTheOldInstanceRetired")]
    private static void CopyRebuildDespawnDestroysTheNewSimAndAResetKeepsTheOldInstanceRetired()
    {
        CopyRebuild during = RbOpen();
        during.Next(RbCandidate(RbSim), 0L);
        during.Phase(RbSim, RebuildPhase.Make, true, 0, 100L);
        Assert(during.Despawn(RbSim, 200L), "DESPAWN_SIM during a rebuild: the made Sim is destroyed");
        Assert(during.InFlight == 0 && !during.Overrides(RbSim) && during.Report(200L).Contains("/failed:despawn:1/", StringComparison.Ordinal),
            during.Report(200L));

        CopyRebuild after = RbOpen();
        RbComplete(after, RbSim, 9001uL, 0L);
        Assert(after.Overrides(RbSim) && after.PhaseOf(RbSim) == "rebuilt", "rebuilt: the override maps the id");
        Assert(after.Despawn(RbSim, 100L) && !after.Overrides(RbSim), "after: the new Sim is destroyed and the override dropped");
        Assert(!after.Despawn(RbSim, 200L), "nothing left to destroy");

        PresentationSession session = new PresentationSession();
        CopyRebuild early = RbOpen();
        session.Register(early);
        early.Next(RbCandidate(RbSim), 0L);
        early.Phase(RbSim, RebuildPhase.Make, true, 0, 100L);
        session.Begin("test");
        RebuildStep ended = early.Next(RbCandidate(RbSim), 200L);
        Assert(ended.Phase == RebuildPhase.Failed && ended.FailedPhase == RebuildPhase.Bind && ended.DestroyNew && !ended.Unbind,
            "a reset before the bind ends the rebuild: the old copy stays bound");

        CopyRebuild retired = RbOpen();
        PresentationSession second = new PresentationSession();
        second.Register(retired);
        RbComplete(retired, RbSim, 9001uL, 0L);
        RebuildCandidate other = RbCandidate(2uL);
        retired.Next(other, 1000L);
        retired.Phase(2uL, RebuildPhase.Make, true, 0, 1000L);
        retired.Phase(2uL, RebuildPhase.Bind, true, 0, 1000L);
        second.Begin("test");
        Assert(retired.OldAlive == 1 && retired.OldAliveOf(RbSim) == 1, "a reset keeps the old instance retired and counted");
        Assert(retired.Overrides(RbSim) && retired.Overrides(2uL), "and keeps the overrides");
        Assert(retired.Next(other, 1100L).Phase == RebuildPhase.Baseline, "a rebuild past its bind runs on");
    }
}
