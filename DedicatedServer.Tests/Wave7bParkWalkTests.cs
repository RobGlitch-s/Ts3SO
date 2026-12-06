using System;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("Wave7b.VehicleTravelDismountAndReattachLifecycle")]
    private static void Wave7bVehicleTravelDismountAndReattachLifecycle()
    {
        VehicleTravel travel = new VehicleTravel();
        Assert(travel.Apply("1|Vs|700|1000|100|45|200|0|99".Split('|')), "Route start Vs should register route.");
        Assert(travel.HasRoute(700uL), "Vehicle route should be active after Vs.");
        Assert(travel.Apply("2|Vh|50|700|0|ride|200".Split('|')), "Ride attach should succeed.");
        Assert(travel.Holds(50uL), "Sim hold should be active.");
        Assert(travel.Apply("4|Ve|700|205|150|45|250|99".Split('|')), "Matching Ve endpoint pose should apply.");

        bool foundPose = false;
        foreach (System.Collections.Generic.KeyValuePair<ulong, VehicleTravel.Pose> kv in travel.Poses)
        {
            if (kv.Key == 700uL && Math.Abs(kv.Value.X - 150f) < 1e-4f && Math.Abs(kv.Value.Z - 250f) < 1e-4f)
            {
                foundPose = true;
            }
        }
        Assert(foundPose, "Endpoint Ve pose should update the stored vehicle target.");

        Assert(travel.ForceRelease(50uL) && !travel.Holds(50uL),
            "ForceRelease clears rider hold cleanly.");
        Assert(!travel.ForceRelease(50uL),
            "Repeated ForceRelease returns false.");
        Assert(VehicleTravel.ShouldSkipReattachAfterDetach(true, 200L, 200L),
            "Same-tick reattach after external detach remains blocked.");
        Assert(!VehicleTravel.ShouldSkipReattachAfterDetach(true, 200L, 201L),
            "Subsequent ride tick is allowed to attach.");

        travel.Clear();
        Assert(!travel.HasRoute(700uL), "Clear removes vehicle route state.");
    }

    [Test("Wave7b.SourceContractsForVehicleRideMotionWatchAndPlayout")]
    private static void Wave7bSourceContractsForVehicleRideMotionWatchAndPlayout()
    {
        string root = SolutionRoot();
        string motionWatch = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "MotionWatch.cs"));
        string transformPlayout = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "TransformPlayout.cs"));
        string vehicles = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Vehicles.cs"));

        Assert(motionWatch.Contains("VehiclePlayoutBridge.IsRiderActive(sObjects[i])", StringComparison.Ordinal),
            "MotionWatch reports walking=1 when riding in a streamed vehicle just like server IsRouting.");

        Assert(transformPlayout.Contains("track.Queue.Count > 0", StringComparison.Ordinal)
            && transformPlayout.Contains("sRiderVehicle", StringComparison.Ordinal)
            && transformPlayout.Contains("sActiveRiders", StringComparison.Ordinal)
            && transformPlayout.Contains("EndVehicleRoute", StringComparison.Ordinal)
            && transformPlayout.Contains("public static bool IsRiderActive(", StringComparison.Ordinal),
            "TransformPlayout releases dry tracks, uses deep vehicle queue/catch-up, tracks active riders, and settles vehicle endpoints.");

        Assert(vehicles.Contains("PlayoutEndVehicleRoute", StringComparison.Ordinal)
            && vehicles.Contains("PlayoutNoteRiderVehicle", StringComparison.Ordinal)
            && vehicles.Contains("PlayoutSetRiderActive", StringComparison.Ordinal)
            && vehicles.Contains("PlayoutClearRiders", StringComparison.Ordinal),
            "Vehicles integrates vehicle route completion and rider tracking with TransformPlayout.");
    }

    [Test("Wave7b.SourceContractsForVehicleDismountWalkAndClientShadowEagerStart")]
    private static void Wave7bSourceContractsForVehicleDismountWalkAndClientShadowEagerStart()
    {
        string root = SolutionRoot();
        string walks = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        string clientProgram = File.ReadAllText(Path.Combine(root, "SimsOnline.Client", "Program.cs"));

        int dismountIdx = walks.IndexOf("private static bool TryApplyVehicleDismount(", StringComparison.Ordinal);
        Assert(dismountIdx >= 0, "TryApplyVehicleDismount must exist in Walks.cs.");
        string dismountBody = walks.Substring(dismountIdx, Math.Min(3000, walks.Length - dismountIdx));
        Assert(dismountBody.Contains("ApplyPlacementAndFacing", StringComparison.Ordinal)
            && dismountBody.Contains("sVehicleDismounts.MarkApplied", StringComparison.Ordinal),
            "TryApplyVehicleDismount places the copy at the kerb and marks the dismount applied.");

        int awaitIdx = clientProgram.IndexOf("await EnsureClientShadowStartedAsync(", StringComparison.Ordinal);
        int setRoleIdx = clientProgram.IndexOf("new ClientCommand.SetClientRole(", StringComparison.Ordinal);
        Assert(awaitIdx >= 0 && setRoleIdx > awaitIdx,
            "SimsOnline.Client awaits EnsureClientShadowStartedAsync before SetClientRole so post-rejoin SACS_HISTORY never stalls behind lazy shadow startup.");
    }
}
