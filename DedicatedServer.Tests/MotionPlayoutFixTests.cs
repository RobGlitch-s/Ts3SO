using System;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("MotionPlayoutFix.DoorLegVerdictNamesTheCandidate")]
    private static void MotionPlayoutFixDoorLegVerdictNamesTheCandidate()
    {
        // The door lane 1133.61,988.66 -> 1134.79,987.83 (suite 10 carry-paper's door, roughly).
        float len = WalkTrack.Distance(1133.61f, 988.66f, 1134.79f, 987.83f);
        Assert(Math.Abs(WalkTrack.SegmentProgress(1134.79f, 987.83f, 1133.61f, 988.66f, 1134.79f, 987.83f) - len) < 0.001f,
            "the lane's end is the whole lane along");
        Assert(WalkTrack.SegmentProgress(1132.0f, 990.0f, 1133.61f, 988.66f, 1134.79f, 987.83f) == 0f, "before the lane clamps to 0");
        Assert(WalkTrack.SegmentOffset(1133.61f, 988.66f, 1133.61f, 988.66f, 1134.79f, 987.83f) < 0.001f, "on the lane is 0 off");
        Assert(Math.Abs(WalkTrack.SegmentOffset(0f, 1f, 0f, 0f, 2f, 0f) - 1f) < 0.001f, "1 m beside the lane is 1 m off");
        Assert(WalkTrack.DoorLegVerdict(1.2f, false, 0.1f).StartsWith("follower walked"), "a follower that moved rules out 1 and 2");
        Assert(WalkTrack.DoorLegVerdict(0.0f, true, 0.1f).StartsWith("candidate 2"), "a still follower that waited is 2");
        Assert(WalkTrack.DoorLegVerdict(0.0f, false, 0.6f).StartsWith("candidate 3"), "a still follower, the copy off the lane, is 3");
        Assert(WalkTrack.DoorLegVerdict(0.0f, false, 0.1f).StartsWith("candidate 1"), "a still follower, no wait, on the lane, is 1");
        Assert(WalkTrack.IsDoorWaitEvent(13) && WalkTrack.IsDoorWaitEvent(18) && !WalkTrack.IsDoorWaitEvent(4) && !WalkTrack.IsDoorWaitEvent(14),
            "approach and obstruction are waits; travelling and completing are not");
    }

    [Test("MotionPlayoutFix.WalkWindowYieldsToTheStreamClip")]
    private static void MotionPlayoutFixWalkWindowYieldsToTheStreamClip()
    {
        // Suite 10 two-families-home: the sit clip turned Jennifer 155-158 deg 0.1 s after it started while the window
        // held the record's 155.0 deg, reversing the turn 4 times in 1 s.
        Assert(WalkTrack.RecordYieldsToClip(100.0, 3000.0), "a clip 0.1 s ago owns the copy");
        Assert(!WalkTrack.RecordYieldsToClip(3000.0, 3000.0), "past the anim hold the window plays out");
        Assert(!WalkTrack.RecordYieldsToClip((DateTime.UtcNow - DateTime.MinValue).TotalMilliseconds, 3000.0),
            "a copy the stream never animated keeps its window");
    }

    [Test("MotionPlayoutFix.StandingFacingYieldsToTheStreamClip")]
    private static void MotionPlayoutFixStandingFacingYieldsToTheStreamClip()
    {
        // Suite 12 phone-seated: the standing facing held the walk's end facing over the replayed sit for 1 s. Both of the
        // record's writers on a copy that is not walking go through the one rule.
        string walks = System.IO.File.ReadAllText(System.IO.Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        int stand = walks.IndexOf("private static void StandStep(", StringComparison.Ordinal);
        int window = walks.IndexOf("CloseWindow(id, entry, \"stream animating\")", StringComparison.Ordinal);
        Assert(stand > 0 && window > 0, "StandStep and the window's yield are where they were");
        int setForward = walks.IndexOf("sim.SetForward(", stand, StringComparison.Ordinal);
        int yields = walks.IndexOf("WalkTrack.RecordYieldsToClip(", stand, StringComparison.Ordinal);
        Assert(yields > stand && yields < setForward, "StandStep asks RecordYieldsToClip before it sets a facing");
        Assert(walks.LastIndexOf("WalkTrack.RecordYieldsToClip(", window, StringComparison.Ordinal) > 0, "the window asks the same rule");
    }

    [Test("MotionPlayoutFix.ADoorLegClosesTheWindow")]
    private static void MotionPlayoutFixADoorLegClosesTheWindow()
    {
        // Option 1 of docs/design/copy-walk-door-handoff.md: a door leg is a portal leg like a stair leg.
        Assert(WalkTrack.NativePortalLeg(false, false, false, true), "a leg starting with a portal path is a portal leg");
        Assert(WalkTrack.NativePortalLeg(false, false, true, false), "a stair leg still is");
        Assert(!WalkTrack.NativePortalLeg(false, false, false, false), "a walking leg is not");
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        WalkTrackStep step = WalkTrack.Decide(true, false, WalkTrack.NativePortalLeg(false, false, false, true), buffer, 1000L,
            0f, 1f, 1f, false, 0f, 0f, WalkTrack.DefaultMaxStep, WalkTrack.DefaultMaxGap);
        Assert(step.Action == WalkTrackAction.Skip, "the tracker leaves a door leg to the copy's own traversal");
    }

    [Test("MotionPlayoutFix.ServerCutEndsTheCopyWalk")]
    private static void MotionPlayoutFixServerCutEndsTheCopyWalk()
    {
        // Suite 10 two-park-meet: Rx ... inactive at 20:13:43.220 (a stairs walk cut at the top) left the copy walking.
        Assert(WalkTrack.ServerCutEndsCopyWalk("inactive", true, false), "a cut walk's end stops the copy's walk");
        Assert(!WalkTrack.ServerCutEndsCopyWalk("arrived", true, false), "an arrived walk is finished by the walk track");
        Assert(!WalkTrack.ServerCutEndsCopyWalk("stop", true, false), "a server Stop is replayed at the same point (Rh)");
        Assert(!WalkTrack.ServerCutEndsCopyWalk("inactive", false, false), "a copy that is not walking has nothing to stop");
        Assert(!WalkTrack.ServerCutEndsCopyWalk("inactive", true, true), "a stop already asked for is not asked again");
    }

    [Test("MotionPlayoutFix.OtherPlacementIsAJumpPastTheStepCeiling")]
    private static void MotionPlayoutFixOtherPlacementIsAJumpPastTheStepCeiling()
    {
        // Suite 10 carry-paper: 1.40 m back to the door's entry between two tracker updates.
        Assert(WalkTrack.IsOtherPlacement(true, 1.40f), "a 1.4 m move between updates is another writer's");
        Assert(!WalkTrack.IsOtherPlacement(true, WalkTrack.StepCeiling), "a step at the ceiling is the tracker's own reach");
        Assert(!WalkTrack.IsOtherPlacement(true, 0.05f), "a route's ordinary step is drift, not a placement");
        Assert(!WalkTrack.IsOtherPlacement(false, 1.40f), "a copy that is not routing is placed by others by design");
    }

    [Test("MotionPlayoutFix.ReconcileAndSettleSkipPostureAndDeadbandMoves")]
    private static void MotionPlayoutFixReconcileAndSettleSkipPostureAndDeadbandMoves()
    {
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.20f, 0.25f, 1.0f, false, false, false, true, true),
            "ReconcilePlace skips sub-deadband (0.20 m <= 0.25 m) non-walk jumps.");
        Assert(!WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, false, false, true, true),
            "ReconcilePlace allows standing drift past deadband.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, true, false, false, true, true),
            "ReconcilePlace skips when copy is on an object within postureSnapDistance.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, true, false, true, true),
            "ReconcilePlace skips while a posture clip is active.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, false, true, false, true),
            "ReconcilePlace skips when server recently entered a non-standing posture.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, false, false, true, false),
            "ReconcilePlace skips while copy is non-standing within postureSnapDistance.");

        Assert(!WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, false, false, false, true, true),
            "SettlePlace allows finite standing settle outside chair/posture guards.");
        Assert(WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, true, false, false, true, true),
            "SettlePlace skips when copy is on an object within postureSnapDistance.");
        Assert(WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, false, true, false, true, true),
            "SettlePlace skips during an active posture clip.");
        Assert(WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, false, false, false, true, false),
            "SettlePlace skips while copy is still seated/non-standing within postureSnapDistance.");
        Assert(WalkTrack.ShouldSkipSettlePlace(float.PositiveInfinity, 1.0f, false, false, false, true, true),
            "SettlePlace skips non-finite offsets.");
    }

    [Test("MotionPlayoutFix.CopyReconcileSuppressesPositionAndFacingDuringSitStandClips")]
    private static void MotionPlayoutFixCopyReconcileSuppressesPositionAndFacingDuringSitStandClips()
    {
        // Active PostureClip (even without OnObject set yet) suppresses both position and facing counting.
        Rc clip = new Rc();
        clip.C.X = 1.0;
        RcFacing(clip.C, 90.0);
        clip.C.PostureClip = true;
        clip.Obs();
        clip.Run(6000L);
        Assert(clip.R.CountedOf("position") == 0L && clip.R.CountedOf("facing") == 0L,
            "PostureClip suppresses position and facing mismatches while sit/stand clip plays.");

        // Seated copy (even if OnObject is momentarily false) suppresses both position and facing counting.
        Rc seated = new Rc();
        seated.C.X = 1.0;
        RcFacing(seated.C, 90.0);
        seated.C.Seated = true;
        seated.Obs();
        seated.Run(6000L);
        Assert(seated.R.CountedOf("position") == 0L && seated.R.CountedOf("facing") == 0L,
            "Seated suppresses position and facing mismatches.");

        // Once clip and seated clear, standing drift resumes normal reconcile counting.
        seated.C.Seated = false;
        seated.Run(2400L);
        Assert(seated.R.CountedOf("position") == 0L && seated.R.CountedOf("facing") == 0L,
            "Reconcile window starts fresh when seated clears.");
        seated.Run(200L);
        Assert(seated.R.CountedOf("position") == 1L && seated.R.CountedOf("facing") == 1L,
            "Position and facing mismatches count normally once clip/seated clears.");
    }

    [Test("MotionPlayoutFix.WorldPointAndPlayoutPositionGuardsRejectOutOfWorldAndNonFinite")]
    private static void MotionPlayoutFixWorldPointAndPlayoutPositionGuardsRejectOutOfWorldAndNonFinite()
    {
        Assert(WalkTrack.IsValidWorldPoint(100f, 0.5f, 120f), "Normal in-world coordinates are valid.");
        Assert(!WalkTrack.IsValidWorldPoint(-20000f, -20000f, -20000f),
            "TS3 out-of-world sentinel (-20000) is rejected by WalkTrack.");
        Assert(!WalkTrack.IsValidWorldPoint(10f, 0f, WalkTrack.OutOfWorldCoordFloor),
            "Boundary OutOfWorldCoordFloor coordinate is rejected.");
        Assert(!WalkTrack.IsValidWorldPoint(float.NaN, 0f, 10f), "NaN coordinate is rejected.");
        Assert(!WalkTrack.IsValidWorldPoint(10f, float.PositiveInfinity, 10f), "Infinity coordinate is rejected.");

        Assert(PlayoutClock.IsValidTransformPos(128f, 1.5f, 256f), "PlayoutClock accepts normal world coordinates.");
        Assert(!PlayoutClock.IsValidTransformPos(-20000f, 0f, 10f), "PlayoutClock rejects TS3 -20000 sentinel.");
        Assert(!PlayoutClock.IsValidTransformPos(10f, 0f, float.NaN), "PlayoutClock rejects NaN.");
        Assert(!PlayoutClock.IsValidTransformPos(float.NegativeInfinity, 0f, 10f), "PlayoutClock rejects Infinity.");
    }

    [Test("MotionPlayoutFix.LeadWaitIsStrictlyBoundedAgainstClockSkewAndRunawayLoops")]
    private static void MotionPlayoutFixLeadWaitIsStrictlyBoundedAgainstClockSkewAndRunawayLoops()
    {
        Assert(WalkTrack.ShouldContinueLeadWait(50L, 120L, 50L, 1),
            "Wait continues within lead window, time cap, and loop cap.");
        Assert(!WalkTrack.ShouldContinueLeadWait(-10L, 120L, 0L, 0),
            "Negative clock skew exits lead wait immediately.");
        Assert(!WalkTrack.ShouldContinueLeadWait(120L, 120L, 120L, 2),
            "Elapsed >= startLeadMs exits lead wait.");
        Assert(!WalkTrack.ShouldContinueLeadWait(500L, 60000L, WalkTrack.MaxStartLeadMs, 10),
            "Elapsed waitedMs >= MaxStartLeadMs bounds huge start-lead tunables.");
        Assert(!WalkTrack.ShouldContinueLeadWait(50L, 120L, 50L, WalkTrack.MaxStartLeadLoops),
            "Reaching MaxStartLeadLoops exits lead wait unconditionally.");
    }
}
