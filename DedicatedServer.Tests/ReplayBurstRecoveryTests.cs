using System.IO.MemoryMappedFiles;
using SimsOnline.DedicatedServer.HostBridge;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("ReplayBatchGroup.LifecycleBurstDrainsAndReturnsToRing")]
    private static void ReplayLifecycleBurstDrainsAndReturnsToRing()
    {
        SkipUnlessWindows();
        const int ringSize = 4096;
        string name = @"Local\SimsOnline.SimLink.test-burst-" + Guid.NewGuid().ToString("N");
        using var inFile = MemoryMappedFile.CreateNew(name + ".in", SimLinkShadowReader.HeaderSize + ringSize);
        using var outFile = MemoryMappedFile.CreateNew(name + ".out", SimLinkShadowReader.HeaderSize + ringSize);
        using var inView = inFile.CreateViewAccessor();
        using var outView = outFile.CreateViewAccessor();
        WriteTestHeader(inView, ringSize);
        WriteTestHeader(outView, ringSize);
        using var inbound = SimLinkShadowReader.TryOpenByName(name + ".in", out string reason) ?? throw new InvalidOperationException(reason);
        using var outbound = SimLinkShadowReader.TryOpenByName(name + ".out", out reason) ?? throw new InvalidOperationException(reason);
        using var consumer = SimLinkShadowReader.TryOpenByName(name + ".in", out reason) ?? throw new InvalidOperationException(reason);
        using var ring = SimLinkClientShadowSession.ForTest(outbound, inbound, _ => { });

        var legacy = RunReplayLifecycleBurst(8, ring, consumer).GetAwaiter().GetResult();
        var extended = RunReplayLifecycleBurst(32, ring, consumer).GetAwaiter().GetResult();
        Assert(extended.Grouped + extended.Ordinary < legacy.Grouped + legacy.Ordinary,
            $"Expected fewer acknowledged replay calls, got {legacy} at eight and {extended} at 32.");
    }

    private static async Task<(int Grouped, int Ordinary)> RunReplayLifecycleBurst(int limit,
        SimLinkClientShadowSession ring, SimLinkShadowReader consumer)
    {
        // 2026-12-04 C1 01:52:53.426Z through 01:54:01.199Z, consecutive 'received:' animation envelopes.
        // Use the observed run lengths and lifecycle positions, with synthetic stream lines and other barriers.
        int[] runs = [51, 6, 15, 28, 2, 31, 2, 3, 22, 4, 15, 10, 1, 5, 28, 26, 4, 9, 14, 30,
            10, 29, 38, 3, 20, 4, 24, 18, 30, 30, 4, 8, 40, 9, 60, 1, 15, 20, 3, 26,
            3, 20, 6, 4, 14, 26, 13, 13, 6, 22, 13, 44, 28, 26, 24, 61, 20, 11, 20, 5];
        List<string> expected = new(), delivered = new(), arrivals = new(), completions = new();
        HashSet<string> registered = new(ReferenceEqualityComparer.Instance);
        ReceiveQueue queue = new();
        int registeredCount = 0, completedCount = 0;
        using ClientLifecycleDispatch lifecycle = new(new object(), Track);
        string Track(string line)
        {
            Assert(registered.Add(line), "An envelope must register once.");
            registeredCount++;
            return line;
        }
        string Observe(string raw, bool pending)
        {
            if (PublicProtocolCodec.DecodeEvent(raw) is not ServerEvent.SimAnimation animation) return raw;
            if (pending || registered.Count > 0 || !ring.TryRoute(animation.Lines)) return Track(raw);
            return PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation([]));
        }
        void Receive(ServerEvent item)
        {
            string raw = PublicProtocolCodec.EncodeEvent(item);
            bool queued = lifecycle.Enqueue(raw, _ => null, Observe, line =>
            {
                arrivals.Add(line);
                return queue.TryWrite(line);
            }, line => registered.Remove(line));
            Assert(queued, "The receive queue must admit the burst and the fresh envelope.");
            if (item is not ServerEvent.SimAnimation) expected.Add(raw);
        }

        static ServerEvent Spawn(ulong id) => new ServerEvent.SimSpawned(id, id + 100, new Vector3Dto(1, 2, 3));
        int sequence = 1, expectedGroups = 0, expectedOrdinary = 0;
        for (int run = 0; run < runs.Length; run++)
        {
            switch (run)
            {
                case 0: Receive(Spawn(7)); Receive(Spawn(8)); Receive(Spawn(9)); break;
                case 2: Receive(new ServerEvent.SimDespawned(7, 107)); break;
                case 4: Receive(new ServerEvent.SimDespawned(8, 108)); break;
                case 8: Receive(Spawn(10)); break;
                case 18: Receive(new ServerEvent.SimDespawned(9, 109)); break;
                case 32: Receive(Spawn(11)); Receive(Spawn(12)); break;
                default: Receive(new ServerEvent.HouseholdFundsChanged(42, run)); break;
            }
            List<string> runLines = new();
            for (int envelope = 0; envelope < runs[run]; envelope++)
            {
                List<string> lines = new();
                for (int i = 0; i < 8; i++)
                {
                    // The attachment fences the two poses of the same object. All five lines must survive.
                    lines.Add($"{sequence++}|Pz|42|1|0|2|0|0|1");
                    lines.Add($"{sequence++}|T|42|99|7|1|0");
                    lines.Add($"{sequence++}|Pz|42|3|0|4|0|0|1");
                    lines.Add($"{sequence++}|U|42");
                    lines.Add($"{sequence++}|P|42|104|fixture-param");
                }
                Receive(new ServerEvent.SimAnimation(lines));
                runLines.AddRange(lines);
            }
            var frames = PresentationStream.ReplayBatches(runLines);
            expected.AddRange(frames.Select(frame => string.Join('\n', frame)));
            expectedGroups += frames.Count / limit + (frames.Count % limit >= 2 ? 1 : 0);
            if (frames.Count % limit == 1) expectedOrdinary++;
        }
        Assert(lifecycle.Pending == 9 && registered.Count == 1077, "All nine control leases and 1,077 animation receipts start queued.");

        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int grouped = 0, ordinary = 0;
        FakeMirrorHost host = null!;
        host = new() { ExtendedReplayGroupLimit = limit, ReplayGroup = async (frames, token) =>
        {
            RecordOrdinary();
            if (++grouped == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
            }
            var decoded = ReplayBatchGroup.Decode(ReplayBatchGroup.Encode(frames, limit), limit);
            delivered.AddRange(decoded.Select(frame => string.Join('\n', frame)));
            return "errors=0";
        } };
        void RecordOrdinary()
        {
            while (ordinary < host.SacsReplayCalls.Count)
                delivered.Add(string.Join('\n', host.SacsReplayCalls[ordinary++]));
        }
        MirrorEngine engine = new(host);
        Task<bool> Dispatch(MirrorEngine? target, string line, bool json, CancellationToken token, Func<ClientCommand, Task> send) =>
            lifecycle.DispatchAsync(line, async () =>
            {
                ServerEvent item = PublicProtocolCodec.DecodeEvent(line);
                var result = await target!.DispatchAsync(item, token);
                Assert(result.Failed == 0, $"Native dispatch failed for {item.GetType().Name}.");
                RecordOrdinary();
                if (item is not ServerEvent.SimAnimation) delivered.Add(line);
                return false;
            });
        Task<bool> AfterLine(string raw, int _)
        {
            if (registered.Remove(raw)) completedCount++;
            completions.Add(raw);
            return Task.FromResult(false);
        }

        // Drain all 60 runs in one greedy cycle to isolate replay framing from where the cycle happens to end.
        MirrorCoordinator coordinator = new(new CoordinatorConfig(1, 64, TimeSpan.FromSeconds(30), BacklogMaxFoldPerCycle: 2048));
        string fresh = $"{sequence}|R|7|2|0";
        coordinator.Post(queue.TryWrite, _ =>
        {
            try { Receive(new ServerEvent.SimAnimation([fresh])); }
            finally { queue.TryComplete(); }
            return Task.CompletedTask;
        });
        Task drain = coordinator.RunAsync(queue.Reader, engine, false, CancellationToken.None, _ => Task.CompletedTask, Dispatch, AfterLine);
        try
        {
            await Task.WhenAny(started.Task, drain).WaitAsync(CoordinatorTestWait);
            if (drain.IsCompleted) await drain;
            Assert(started.Task.IsCompleted && lifecycle.Pending == 6 && registered.Count == 1077
                && completions.Count == 3 && host.SpawnCalls.Count == 3 && host.DespawnCalls.Count == 0 && host.CashCalls.Count == 0,
                "Only the three leading spawns may finish while the first native grouped acknowledgement is held.");
        }
        finally { release.TrySetResult(); }
        await drain.WaitAsync(CoordinatorTestWait);

        Assert(delivered.SequenceEqual(expected), "Every replay frame and intervening barrier must arrive in native dispatch order.");
        Assert(grouped == expectedGroups && ordinary == expectedOrdinary,
            $"Expected {expectedGroups} grouped and {expectedOrdinary} ordinary calls at {limit}, got {grouped} and {ordinary}.");
        Assert(host.SpawnCalls.Count == 6 && host.DespawnCalls.Count == 3 && lifecycle.Pending == 0,
            "All nine lifecycle commands must apply and release their leases.");
        Assert(registeredCount == 1077 && completedCount == 1077 && registered.Count == 0
            && completions.SequenceEqual(arrivals, ReferenceEqualityComparer.Instance),
            "Every original receipt must complete once, in order, including all envelopes merged by the coordinator.");
        List<SimLinkShadowReader.Record> records = new();
        consumer.Drain(records);
        Assert(records.Where(r => r.Lane == SimLinkShadowReader.LaneReplayLine).Select(r => r.Payload).SequenceEqual(new[] { fresh }),
            "Only the next fresh frame must reach the client ring, with zero additional replay calls.");
        return (grouped, ordinary);
    }
}
