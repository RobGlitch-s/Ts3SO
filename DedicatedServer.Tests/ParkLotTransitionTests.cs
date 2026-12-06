using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnline.DedicatedServer.Authority;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private const ulong ParkWalkCentralParkLotId = 9038443088839058560uL;
    private const ulong ParkWalkStartLotId = 1000uL;
    private const ulong ParkWalkWorldLotId = ulong.MaxValue;

    [Test("ParkLotTransition.WorldLotTransitNeverSticksScopeOrMode")]
    private static void ParkLotTransitionWorldLotTransitNeverSticksScopeOrMode()
    {
        InMemoryAuthoritativeHost host = new();
        AuthoritativeSession session = new(host);
        session.ConfigureInterestScopedMirroring(true);
        session.ConfigureClientNativeModes(true);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "p1"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "p2"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 101uL), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 2, 102uL), CancellationToken.None).GetAwaiter().GetResult();

        // 1) Both Sims start on Langeraks (ParkWalkStartLotId).
        SimulationSnapshot startSnap = new(
            Tick: 10L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(101uL, "Jennifer", 1uL, new Vector3Dto(10f, 0f, 10f), null, 1, null, ParkWalkStartLotId),
                new SimSnapshot(102uL, "Iliana", 1uL, new Vector3Dto(12f, 0f, 12f), null, 1, null, ParkWalkStartLotId),
            },
            Objects: Array.Empty<ObjectSnapshot>());
        session.UpdateInterestLotIndex(startSnap);
        Assert(session.DetectLotLocalAuthorityModeRawForPlayer(1) == LotLocalAuthorityMode.ProxMirror,
            "Co-located claimed Sims on a real lot start in prox_mirror.");

        // 2) Both Sims travel onto the uncontained World Lot (18446744073709551615).
        SimulationSnapshot transitSnap = new(
            Tick: 20L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(101uL, "Jennifer", 1uL, new Vector3Dto(500f, 0f, 500f), null, 1, null, ParkWalkWorldLotId),
                new SimSnapshot(102uL, "Iliana", 1uL, new Vector3Dto(502f, 0f, 502f), null, 1, null, ParkWalkWorldLotId),
                new SimSnapshot(900uL, "RoadTownie", 2uL, new Vector3Dto(400f, 0f, 400f), null, 1, null, ParkWalkWorldLotId),
            },
            Objects: new[]
            {
                new ObjectSnapshot(5001uL, "StreetLamp", new Vector3Dto(400f, 0f, 400f), ParkWalkWorldLotId),
                new ObjectSnapshot(5002uL, "ParkBench", new Vector3Dto(900f, 0f, 900f), ParkWalkCentralParkLotId),
            });
        session.UpdateInterestLotIndex(transitSnap);
        var roadClaims = new Dictionary<ulong, int> { [101] = 1, [102] = 2 };
        Assert(PresentationStream.Targets(roadClaims, transitSnap.Sims).SetEquals(roadClaims.Keys),
            "Sharing the town-wide road ID must not stream an unrelated traveler's animation history.");
        session.SyncSimulationScopeAsync(DateTimeOffset.UtcNow, CancellationToken.None).GetAwaiter().GetResult();

        Assert(session.DetectLotLocalAuthorityModeRawForPlayer(1) == LotLocalAuthorityMode.FullPuppetFallback,
            "WorldLot (ulong.MaxValue) must never enter lot-local ProxMirror/SoloNative while Sims travel between lots.");
        Assert(session.PublishedSimulationScope != null && !session.PublishedSimulationScope.LotIds.Contains(ParkWalkWorldLotId),
            "WorldLot (ulong.MaxValue) must not be emitted in SET_SIM_SCOPE lots.");

        // Claimed Sims remain in scoped snapshots while traveling across WorldLot.
        SimulationSnapshot scopedTransit = session.ApplyMirrorScopeForPlayer(1, transitSnap);
        Assert(scopedTransit.Sims.Any(s => s.ObjectId == 101uL && s.LotId == ParkWalkWorldLotId)
            && scopedTransit.Sims.Any(s => s.ObjectId == 102uL && s.LotId == ParkWalkWorldLotId),
            "Mirror scope keeps claimed Sims during WorldLot transit without stripping player 1's Sim.");

        // 3) Jennifer arrives at Central Park (9038443088839058560) while a later sparse delta only reports Iliana in transit + Park objects.
        SimulationSnapshot arrivalSnap = new(
            Tick: 30L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(101uL, "Jennifer", 1uL, new Vector3Dto(900f, 0f, 900f), null, 1, null, ParkWalkCentralParkLotId),
            },
            Objects: Array.Empty<ObjectSnapshot>());
        session.UpdateInterestLotIndex(arrivalSnap);

        SimulationSnapshot sparseDelta = new(
            Tick: 31L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(102uL, "Iliana", 1uL, new Vector3Dto(700f, 0f, 700f), null, 1, null, ParkWalkWorldLotId),
            },
            Objects: new[]
            {
                new ObjectSnapshot(5001uL, "StreetLamp", new Vector3Dto(400f, 0f, 400f), ParkWalkWorldLotId),
                new ObjectSnapshot(5002uL, "ParkBench", new Vector3Dto(900f, 0f, 900f), ParkWalkCentralParkLotId),
            });

        SimulationSnapshot scopedArrival = session.ApplyInterestScopeForPlayer(1, sparseDelta);
        Assert(scopedArrival.Objects.Any(o => o.ObjectId == 5002uL)
            && !scopedArrival.Objects.Any(o => o.ObjectId == 5001uL),
            "Sparse delta keeps Central Park objects from _interestLotIndexSnapshot while excluding WorldLot objects.");
    }

    [Test("ParkLotTransition.StreetPresentationKeepsOnlyNearbyTravelers")]
    private static void StreetPresentationKeepsOnlyNearbyTravelers()
    {
        static SimSnapshot At(ulong id, ulong lot, float x) =>
            new(id, "Sim", 1, new Vector3Dto(x, 0, 0), null, null, LotId: lot);

        // Sim 4 stands 30 m from the players: past the stream's 25 m sight radius, inside the street interest.
        var scope = new StreetPresentationInterest();
        var claims = new Dictionary<ulong, int> { [1] = 1, [2] = 2 };
        SimSnapshot[] sims = { At(1, ParkWalkWorldLotId, 0), At(2, ParkWalkStartLotId, 0),
            At(3, ParkWalkStartLotId, -10), At(4, ParkWalkWorldLotId, 30), At(5, ParkWalkWorldLotId, 450) };
        var targets = scope.SelectTargets(claims, sims, new HashSet<ulong>(), 1000);
        Assert(targets.SetEquals(new ulong[] { 1, 2, 3 }), "Keep both claimed players and the visitor on the real lot.");
        targets = scope.SelectTargets(claims, sims, targets, 2499);
        Assert(!targets.Contains(4), "A passing Sim does not trigger history before the dwell elapses.");
        targets = scope.SelectTargets(claims, sims, targets, 2500);
        Assert(targets.SetEquals(new ulong[] { 1, 2, 3, 4 }), "Adopt the nearby traveler but omit the distant pedestrian.");
        sims[3] = At(4, ParkWalkWorldLotId, 80);
        targets = scope.SelectTargets(claims, sims, targets, 3000);
        Assert(targets.Contains(4), "Keep the traveler's stream through the exit margin.");
        sims[3] = At(4, ParkWalkWorldLotId, 95);
        targets = scope.SelectTargets(claims, sims, targets, 3500);
        Assert(!targets.Contains(4), "Drop the traveler outside the exit margin.");
        sims[3] = At(4, ParkWalkWorldLotId, 30);
        targets = scope.SelectTargets(claims, sims, targets, 5000);
        Assert(!targets.Contains(4), "Re-entering requires a fresh dwell.");
        sims[0] = At(1, ParkWalkStartLotId, 0);
        targets = scope.SelectTargets(claims, sims, targets, 7000);
        Assert(targets.SetEquals(new ulong[] { 1, 2, 3 }), "Street interest ends when both players are on real lots.");
    }

    [Test("ParkLotTransition.RecorderTargetsFollowTravelAcrossWorlds")]
    private static void RecorderTargetsFollowTravelAcrossWorlds()
    {
        InMemoryAuthoritativeHost host = new();
        host.SacsRecorderHandler = args => args[0] switch
        {
            "ring-on" => "recorder=on;ring=on",
            "dump" => "seq=10;more=0\n",
            "snapshot" => "drivers=",
            _ => null
        };
        AuthoritativeSession session = new(host);
        for (int player = 1; player <= 2; player++)
        {
            session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), player, $"p{player}"), CancellationToken.None).GetAwaiter().GetResult();
            session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), player, (ulong)(100 + player)), CancellationToken.None).GetAwaiter().GetResult();
        }

        static SimSnapshot At(ulong id, ulong lot, float x) =>
            new(id, "Sim", 1, new Vector3Dto(x, 0, 0), null, null, LotId: lot);

        void CheckDump(string world, string save, string expected, params SimSnapshot[] sims)
        {
            session.UpdateInterestLotIndex(new SimulationSnapshot(10, world, save, GameSpeed.Normal, sims, Array.Empty<ObjectSnapshot>()));
            host.SacsRecorderCalls.Clear();
            session.PublishPresentationAsync((_, _) => Task.FromResult(true), CancellationToken.None).GetAwaiter().GetResult();
            // The targets only: a dump also names the Sims entering interest (posture-entry=..., PostureEntryRequest).
            string[] dumps = host.SacsRecorderCalls.Where(s => s.StartsWith("dump 10 ", StringComparison.Ordinal))
                .Select(s => string.Join(' ', s.Split(' ').Take(3))).ToArray();
            Assert(dumps.SequenceEqual(new[] { $"dump 10 {expected}" }), $"Recorder targets for '{world}'/'{save}': {string.Join(" / ", dumps)}");
        }

        CheckDump("Town A", "Home", "101,102,902,904",
            At(101, 10, 0), At(902, 10, 5), At(102, 20, 500), At(904, 20, 502));
        // A previously streamed companion stays inside the exit margin. The other player's real lot
        // still has its visitor, even when a sparse delta omits them both.
        CheckDump("Town A", "Home", "101,102,902,904",
            At(101, ParkWalkWorldLotId, 0), At(902, ParkWalkWorldLotId, 80), At(903, ParkWalkWorldLotId, 450));
        CheckDump("", "Checkpoint", "101,102,902,904");
        CheckDump("TOWN A", "Checkpoint", "101,102,902,904");
        // Both an absent old visitor (904) and a reused id (902) must lose their old world's eligibility.
        CheckDump("Town B", "Checkpoint", "101,102", At(101, ParkWalkWorldLotId, 0), At(902, ParkWalkWorldLotId, 80));
    }

    [Test("ParkLotTransition.StandingPostureDetachesVisibleVehicleParent")]
    private static void ParkLotTransitionStandingPostureDetachesVisibleVehicleParent()
    {
        // On arrival at Central Park, a client copy still parented to a visible in-world vehicle after
        // StandingPosture arrives must be detached (WalkRunning == 0, not WalkHoldsPlace which parented sets).
        Assert(VehicleTravel.IsStrandedParent(
            hasParent: true,
            parentValid: true,
            parentOutOfWorld: false,
            simOutOfWorld: false,
            parentHidden: false,
            parentIsVehicle: true,
            serverStandingOrReleased: true,
            parentMatchesReleasedVehicle: false),
            "A standing Sim still attached to a visible in-world vehicle is detached as a stranded parent.");

        string hostMain = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(hostMain.Contains("PresentationModules.WalkRunning", StringComparison.Ordinal)
            && hostMain.Contains("DetachStrandedSimParent(simId, sim, posture == \"StandingPosture\" && noActiveWalk);", StringComparison.Ordinal)
            && hostMain.Contains("DetachFromSlotForSim(simId, true);", StringComparison.Ordinal),
            "ReplayStreamPosture gates DetachStrandedSimParent on WalkRunning (not WalkHoldsPlace) and re-adds detached Sims to the scene.");
    }
}
