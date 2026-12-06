using System;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static bool Wave5VehicleLine(VehicleTravel travel, string line)
    {
        return travel.Apply(("1|" + line).Split('|'));
    }

    [Test("Wave5.StaleEnterPhaseReleasesAfterTimeoutAndStanding")]
    private static void Wave5StaleEnterPhaseReleasesAfterTimeoutAndStanding()
    {
        VehicleTravel travel = new VehicleTravel();
        Assert(Wave5VehicleLine(travel, "Vh|10|0|0|enter|10") && travel.Holds(10uL),
            "Enter opens hold before vehicle id resolves.");

        // Continuous standing stays held under the timeout window.
        Assert(!travel.ObserveRideState(10uL, false, true, 1000L) && travel.Holds(10uL),
            "First standing check arms the enter timeout.");
        Assert(!travel.ObserveRideState(10uL, false, true, 10000L) && travel.Holds(10uL),
            "Enter holds cleanly while below StaleEnterStandingReleaseMs.");
        Assert(travel.ObserveRideState(10uL, false, true, 1000L + VehicleTravel.StaleEnterStandingReleaseMs)
            && !travel.Holds(10uL),
            "Stale enter phase unwinds once standing persists past StaleEnterStandingReleaseMs.");

        // Missed Vh|ride after sitting still releases immediately once StandingPosture resumes.
        Assert(Wave5VehicleLine(travel, "Vh|11|0|0|enter|20") && travel.Holds(11uL),
            "Second enter opens hold.");
        Assert(!travel.ObserveRideState(11uL, false, false, 2000L) && travel.Holds(11uL),
            "Non-standing posture during enter marks SawNonStanding and keeps hold.");
        Assert(travel.ObserveRideState(11uL, false, true, 2050L) && !travel.Holds(11uL),
            "Returning to StandingPosture releases immediately after SawNonStanding during enter.");
    }

    [Test("Wave5.BoardingSlotAttachDefersToPendingRouteOrFence")]
    private static void Wave5BoardingSlotAttachDefersToPendingRouteOrFence()
    {
        Assert(VehicleTravel.ShouldDeferVehicleSlotAttach(false, true),
            "Vehicle attach must defer while a route run or attachment fence owns slot order.");
        Assert(!VehicleTravel.ShouldDeferVehicleSlotAttach(true, true),
            "Already-slotted copy can record attachment without re-invoking AttachToSlot.");
        Assert(!VehicleTravel.ShouldDeferVehicleSlotAttach(false, false),
            "Idle copy with no pending route or fence can attach immediately.");
    }

    [Test("Wave5.SimParentAndStaleObjectDetachWhenServerStanding")]
    private static void Wave5SimParentAndStaleObjectDetachWhenServerStanding()
    {
        Assert(VehicleTravel.IsStrandedParent(
            hasParent: true,
            parentValid: true,
            parentOutOfWorld: false,
            simOutOfWorld: false,
            parentHidden: false,
            parentIsVehicle: false,
            serverStandingOrReleased: true,
            parentMatchesReleasedVehicle: false,
            parentIsSim: true,
            serverOnObject: true),
            "Copy slotted to a Sim parent must detach when the server reports StandingPosture.");

        Assert(VehicleTravel.IsStrandedParent(
            hasParent: true,
            parentValid: true,
            parentOutOfWorld: false,
            simOutOfWorld: false,
            parentHidden: false,
            parentIsVehicle: false,
            serverStandingOrReleased: true,
            parentMatchesReleasedVehicle: false,
            parentIsSim: false,
            serverOnObject: false),
            "Copy slotted to a visible non-vehicle parent detaches once server is standing off-object.");

        Assert(!VehicleTravel.IsStrandedParent(
            hasParent: true,
            parentValid: true,
            parentOutOfWorld: false,
            simOutOfWorld: false,
            parentHidden: false,
            parentIsVehicle: false,
            serverStandingOrReleased: false,
            parentMatchesReleasedVehicle: false,
            parentIsSim: true,
            serverOnObject: true),
            "Sim parent stays untouched while server has not stood or released.");
    }

    [Test("Wave5.LotDetailPromotionAndReassignmentRules")]
    private static void Wave5LotDetailPromotionAndReassignmentRules()
    {
        const ulong homeLot = 7787005346371421056uL;
        const ulong parkLot = 9038443088839058560uL;

        Assert(!VehicleTravel.IsRealLotId(0uL), "Zero lot id is not a real lot.");
        Assert(!VehicleTravel.IsRealLotId(ulong.MaxValue), "WorldLot sentinel is not a real lot.");
        Assert(VehicleTravel.IsRealLotId(parkLot), "Community park lot id is a real lot.");

        Assert(VehicleTravel.ShouldPromoteLotDetail(homeLot, parkLot, lowAutonomyLod: true),
            "Low-LOD Sim requires lot detail promotion.");
        Assert(VehicleTravel.ShouldPromoteLotDetail(homeLot, parkLot, lowAutonomyLod: false),
            "Cross-lot move to another real lot promotes destination lot detail.");
        Assert(!VehicleTravel.ShouldPromoteLotDetail(parkLot, parkLot, lowAutonomyLod: false),
            "High-LOD Sim already on target lot needs no promotion.");
        Assert(!VehicleTravel.ShouldPromoteLotDetail(parkLot, ulong.MaxValue, lowAutonomyLod: false),
            "High-LOD Sim entering WorldLot skips real-lot detail promotion.");

        Assert(VehicleTravel.ShouldReassignSimLot(homeLot, parkLot),
            "Sim LotCurrent updates when world position enters another lot.");
        Assert(VehicleTravel.ShouldReassignSimLot(homeLot, ulong.MaxValue),
            "Sim LotCurrent updates when world position moves onto WorldLot.");
        Assert(!VehicleTravel.ShouldReassignSimLot(parkLot, parkLot),
            "Same lot requires no reassignment.");
        Assert(!VehicleTravel.ShouldReassignSimLot(homeLot, 0uL),
            "Invalid zero lot does not reassign LotCurrent.");
    }

    [Test("Wave5.SourceContractsForVehicleAndLodHandlers")]
    private static void Wave5SourceContractsForVehicleAndLodHandlers()
    {
        string root = SolutionRoot();
        string vehicleRecorder = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "VehicleRecorder.cs"));
        string vehicles = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Vehicles.cs"));
        string walks = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        string hostMain = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));

        Assert(vehicleRecorder.Contains("NoteReleasedVehicle", StringComparison.Ordinal)
            && vehicleRecorder.Contains("sReleasedVehicles.TryGetValue(vehicle, out releasedRider)", StringComparison.Ordinal),
            "VehicleRecorder preserves recently released vehicles in Concerns so Ve lines are not dropped.");

        Assert(vehicles.Contains("World.AddObjectToScene(simObj);", StringComparison.Ordinal)
            && vehicles.Contains("Walks.HasPendingAttachment(localSim.Value)", StringComparison.Ordinal),
            "Vehicles re-adds detached Sims to scene and defers seat attach while a route attachment fence is pending.");

        Assert(walks.Contains("World.LotSetDetailPriority(", StringComparison.Ordinal)
            && walks.Contains("sim.Autonomy.SetIsHighAutonomyLOD(true);", StringComparison.Ordinal)
            && walks.Contains("sim.InternalOnSetLotCurrent(actualLot);", StringComparison.Ordinal),
            "Walks promotes source/destination lot detail, Autonomy high LOD, and LotCurrent across lot transitions.");

        Assert(hostMain.Contains("PromoteSimAndLotDetail(", StringComparison.Ordinal)
            && hostMain.Contains("parentObj is Sim", StringComparison.Ordinal),
            "ServerHostMain promotes low-LOD copies and passes Sim-parent check to DetachStrandedSimParent.");
    }
}
