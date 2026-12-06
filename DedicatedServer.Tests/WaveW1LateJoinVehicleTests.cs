using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("WaveW1.RoutedObjectPoseCaptureCrossRouteDedup")]
    private static void WaveW1RoutedObjectPoseCaptureCrossRouteDedup()
    {
        List<string> lines = new();
        RoutedObjectPoseCapture capture = new(4, ReadPoseRoute, line => { lines.Add(line); return true; });

        PoseRoute firstRoute = new() { Owner = 100uL, Pose = "Ob|100|SetTransform:m|parked", Active = true };
        capture.Watch(firstRoute);
        capture.Tick();
        firstRoute.Active = false;
        capture.Tick();
        Assert(lines.Count == 1 && capture.Count == 0, "First route emits its parked pose and retires.");

        PoseRoute secondRoute = new() { Owner = 100uL, Pose = "Ob|100|SetTransform:m|parked", Active = true };
        capture.Watch(secondRoute);
        capture.Tick();
        Assert(lines.Count == 1, "Cross-route handoff suppresses an identical pose for the same owner.");

        secondRoute.Pose = "Ob|100|SetTransform:m|moved";
        secondRoute.Active = false;
        capture.Tick();
        Assert(lines.Count == 2 && lines[1].EndsWith("|moved", StringComparison.Ordinal),
            "Cross-route pose change emits cleanly and retires on inactive.");

        capture.Clear();
        PoseRoute freshWorld = new() { Owner = 100uL, Pose = "Ob|100|SetTransform:m|moved", Active = true };
        capture.Watch(freshWorld);
        capture.Tick();
        Assert(lines.Count == 3, "Clear resets cross-route watermark for a fresh session.");
    }

    [Test("WaveW1.TransformPlayoutContiguousStillUntilAndVehicleAuthority")]
    private static void WaveW1TransformPlayoutContiguousStillUntilAndVehicleAuthority()
    {
        // Multi-pose curb-stop dwell: ShownAtOwnPace catches up across the full stationary window (stillUntil)
        // at CatchUpRate without snapping when ShownMs initializes at FromMs.
        int how;
        long movingShown = PlayoutClock.ShownAtOwnPace(
            shownMs: 1000L, fromMs: 1000L, nowMs: 1600L, holdMs: 400.0, dtMs: 50.0, rate: 2.0, stillUntilMs: 0L, out how);
        long stillShown = PlayoutClock.ShownAtOwnPace(
            shownMs: 1000L, fromMs: 1000L, nowMs: 1600L, holdMs: 400.0, dtMs: 50.0, rate: 2.0, stillUntilMs: 1200L, out how);
        Assert(movingShown == 1051L && stillShown == 1101L && how == PlayoutClock.Limited,
            "Contiguous stationary dwell advances ShownAtOwnPace at CatchUpRate through stillUntil without jumping.");

        string playoutSrc = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "TransformPlayout.cs"));
        string vehiclesSrc = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Vehicles.cs"));

        Assert(playoutSrc.Contains("if (track.ShownMs == 0L)", StringComparison.Ordinal)
            && playoutSrc.Contains("track.ShownMs = track.FromMs;", StringComparison.Ordinal),
            "TransformPlayout anchors ShownMs to FromMs on first playout start instead of snapping to now - hold.");
        Assert(playoutSrc.Contains("for (int qi = 0; qi < track.Queue.Count && SamePlace(track.From, track.Queue[qi].Transform); qi++)", StringComparison.Ordinal),
            "TransformPlayout computes stillUntil across all contiguous SamePlace queued poses.");
        Assert(playoutSrc.Contains("FinishThrough(track, sDelayed ? sLineArrivedMs : long.MaxValue);", StringComparison.Ordinal)
            && playoutSrc.Contains("internal static bool IsPlayoutDriven(ulong localObjectId)", StringComparison.Ordinal)
            && playoutSrc.Contains("public static bool IsPlayoutDriven(ulong localObjectId)", StringComparison.Ordinal),
            "EndVehicleRoute flushes only up to the barrier timestamp and preserves IsPlayoutDriven authority after queue drain.");
        Assert(vehiclesSrc.Contains("private static bool PlayoutDrivesVehicle(ulong localVehicle)", StringComparison.Ordinal)
            && vehiclesSrc.Contains("if (PlayoutOwnsVehicle(localVehObj.Value) || PlayoutDrivesVehicle(localVehObj.Value))", StringComparison.Ordinal),
            "Vehicles.Tick yields permanently to TransformPlayout/IObjects for any playout-driven vehicle.");
        Assert(playoutSrc.Contains("if (f[0] == \"0\")", StringComparison.Ordinal),
            "TransformPlayout leaves seq-0 BoundaryState snapshot placements to atomic BoundaryReplay + lot promotion.");
    }

    [Test("WaveW1.ContainerPostureAndIdleRepeatContracts")]
    private static void WaveW1ContainerPostureAndIdleRepeatContracts()
    {
        string hostSrc = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));

        Assert(hostSrc.Contains("BoundaryState.Remember(\"Po|\" + id.ToString(c), postureLine, true);", StringComparison.Ordinal),
            "PublishPostures stores Po| lines in BoundaryState so late joiners know non-seat container postures before SACS replay.");
        Assert(hostSrc.Contains("stateHash == ResourceUtils.HashString32(\"ExitStanding\")", StringComparison.Ordinal)
            && hostSrc.Contains("ServerSimInContainerPosture(localActorId)", StringComparison.Ordinal),
            "ShouldEnterSeatedJoinStateForLine directly enters active non-seat container postures (e.g. BedRelax) while skipping Enter/Exit/ExitStanding.");
        Assert(hostSrc.Contains("private static bool IsIdleHistoryRepeat(string[] f, uint serverDriver, uint bridge)", StringComparison.Ordinal)
            && hostSrc.Contains("if (repairDup || IsIdleHistoryRepeat(f, serverDriver, bridge))", StringComparison.Ordinal),
            "ApplyReplayBatchBody skips redundant historical 0|R| requests on an idle driver already in that state.");
        Assert(hostSrc.Contains("if (plan == IdleRepairPlan.EngineDefault && streamOwns && label == \"repair:z\")", StringComparison.Ordinal)
            && hostSrc.Contains("plan = IdleRepairPlan.StandingIdle;", StringComparison.Ordinal),
            "RepairStandingIdle avoids entering standing (2689084685) on repair:z when the stream owns standing idle.");
        Assert(hostSrc.Contains("PromoteSimAndLotDetail(placedSim, placedSim.Position);", StringComparison.Ordinal),
            "Ob Sim placements promote lot detail and LotCurrent atomically for cross-lot transitions.");
    }

    [Test("WaveW1.PresentationHistoryBoundarySnapshotOnly")]
    private static void WaveW1PresentationHistoryBoundarySnapshotOnly()
    {
        PresentationHistory history = new();
        history.Add("0|Z|100");
        history.Add("0|Ob|100|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~100~45~200~1");
        history.Add("0|Po|100|Relax|200|0|0|0|5|BedRelax|Bed|0|0|0|0");
        history.Add("0|A|5|12345|67890|100|99999|0");
        history.Add("0|R|5|111|222|448|100|0|0|0|0");
        history.Cover(5u, 42L, new[] { "0|A|5|12345|67890|100|99999|0" });

        PresentationHistory snapshot = history.BoundarySnapshotOnly();
        Assert(!snapshot.HasCoverage && snapshot.Count == 3
            && snapshot[0] == "0|Z|100"
            && snapshot[1].StartsWith("0|Ob|100|", StringComparison.Ordinal)
            && snapshot[2].StartsWith("0|Po|100|", StringComparison.Ordinal),
            "BoundarySnapshotOnly strips catching-up driver lines while keeping boundary Z/Ob/Po snapshot lines.");

        List<string> combined = snapshot.FollowedBy(new[] { "43|R|9|111|222|0|100" });
        Assert(combined.Count == 4 && combined[1].StartsWith("0|Ob|100|", StringComparison.Ordinal) && combined[3] == "43|R|9|111|222|0|100",
            "Boundary snapshot precedes held live lines even when driver history is cut over.");

        string sessionSrc = File.ReadAllText(Path.Combine(SolutionRoot(), "DedicatedServer", "Authority", "AuthoritativeSession.cs"));
        Assert(sessionSrc.Contains("history = history!.BoundarySnapshotOnly();", StringComparison.Ordinal),
            "DeliverJoinGatherAsync preserves boundary snapshot lines when catchingUp drops driver history.");
    }
}
