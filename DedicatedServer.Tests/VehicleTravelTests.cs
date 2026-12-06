using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("VehicleTravel.RouteEndUsesHandleNotDestinationTag")]
    private static void VehicleTravelRouteEndUsesHandleNotDestinationTag()
    {
        string[] start = "1|Rs|10|1|2|3|7|0|0||100|0|0|0|0|0|99".Split('|');
        Assert(RouteStreamIdentity.StartHandle(start) == "99",
            "Route starts carry their handle separately from destination tags.");
        Assert(RouteStreamIdentity.EndMatches(start, "2|Rx|10|1|2|3|99|200".Split('|')),
            "The matching native end must finish the pending foot leg.");
        Assert(!RouteStreamIdentity.EndMatches(start, "2|Rx|10|1|2|3|7|200".Split('|')),
            "A destination tag cannot stand in for a different route's handle.");
        Assert(RouteStreamIdentity.EndMatches("1|Rt|10|1|2|3|7".Split('|'), "2|Rte|10|1|2|3".Split('|')),
            "Legacy polling routes retain their actor-scoped terminal signal.");
    }

    private static bool VehicleLine(VehicleTravel travel, string line)
    {
        return travel.Apply(("1|" + line).Split('|'));
    }

    [Test("VehicleTravel.RouteEndDoesNotDismountPassengers")]
    private static void VehicleTravelRouteEndDoesNotDismountPassengers()
    {
        var travel = new VehicleTravel();
        Assert(VehicleLine(travel, "Vh|10|0|0|enter|1") && travel.Holds(10),
            "The get-in route action holds the position mirror before the vehicle is known.");
        Assert(VehicleLine(travel, "Vh|10|100|5|ride|2"), "The actual posture binds the driver seat.");
        Assert(VehicleLine(travel, "Vh|11|100|6|ride|2"), "Passengers share the same vehicle pose.");
        Assert(VehicleLine(travel, "Vs|100|1000|5|0|8|-|22"), "The vehicle's own route opens.");
        Assert(VehicleLine(travel, "Ve|100|3|5|0|8|22") && !travel.HasRoute(100),
            "The matching route ends.");
        var end = travel.Poses.Single().Value;
        Assert(end.X == 5 && end.Z == 8, "Arrival supplies the final vehicle position.");
        Assert(travel.Holds(10) && travel.Holds(11), "A route end never releases an occupied vehicle.");
        Assert(VehicleLine(travel, "Vh|10|100|5|release|4") && !travel.Holds(10) && travel.Holds(11),
            "Only the server's dismount releases that passenger.");
    }

    [Test("VehicleTravel.OldRideCannotReleaseNewVehicle")]
    private static void VehicleTravelOldRideCannotReleaseNewVehicle()
    {
        var travel = new VehicleTravel();
        Assert(VehicleLine(travel, "Vh|10|100|5|ride|2"), "First ride binds.");
        Assert(VehicleLine(travel, "Vh|10|200|7|ride|4"), "A new authoritative vehicle replaces the old one.");
        Assert(!VehicleLine(travel, "Vh|10|100|5|release|5") && travel.Holds(10),
            "A delayed release from another vehicle cannot detach the new ride.");
        Assert(!VehicleLine(travel, "Vh|10|200|7|release|3"), "An older observation cannot release the new ride.");
        Assert(VehicleLine(travel, "Vs|200|1000|5|0|8|-|22"), "First route opens.");
        Assert(VehicleLine(travel, "Vs|200|1000|5|0|8|-|23"), "A new leg replaces it.");
        Assert(!VehicleLine(travel, "Ve|200|5|5|0|8|22") && travel.HasRoute(200),
            "The previous leg's end cannot end the current one.");
    }

    [Test("VehicleTravel.RejectsMalformedBoundaryData")]
    private static void VehicleTravelRejectsMalformedBoundaryData()
    {
        var travel = new VehicleTravel();
        Assert(!VehicleLine(travel, "Vh|10|0|5|ride|1"), "A seated rider must name a vehicle.");
        Assert(!VehicleLine(travel, "Vh|10|100|4294967296|ride|1"), "A slot must fit its native uint.");
        Assert(!VehicleLine(travel, "Vp|100|1|4|0|7|0|1") && !travel.Poses.Any(),
            "A polled pose line is no longer a vehicle record: the transform comes as Ob SetTransform:m.");
        Assert(!VehicleLine(travel, "Vh|10|100|5|drive|1") && !travel.Holds(10), "Unknown phases acquire no hold.");
    }

    [Test("VehicleTravel.OutOfWorldAndStrandedParentRules")]
    private static void VehicleTravelOutOfWorldAndStrandedParentRules()
    {
        Assert(VehicleTravel.IsOutOfWorldPosition(-20000f, 0f, -20000f), "Exact -20000 holding coord is out of world.");
        Assert(VehicleTravel.IsOutOfWorldPosition(-20000.37f, 0f, -19999.95f), "Vehicle holding spot near -20000 is out of world.");
        Assert(VehicleTravel.IsOutOfWorldPosition(VehicleTravel.OutOfWorldCoordFloor, 0f, 0f), "Coord at OutOfWorldCoordFloor is out of world.");
        Assert(VehicleTravel.IsOutOfWorldPosition(float.NaN, 0f, 0f), "NaN coord is treated as out of world.");
        Assert(VehicleTravel.IsOutOfWorldPosition(100f, float.PositiveInfinity, 100f), "Infinity coord is treated as out of world.");
        Assert(!VehicleTravel.IsOutOfWorldPosition(105.5f, 0.25f, 120.75f), "In-world lot coords are valid.");

        Assert(!VehicleTravel.IsStrandedParent(false, false, true, true, true, true, true, true),
            "Without a parent there is nothing stranded to detach.");
        Assert(VehicleTravel.IsStrandedParent(true, false, false, false, false, false, false, false),
            "Missing or destroyed parent must be detached.");
        Assert(VehicleTravel.IsStrandedParent(true, true, true, false, false, true, false, false),
            "Parent moved to -20000 holding coordinates must be detached immediately.");
        Assert(VehicleTravel.IsStrandedParent(true, true, false, true, false, false, false, false),
            "Sim stranded at -20000 on a parent must be detached.");
        Assert(VehicleTravel.IsStrandedParent(true, true, false, false, true, true, false, false),
            "Hidden vehicle parent must be detached even before standing observation.");
        Assert(!VehicleTravel.IsStrandedParent(true, true, false, false, true, false, false, false),
            "Unmatched hidden non-vehicle parent is left alone while Sim is still seated on it.");
        Assert(VehicleTravel.IsStrandedParent(true, true, false, false, true, false, true, false),
            "Hidden non-vehicle parent is detached once server stands or releases.");
        Assert(!VehicleTravel.IsStrandedParent(true, true, false, false, false, true, false, false),
            "Visible occupied in-world vehicle stays attached during active ride.");
        Assert(VehicleTravel.IsStrandedParent(true, true, false, false, false, false, true, true),
            "Raw-T attachment to a released vehicle detaches on Vh|release even if parent type lookup disagrees.");
        Assert(VehicleTravel.IsStrandedParent(true, true, false, false, false, true, true, false),
            "In-world vehicle parent detaches once server stands or releases.");

        Assert(!VehicleTravel.CanAttachSimToParent(false, false, false, true), "Cannot attach to invalid parent.");
        Assert(!VehicleTravel.CanAttachSimToParent(true, true, false, true), "Cannot attach to -20000 parent.");
        Assert(!VehicleTravel.CanAttachSimToParent(true, false, true, true), "Cannot attach to hidden vehicle.");
        Assert(VehicleTravel.CanAttachSimToParent(true, false, false, true), "Can attach to visible in-world vehicle.");
        Assert(VehicleTravel.CanAttachSimToParent(true, false, true, false), "Regular hidden furniture attach rule remains unchanged.");

        Assert(VehicleTravel.ShouldDetachChildSimOnParentHide(true, false, true), "Hiding a vehicle detaches child Sims.");
        Assert(VehicleTravel.ShouldDetachChildSimOnParentHide(false, true, true), "Hiding any parent detaches once server is standing.");
        Assert(VehicleTravel.ShouldDetachChildSimOnParentHide(false, false, false), "Hiding parent detaches when server is not on an object.");
        Assert(!VehicleTravel.ShouldDetachChildSimOnParentHide(false, false, true), "Seated furniture hide does not detach active sitter.");
    }

    [Test("VehicleTravel.EnterCanReleaseWithoutRide")]
    private static void VehicleTravelEnterCanReleaseWithoutRide()
    {
        var travel = new VehicleTravel();
        Assert(VehicleLine(travel, "Vh|10|0|0|enter|1") && travel.Holds(10), "Enter opens hold before vehicle id is known.");
        Assert(VehicleLine(travel, "Vh|10|100|5|release|2") && !travel.Holds(10),
            "Release after enter (old.Vehicle == 0) must still release even if ride line was missed.");

        Assert(VehicleLine(travel, "Vh|11|200|5|ride|3") && travel.Holds(11), "Seated ride holds Sim 11 on vehicle 200.");
        Assert(!VehicleLine(travel, "Vh|11|100|5|release|4") && travel.Holds(11),
            "Release from a different non-zero vehicle still must not release vehicle 200.");
    }

    [Test("VehicleTravel.NeedsCorrectionAndFacingParity")]
    private static void VehicleTravelNeedsCorrectionAndFacingParity()
    {
        Assert(VehicleTravel.NeedsPositionCorrection(-20000f, 0f, -20000f, 95f, 0f, 110f, 5.0f),
            "Sim at -20000 always corrects to an in-world server standing position.");
        Assert(!VehicleTravel.NeedsPositionCorrection(95f, 0f, 110f, -20000f, 0f, -20000f, 0.1f),
            "Never pull an in-world Sim out to -20000.");
        Assert(!VehicleTravel.NeedsPositionCorrection(95.1f, 0f, 110.1f, 95f, 0f, 110f, 0.35f),
            "Small delta within deadband needs no position snap.");
        Assert(VehicleTravel.NeedsPositionCorrection(96.0f, 0f, 110f, 95f, 0f, 110f, 0.35f),
            "Delta outside deadband triggers position correction.");

        // Reproduces two-lots-walk vehicle dismount facing parity mismatch (-0.55, -0.84 vs -0.55, 0.83).
        Assert(VehicleTravel.NeedsFacingCorrection(-0.55f, -0.84f, -0.55f, 0.83f, 0.985f),
            "Flipped Z forward after car dismount must require facing correction.");
        Assert(!VehicleTravel.NeedsFacingCorrection(-0.55f, 0.83f, -0.551f, 0.829f, 0.985f),
            "Aligned server and client facing need no correction.");
        Assert(VehicleTravel.NeedsFacingCorrection(0f, 0f, 0f, 1f, 0.985f),
            "Zero current forward is corrected toward valid server facing.");
        Assert(!VehicleTravel.NeedsFacingCorrection(0f, 1f, float.NaN, 1f, 0.985f),
            "Non-finite or near-zero target facing is ignored.");
    }

    [Test("VehicleTravel.DismountTrackerWaitsForWalkAndPreservesSettleWindow")]
    private static void VehicleTravelDismountTrackerWaitsForWalkAndPreservesSettleWindow()
    {
        var tracker = new VehicleDismountTracker();
        tracker.OnVehicleRelease(10uL, 1000L);
        Assert(tracker.IsPending(10uL), "Vehicle release registers dismount recovery.");

        Assert(!tracker.ShouldApplyNow(10uL, false, true, false, false, true, 1500L) && tracker.IsPending(10uL),
            "Walking pauses dismount snap while preserving pending state.");
        Assert(!tracker.ShouldApplyNow(10uL, false, false, true, false, true, 2000L) && tracker.IsPending(10uL),
            "Active native routing pauses dismount snap while preserving pending state.");
        Assert(!tracker.ShouldApplyNow(10uL, false, false, false, true, false, 2500L) && tracker.IsPending(10uL),
            "Still sitting in vehicle waits for StandingPosture while preserving pending state.");

        // Suppose dismount + post-exit walk finishes 4.5s after release (> 3s window from release, < 30s max).
        Assert(tracker.ShouldApplyNow(10uL, false, false, false, false, true, 5500L),
            "Once standing and idle after walk, immediate dismount convergence activates.");
        tracker.MarkApplied(10uL, 5500L);
        Assert(tracker.IsPending(10uL), "First application opens the settle window from AppliedAtMs rather than expiring immediately.");
        Assert(tracker.ShouldApplyNow(10uL, false, false, false, false, true, 6500L),
            "Follow-up Pz/Po updates within DismountApplyWindowMs still apply immediately.");

        long expired = 5500L + VehicleDismountTracker.DismountApplyWindowMs + 1L;
        Assert(!tracker.ShouldApplyNow(10uL, false, false, false, false, true, expired) && !tracker.IsPending(10uL),
            "After DismountApplyWindowMs from first application, tracker retires cleanly.");

        tracker.OnVehicleRelease(20uL, 1000L);
        tracker.OnVehicleHold(20uL);
        Assert(!tracker.IsPending(20uL), "Entering a new vehicle cancels prior dismount recovery.");

        tracker.OnVehicleRelease(30uL, 1000L);
        Assert(!tracker.ShouldApplyNow(30uL, false, false, false, false, false, 1000L + VehicleDismountTracker.DismountMaxWaitMs + 1L)
            && !tracker.IsPending(30uL), "Pending dismount expires after DismountMaxWaitMs.");
    }

    [Test("VehicleTravel.ForceReleaseClearsHoldAndRejectsOlderRideLines")]
    private static void VehicleTravelForceReleaseClearsHoldAndRejectsOlderRideLines()
    {
        var travel = new VehicleTravel();
        Assert(!travel.ForceRelease(10uL), "ForceRelease returns false when no hold exists.");
        Assert(VehicleLine(travel, "Vh|10|200|5|ride|50") && travel.Holds(10uL), "Ride at tick 50 opens hold.");

        Assert(travel.ForceRelease(10uL) && !travel.Holds(10uL), "ForceRelease clears vehicle hold.");
        Assert(!travel.ForceRelease(10uL), "Second ForceRelease returns false once already released.");
        Assert(!VehicleLine(travel, "Vh|10|200|5|ride|49") && !travel.Holds(10uL),
            "Older Vh|ride line cannot resurrect a released hold (tick preserved).");
        Assert(VehicleLine(travel, "Vh|10|200|5|ride|51") && travel.Holds(10uL),
            "Newer Vh|ride line at tick 51 is still accepted.");
    }

    [Test("VehicleTravel.ObserveRideStateKeepsEnterAndFreshRide")]
    private static void VehicleTravelObserveRideStateKeepsEnterAndFreshRide()
    {
        var travel = new VehicleTravel();
        Assert(VehicleLine(travel, "Vh|10|0|0|enter|10") && travel.Holds(10uL), "Enter opens hold.");
        Assert(!travel.ObserveRideState(10uL, false, true, 1000L) && travel.Holds(10uL),
            "Enter phase never releases via stale-ride observer while vehicle id is still unknown.");
        Assert(!travel.ObserveRideState(10uL, false, true, 10000L) && travel.Holds(10uL),
            "Enter phase remains held even past StaleRideStandingReleaseMs.");

        Assert(VehicleLine(travel, "Vh|11|200|5|ride|11") && travel.Holds(11uL), "Ride opens hold.");
        Assert(!travel.ObserveRideState(11uL, true, true, 1000L) && travel.Holds(11uL),
            "Fresh ride before Po|SittingInVehicle arrives is not released while serverStanding == true and elapsed < 3000ms.");
        Assert(!travel.ObserveRideState(11uL, true, true, 1000L + VehicleTravel.StaleRideStandingReleaseMs - 1L)
            && travel.Holds(11uL),
            "Fresh ride stays held until StaleRideStandingReleaseMs elapses without seeing SittingInVehicle.");
    }

    [Test("VehicleTravel.ObserveRideStateReleasesOnStandingAfterSitVehicleOdAndTimeout")]
    private static void VehicleTravelObserveRideStateReleasesOnStandingAfterSitVehicleOdAndTimeout()
    {
        // Case 1: missed Vh|release after sitting -> releases immediately upon returning to StandingPosture.
        var travel = new VehicleTravel();
        Assert(VehicleLine(travel, "Vh|10|200|5|ride|10") && travel.Holds(10uL), "Case 1 ride opens hold.");
        Assert(!travel.ObserveRideState(10uL, true, false, 1000L) && travel.Holds(10uL),
            "SittingInVehicle (serverStanding == false) marks SawNonStanding and preserves hold.");
        Assert(travel.ObserveRideState(10uL, true, true, 1050L) && !travel.Holds(10uL),
            "Returning to StandingPosture releases ride immediately even if Vh|release was dropped.");

        // Case 2: vehicle destroyed via Od -> releases immediately.
        Assert(VehicleLine(travel, "Vh|11|201|5|ride|20") && travel.Holds(11uL), "Case 2 ride opens hold.");
        Assert(travel.ObserveRideState(11uL, false, false, 2000L) && !travel.Holds(11uL),
            "Invalid vehicle alias (destroyed via Od) releases ride immediately.");

        // Case 3: server never left standing -> releases once StaleRideStandingReleaseMs elapses.
        Assert(VehicleLine(travel, "Vh|12|202|5|ride|30") && travel.Holds(12uL), "Case 3 ride opens hold.");
        Assert(!travel.ObserveRideState(12uL, true, true, 3000L) && travel.Holds(12uL),
            "Initial standing check under grace window preserves hold.");
        Assert(travel.ObserveRideState(12uL, true, true, 3000L + VehicleTravel.StaleRideStandingReleaseMs)
            && !travel.Holds(12uL),
            "Persisting StandingPosture >= StaleRideStandingReleaseMs releases stale ride.");
    }
}
