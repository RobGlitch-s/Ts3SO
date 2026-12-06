using System;
using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyReconcile (internal documentation, piece 4: per-copy reconciliation) with a fake clock and hand-built
/// views: each field's tolerance and window edges, the excuses, the fence rule and the unbound tally, the repair ladder,
/// the instant flags and the report. Spec tests 1 to 6.
/// </summary>
internal static partial class Program
{
    private const ulong RcSim = 7001uL;
    private const ulong RcOther = 7002uL;

    // One copy against its server view, on a fake clock that ticks every 100 ms (never a hitch on its own).
    private sealed class Rc
    {
        internal readonly CopyReconcile R;
        internal readonly ServerView S = new ServerView();
        internal readonly CopyView C = new CopyView();
        internal readonly List<string> Notes = new List<string>();
        internal long Now = 10000000L; // late enough that a 2,338 s old fence start is still a positive time
        internal long Tick = 1L;
        internal Action? Each;

        internal Rc()
            : this(new CopyReconcile(), RcSim)
        {
        }

        internal Rc(CopyReconcile reconcile, ulong sim)
        {
            R = reconcile;
            S.Sim = sim;
            S.Bound = true;
            S.ForwardX = 1.0;
            C.Exists = true;
            C.ForwardX = 1.0;
            R.Watch(null, delegate(ulong who, string what) { Notes.Add(who + " " + what); });
        }

        internal void Obs()
        {
            R.Observe(S, C, Now, Tick);
            Each?.Invoke();
        }

        // Advance ms in ticks of at most 100 ms, observing at each.
        internal void Run(long ms)
        {
            while (ms > 0L)
            {
                long d = ms > 100L ? 100L : ms;
                Now += d;
                Tick++;
                ms -= d;
                Obs();
            }
        }

