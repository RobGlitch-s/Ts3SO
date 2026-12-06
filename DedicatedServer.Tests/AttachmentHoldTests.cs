using System;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// AttachmentHold.Decide and the hold rule (internal documentation, piece 5, part 3: attachment holds with no
/// fence): the four causes, a parented copy whose parent matches, the hold rule at 5 s and 30 s, an absent server
/// parent, a 2,338 s hold, and the fence an absent parent ends. Spec tests 7 to 11.
/// </summary>
internal static partial class Program
{
    // A copy seated in parent 600 on the client while the server's Sim is in bound parent 601, its Pz Deferred parented.
    private static Rc RcHeld(long ageMs)
    {
        Rc rc = new Rc();
        rc.C.ParentId = 600uL;
        rc.C.Slot = "seat0";
        rc.S.ParentId = 601uL;
        rc.S.Slot = "seat0";
        rc.S.ParentBound = true;
        rc.S.GapWhy = ApplyWhy.Parented;
        rc.S.GapSinceMs = rc.Now - ageMs;
        return rc;
    }

    [Test("AttachmentHold.EachCauseGivesItsWhy")]
    private static void AttachmentHoldEachCauseGivesItsWhy()
    {
        Assert(AttachmentHold.Decide(true, true, true, true, 1uL, "a", true, 2uL, "a") == ApplyWhy.Attachment, "a pending fence first");
        Assert(AttachmentHold.Decide(false, true, true, true, 1uL, "a", true, 2uL, "a") == ApplyWhy.AttachmentFault, "a fault mark");
        Assert(AttachmentHold.Decide(false, false, true, true, 1uL, "a", true, 2uL, "a") == ApplyWhy.AttachmentRun, "a live run");
        Assert(AttachmentHold.Decide(false, false, false, true, 1uL, "a", true, 2uL, "a") == ApplyWhy.Parented, "a slot parent alone");
        Assert(AttachmentHold.Decide(false, false, false, false, 0uL, null, true, 0uL, null) == null, "nothing holds it");
        Assert(AttachmentHold.ToResult(ApplyWhy.AttachmentRun).Outcome == ApplyOutcome.Deferred
            && AttachmentHold.ToResult(ApplyWhy.AttachmentRun).Why == ApplyWhy.AttachmentRun, "Deferred with the cause");
    }

    [Test("AttachmentHold.SameParentIsAppliedADifferentOneIsHeldAndSettledOnce")]
    private static void AttachmentHoldSameParentIsAppliedADifferentOneIsHeldAndSettledOnce()
    {
        Assert(AttachmentHold.Decide(false, false, false, true, 601uL, "seat0", true, 601uL, "seat0") == ApplyWhy.Parent, "same parent and slot");
        ApplyResult same = AttachmentHold.ToResult(ApplyWhy.Parent);
        Assert(same.IsApplied && same.Why == ApplyWhy.Parent, "Applied, by parent");
        Assert(AttachmentHold.Decide(false, false, false, true, 601uL, "seat1", true, 601uL, "seat0") == ApplyWhy.Parented, "another slot");
        Assert(AttachmentHold.Decide(false, false, false, true, 601uL, "seat0", false, 601uL, "seat0") == ApplyWhy.Parented,
            "the server's parent not known: held");
        Assert(AttachmentHold.Decide(false, false, false, true, 0uL, null, true, 0uL, null) == ApplyWhy.Parented, "an unmapped parent");

        Rc rc = RcHeld(0L);
        rc.Obs();
        rc.Run(4900L);
        Assert(rc.R.CountedOf("gap:parented") == 0L, "not counted before 5 s");
        rc.Run(100L);
        Assert(rc.R.CountedOf("gap:parented") == 1L, "counted at 5 s");
        Assert(!rc.R.Next(RcSim).Any, "nothing settles before 30 s");
        rc.Run(25000L);
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.ParentSettle && step.Field == ReconcileField.Parent && !step.Unparent && step.FenceId == null,
            "the hold rule applies the newest T: " + step.Rung);
        Assert(!rc.R.Next(RcSim).Any, "once");
        Assert(rc.R.CountedOf("parent") == 0L, "the parent field waits on the hold rule, it does not climb its own ladder");
        rc.R.Repaired(step, true, rc.Now);
        rc.C.ParentId = 601uL;
        rc.S.GapWhy = null; // the next Pz is Applied by parent
        rc.S.GapSinceMs = -1L;
        rc.Run(100L);
        Assert(rc.R.Report(rc.Now).Contains("/holds:settled:1+repaired:1+parentAbsent:0/", StringComparison.Ordinal), rc.R.Report(rc.Now));

