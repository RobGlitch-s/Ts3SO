using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SimsOnline.Client;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("Wave7.VehicleHeadingNormalization")]
    private static void Wave7VehicleHeadingNormalization()
    {
        float nfx, nfz;
        Assert(VehicleTravel.NormalizeHeading(3f, 4f, out nfx, out nfz)
            && Math.Abs(nfx - 0.6f) < 1e-4f && Math.Abs(nfz - 0.8f) < 1e-4f,
            "NormalizeHeading normalizes non-unit forward vectors.");
        Assert(!VehicleTravel.NormalizeHeading(0f, 0f, out nfx, out nfz),
            "Zero heading returns false so caller preserves prior orientation.");
    }

    [Test("Wave7.VehicleSameTickReleaseAndDetachReattachGuards")]
    private static void Wave7VehicleSameTickReleaseAndDetachReattachGuards()
    {
        VehicleTravel travel = new VehicleTravel();
        Assert(travel.Apply("1|Vh|10|500|0|ride|100".Split('|')) && travel.Holds(10uL),
            "Initial ride attaches hold.");
        Assert(travel.Apply("2|Vh|10|500|0|release|100".Split('|')) && !travel.Holds(10uL),
            "Same-tick release clears ride hold.");
        Assert(!travel.Apply("3|Vh|10|500|0|ride|100".Split('|')) && !travel.Holds(10uL),
            "Stale or replayed ride on the same tick as release cannot re-open the hold.");
        Assert(travel.Apply("4|Vh|10|501|0|ride|101".Split('|')) && travel.Holds(10uL),
            "Newer tick ride opens a fresh hold cleanly.");

        Assert(VehicleTravel.ShouldSkipReattachAfterDetach(true, 100L, 100L),
            "After U| detaches a copy from its vehicle, Tick must not re-attach on the same ride tick.");
        Assert(!VehicleTravel.ShouldSkipReattachAfterDetach(true, 100L, 101L),
            "A newer ride tick is allowed to attach.");
        Assert(!VehicleTravel.ShouldSkipReattachAfterDetach(false, 0L, 100L),
            "A copy never externally detached can attach normally.");
    }

    [Test("Wave7.LineDelayQueueBacklogCoalescingPreservesBarriers")]
    private static void Wave7LineDelayQueueBacklogCoalescingPreservesBarriers()
    {
        string[] lines = new string[]
        {
            "1|Ck|1000|100",
            "3|Pz|10|10|45|10|0|0|1",
            "4|Ck|1033|101",
            "6|Pz|10|15|45|10|0|0|1",
            "7|Ck|1066|102",
            "8|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~15~45~10~1",
            "9|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~20~45~10~1",
            "10|U|10|500",
            "11|Vh|10|500|0|release|102",
            "12|Pz|10|21|45|11|0|0|1",
            "13|Po|10|StandingPosture|0|0|0|0|0|-|Standing|1|0|0|1",
            "14|Pz|10|22|45|11|0|0|1",
            "15|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1",
            "16|Vp|rt|10|1|22|45|11|0|1",
            "17|P|99|111|222",
            "18|Ck|1100|103",
            "19|Ck|1133|104"
        };

        string[] coalesced = LineDelayQueue.CoalesceBacklogLines(lines);
        List<string> kept = new List<string>(coalesced);

        // Superseded pre-barrier poses and adjacent Ck lines are dropped.
        Assert(!kept.Contains("3|Pz|10|10|45|10|0|0|1"), "Older pre-barrier Pz pose is superseded.");
        Assert(!kept.Contains("8|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~15~45~10~1"),
            "Older in-world Ob SetTransform:m is superseded.");
        Assert(!kept.Contains("1|Ck|1000|100"), "Adjacent superseded Ck is collapsed.");
        Assert(!kept.Contains("18|Ck|1100|103"), "Earlier trailing Ck is collapsed into latest Ck.");

        // Latest pre-barrier poses, barriers, SACS lines, out-of-world teleports, and route points are all kept in order.
        string[] expected = new string[]
        {
            "4|Ck|1033|101",
            "6|Pz|10|15|45|10|0|0|1",
            "7|Ck|1066|102",
            "9|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~20~45~10~1",
            "10|U|10|500",
            "11|Vh|10|500|0|release|102",
            "12|Pz|10|21|45|11|0|0|1",
            "13|Po|10|StandingPosture|0|0|0|0|0|-|Standing|1|0|0|1",
            "14|Pz|10|22|45|11|0|0|1",
            "15|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1",
            "16|Vp|rt|10|1|22|45|11|0|1",
            "17|P|99|111|222",
            "19|Ck|1133|104"
        };

        Assert(coalesced.Length == expected.Length,
            $"Expected {expected.Length} coalesced lines, got {coalesced.Length}: {string.Join(" ; ", coalesced)}");
        for (int i = 0; i < expected.Length; i++)
        {
            Assert(coalesced[i] == expected[i], $"Mismatch at index {i}: expected '{expected[i]}', got '{coalesced[i]}'.");
        }
    }

    [Test("Wave7.StreamLineCoalescerBacklogPreservesBarriers")]
    private static void Wave7StreamLineCoalescerBacklogPreservesBarriers()
    {
        List<string> raw = new List<string>();
        for (int i = 0; i < 40; i++)
        {
            raw.Add($"{i * 3 + 1}|Ck|{1000 + i * 33}|{100 + i}");
            raw.Add($"{i * 3 + 2}|Vp|700|{100 + i}|{100 + i}|45|200|0|1");
            raw.Add($"{i * 3 + 3}|Pz|20|{100 + i}|45|200|0|0|1");
        }
        raw.Add("500|U|20|700");
        raw.Add("501|Vh|20|700|0|release|140");
        raw.Add("502|Pz|20|141|45|201|0|0|1");
        raw.Add("503|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1");

        IReadOnlyList<string> coalesced = StreamLineCoalescer.CoalesceBacklog(raw);
        Assert(coalesced.Count == 7, $"Expected 7 surviving lines from 124-line drive burst, got {coalesced.Count}.");
        Assert(coalesced[1] == "119|Vp|700|139|139|45|200|0|1", "Latest Vp before U| kept.");
        Assert(coalesced[2] == "120|Pz|20|139|45|200|0|0|1", "Latest Pz before U| kept.");
        Assert(coalesced[3] == "500|U|20|700", "Detach U| kept in order.");
        Assert(coalesced[4] == "501|Vh|20|700|0|release|140", "Vehicle release Vh| kept in order.");
        Assert(coalesced[5] == "502|Pz|20|141|45|201|0|0|1", "Post-dismount Pz kept in order.");
        Assert(coalesced[6] == "503|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1",
            "Out-of-world teleport preserved.");
    }

    [Test("Wave7.MirrorCoordinatorBacklogDrainAndEmptyAnimationCoalescing")]
    private static void Wave7MirrorCoordinatorBacklogDrainAndEmptyAnimationCoalescing()
    {
        MirrorEngine engine = new MirrorEngine(new LoggingMirrorHost(TextWriter.Null, false));
        engine.DispatchAsync(
            new ServerEvent.SessionJoined(1, "p1", null, new[] { ServerCapability.PresentationStream }),
            CancellationToken.None).GetAwaiter().GetResult();
        Assert(!engine.InteractionReplayEnabled, "PresentationStream capability turns interaction replay off.");

        List<string> dispatchedTypes = new List<string>();
        List<long> deltaTicks = new List<long>();
        int afterLineCount = 0;

        Task<bool> FakeDispatch(MirrorEngine? eng, string line, bool json, CancellationToken ct, Func<ClientCommand, Task> send)
        {
            ServerEvent decoded = PublicProtocolCodec.DecodeEvent(line);
            dispatchedTypes.Add(decoded.GetType().Name);
            if (decoded is ServerEvent.SnapshotDelta sd)
            {
                deltaTicks.Add(sd.Snapshot.Tick);
            }

            return Task.FromResult(false);
        }

        Channel<string> channel = Channel.CreateUnbounded<string>();
        string emptyAnim = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(Array.Empty<string>()));

        // Simulate 300 deltas interleaved with 300 empty ring-routed SimAnimations + WorldTimeChanged,
        // interrupted by one critical SimSpawned lifecycle event, followed by 100 more deltas.
        for (int i = 1; i <= 300; i++)
        {
            channel.Writer.TryWrite(MakeSnapshotDeltaLine(i, 42uL, i));
            channel.Writer.TryWrite(emptyAnim);
            if (i % 10 == 0)
            {
                channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(
                    new ServerEvent.WorldTimeChanged(new WorldTime(1, i / 60, i % 60))));
            }
        }

        channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(
            new ServerEvent.SimSpawned(99uL, 199uL, new Vector3Dto(10f, 45f, 10f))));

        for (int i = 301; i <= 400; i++)
        {
            channel.Writer.TryWrite(MakeSnapshotDeltaLine(i, 42uL, i));
            channel.Writer.TryWrite(emptyAnim);
        }

        channel.Writer.Complete();

        MirrorCoordinator coordinator = new MirrorCoordinator(new CoordinatorConfig(
            SelfPlayerId: 1,
            MaxFoldPerCycle: 8,
            ResyncCooldown: TimeSpan.FromSeconds(60),
            BacklogMaxFoldPerCycle: 1024));

        coordinator.RunAsync(
            channel.Reader,
            engine,
            false,
            CancellationToken.None,
            _ => Task.CompletedTask,
            FakeDispatch,
            (_, count) =>
            {
                afterLineCount = count;
                return Task.FromResult(false);
            }).GetAwaiter().GetResult();

        Assert(afterLineCount == 831, $"Expected afterLine to account for all 831 raw events, got {afterLineCount}.");
        Assert(deltaTicks.Count == 2 && deltaTicks[0] == 300 && deltaTicks[1] == 400,
            $"Expected 2 coalesced SnapshotDelta dispatches (ticks 300 and 400 across SimSpawned fence), got [{string.Join(",", deltaTicks)}].");
        Assert(!dispatchedTypes.Contains("SimAnimation"),
            "Empty ring-routed SimAnimations should not emit redundant dispatches when interaction replay is already off.");
        Assert(dispatchedTypes.Contains("SimSpawned") && dispatchedTypes.Contains("WorldTimeChanged"),
            "Critical lifecycle and latest WorldTimeChanged events must still dispatch.");
    }

    [Test("Wave7.SourceContractsForVehiclePlayoutAndQueueBacklog")]
    private static void Wave7SourceContractsForVehiclePlayoutAndQueueBacklog()
    {
        string root = SolutionRoot();
        string transformPlayout = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "TransformPlayout.cs"));
        string vehicles = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Vehicles.cs"));
        string lineDelay = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "LineDelay.cs"));
        string clientProgram = File.ReadAllText(Path.Combine(root, "SimsOnline.Client", "Program.cs"));

        Assert(transformPlayout.Contains("VehiclePlayoutBridge", StringComparison.Ordinal)
            && !transformPlayout.Contains("\"Vp\"", StringComparison.Ordinal)
            && transformPlayout.Contains("Tunables.Get(\"playout.stall-resume\", 1.0)", StringComparison.Ordinal),
            "TransformPlayout plays a vehicle from its Ob SetTransform:m record only (no polled Vp pose), defaults stall-resume to 1.0, and exposes VehiclePlayoutBridge.");

        Assert(vehicles.Contains("PlayoutOwnsVehicle", StringComparison.Ordinal)
            && vehicles.Contains("PlayoutBarrier", StringComparison.Ordinal)
            && vehicles.Contains("ShouldSkipReattachAfterDetach", StringComparison.Ordinal),
            "Vehicles leaves a playing vehicle to TransformPlayout, enforces dismount barriers, and prevents re-attach after U|.");

        Assert(!lineDelay.Contains("kind == \"Vp\"", StringComparison.Ordinal)
            && lineDelay.Contains("TransformPlayout.TakeOnArrival", StringComparison.Ordinal)
            && lineDelay.Contains("CoalesceBacklogLines", StringComparison.Ordinal),
            "LineDelay offers Ob transforms on arrival (no polled Vp pose) and coalesces stale due backlog batches.");

        Assert(clientProgram.Contains("BacklogMaxFoldPerCycle", StringComparison.Ordinal)
            && clientProgram.Contains("StreamLineCoalescer.CoalesceBacklog", StringComparison.Ordinal),
            "SimsOnline.Client expands fold limit during backlog and coalesces ring hold bursts safely.");
    }

    [Test("Wave7.MirrorCoordinatorMultiAnimationCoalescesPoseBacklog")]
    private static void Wave7MirrorCoordinatorMultiAnimationCoalescesPoseBacklog()
    {
        List<ServerEvent.SimAnimation> sentAnims = new List<ServerEvent.SimAnimation>();
        Task<bool> FakeDispatch(MirrorEngine? eng, string line, bool json, CancellationToken ct, Func<ClientCommand, Task> send)
        {
            if (PublicProtocolCodec.DecodeEvent(line) is ServerEvent.SimAnimation anim)
            {
                sentAnims.Add(anim);
            }
            return Task.FromResult(false);
        }

        Channel<string> channel = Channel.CreateUnbounded<string>();
        for (int i = 0; i < 40; i++)
        {
            channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(new[]
            {
                $"{i * 2 + 1}|Ck|{1000 + i * 33}|{100 + i}",
                $"{i * 2 + 2}|Vp|700|{100 + i}|{100 + i}|45|200|0|1"
            })));
        }
        channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(new[]
        {
            "200|U|20|700",
            "201|Vh|20|700|0|release|140",
            "202|Pz|20|141|45|201|0|0|1"
        })));
        channel.Writer.Complete();

        MirrorCoordinator coordinator = new MirrorCoordinator(new CoordinatorConfig(
            SelfPlayerId: 1,
            MaxFoldPerCycle: 8,
            ResyncCooldown: TimeSpan.FromSeconds(60),
            BacklogMaxFoldPerCycle: 128));

        coordinator.RunAsync(channel.Reader, null, false, CancellationToken.None, _ => Task.CompletedTask, FakeDispatch)
            .GetAwaiter().GetResult();

        Assert(sentAnims.Count == 1, $"41 SimAnimation backlog events should merge into 1 dispatch, got {sentAnims.Count}.");
        Assert(sentAnims[0].Lines.Count == 5, $"Expected 5 coalesced lines (Ck, latest Vp, U, Vh, Pz), got {sentAnims[0].Lines.Count}.");
        Assert(sentAnims[0].Lines[1] == "80|Vp|700|139|139|45|200|0|1", "Latest Vp before dismount is retained.");
        Assert(sentAnims[0].Lines[2] == "200|U|20|700" && sentAnims[0].Lines[3] == "201|Vh|20|700|0|release|140",
            "Detach and vehicle release barriers are retained in order.");
    }

    [Test("Wave7.MirrorCoordinatorPreservesOccupiedTaxiPathAcrossBatches")]
    private static void Wave7MirrorCoordinatorPreservesOccupiedTaxiPathAcrossBatches()
    {
        // native park-walk 20261204-134134, motion 135115 / 135116-c2.
        // The server crossed this 24 m interval in 806 ms. Both clients crossed it in one sample.
        // Actual taxi X positions from the bridge payload 3F3B82D9; fixed Y/Z and local fixture IDs.
        string[] road = {
            "1046.63403", "1045.63403", "1044.63403", "1043.63403", "1042.63403", "1038.63403",
            "1037.63403", "1036.63403", "1035.63403", "1033.63403", "1032.63416", "1031.63428",
            "1030.63452", "1029.63464", "1027.63501", "1025.63538", "1023.63531", "1022.63531",
            "1021.63531"
        };
        Channel<string> channel = Channel.CreateUnbounded<string>();
        void Queue(params string[] lines) =>
            channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(lines)));
        static string Transform(int sequence, int id, string x) =>
            $"{sequence}|Ob|{id}|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~{x}~42.9~1023.875~1";
        string[] boarding = {
            "1|T|20|700|2820733090|1|0", "2|Vh|20|700|2820733090|ride|100",
            "3|Vs|700|1000|1020|42.9|1023.875|-|7",
            "4|T|21|700|2820733095|1|0", "5|Vh|21|700|2820733095|ride|100"
        };
        Queue(boarding);
        List<string> motion = new(), delivered = new();
        HashSet<string> parkedMatrices = new(), parkedPoses = new();
        string[] dismount = {
            "500|Ve|700|130|1019.87573|42.9|1023.875|7",
            "501|U|20|700", "502|Vh|20|700|2820733090|release|130"
        };
        Task<bool> Dispatch(MirrorEngine? engine, string line, bool json, CancellationToken token, Func<ClientCommand, Task> send)
        {
            var posted = (ServerEvent.SimAnimation)PublicProtocolCodec.DecodeEvent(line);
            bool firstDispatch = delivered.Count == 0;
            delivered.AddRange(posted.Lines);
            if (firstDispatch)
            {
                Assert(posted.Lines.SequenceEqual(boarding), "The coordinator dispatches the initial boarding before the road backlog arrives.");
                // Attachment is in the already dispatched batch, as it was before the captured burst.
                for (int i = 0; i < road.Length; i++)
                {
                    int seq = 10 + i * 6, tick = 101 + i;
                    string stamp = $"{seq}|Ck|{1000 + i * 33}|{tick}";
                    string matrix = Transform(seq + 1, 700, road[i]);
                    string pose = $"{seq + 2}|Vp|700|{tick}|{road[i]}|42.9|1023.875|-1|0";
                    motion.AddRange(new[] { stamp, matrix, pose });
                    Queue(stamp, matrix, pose, Transform(seq + 3, 900, road[i]));
                    if (i == 7)
                    {
                        // A second occupant leaves; the original rider still needs the remaining road poses.
                        Queue($"{seq + 4}|U|21|700", $"{seq + 5}|Vh|21|700|2820733095|release|{tick}");
                    }
                }
                for (int i = 0; i < 6; i++)
                {
                    int seq = 300 + i * 3, tick = 121 + i;
                    string matrix = Transform(seq + 1, 700, "1019.87573");
                    string pose = $"{seq + 2}|Vp|700|{tick}|1019.87573|42.9|1023.875|-1|0";
                    parkedMatrices.Add(matrix);
                    parkedPoses.Add(pose);
                    Queue($"{seq}|Ck|{1800 + i * 33}|{tick}", matrix, pose);
                }
                Queue(dismount);
                // The unoccupied car can coalesce normally again.
                Queue(Transform(503, 700, "1018"), Transform(504, 700, "1017"));
                channel.Writer.Complete();
            }
            return Task.FromResult(false);
        }

        var coordinator = new MirrorCoordinator(new CoordinatorConfig(1, 128, TimeSpan.FromSeconds(60)));
        coordinator.RunAsync(channel.Reader, null, false, CancellationToken.None, _ => Task.CompletedTask, Dispatch)
            .GetAwaiter().GetResult();
        var observedPath = delivered.Where(motion.Contains).ToArray();
        Assert(observedPath.SequenceEqual(motion),
            $"Occupied taxi lost a source tick or road pose: retained {observedPath.Length} of {motion.Count} ordered lines.");
        Assert(delivered.Count(parkedMatrices.Contains) is >= 1 and <= 2 &&
            delivered.Count(parkedPoses.Contains) is >= 1 and <= 2,
            "A parked occupied vehicle needs the dwell endpoints, without a replay of every identical pose.");
        Assert(delivered.Count(l => l.Contains("|Ob|900|", StringComparison.Ordinal)) == 1,
            "An unrelated object's stale transforms still fold during the drive.");
        Assert(delivered.Take(boarding.Length).SequenceEqual(boarding) &&
            delivered.TakeLast(4).SequenceEqual(dismount.Append(Transform(504, 700, "1017"))),
            "Boarding precedes the drive, and the end and detach precede the one unoccupied transform.");
    }

    [Test("Wave7.MirrorCoordinatorKeepsHeldVehicleOriginAfterDismount")]
    private static void Wave7MirrorCoordinatorKeepsHeldVehicleOriginAfterDismount()
    {
        static string Envelope(IEnumerable<string> lines) =>
            PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(lines.ToArray()));
        var origins = new VehicleReplayOrigins();
        origins.Observe(Envelope(new[] { "1|Vh|20|700|2820733090|ride|90" }), remember: false);
        var road = Enumerable.Range(0, 40).SelectMany(i => new[] {
            $"{10 + 2 * i}|Ck|{1000 + i * 33}|{100 + i}",
            $"{11 + 2 * i}|Vp|700|{100 + i}|{1046 - i}|43|1024|-1|0"
        }).ToArray();
        // An ordered ring hold outlives its incoming envelopes. The receiver observes the release
        // before the combined prefix drains, then assigns the held prefix its original ride state.
        var beforeHold = origins.Observe(Envelope(road.Take(20)), remember: false);
        origins.Observe(Envelope(road.Skip(20).Take(20)), remember: false);
        string suffix = Envelope(road.Skip(40));
        origins.Observe(suffix);
        string release = Envelope(new[] { "100|U|20|700", "101|Vh|20|700|2820733090|release|141" });
        origins.Observe(release);
        string heldPrefix = Envelope(road.Take(40));
        origins.Remember(heldPrefix, beforeHold);

        var delivered = DrainVehiclePackets(origins, new[] { heldPrefix, suffix, release });
        Assert(delivered.SequenceEqual(road.Concat(new[] { "100|U|20|700", "101|Vh|20|700|2820733090|release|141" })),
            "A delayed prefix keeps its original occupied path and clock order through a later release.");
    }

    [Test("Wave7.VehicleReplayOwnershipRespectsTransferAndReleaseTicks")]
    private static void Wave7VehicleReplayOwnershipRespectsTransferAndReleaseTicks()
    {
        var state = new VehicleReplayOccupancy();
        state.Observe("1|Vh|20|700|2|ride|100");
        state.Observe("2|Vh|20|800|2|ride|110");
        state.Observe("3|Vh|20|700|2|ride|105");
        string[] motion = {
            "4|Vp|700|111|1|2|3|0|1", "5|Vp|800|111|4|2|3|0|1",
            "6|Vp|700|112|2|2|3|0|1", "7|Vp|800|112|5|2|3|0|1"
        };
        var kept = StreamLineCoalescer.CoalesceBacklog(motion, state);
        Assert(kept.SequenceEqual(motion.Skip(1)),
            "Replaying an older ride cannot transfer the passenger back to an empty vehicle.");
        state.Observe("8|Vh|20|800|2|release|110");
        state.Observe("9|Vh|20|800|2|ride|110");
        Assert(!state.HasRiders, "A same-tick ride cannot resurrect a released vehicle hold.");
        state.Observe("10|Vh|20|800|2|ride|113");
        Assert(state.HasRiders, "A genuinely newer ride can board the vehicle again.");
    }

    [Test("Wave7.VehicleReplayKeepsBothEndsOfAnOccupiedDwell")]
    private static void Wave7VehicleReplayKeepsBothEndsOfAnOccupiedDwell()
    {
        var state = new VehicleReplayOccupancy();
        state.Observe("1|Vh|20|700|2|ride|90");
        string[] dwell = Enumerable.Range(0, 8).SelectMany(i => new[] {
            $"{10 + 2 * i}|Ck|{1000 + i * 33}|{100 + i}",
            $"{11 + 2 * i}|Vp|700|{100 + i}|1019.87573|42.9|1023.875|-1|0"
        }).ToArray();
        var kept = StreamLineCoalescer.CoalesceBacklog(dwell, state);
        Assert(kept.SequenceEqual(dwell.Take(2).Concat(dwell.TakeLast(2))),
            "A standalone parked burst retains the first and last source-timed pose without its six identical middle poses.");
    }

    [Test("Wave7.OtherCarBoardingKeepsTheTaxiDwellAndReclaimPreservesQueueOrder")]
    private static void OtherCarBoardingKeepsTheTaxiDwellAndReclaimPreservesQueueOrder()
    {
        var occupied = new VehicleReplayOccupancy();
        occupied.Observe("1|Vh|20|700|2|ride|100");
        string[] motion = { "2|Vp|700|101|1|2|3|0|1", "3|Vp|700|102|1|2|3|0|1",
            "4|Vh|21|800|2|ride|102", "5|Vp|700|103|2|2|3|0|1", "6|Vp|700|104|3|2|3|0|1" };
        Assert(StreamLineCoalescer.CoalesceBacklog(motion, occupied).SequenceEqual(motion),
            "A different vehicle's boarding cannot erase the last clock at the old taxi position.");
        var origins = new VehicleReplayOrigins();
        var hold = new List<string> { motion[2], motion[3] };
        string recovered = origins.ReclaimedEnvelope(motion.Take(2).ToList(), hold, motion.Skip(4).ToArray());
        var payload = (ServerEvent.SimAnimation)PublicProtocolCodec.DecodeEvent(recovered);
        Assert(hold.Count == 0 && origins.RequiresExactReplay(recovered) && payload.Lines.SequenceEqual(motion),
            "An unread ring prefix must precede the pending hold and newest socket frame during recovery.");
    }

    [Test("Wave7.VehicleReplayRejectsTruncatedReparentButAcceptsBareUnparent")]
    private static void Wave7VehicleReplayRejectsTruncatedReparentButAcceptsBareUnparent()
    {
        var state = new VehicleReplayOccupancy();
        state.Observe("1|Vh|20|700|2|ride|90");
        foreach (string row in new[] { "2|T|20|800", "3|T|20|800|2|1", "4|Tx|20|800", "5|B|20|800" })
        {
            state.Observe(row);
            Assert(state.HasRiders, $"An incomplete reparent frame must not release the existing vehicle: {row}");
        }
        state.Observe("6|U|20");
        Assert(!state.HasRiders, "An unparent frame without the optional parent id releases the known rider.");
    }

    [Test("Wave7.MirrorCoordinatorReclaimedMotionSurvivesMergeWithoutRideHistory")]
    private static void Wave7MirrorCoordinatorReclaimedMotionSurvivesMergeWithoutRideHistory()
    {
        var origins = new VehicleReplayOrigins();
        // A stuck native ring returns original unread rows. The earlier boarding can already be
        // gone when this recovery builds a new envelope, so those rows require exact replay.
        string[] originals = Enumerable.Range(0, 48).SelectMany(i => new[] {
            $"{1 + 2 * i}|Ck|{1000 + i * 33}|{100 + i}",
            $"{2 + 2 * i}|Vp|700|{100 + i}|{1046 - i}|43|1024|-1|0"
        }).ToArray();
        const string before = "0|Pz|99|7|4|11|0|0|1", after = "99|Pz|98|8|4|12|0|0|1";
        string[] envelopes = new[] { new[] { before }, originals, new[] { after } }
            .Select(group => PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(group))).ToArray();
        origins.PreserveReclaimed(envelopes[1]);
        Assert(DrainVehiclePackets(origins, envelopes).SequenceEqual(originals.Prepend(before).Append(after)),
            "An exact-replay envelope merged between ordinary envelopes must preserve the original ordered motion.");
    }

    private static List<string> DrainVehiclePackets(VehicleReplayOrigins origins, IEnumerable<string> packets)
    {
        Channel<string> channel = Channel.CreateUnbounded<string>();
        foreach (string packet in packets) channel.Writer.TryWrite(packet);
        channel.Writer.Complete();
        List<string> received = new();
        Task<bool> Dispatch(MirrorEngine? engine, string line, bool json, CancellationToken token, Func<ClientCommand, Task> send)
        {
            received.AddRange(((ServerEvent.SimAnimation)PublicProtocolCodec.DecodeEvent(line)).Lines);
            return Task.FromResult(false);
        }
        var coordinator = new MirrorCoordinator(new CoordinatorConfig(1, 128, TimeSpan.FromSeconds(60)), origins);
        coordinator.RunAsync(channel.Reader, null, false, CancellationToken.None, _ => Task.CompletedTask, Dispatch)
            .GetAwaiter().GetResult();
        return received;
    }
}