        internal bool Noted(string text)
        {
            foreach (string note in Notes)
            {
                if (note.Contains(text, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static void RcFacing(CopyView copy, double degrees)
    {
        double rad = degrees * Math.PI / 180.0;
        copy.ForwardX = Math.Cos(rad);
        copy.ForwardZ = Math.Sin(rad);
    }

    // ---- 1. Each field at its tolerance and window edges ------------------------------------------------------------

    private static void RcWindowEdges(string field, long window, Action<Rc, bool> set)
    {
        Rc inside = new Rc();
        set(inside, false);
        inside.Obs();
        inside.Run(window * 2L + 500L);
        Assert(inside.R.CountedOf(field) == 0L, field + ": inside the tolerance never counts");

        Rc edge = new Rc();
        set(edge, true);
        edge.Obs();
        if (window == 0L)
        {
            Assert(edge.R.CountedOf(field) == 1L, field + ": a zero window counts at once");
            edge.Run(1000L);
            Assert(edge.R.CountedOf(field) == 1L, field + ": counted once");
            return;
        }

        edge.Run(window - 1L);
        Assert(edge.R.CountedOf(field) == 0L, field + ": outside for window minus 1 ms does not count");
        edge.Run(1L);
        Assert(edge.R.CountedOf(field) == 1L, field + ": outside for the whole window counts");
        edge.Run(window * 2L);
        Assert(edge.R.CountedOf(field) == 1L, field + ": counted once");

        Rc restart = new Rc();
        set(restart, true);
        restart.Obs();
        restart.Run(window - 100L);
        set(restart, false);
        restart.Run(100L);
        set(restart, true);
        restart.Run(100L);
        restart.Run(window - 1L);
        Assert(restart.R.CountedOf(field) == 0L, field + ": one tick back inside restarts the window");
        restart.Run(1L);
        Assert(restart.R.CountedOf(field) == 1L, field + ": the restarted window counts at its end");
    }

    [Test("CopyReconcile.EveryFieldHasItsToleranceAndWindow")]
    private static void CopyReconcileEveryFieldHasItsToleranceAndWindow()
    {
        RcWindowEdges("position", 2500L, delegate(Rc rc, bool outside) { rc.C.X = outside ? 0.26 : 0.25; });
        RcWindowEdges("route-behind", 1000L, delegate(Rc rc, bool outside)
        {
            rc.S.Walking = true;
            rc.C.ClientWalk = true;
            rc.S.X = outside ? 1.01 : 1.0;
        });
        RcWindowEdges("facing", 2500L, delegate(Rc rc, bool outside) { RcFacing(rc.C, outside ? 30.5 : 29.5); });
        RcWindowEdges("posture", 2000L, delegate(Rc rc, bool outside)
        {
            rc.S.Posture = "stand";
            rc.C.Posture = outside ? "sit" : "stand";
        });
        RcWindowEdges("parent", 1000L, delegate(Rc rc, bool outside)
        {
            rc.S.ParentId = 55uL;
            rc.S.Slot = "seat0";
            rc.C.ParentId = outside ? 0uL : 55uL;
            rc.C.Slot = outside ? null : "seat0";
        });
        RcWindowEdges("route", 1000L, delegate(Rc rc, bool outside) { rc.S.Walking = outside; });
        RcWindowEdges("outfit", 3000L, delegate(Rc rc, bool outside)
        {
            rc.S.OutfitRevision = 2;
            rc.C.OutfitRevision = outside ? 1 : 2;
        });
        RcWindowEdges("existence", 2000L, delegate(Rc rc, bool outside) { rc.C.Exists = !outside; });
        RcWindowEdges("description", 0L, delegate(Rc rc, bool outside)
        {
            rc.S.DescriptionId = 70uL;
            rc.C.DescriptionId = outside ? 71uL : 70uL;
        });
    }

    [Test("CopyReconcile.FieldsAreNotComparedWhileTheirRuleSaysSo")]
    private static void CopyReconcileFieldsAreNotComparedWhileTheirRuleSaysSo()
    {
        Rc rc = new Rc();
        rc.C.X = 3.0;
        rc.C.OnObject = true;          // position: on an object within mirror.posture-snap
        RcFacing(rc.C, 90.0);
        rc.C.Seated = true;            // facing: the seat settle owns it
        rc.S.Posture = "sit";
        rc.C.Posture = "stand";
        rc.C.PostureClip = true;       // posture: a clip is playing
        rc.S.OutfitRevision = 3;
        rc.S.OutfitHeld = true;        // outfit: held behind a walk
        rc.Obs();
        rc.Run(10000L);
        Assert(rc.R.CountedOf("position") == 0L && rc.R.CountedOf("facing") == 0L && rc.R.CountedOf("posture") == 0L
            && rc.R.CountedOf("outfit") == 0L, "nothing counts while its field is not compared");
    }

    // ---- 2. Excuses ----------------------------------------------------------------------------------------------------

    [Test("CopyReconcile.AHitchRestartsEveryWindow")]
    private static void CopyReconcileAHitchRestartsEveryWindow()
    {
        Rc rc = new Rc();
        rc.C.X = 1.0;
        rc.Obs();
        rc.Run(2000L);
        rc.Now += 400L;                // a probe tick 400 ms after the last one
        rc.Tick++;
        rc.Obs();
        Assert(rc.R.Hitches == 1L, "a late probe tick is a hitch");
        rc.Run(2400L);
        Assert(rc.R.CountedOf("position") == 0L, "the hitch restarted the window");
        rc.Run(100L);
        Assert(rc.R.CountedOf("position") == 1L, "the restarted window counts at its end");

        rc.Now += 100L;
        rc.Tick += 5L;                 // a game-tick gap of 5
        rc.Obs();
        Assert(rc.R.Hitches == 2L, "a game-tick gap above 3 is a hitch");
    }

    [Test("CopyReconcile.AStarvedChannelReadsStarved")]
    private static void CopyReconcileAStarvedChannelReadsStarved()
    {
        Rc rc = new Rc();
        rc.S.Walking = true;
        rc.C.ClientWalk = true;
        rc.S.X = 5.0;                  // the copy is 5 m behind the server's (stale) place
        long stamp = 1000L;
        rc.Each = null;
        for (int i = 0; i < 3; i++)
        {
            stamp += 100L;
            rc.S.PzStamp = stamp;
            rc.S.StreamStamp = stamp;
            rc.Run(100L);
        }

        Assert(rc.R.StarvedTotal == 0L, "a channel keeping its cadence is not starved");
        long stream = stamp;
        rc.Each = delegate { };
        for (int i = 0; i < 30; i++)
        {
            stream += 100L;
            rc.S.StreamStamp = stream; // the stream goes on; the entity's Pz stamp stays
            rc.Run(100L);
        }

        Assert(rc.R.StarvedTotal == 1L, "the channel starved once");
        Assert(rc.R.ExplainedOf("starved") >= 1L, "the field reads starved");
        Assert(rc.R.CountedOf("route-behind") == 0L, "a starved view counts no mismatch");
    }

    [Test("CopyReconcile.AParentedSimsStarvationIsReadFromItsParent")]
    private static void CopyReconcileAParentedSimsStarvationIsReadFromItsParent()
    {
        Rc rc = new Rc();
        rc.S.ParentId = 900uL;         // in the car
        rc.C.ParentId = 900uL;
        rc.S.PzStamp = 10L;
        rc.S.StreamStamp = 10L;
        rc.Obs();
        rc.S.PzStamp = 20L;            // the Sim's own channel: a cadence of 10, then still
        rc.Run(100L);
        long parent = 20L;
        for (int i = 0; i < 10; i++)
        {
            parent += 100L;
            rc.S.ParentPzStamp = parent;
            rc.S.StreamStamp = parent;
            rc.Run(100L);
        }

        Assert(rc.R.StarvedTotal == 0L, "the Sim's own still channel does not starve a parented Sim");
        long stream = parent;
        for (int i = 0; i < 4; i++)
        {
            stream += 100L;
            rc.S.StreamStamp = stream; // the car's poses stop arriving
            rc.Run(100L);
        }

        Assert(rc.R.StarvedTotal == 1L, "the parent's channel starved (meas-3's car)");
        rc.C.X += 12.6;                // the car's idle restart: the newest pose at once
        rc.Run(100L);
        Assert(rc.R.MovesUnexplained == 0L && rc.R.MovesPortal == 0L, "a starved jump is not an unexplained move");
        Assert(rc.Noted("reconcile move starved"), "the jump is noted as starved");
    }

    [Test("CopyReconcile.AnOpenGapExcusesItsFieldsUntilItsLimit")]
    private static void CopyReconcileAnOpenGapExcusesItsFieldsUntilItsLimit()
    {
        Rc rc = new Rc();
        rc.C.X = 1.0;
        rc.S.GapWhy = ApplyWhy.MirrorSettle;
        rc.S.GapSinceMs = rc.Now;
        rc.Obs();
        rc.Run(2400L);
        Assert(rc.R.CountedOf("position") == 0L, "the gap excuses position within its limit");
        Assert(rc.R.ExplainedOf("gap:mirror-settle") >= 1L, "explained by the gap");
        Assert(rc.R.CountedOf("gap:mirror-settle") == 0L, "the gap is inside its limit");
        rc.Run(100L);
        Assert(rc.R.CountedOf("gap:mirror-settle") == 1L, "past its limit the gap counts as gap:<why>");
        rc.Run(2499L);
        Assert(rc.R.CountedOf("position") == 0L, "the field's own window starts at the limit");
        rc.Run(1L);
        Assert(rc.R.CountedOf("position") == 1L, "then the field counts");
        rc.Run(5000L);
        Assert(rc.R.CountedOf("gap:mirror-settle") == 1L, "the gap counted once");

        Rc walk = new Rc();
        walk.S.Walking = true;
        walk.S.GapWhy = ApplyWhy.ClientWalk;
        walk.S.GapSinceMs = walk.Now;
        walk.Obs();
        walk.Run(30000L);
        Assert(walk.R.CountedOf("route") == 0L && walk.R.CountedOf("gap:client-walk") == 0L,
            "client-walk has no limit of its own (piece 2's hold limit bounds it)");
    }

    [Test("CopyReconcile.PieceTwoOwnsRouteAndPositionWhileItRecovers")]
    private static void CopyReconcilePieceTwoOwnsRouteAndPositionWhileItRecovers()
    {
        Rc rc = new Rc();
        rc.C.ClientWalk = true;        // the copy walks on, the server's Sim has stopped
        rc.C.RecoveryState = CopyRecoveryState.StopRequested;
        rc.C.RecoveryRuns = 1;
        rc.S.X = 3.0;
        rc.Obs();
        rc.Run(5000L);
        Assert(rc.R.CountedOf("route") == 0L && rc.R.CountedOf("route-behind") == 0L, "a stopped walk is piece 2's");
        Assert(rc.R.ExplainedOf("recovering") >= 1L, "reported as recovering");

        Rc ride223 = new Rc();
        ride223.S.Walking = true;
        ride223.C.ClientWalk = true;   // an ordinary walk, stalled 1.97 m short
        ride223.C.RecoveryState = CopyRecoveryState.Running;
        ride223.C.RecoveryRuns = 1;
        ride223.S.X = 1.97;
        ride223.Obs();
        ride223.Run(2000L);
        Assert(ride223.R.CountedOf("route-behind") == 1L, "ride 223: counted route-behind on the copy's own walk");
    }

    // ---- 3. The fence rule and the unbound tally ------------------------------------------------------------------------

    private static Rc RcFenced(long ageMs)
    {
        Rc rc = new Rc();
        rc.S.ParentId = 500uL;
        rc.S.Slot = "slot1";
        rc.C.ParentId = 500uL;
        rc.C.Slot = "slot1";
        rc.C.FenceId = "f1";
        rc.C.FenceSinceMs = rc.Now - ageMs;
        rc.C.Held = 12;
        return rc;
    }

    [Test("CopyReconcile.AFenceIsFlaggedAtFiveSeconds")]
    private static void CopyReconcileAFenceIsFlaggedAtFiveSeconds()
    {
        Rc rc = RcFenced(0L);
        rc.Obs();
        rc.Run(4900L);
        Assert(!rc.R.FenceStuck(RcSim) && rc.R.CountedOf("gap:attachment") == 0L, "not flagged before 5 s");
        rc.Run(100L);
        Assert(rc.R.FenceStuck(RcSim), "flagged at 5 s");
        Assert(rc.R.CountedOf("gap:attachment") == 1L, "counted gap:attachment");
        string list = rc.R.FenceList(rc.Now);
        Assert(list == RcSim + "@fence-f1:5000:500:500:12", "listed as fence-stuck: " + list);
        Assert(!rc.R.Next(RcSim).Any, "nothing is repaired before 30 s");
    }

    [Test("CopyReconcile.AtThirtySecondsTheRightParentReleasesTheFence")]
    private static void CopyReconcileAtThirtySecondsTheRightParentReleasesTheFence()
    {
        ReconcileField settledField = ReconcileField.Route;
        ReconcileRung settledRung = ReconcileRung.None;
        Rc rc = RcFenced(29900L);
        rc.R.OnSettled(delegate(ulong sim, ReconcileField field, ReconcileRung rung) { settledField = field; settledRung = rung; });
        rc.Obs();
        Assert(!rc.R.Next(RcSim).Any, "not before 30 s");
        rc.Run(100L);
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.FenceRelease && step.FenceId == "f1", "the obligation is met: " + step.Rung);
        Assert(!rc.R.Next(RcSim).Any, "once");
        rc.R.Repaired(step, true, rc.Now);
        rc.C.FenceId = null;           // the shell cleared the fence and released the held lines
        rc.Run(100L);
        Assert(rc.R.RepairedOf(ReconcileRung.FenceRelease) == 1L, "repaired:fence");
        Assert(settledField == ReconcileField.Parent && settledRung == ReconcileRung.FenceRelease, "settled for AppliedLater");
        Assert(rc.R.FenceList(rc.Now) == "-", "the fence is gone from the list");
    }

    [Test("CopyReconcile.AtThirtySecondsADifferentBoundParentAppliesTheNewest")]
    private static void CopyReconcileAtThirtySecondsADifferentBoundParentAppliesTheNewest()
    {
        Rc rc = RcFenced(30000L);
        rc.S.ParentId = 501uL;
        rc.S.ParentBound = true;
        rc.Obs();
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.FenceApply && step.FenceId == "f1", "the newest T/U alone: " + step.Rung);

        Rc unparent = RcFenced(30000L);
        unparent.S.ParentId = 0uL;     // the server's newest is a U
        unparent.S.Slot = null;
        unparent.Obs();
        Assert(unparent.R.Next(RcSim).Rung == ReconcileRung.FenceApply, "a U applies as the newest");
    }

    [Test("CopyReconcile.AnUnboundServerParentIsFenceUnbound")]
    private static void CopyReconcileAnUnboundServerParentIsFenceUnbound()
    {
        Rc rc = RcFenced(30000L);
        rc.S.ParentId = 502uL;
        rc.S.ParentBound = false;
        rc.Obs();
        Assert(!rc.R.Next(RcSim).Any, "an unbound parent is left for piece 5");
        Assert(rc.R.FenceUnbound(RcSim), "fence-unbound");
        Assert(rc.R.FenceList(rc.Now).EndsWith(":unbound", StringComparison.Ordinal), "listed unbound: " + rc.R.FenceList(rc.Now));
        rc.Run(60000L);
        Assert(!rc.R.Next(RcSim).Any, "and never repaired");
    }

    [Test("CopyReconcile.ANativeRunAtThirtySecondsAsksReconcileStopNotAFenceChange")]
    private static void CopyReconcileANativeRunAtThirtySecondsAsksReconcileStopNotAFenceChange()
    {
        string[] runs = { "attachment", "stair", "recovery" };
        foreach (string run in runs)
        {
            Rc rc = RcFenced(30000L);
            rc.S.ParentId = 501uL;
            if (run == "attachment") rc.C.AttachmentRuns = true;
            if (run == "stair") rc.C.StairWaiter = true;
            if (run == "recovery") rc.C.RecoveryRuns = 1;
            rc.Obs();
            ReconcileStep step = rc.R.Next(RcSim);
            Assert(step.Rung == ReconcileRung.Rebaseline && step.FenceId == "f1", run + ": ReconcileStop: " + step.Rung);
            rc.Run(29900L);
            Assert(!rc.R.Next(RcSim).Any, run + ": never a fence change");
            Assert(!rc.R.IsDiverged(RcSim, ReconcileField.Parent), run + ": not diverged inside piece 2's window");
            rc.Run(100L);
            Assert(rc.R.IsDiverged(RcSim, ReconcileField.Parent), run + ": still fenced afterwards: diverged");
            Assert(rc.R.DivergedList(rc.Now).Contains("@parent:fence-f1:", StringComparison.Ordinal), run + ": with the fence id");
        }
    }

    [Test("CopyReconcile.The2338SecondFenceIsRepairedOnceNotEveryTick")]
    private static void CopyReconcileThe2338SecondFenceIsRepairedOnceNotEveryTick()
    {
        Rc rc = RcFenced(2338000L);
        int steps = 0;
        rc.Each = delegate
        {
            if (rc.R.Next(RcSim).Any)
            {
                steps++;
            }
        };
        rc.Obs();
        rc.Run(20000L);
        Assert(steps == 1, "repaired once: " + steps);
        Assert(rc.R.FenceStuck(RcSim) && rc.R.CountedOf("gap:attachment") == 1L, "flagged and counted once");
    }

    [Test("CopyReconcile.UnboundIdsAreTalliedAndThePersistentOneNamed")]
    private static void CopyReconcileUnboundIdsAreTalliedAndThePersistentOneNamed()
    {
        CopyReconcile r = new CopyReconcile();
        long t0 = 50000L;
        for (long t = 0L; t <= 10000L; t += 500L)
        {
            r.NoteUnbound(42uL, t0 + t);
        }

        Assert(!r.UnboundPersistent(42uL), "10 s exactly is not past the limit");
        r.NoteUnbound(42uL, t0 + 10500L);
        Assert(r.UnboundPersistent(42uL), "named unbound-persistent after 10 s");
        for (ulong id = 1uL; id <= 6uL; id++)
        {
            for (ulong n = 0uL; n < id; n++)
            {
                r.NoteUnbound(id, t0 + 10500L);
            }
        }

        string list = r.UnboundList(t0 + 11000L);
        Assert(list == "42:22:11000+6:6:500+5:5:500+4:4:500+3:3:500", "the worst 5 by lines: " + list);
        Assert(r.Counts(t0 + 11000L).Contains("/unboundIds:7/unboundPersistent:1/", StringComparison.Ordinal), r.Counts(t0 + 11000L));

        Rc rc = new Rc(r, 42uL);
        rc.Obs();                      // bound now
        Assert(!r.UnboundPersistent(42uL) && !r.UnboundList(rc.Now).StartsWith("42:", StringComparison.Ordinal), "a binding drops the id");
    }

    // ---- 4. The ladder -------------------------------------------------------------------------------------------------

    [Test("CopyReconcile.TheRungsClimbInOrderThenDiverge")]
    private static void CopyReconcileTheRungsClimbInOrderThenDiverge()
    {
        Rc rc = new Rc();
        rc.C.X = 2.0;
        rc.Obs();
        rc.Run(2500L);
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.Reapply && step.Field == ReconcileField.Position && !step.Place, "rung 1: " + step.Rung);
        Assert(!rc.R.Next(RcSim).Any, "issued once");
        rc.R.Repaired(step, true, rc.Now);
        rc.Run(2400L);
        Assert(!rc.R.Next(RcSim).Any, "the next rung waits a full window");
        rc.Run(100L);
        step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.Resync, "rung 2: " + step.Rung);
        rc.R.Repaired(step, true, rc.Now);
        rc.Run(2500L);
        Assert(!rc.R.Next(RcSim).Any, "no rung 3 without a live run");
        Assert(rc.R.IsDiverged(RcSim, ReconcileField.Position), "every rung used: diverged");
        Assert(rc.R.DivergedList(rc.Now) == RcSim + "@position:2.00:7500:resync", rc.R.DivergedList(rc.Now));
        rc.Run(20000L);
        Assert(!rc.R.Next(RcSim).Any && rc.R.IsDiverged(RcSim, ReconcileField.Position), "diverged is terminal");
        rc.C.X = 0.0;
        rc.Run(100L);
        Assert(!rc.R.IsDiverged(RcSim, ReconcileField.Position), "back inside ends it");
        Assert(rc.R.RepairedOf(ReconcileRung.Reapply) == 0L && rc.R.RepairedOf(ReconcileRung.Resync) == 0L, "a diverged field is not repaired");
    }