        Rc run = RcHeld(30000L);
        run.C.StairWaiter = true;
        run.Obs();
        Assert(run.R.Next(RcSim).Rung == ReconcileRung.Rebaseline, "with a native run: rung 3");
    }

    [Test("AttachmentHold.AnAbsentServerParentGivesParentAbsentAndNoneGivesU")]
    private static void AttachmentHoldAnAbsentServerParentGivesParentAbsentAndNoneGivesU()
    {
        Rc none = RcHeld(30000L);
        none.S.ParentId = 0uL;
        none.S.Slot = null;
        none.Obs();
        ReconcileStep u = none.R.Next(RcSim);
        Assert(u.Rung == ReconcileRung.ParentSettle && u.Unparent, "the server's Sim has none at T: its newest U");

        Rc absent = RcHeld(30000L);
        absent.S.ParentId = 602uL;
        absent.S.ParentBound = false;
        absent.S.ParentAbsent = true;
        absent.Obs();
        Assert(!absent.R.Next(RcSim).Any, "an absent parent has no step");
        Assert(absent.R.ParentAbsent(RcSim), "parent-absent");
        string why = AttachmentHold.Decide(false, false, false, true, 600uL, "seat0", true, 602uL, "seat0", absent.R.ParentAbsent(RcSim));
        Assert(why == ApplyWhy.ParentAbsent && AttachmentHold.ToResult(why).Outcome == ApplyOutcome.Rejected, "its lines are Rejected parent-absent");
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", RcSim, 7, ApplyResult.Deferred(ApplyWhy.Parented), 0);
        ledger.Settle("Pz", RcSim, 8, AttachmentHold.ToResult(why), 1);
        Assert(!ledger.Watermark("Pz", RcSim).HasGap, "and retired");

        Rc awaiting = RcHeld(30000L);
        awaiting.S.ParentId = 603uL;
        awaiting.S.ParentBound = false; // still awaiting its binding
        awaiting.Obs();
        Assert(!awaiting.R.Next(RcSim).Any && !awaiting.R.ParentAbsent(RcSim), "awaiting: nothing yet");
        awaiting.S.ParentAbsent = true;
        awaiting.Run(100L);
        Assert(awaiting.R.ParentAbsent(RcSim), "absent once the streamed set says so");
    }

    [Test("AttachmentHold.ALongHoldIsSettledOnceNotEveryTick")]
    private static void AttachmentHoldALongHoldIsSettledOnceNotEveryTick()
    {
        Rc rc = RcHeld(2338000L); // Pz#18031288061671317008, Deferred for about 2,338 s
        int steps = 0;
        rc.Each = delegate { if (rc.R.Next(RcSim).Any) steps++; };
        rc.Obs();
        rc.Run(60000L);
        Assert(steps == 1, "one step in a minute of ticks: " + steps);
        Assert(rc.R.HoldsSettled == 1L, "settled once");
        Assert(rc.R.IsDiverged(RcSim, ReconcileField.Parent), "still held 30 s after its step: Diverged");
        Assert(rc.R.CountedOf("gap:parented") == 1L, "counted once");
    }

    [Test("AttachmentHold.AnAbsentParentEndsAFenceUnboundFence")]
    private static void AttachmentHoldAnAbsentParentEndsAFenceUnboundFence()
    {
        Rc rc = RcFenced(30000L);
        rc.S.ParentId = 502uL;
        rc.S.ParentBound = false;
        rc.Obs();
        Assert(rc.R.FenceUnbound(RcSim) && !rc.R.Next(RcSim).Any, "awaiting the parent: fence-unbound, as in piece 4");
        rc.S.ParentAbsent = true;
        rc.Run(100L);
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.FenceRelease && step.ParentAbsent && step.FenceId == "f1",
            "released with skip 7964 parent-absent: " + step.Rung);
        Assert(!rc.R.FenceUnbound(RcSim) && rc.R.ParentAbsent(RcSim), "no longer fence-unbound");

        Rc running = RcFenced(30000L);
        running.S.ParentId = 502uL;
        running.S.ParentBound = false;
        running.S.ParentAbsent = true;
        running.C.RecoveryRuns = 1;
        running.Obs();
        ReconcileStep stop = running.R.Next(RcSim);
        Assert(stop.Rung == ReconcileRung.Rebaseline && !stop.ParentAbsent, "with a native run it stays rung 3");
    }
}