    [Test("CopyReconcile.ARungThatWorksEndsTheClimbAndSettles")]
    private static void CopyReconcileARungThatWorksEndsTheClimbAndSettles()
    {
        int settled = 0;
        Rc rc = new Rc();
        rc.R.OnSettled(delegate(ulong sim, ReconcileField field, ReconcileRung rung)
        {
            if (sim == RcSim && field == ReconcileField.Position && rung == ReconcileRung.Reapply) settled++;
        });
        rc.C.X = 2.0;
        rc.Obs();
        rc.Run(2500L);
        ReconcileStep step = rc.R.Next(RcSim);
        rc.R.Repaired(step, true, rc.Now);
        rc.C.X = 0.1;                  // the mirror walked it there
        rc.Run(100L);
        Assert(rc.R.RepairedOf(ReconcileRung.Reapply) == 1L, "repaired:reapply");
        Assert(settled == 1, "settled once (AppliedLater for Pz)");
        rc.Run(5000L);
        Assert(!rc.R.Next(RcSim).Any, "the climb ended");
    }

    [Test("CopyReconcile.ServerWalksCopyStandsWalksFirstThenPlaces")]
    private static void CopyReconcileServerWalksCopyStandsWalksFirstThenPlaces()
    {
        Rc rc = new Rc();
        rc.S.Walking = true;           // rig-336: the copy's own plan failed, it stands
        rc.S.X = 0.97;
        rc.Obs();
        rc.Run(1000L);
        Assert(rc.R.CountedOf("route") == 1L, "counted route within 1 s");
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.Reapply && step.Field == ReconcileField.Route && !step.Place, "a mirror walk first");
        rc.R.Repaired(step, false, rc.Now);  // the walk's route search failed
        step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.Reapply && step.Field == ReconcileField.Route && step.Place, "then the placement");
        Assert(!rc.R.Next(RcSim).Any, "once");
        rc.R.Repaired(step, true, rc.Now);
        rc.C.ClientWalk = true;        // the mirror walk follows the server's path
        rc.Run(100L);
        Assert(rc.R.RepairedOf(ReconcileRung.Reapply) == 1L, "repaired:reapply");
    }

    [Test("CopyReconcile.ALiveRunGetsRungThreeOnce")]
    private static void CopyReconcileALiveRunGetsRungThreeOnce()
    {
        Rc rc = new Rc();
        rc.S.Posture = "stand";
        rc.C.Posture = "sit";
        rc.C.RecoveryState = CopyRecoveryState.Running;
        rc.C.RecoveryRuns = 1;
        rc.Obs();
        rc.Run(2000L);
        ReconcileStep step = rc.R.Next(RcSim);
        Assert(step.Rung == ReconcileRung.Rebaseline && step.Field == ReconcileField.Posture, "no rung 1 or 2 with a live run: " + step.Rung);
        rc.R.Repaired(step, true, rc.Now);
        int more = 0;
        rc.Each = delegate { if (rc.R.Next(RcSim).Any) more++; };
        rc.Run(10000L);
        Assert(more == 0, "ReconcileStop once: " + more);
        Assert(rc.R.IsDiverged(RcSim, ReconcileField.Posture), "then diverged");
    }

    [Test("CopyReconcile.TheBudgetsAreBoundedAndShared")]
    private static void CopyReconcileTheBudgetsAreBoundedAndShared()
    {
        // Rung 1: 2 per field per 30 s.
        Rc rc = new Rc();
        rc.S.Posture = "stand";
        ReconcileRung[] seen = new ReconcileRung[3];
        for (int episode = 0; episode < 3; episode++)
        {
            rc.C.Posture = "sit";
            rc.Run(2100L);
            ReconcileStep step = rc.R.Next(RcSim);
            seen[episode] = step.Rung;
            rc.R.Repaired(step, true, rc.Now);
            rc.C.Posture = "stand";
            rc.Run(100L);
        }

        Assert(seen[0] == ReconcileRung.Reapply && seen[1] == ReconcileRung.Reapply && seen[2] == ReconcileRung.Resync,
            "the third episode in 30 s skips rung 1: " + seen[0] + "," + seen[1] + "," + seen[2]);
        rc.Run(30000L);
        rc.C.Posture = "sit";
        rc.Run(2100L);
        Assert(rc.R.Next(RcSim).Rung == ReconcileRung.Reapply, "rung 1 again after 30 s");

        // Rung 2 shares piece 2's RepairLimit (3 in 120 s).
        Rc shared = new Rc();
        shared.C.RecoveryRepairs = CopyRecoveryLimits.DefaultRepairLimit;
        shared.C.X = 2.0;
        shared.Obs();
        shared.Run(2500L);
        ReconcileStep first = shared.R.Next(RcSim);
        Assert(first.Rung == ReconcileRung.Reapply, "rung 1 is not piece 2's budget");
        shared.R.Repaired(first, true, shared.Now);
        shared.Run(2500L);
        Assert(!shared.R.Next(RcSim).Any && shared.R.IsDiverged(RcSim, ReconcileField.Position), "piece 2 spent the budget: no resync");

        Rc own = new Rc();
        own.C.RecoveryRepairs = CopyRecoveryLimits.DefaultRepairLimit - 1;
        int resyncs = 0;
        for (int episode = 0; episode < 4; episode++)
        {
            own.C.X = 2.0;
            own.Run(2600L);
            ReconcileStep step = own.R.Next(own.S.Sim);
            while (step.Any && step.Rung != ReconcileRung.Resync)
            {
                own.R.Repaired(step, true, own.Now);
                own.Run(2600L);
                step = own.R.Next(own.S.Sim);
            }

            if (step.Rung == ReconcileRung.Resync)
            {
                resyncs++;
                own.R.Repaired(step, true, own.Now);
            }

            own.C.X = 0.0;
            own.Run(100L);
        }

        Assert(resyncs == 1, "one resync left in piece 2's window: " + resyncs);
    }

    [Test("CopyReconcile.AFaultedCopyIsReportedForRebuildAndNeverRepaired")]
    private static void CopyReconcileAFaultedCopyIsReportedForRebuildAndNeverRepaired()
    {
        Rc rc = new Rc();
        rc.C.RecoveryState = CopyRecoveryState.Faulted;
        rc.C.Held = 344;
        rc.S.Posture = "stand";
        rc.C.Posture = "sit";
        rc.C.X = 4.0;
        rc.C.FenceId = "f9";
        rc.C.FenceSinceMs = rc.Now - 60000L;
        int steps = 0;
        rc.Each = delegate { if (rc.R.Next(RcSim).Any) steps++; };
        rc.Obs();
        rc.Run(20000L);
        Assert(steps == 0, "a Faulted copy is never repaired");
        Assert(rc.R.NeedsRebuild(RcSim), "faulted, needs rebuild");
        Assert(rc.R.RebuildList(rc.Now) == RcSim + "@faulted:20000:344:0", rc.R.RebuildList(rc.Now));
        Assert(rc.R.Counts(rc.Now).Contains("/faultedNative:1/", StringComparison.Ordinal), rc.R.Counts(rc.Now));
        Assert(rc.R.CountedOf("posture") == 0L && rc.R.CountedOf("position") == 0L, "nothing is counted on it");
    }

    [Test("CopyReconcile.AResetAndARebindDropRecords")]
    private static void CopyReconcileAResetAndARebindDropRecords()
    {
        Rc rc = new Rc();
        rc.C.X = 2.0;
        rc.Obs();
        rc.Run(2500L);
        rc.R.NoteUnbound(99uL, rc.Now);
        Assert(rc.R.Copies == 1, "one record");
        Assert(rc.R.Rebound(RcSim) && rc.R.Copies == 0 && !rc.R.Next(RcSim).Any, "a rebind drops the id's record");
        rc.Run(2600L);
        Assert(rc.R.Next(RcSim).Rung == ReconcileRung.Reapply, "the new binding starts its own window");
        Assert(rc.R.Drop(4) == 1 && rc.R.Copies == 0 && rc.R.Generation == 4, "a session reset drops every record");
        Assert(!rc.R.Next(RcSim).Any && rc.R.UnboundList(rc.Now) == "-", "and the unbound tally");
        Assert(rc.R.Name == "copyReconcile", "its session store name");
    }

    // ---- 5. Instant flags ----------------------------------------------------------------------------------------------

    [Test("CopyReconcile.UnexplainedMoveAndPortalStepOverAStepSeries")]
    private static void CopyReconcileUnexplainedMoveAndPortalStepOverAStepSeries()
    {
        Rc rc = new Rc();
        rc.S.X = 0.0;
        rc.Obs();
        for (int i = 0; i < 3; i++)
        {
            rc.C.X += 0.1;             // small steps: native settling, inside the threshold
            rc.Run(100L);
        }

        Assert(rc.R.MovesUnexplained == 0L, "steps under 0.35 m are not flagged");
        rc.C.X += 0.5;                 // rig-332's overshoot: walking=0
        rc.Run(100L);
        Assert(rc.R.MovesUnexplained == 1L && rc.Noted("unexplained-move 0.50m walking=0"), "an unexplained move");

        rc.C.PortalLegMs = 200L;       // a stair leg began 200 ms ago (rig-330's 0.49 m)
        rc.C.X += 0.49;
        rc.Run(100L);
        Assert(rc.R.MovesPortal == 1L && rc.R.MovesUnexplained == 1L, "a portal-step");
        rc.C.PortalLegMs = 600L;
        rc.C.X += 0.49;
        rc.Run(100L);
        Assert(rc.R.MovesUnexplained == 2L, "a leg older than 0.5 s does not explain it");

        rc.C.PortalLegMs = -1L;
        rc.C.PlacedM = 0.6;            // a shell placement explains it
        rc.C.X += 0.6;
        rc.Run(100L);
        rc.C.PlacedM = 0.0;
        rc.S.Speed = 5.0;              // 5 m/s * 0.1 s + 0.2 m = 0.7 m
        rc.C.ClientWalk = true;        // a walking copy keeping the server's pace
        rc.C.X += 0.6;
        rc.Run(100L);
        Assert(rc.R.MovesUnexplained == 2L, "a placement or the server's speed explains a move");

        rc.C.ClientWalk = false;
        rc.S.Speed = 0.0;
        rc.Now += 400L;                // a hitch frame: no move flag
        rc.Tick++;
        rc.C.X += 3.0;
        rc.Obs();
        Assert(rc.R.MovesUnexplained == 2L && rc.R.Hitches == 1L, "a hitch is not an unexplained move");

        for (int i = 0; i < 5; i++)
        {
            rc.C.X += 0.19;            // rig-332: 0.19 m a tick after its walk end, walking=0
            rc.Run(100L);
        }

        Assert(rc.R.MovesUnexplained == 3L && rc.Noted("unexplained-move 0.38m walking=0 drift"), "native drift is flagged once");

        rc.C.ParentId = 900uL;         // in a car: its moves are the car's
        for (int i = 0; i < 5; i++)
        {
            rc.C.X += 2.8;
            rc.Run(100L);
        }

        Assert(rc.R.MovesUnexplained == 3L, "a parented copy's moves are never unexplained");
    }

    [Test("CopyReconcile.ASnapNamesItsContextAndTheMismatchItEnded")]
    private static void CopyReconcileASnapNamesItsContextAndTheMismatchItEnded()
    {
        Rc rc = new Rc();
        rc.C.X = 2.27;
        rc.Obs();
        rc.Run(1000L);
        rc.C.X = 0.0;                  // the walk end snap
        rc.C.PlacedM = 2.27;
        rc.C.PlaceContext = "walk end snap";
        rc.Run(100L);
        Assert(rc.R.Snaps == 1L, "a placement of 1 m or more is a snap");
        Assert(rc.Noted("reconcile snap 2.27m context:walk_end_snap ended:position"), "named: " + string.Join(" | ", rc.Notes));
        rc.C.PlacedM = 0.5;
        rc.Run(100L);
        Assert(rc.R.Snaps == 1L, "a shorter placement is not");
    }

    // ---- 6. The report -------------------------------------------------------------------------------------------------

    [Test("CopyReconcile.TheReportNestsAsOneField")]
    private static void CopyReconcileTheReportNestsAsOneField()
    {
        Rc rc = new Rc();
        ServerView fs = new ServerView();
        fs.Sim = RcOther;
        fs.Bound = true;
        fs.ParentId = 600uL;
        fs.ParentBound = false;
        CopyView fc = new CopyView();
        fc.Exists = true;
        fc.FenceId = "a=b;c,d|e/f";    // separators inside a value never leak
        fc.FenceSinceMs = rc.Now - 40000L;
        fc.Held = 3;
        rc.Each = delegate { rc.R.Observe(fs, fc, rc.Now, rc.Tick); };
        rc.S.Posture = "Sit;Couch=1";
        rc.C.Posture = "stand";
        rc.S.GapWhy = ApplyWhy.Playout;
        rc.S.GapSinceMs = rc.Now;
        rc.Obs();
        rc.Run(9000L);
        rc.R.NoteUnbound(18031288061648153200uL, rc.Now - 12000L);
        rc.R.NoteUnbound(18031288061648153200uL, rc.Now);

        string counts = rc.R.Counts(rc.Now);
        Assert(counts.IndexOfAny(new[] { ';', '|', ',', '=' }) < 0, "the field body has no separator: " + counts);
        string[] keys =
        {
            "checked", "copies", "hitches", "starved", "explained", "mismatch", "counted", "repaired", "diverged",
            "faultedNative", "fenceStuck", "fenceUnbound", "unboundIds", "unboundPersistent", "moves", "snaps", "holds", "doublePlaces",
            "snapsBy", "worst"
        };
        string[] parts = counts.Split('/');
        Assert(parts.Length == keys.Length, "one token per key: " + counts);
        for (int i = 0; i < keys.Length; i++)
        {
            Assert(parts[i].StartsWith(keys[i] + ":", StringComparison.Ordinal), "token " + i + " is " + keys[i] + ": " + parts[i]);
        }

        Assert(counts.Contains("/counted:gap:attachment:1+gap:playout:1+posture:1/", StringComparison.Ordinal), counts);
        Assert(counts.Contains("/fenceStuck:1/fenceUnbound:1/unboundIds:1/unboundPersistent:1/", StringComparison.Ordinal), counts);
        Assert(counts.Contains("/repaired:reapply:0+resync:0+rebaseline:0+fence:0/", StringComparison.Ordinal), counts);

        string report = rc.R.Report(rc.Now);
        string[] fields = report.Split(';');
        string[] names = { "reconcile", "reconcileDiverged", "reconcileUnbound", "reconcileFence", "reconcileRebuild" };
        Assert(fields.Length == names.Length, "five report fields: " + report);
        for (int i = 0; i < names.Length; i++)
        {
            Assert(fields[i].StartsWith(names[i] + "=", StringComparison.Ordinal) && fields[i].IndexOf('=') == fields[i].LastIndexOf('='),
                "one '=' in " + names[i] + ": " + fields[i]);
            Assert(fields[i].IndexOfAny(new[] { '|', ',' }) < 0, "no '|' or ',' in " + fields[i]);
        }

        Assert(fields[0] == "reconcile=" + counts, "the counts are the first field");
        Assert(fields[2] == "reconcileUnbound=18031288061648153200:2:12000", fields[2]);
        Assert(fields[3].StartsWith("reconcileFence=" + RcOther + "@fence-a_b_c_d_e_f:", StringComparison.Ordinal), fields[3]);
        Assert(fields[4] == "reconcileRebuild=-", fields[4]);
    }

    [Test("CopyReconcile.EveryFailureKindNamesItsPiece")]
    private static void CopyReconcileEveryFailureKindNamesItsPiece()
    {
        Assert(CopyReconcile.PieceOf("hitch") == "7" && CopyReconcile.PieceOf("starved") == "7", "hitch and starved: piece 7");
        Assert(CopyReconcile.PieceOf("portal-step") == "6" && CopyReconcile.PieceOf("unexplained-move") == "6", "portal and overshoot: piece 6");
        Assert(CopyReconcile.PieceOf("fence-stuck") == "5" && CopyReconcile.PieceOf("unbound-persistent") == "5"
            && CopyReconcile.PieceOf("faulted") == "5", "fence, unbound and faulted: piece 5");
        Assert(CopyReconcile.PieceOf("route") == "4", "the rest is piece 4's");
        Assert(CopyReconcile.PieceOf("absent") == "5" && CopyReconcile.PieceOf("parent-absent") == "5"
            && CopyReconcile.PieceOf("parented") == "5", "piece 5's kinds");
    }

    // ---- Piece 5 (spec tests 18 to 20) ------------------------------------------------------------------------------

    [Test("CopyReconcile.ThePieceFiveWhysHaveGapLimitsAndCovers")]
    private static void CopyReconcileThePieceFiveWhysHaveGapLimitsAndCovers()
    {
        CopyReconcile r = new CopyReconcile();
        Assert(r.GapLimit(ApplyWhy.Parented) == 5000L && r.GapLimit(ApplyWhy.AttachmentRun) == 5000L
            && r.GapLimit(ApplyWhy.AttachmentFault) == 5000L, "5 s each");
        Assert(r.GapLimit(ApplyWhy.Absent) == -1L && r.GapLimit(ApplyWhy.ParentAbsent) == -1L, "retired whys have no gap");
        string[] whys = { ApplyWhy.Parented, ApplyWhy.AttachmentRun, ApplyWhy.AttachmentFault };
        foreach (string why in whys)
        {
            Assert(CopyReconcile.GapCovers(why, ReconcileField.Parent) && CopyReconcile.GapCovers(why, ReconcileField.Position)
                && CopyReconcile.GapCovers(why, ReconcileField.Posture) && CopyReconcile.GapCovers(why, ReconcileField.Route)
                && !CopyReconcile.GapCovers(why, ReconcileField.Outfit), why + " covers what attachment covers");
        }

        // attachment-run with piece 2's record: recovering, never counted; with no record: counted at 5 s.
        Rc owned = new Rc();
        owned.S.Posture = "stand";
        owned.C.Posture = "sit";
        owned.S.GapWhy = ApplyWhy.AttachmentRun;
        owned.S.GapSinceMs = owned.Now;
        owned.C.RecoveryState = CopyRecoveryState.Running;
        owned.Obs();
        owned.Run(8000L);
        Assert(owned.R.CountedOf("gap:attachment-run") == 0L && owned.R.CountedOf("posture") == 0L, "piece 2 owns it");
        Assert(owned.R.ExplainedOf("recovering") >= 1L, "excused as recovering");

        Rc orphan = new Rc();
        orphan.S.GapWhy = ApplyWhy.AttachmentFault;
        orphan.S.GapSinceMs = orphan.Now;
        orphan.Obs();
        orphan.Run(4900L);
        Assert(orphan.R.CountedOf("gap:attachment-fault") == 0L, "not before 5 s");
        orphan.Run(100L);
        Assert(orphan.R.CountedOf("gap:attachment-fault") == 1L, "a cause with no owner is counted");
    }

    [Test("CopyReconcile.ParentAbsentExcusesPosture")]
    private static void CopyReconcileParentAbsentExcusesPosture()
    {
        // 14167198658853115648 in its own car: the car is never bound on the client.
        Rc rc = new Rc();
        rc.S.ParentId = 11539349196842800960uL;
        rc.S.ParentBound = false;
        rc.S.ParentAbsent = true;
        rc.S.Posture = "SittingInVehicle";
        rc.C.Posture = "PuppetPosture";
        rc.Obs();
        rc.Run(30000L);
        Assert(rc.R.CountedOf("posture") == 0L && !rc.R.IsDiverged(RcSim, ReconcileField.Posture), "not Diverged");
        Assert(rc.R.CountedOf("parent") == 0L && rc.R.ExplainedOf("parent-absent") >= 1L, "excused as parent-absent");

        Rc bound = new Rc();
        bound.S.ParentId = 11539349196842800960uL;
        bound.S.ParentBound = false;
        bound.S.Posture = "SittingInVehicle";
        bound.C.Posture = "PuppetPosture";
        bound.Obs();
        bound.Run(5000L);
        Assert(bound.R.CountedOf("posture") == 1L, "a parent not known absent is still compared");
    }

    [Test("CopyReconcile.ARebuiltSimsRecordStartsFresh")]
    private static void CopyReconcileARebuiltSimsRecordStartsFresh()
    {
        Rc rc = new Rc();
        rc.C.RecoveryState = CopyRecoveryState.Faulted;
        rc.C.Held = 520;
        rc.Obs();
        rc.Run(6000L);
        Assert(rc.R.NeedsRebuild(RcSim) && rc.R.FaultedAgeMs(RcSim, rc.Now) == 6000L, "Faulted for 6 s");
        CopyRebuild rebuild = new CopyRebuild();
        rc.R.Rebuild = rebuild;
        Assert(rc.R.RebuildList(rc.Now) == RcSim + "@faulted:6000:520:0", rc.R.RebuildList(rc.Now));
        rebuild.Next(RbCandidate(RcSim), rc.Now);
        Assert(rc.R.RebuildList(rc.Now) == RcSim + "@gate:6000:520:0", "a refusal names the wait: " + rc.R.RebuildList(rc.Now));

        Assert(rc.R.Rebound(RcSim), "the bind's generation bump drops the record");
        Assert(!rc.R.NeedsRebuild(RcSim) && rc.R.FaultedAgeMs(RcSim, rc.Now) == -1L, "the new Sim is not Faulted");
        rc.C.RecoveryState = CopyRecoveryState.Idle;
        rc.C.Held = 0;
        rc.Run(100L);
        Assert(rc.R.Copies == 1 && !rc.R.NeedsRebuild(RcSim) && rc.R.RebuildList(rc.Now) == "-", "a fresh record");
    }

    // ---- Piece 6 (spec tests 10 and 11, and the double placement) ----------------------------------------------------

    [Test("CopyReconcile.ATailAfterAWalkEndAndNotWhenAPlacementExplainsIt")]
    private static void CopyReconcileATailAfterAWalkEndAndNotWhenAPlacementExplainsIt()
    {
        Rc rc = new Rc();
        rc.C.ClientWalk = true;
        rc.Obs();
        rc.C.X += 0.3;
        rc.Run(100L);
        rc.C.ClientWalk = false;       // rig-332: the walk flag drops, the copy keeps stepping
        rc.C.X += 0.1;                 // the walk's own last step
        rc.Run(100L);
        rc.C.X += 0.19;
        rc.Run(100L);
        Assert(rc.R.Tails == 0L, "0.19 m is not yet a tail");
        rc.C.X += 0.19;
        rc.Run(100L);
        Assert(rc.R.Tails == 1L && rc.Noted("reconcile tail 0.38m after:200ms walking=0"), "a tail 0.2 s after the walk end");
        rc.C.X += 0.19;
        rc.Run(100L);
        Assert(rc.R.Tails == 1L, "flagged once per walk end");

        // Past the 1 s window the same run-out is no tail.
        rc.C.ClientWalk = true;
        rc.Run(100L);
        rc.C.ClientWalk = false;
        rc.Run(1100L);
        rc.C.X += 0.2;
        rc.Run(100L);
        rc.C.X += 0.2;
        rc.Run(100L);
        Assert(rc.R.Tails == 1L, "no tail after 1 s");

        // A placement explains its own move.
        rc.C.ClientWalk = true;
        rc.Run(100L);
        rc.C.ClientWalk = false;
        rc.Run(100L);
        rc.C.PlacedM = 0.5;
        rc.C.PlaceContext = "walk end snap";
        rc.C.X += 0.5;
        rc.Run(100L);
        rc.C.PlacedM = 0.0;
        rc.C.X += 0.1;
        rc.Run(100L);
        Assert(rc.R.Tails == 1L, "a placement's move is not a tail");

        // A parented copy moves with its parent.
        rc.C.ClientWalk = true;
        rc.Run(100L);
        rc.C.ClientWalk = false;
        rc.Run(100L);
        rc.S.ParentId = 600uL;
        rc.C.ParentId = 600uL;
        rc.C.X += 2.0;
        rc.Run(100L);
        Assert(rc.R.Tails == 1L, "a parented copy has no tail");
        Assert(rc.R.Counts(rc.Now).Contains("/moves:unexplained:", StringComparison.Ordinal)
            && rc.R.Counts(rc.Now).Contains("+tail:1/", StringComparison.Ordinal), rc.R.Counts(rc.Now));
        Assert(CopyReconcile.PieceOf("tail") == "6" && CopyReconcile.PieceOf("double-place") == "6", "piece 6's kinds");
    }

    [Test("CopyReconcile.APortalLegOfZeroToHalfASecondMakesAPortalStep")]
    private static void CopyReconcileAPortalLegOfZeroToHalfASecondMakesAPortalStep()
    {
        Rc rc = new Rc();
        rc.Obs();
        long[] ages = { 0L, 250L, 500L };
        foreach (long age in ages)
        {
            rc.C.PortalLegMs = age;
            rc.C.X += 0.5;             // the stair entry step (rig-330's 0.49 m)
            rc.Run(100L);
        }

        Assert(rc.R.MovesPortal == 3L && rc.R.MovesUnexplained == 0L, "0, 250 and 500 ms: portal-steps");
        rc.C.PortalLegMs = 501L;
        rc.C.X += 0.5;
        rc.Run(100L);
        Assert(rc.R.MovesPortal == 3L && rc.R.MovesUnexplained == 1L, "501 ms: unexplained");

        // The age the probe passes: the newer of the leg's start and the climb's start, -1 when neither is known.
        Assert(CopyReconcile.PortalLegAge(1000L, -1L, 1200L) == 200L, "from the leg's start");
        Assert(CopyReconcile.PortalLegAge(1000L, 1100L, 1200L) == 100L, "the climb's start is newer");
        Assert(CopyReconcile.PortalLegAge(-1L, 1200L, 1200L) == 0L, "a climb begun this tick: age 0");
        Assert(CopyReconcile.PortalLegAge(-1L, -1L, 1200L) == -1L, "no leg: -1");
        Assert(CopyReconcile.PortalLegAge(1300L, -1L, 1200L) == -1L, "a start ahead of now is not an age");
    }

    [Test("CopyReconcile.ADoublePlaceAndTheSnapsByContext")]
    private static void CopyReconcileADoublePlaceAndTheSnapsByContext()
    {
        Rc rc = new Rc();
        rc.Obs();
        // meas-p5-1: the position rung placed the copy 0.27 m off, then the walk end snap put it back 0.9 s later.
        rc.C.PlacedM = 0.27;
        rc.C.PlaceContext = "reconcile place";
        rc.Run(100L);
        rc.C.PlacedM = 0.0;
        rc.Run(800L);
        rc.C.PlacedM = 0.27;
        rc.C.PlaceContext = "walk end snap";
        rc.Run(100L);
        rc.C.PlacedM = 0.0;
        Assert(rc.R.DoublePlaces == 1L && rc.Noted("reconcile double-place reconcile-place:0.27m then walk-end:0.27m in:900ms"),
            "a reconcile place then the walk end snap within 1 s");

        rc.Run(2000L);
        rc.C.PlacedM = 0.4;
        rc.C.PlaceContext = "mirror Pz";
        rc.Run(100L);
        rc.C.PlaceContext = "walk end snap";
        rc.Run(100L);
        rc.C.PlaceContext = "reconcile place";
        rc.Run(1100L);                 // eleven placements, a tick apart, the same context: none
        Assert(rc.R.DoublePlaces == 2L, "mirror Pz then walk end is not a rung's; the walk end then a rung's place is");
        rc.C.PlacedM = 0.0;
        rc.Run(1100L);
        rc.C.PlacedM = 0.3;
        rc.C.PlaceContext = "walk end snap";
        rc.Run(100L);
        Assert(rc.R.DoublePlaces == 2L, "more than 1 s apart: none");

        rc.C.PlacedM = 1.2;
        rc.Run(100L);
        rc.C.PlaceContext = "mirror Pz";
        rc.Run(100L);
        rc.C.PlaceContext = null;
        rc.Run(100L);
        string counts = rc.R.Counts(rc.Now);
        Assert(rc.R.SnapTally() == "mirror-pz:1+unknown:1+walk-end:1", rc.R.SnapTally());
        Assert(counts.Contains("/doublePlaces:2/snapsBy:mirror-pz:1+unknown:1+walk-end:1/", StringComparison.Ordinal), counts);
        Assert(CopyReconcile.SnapContext("mirror posture snap") == "posture-snap" && CopyReconcile.SnapContext("join settle") == "join-settle"
            && CopyReconcile.SnapContext("rails") == "rails" && CopyReconcile.SnapContext("reconcile resync") == "reconcile-resync",
            "the placement contexts");
    }
}
