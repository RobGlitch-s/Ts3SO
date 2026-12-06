using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.HostBridge;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private sealed partial class FakeMirrorHost
    {
        public bool SupportsAutonomyBatch { get; init; }
        public bool RefuseAlias { get; set; }
        public List<ulong[]> AutonomyBatchCalls { get; } = new();
        public List<ulong> SnapshotGuardReleases { get; } = new();
        public List<ulong[]> GuardedPositionCalls { get; } = new();
        public string NativeSpawnResult { get; set; } = "result=spawned";
        public string NativeDespawnResult { get; set; } = "result=despawned";
        public Func<IReadOnlyList<ulong>, CancellationToken, Task<IReadOnlyList<AutonomySuppressionOutcome>>>? AutonomyBatchHandler { get; set; }

        public Task<IReadOnlyList<AutonomySuppressionOutcome>> SuppressAutonomyBatchAsync(IReadOnlyList<ulong> ids, CancellationToken token)
        {
            AutonomyBatchCalls.Add(ids.ToArray());
            return AutonomyBatchHandler?.Invoke(ids, token)
                ?? Task.FromResult(AppliedOutcomes(ids));
        }

        public Task ReleaseSnapshotGuardAsync(ulong simObjectId, CancellationToken token)
        {
            SnapshotGuardReleases.Add(simObjectId);
            return Task.CompletedTask;
        }

        public Task ApplyGuardedPositionsAsync(IReadOnlyList<(ulong SimObjectId, Vector3Dto Position)> positions, CancellationToken token)
        {
            GuardedPositionCalls.Add(positions.Select(row => row.SimObjectId).ToArray());
            return Task.CompletedTask;
        }
    }

    private static IReadOnlyList<AutonomySuppressionOutcome> AppliedOutcomes(IReadOnlyList<ulong> ids) =>
        ids.Select(_ => AutonomySuppressionOutcome.Applied).ToArray();

    private static SimulationSnapshot FirstSightSnapshot(IEnumerable<ulong> ids, long tick = 1) =>
        new(tick, "Fixture World", "Fixture Save", GameSpeed.Normal,
            ids.Select(id => new SimSnapshot(id, "Sim " + id, 0, new Vector3Dto(2, 3, 4), null, null)
                { SimDescriptionId = id + 1000 }).ToArray(), Array.Empty<ObjectSnapshot>());

    [Test("SnapshotAutonomyBatch.TwentyOneMirrorsUseTwoCallsAndKeepOwnership")]
    private static void TwentyOneMirrorsUseTwoCallsAndKeepOwnership()
    {
        // Native park-walk 20261204-143142: 21 first-sight actors produced 21 serial APPLY_AUTONOMY commands.
        const ulong own = 777;
        ulong[] ids = Enumerable.Range(30, 21).Select(i => (ulong)i).ToArray();
        var snapshot = FirstSightSnapshot(ids.Prepend(own));
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var engine = new MirrorEngine(host);
        var filtered = MirrorEventFilter.FilterSnapshotSims(new ServerEvent.FullSnapshot(snapshot), new HashSet<ulong> { own });
        var result = engine.DispatchAsync(filtered, CancellationToken.None).GetAwaiter().GetResult();
        Assert(result.Failed == 0, "Every first-sight suppression should succeed.");
        Assert(host.AutonomyBatchCalls.Select(batch => batch.Length).SequenceEqual(new[] { 16, 5 }),
            $"Expected bounded batches of 16 and 5; got {host.AutonomyBatchCalls.Count} batch calls and {host.AutonomyCalls.Count} single-actor calls.");
        Assert(host.AutonomyBatchCalls.SelectMany(batch => batch).SequenceEqual(ids) && host.AutonomyCalls.Count == 0,
            "Only the 21 mirrored actors should be suppressed, in snapshot order.");

        var legacyHost = new FakeMirrorHost();
        var legacyPositionsAtWrite = new List<int>();
        legacyHost.ThrowOnCall = _ =>
        {
            legacyPositionsAtWrite.Add(legacyHost.PositionsBatchCalls.Count);
            return null;
        };
        var legacy = new MirrorEngine(legacyHost).DispatchAsync(filtered, CancellationToken.None).GetAwaiter().GetResult();
        Assert(legacyHost.AutonomyBatchCalls.Count == 0 && legacyHost.AutonomyCalls.SequenceEqual(ids.Select(id => (id, true))),
            "A peer without the capability keeps one native suppression per first-sight actor.");
        Assert(legacyPositionsAtWrite.TakeLast(ids.Length).All(count => count == 1),
            "Legacy single-actor writes keep their original ordering after the position baseline.");
        Assert((result.Translated, result.Succeeded, result.Failed) == (legacy.Translated, legacy.Succeeded, legacy.Failed),
            "Aggregating native writes must preserve the per-actor dispatch counters.");

        engine.DispatchAsync(filtered, CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.AutonomyBatchCalls.Count == 2, "A repeated sight must not suppress an actor twice.");
        engine.UnsuppressMirroredSimAsync(ids[3], CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.SnapshotGuardReleases.SequenceEqual(new[] { ids[3] }) && host.AutonomyCalls.Count == 0,
            "A negotiated ownership transfer conditionally releases only the actor's native guard.");

        var rejoinHost = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var rejoinEngine = new MirrorEngine(rejoinHost);
        var rejoin = MirrorEventFilter.FilterSnapshotSims(new ServerEvent.FullSnapshot(snapshot with { WorldName = "Rejoined World" }),
            new HashSet<ulong> { ids[3] });
        rejoinEngine.DispatchAsync(rejoin, CancellationToken.None).GetAwaiter().GetResult();
        Assert(rejoinHost.AutonomyBatchCalls.SelectMany(rows => rows).SequenceEqual(snapshot.Sims.Select(sim => sim.ObjectId).Except(new[] { ids[3] })),
            "A fresh world's join must establish guards from its current ownership filter, even when object IDs are reused.");
    }

    [Test("SnapshotAutonomyBatch.CoordinatorAwaitsGuardsBeforePositionsAndTaggedUpdates")]
    private static void SnapshotGuardsPrecedePositionsAndTaggedUpdates() => SnapshotCoordinatorOrderAsync().GetAwaiter().GetResult();

    private static async Task SnapshotCoordinatorOrderAsync()
    {
        ulong[] ids = Enumerable.Range(30, 21).Select(i => (ulong)i).ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var prereqs = new List<(int Aliases, int Speed, int Positions)>();
        host.AutonomyBatchHandler = async (batch, _) =>
        {
            prereqs.Add((host.SimAliasCalls.Count, host.GameSpeedCalls.Count, host.PositionsBatchCalls.Count));
            if (batch[0] == ids[16])
            {
                entered.SetResult();
                await release.Task;
            }
            return AppliedOutcomes(batch);
        };
        var engine = new MirrorEngine(host);
        var coordinator = new MirrorCoordinator(new CoordinatorConfig(1, 8, TimeSpan.FromSeconds(60)));
        var queue = new ReceiveQueue();
        void Enqueue(ServerEvent evt) => Assert(queue.TryWrite(PublicProtocolCodec.EncodeEvent(evt)), "Scenario receive queue closed.");
        Enqueue(new ServerEvent.FullSnapshot(FirstSightSnapshot(ids)));
        Enqueue(new ServerEvent.SimStateChanged(ids[0], new[] { 1f }, Array.Empty<SimBuffDto>()));
        Enqueue(new ServerEvent.SimStateChanged(ids[^1], new[] { 2f }, Array.Empty<SimBuffDto>()));
        Enqueue(new ServerEvent.WorldTimeChanged(new WorldTime(1, 8, 45)));
        Enqueue(new ServerEvent.SimDespawned(ids[0], ids[0] + 1000));
        Enqueue(new ServerEvent.SimSpawned(ids[0], ids[0] + 1000, new Vector3Dto(4, 5, 6)));
        queue.TryComplete();
        var order = new List<string>();
        Task run = coordinator.RunAsync(queue.Reader, engine, false, CancellationToken.None, _ => Task.CompletedTask,
            async (target, line, _, token, _) =>
            {
                ServerEvent evt = PublicProtocolCodec.DecodeEvent(line);
                var result = await target!.DispatchAsync(evt, token);
                Assert(result.Failed == 0, string.Join(", ", result.Errors.Select(e => e.Message)));
                order.Add(evt.GetType().Name);
                return false;
            });
        try
        {
            await entered.Task.WaitAsync(CoordinatorTestWait);
            Assert(prereqs.SequenceEqual(new[] { (1, 1, 0), (1, 1, 0) }) && host.GameSpeedCalls.SequenceEqual(new[] { GameSpeed.Normal }),
                "Aliases and authoritative speed are prerequisites for the first snapshot's guards.");
            Assert(host.PositionsBatchCalls.Count == 0 && host.SimStateCalls.Count == 0
                && host.WorldTimeCalls.Count == 0 && host.DespawnCalls.Count == 0 && host.SpawnCalls.Count == 0 && order.Count == 0,
                "Until the final guard reply arrives, positions, tagged state and lifecycle must all wait.");
        }
        finally { release.TrySetResult(); }
        await run.WaitAsync(CoordinatorTestWait);
        Assert(host.PositionsBatchCalls.SelectMany(rows => rows).Select(row => row.SimObjectId).SequenceEqual(ids),
            "The first position baseline must contain every mirrored actor after the guard barrier.");
        Assert(host.SimStateCalls.Select(s => s.SimObjectId).SequenceEqual(new[] { ids[0], ids[^1] })
            && host.WorldTimeCalls.SequenceEqual(new[] { new WorldTime(1, 8, 45) }) && host.DespawnCalls.Count == 1 && host.SpawnCalls.Count == 1
            && order.SequenceEqual(new[] { "FullSnapshot", "SimStateChanged", "SimStateChanged", "WorldTimeChanged", "SimDespawned", "SimSpawned" }),
            "The actor in each frame and its later lifecycle must retain receive order: " + string.Join(", ", order));
    }

    [Test("SnapshotAutonomyBatch.MissingWaitsForSpawnFailedRetriesNextSight")]
    private static void MissingWaitsForSpawnFailedRetriesNextSight()
    {
        ulong[] ids = { 31, 32, 33 };
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        host.AutonomyBatchHandler = (_, _) => Task.FromResult<IReadOnlyList<AutonomySuppressionOutcome>>(
            new[] { AutonomySuppressionOutcome.Applied, AutonomySuppressionOutcome.Missing, AutonomySuppressionOutcome.Failed });
        var engine = new MirrorEngine(host) { RequestSimDescription = _ => Task.CompletedTask };
        DispatchResult Dispatch(ServerEvent evt) => engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
        DispatchResult Sight() => Dispatch(new ServerEvent.SnapshotDelta(FirstSightSnapshot(ids)));
        var result = Sight();
        Assert(result.Failed == 2 && result.Succeeded + 2 == result.Translated && result.Errors.Count == 2
            && result.Errors[0].Message.Contains("32") && result.Errors[1].Message.Contains("33"),
            "Missing and failed receipts must be attributed to individual requested actors in order.");
        Assert(host.PositionsBatchCalls.SelectMany(rows => rows).Select(row => row.SimObjectId).SequenceEqual(new ulong[] { 31 })
            && host.GuardedPositionCalls.SelectMany(rows => rows).SequenceEqual(new ulong[] { 32 }),
            "Only confirmed actors get ordinary baselines; a missing actor takes the native guarded path and a failed actor waits.");
        host.AutonomyBatchHandler = null;
        host.MissingDescriptions.Add(1032);
        var spawn = new ServerEvent.SimSpawned(32, 1032, new Vector3Dto(2, 3, 4));
        Dispatch(spawn);
        Sight();
        Assert(host.AutonomyBatchCalls.Count == 2 && host.AutonomyBatchCalls[1].SequenceEqual(new ulong[] { 33 }),
            "An explicit failed apply is retried, while a missing actor still awaits native creation.");
        Dispatch(new ServerEvent.SimDescriptionData(1032, new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }));
        Sight();
        host.NativeSpawnResult = "result=existed";
        Dispatch(spawn);
        Sight();
        Assert(host.AutonomyBatchCalls.Count == 3 && host.AutonomyBatchCalls[2].SequenceEqual(new ulong[] { 32 })
            && host.AutonomyCalls.Count == 0, "Confirmed native spawn rearms only the missing actor, exactly once.");
    }

    [Test("SnapshotAutonomyBatch.OwnershipTransfersCancelConfirmedPendingAndUnknownGuards")]
    private static void OwnershipTransfersCancelConfirmedPendingAndUnknownGuards()
    {
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var engine = new MirrorEngine(host);
        host.AutonomyBatchHandler = (_, _) => Task.FromResult<IReadOnlyList<AutonomySuppressionOutcome>>(
            new[] { AutonomySuppressionOutcome.Applied, AutonomySuppressionOutcome.Missing, AutonomySuppressionOutcome.Failed });
        void Sight(params ulong[] ids) => engine.DispatchAsync(new ServerEvent.SnapshotDelta(FirstSightSnapshot(ids)), CancellationToken.None)
            .GetAwaiter().GetResult();
        Sight(71, 72, 73);
        host.AutonomyBatchHandler = (_, _) => throw new AutonomyBatchUnacknowledgedException("native reply lost", new IOException());
        Sight(74);
        foreach (ulong id in new ulong[] { 71, 72, 73, 74 })
            engine.UnsuppressMirroredSimAsync(id, CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.SnapshotGuardReleases.SequenceEqual(new ulong[] { 71, 72, 74 }) && host.AutonomyCalls.Count == 0,
            "Native conditional releases cancel confirmed, pending or uncertain guards. A definite failed write needs no cleanup.");
    }

    [Test("SnapshotAutonomyBatch.MalformedOrLostReplyRetriesUnknownActors")]
    private static void MalformedOrLostReplyRetriesUnknownActors()
    {
        foreach (bool malformed in new[] { false, true })
        {
            ulong[] ids = Enumerable.Range(1, 21).Select(i => (ulong)i).ToArray();
            var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
            var engine = new MirrorEngine(host);
            host.AutonomyBatchHandler = (batch, _) =>
            {
                if (batch[0] != ids[0]) return Task.FromResult(AppliedOutcomes(batch));
                if (malformed) return Task.FromResult<IReadOnlyList<AutonomySuppressionOutcome>>(Array.Empty<AutonomySuppressionOutcome>());
                throw new AutonomyBatchUnacknowledgedException("native reply lost", new IOException());
            };
            var evt = new ServerEvent.SnapshotDelta(FirstSightSnapshot(ids));
            var result = engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
            Assert(result.Failed == 16 && result.Errors.Count == 16 && host.AutonomyBatchCalls.Count == 2,
                "The unknown first frame reports each failure, and the independent last frame still runs.");
            Assert(host.PositionsBatchCalls.SelectMany(rows => rows).Select(row => row.SimObjectId).SequenceEqual(ids.Skip(16))
                && host.GuardedPositionCalls.Count == 0,
                "An unknown first frame cannot write positions until it receives a usable suppression result.");
            host.AutonomyBatchHandler = null;
            engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
            Assert(host.AutonomyBatchCalls.Count == 3 && host.AutonomyBatchCalls[2].SequenceEqual(ids.Take(16)),
                "Unknown outcomes retry absolute suppression; actors with confirmed receipts keep their dedupe state.");
        }
    }

    [Test("SnapshotAutonomyBatch.CancelledChunkNeverReservesUnsentActors")]
    private static void CancelledChunkNeverReservesUnsentActors()
    {
        TestCancellation(afterPublication: false);
        TestCancellation(afterPublication: true);
    }

    private static void TestCancellation(bool afterPublication)
    {
        using var cts = new CancellationTokenSource();
        ulong[] ids = Enumerable.Range(101, 21).Select(i => (ulong)i).ToArray();
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var engine = new MirrorEngine(host);
        host.AutonomyBatchHandler = (_, token) =>
        {
            cts.Cancel();
            if (afterPublication)
                throw new AutonomyBatchUnacknowledgedException("cancelled after publication", new OperationCanceledException(token));
            return Task.FromCanceled<IReadOnlyList<AutonomySuppressionOutcome>>(token);
        };
        var evt = new ServerEvent.SnapshotDelta(FirstSightSnapshot(ids));
        bool cancelled = false;
        try { engine.DispatchAsync(evt, cts.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { cancelled = true; }
        Assert(cancelled && host.AutonomyBatchCalls.Count == 1 && host.AutonomyBatchCalls[0].SequenceEqual(ids.Take(16)),
            "Cancellation interrupts the outstanding first frame and leaves later frames unsent.");
        foreach (ulong id in ids)
            engine.UnsuppressMirroredSimAsync(id, CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.SnapshotGuardReleases.SequenceEqual(ids.Take(afterPublication ? 16 : 0)) && host.AutonomyCalls.Count == 0,
            "Only actors in an interrupted, already-published frame can have an unresolved native write.");
        host.AutonomyBatchHandler = null;
        engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.AutonomyBatchCalls.Skip(1).SelectMany(rows => rows).SequenceEqual(ids),
            "Next sight must reapply confirmed releases and reach the never-sent actors.");
    }

    [Test("SnapshotAutonomyBatch.ResponseParserRejectsTruncationAndUnknownStatuses")]
    private static void ResponseParserRejectsTruncationAndUnknownStatuses()
    {
        Guid correlation = Guid.NewGuid();
        string request = BridgeLineCodec.EncodeCommand(new BridgeCommand.SuppressAutonomyBatch(correlation, new ulong[] { 11, 12, 13 }));
        Assert(request == $"SUPPRESS_AUTONOMY_BATCH|{correlation:N}|11,12,13", "Only ordered IDs are transmitted for private snapshot guards.");
        var reply = DecodeRequired($"AUTONOMY_PROBE|{correlation:N}|ok|{BridgeLineCodec.Text("AMF")}");
        Assert(reply.IsAccepted && HeadlessSims3Host.ParseAutonomyBatchReport(reply.ProbeReport, 3).SequenceEqual(new[]
            { AutonomySuppressionOutcome.Applied, AutonomySuppressionOutcome.Missing, AutonomySuppressionOutcome.Failed }),
            "The native result positions map to the corresponding request actors.");
        foreach (string? report in new[] { null, "AM", "AMFA", "AFX" })
        {
            bool rejected = false;
            try { HeadlessSims3Host.ParseAutonomyBatchReport(report, 3); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "Malformed native results must not confirm any actor.");
        }
    }

    [Test("SnapshotAutonomyBatch.RejectedFrameRetriesWithoutBalancingWrite")]
    private static void RejectedFrameRetriesWithoutBalancingWrite()
    {
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        host.AutonomyBatchHandler = (_, _) => throw new AutonomyBatchRejectedException("client role required");
        var engine = new MirrorEngine(host);
        var evt = new ServerEvent.FullSnapshot(FirstSightSnapshot(new ulong[] { 51, 52 }));
        var result = engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
        Assert(result.Failed == 2, "Native frame rejection is a definitive failure for each actor.");
        engine.UnsuppressMirroredSimAsync(51, CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.AutonomyCalls.Count == 0 && host.SnapshotGuardReleases.Count == 0,
            "Rejecting a frame before application creates no native release obligation.");
        host.AutonomyBatchHandler = null;
        engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
        Assert(host.AutonomyBatchCalls.Count == 2 && host.AutonomyBatchCalls[1].SequenceEqual(new ulong[] { 51, 52 }),
            "A rejected frame retries when actors are mirrored again.");
    }

    [Test("SnapshotAutonomyBatch.ReusedObjectIdGetsFreshGuardBeforeNewBaseline")]
    private static void ReusedObjectIdGetsFreshGuardBeforeNewBaseline()
    {
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var engine = new MirrorEngine(host);
        var original = FirstSightSnapshot(new ulong[] { 61 });
        var replacement = original with { Tick = 2, Sims = new[] { original.Sims[0] with { SimDescriptionId = 2061 } } };
        void Dispatch(ServerEvent evt)
        {
            var result = engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
            Assert(result.Failed == 0, string.Join(", ", result.Errors.Select(e => e.Message)));
        }
        Dispatch(new ServerEvent.FullSnapshot(original));
        Dispatch(new ServerEvent.SimDespawned(61, 1061));
        Dispatch(new ServerEvent.SimSpawned(61, 2061, new Vector3Dto(2, 3, 4)));
        var positionsBeforeNewGuard = new List<int>();
        host.AutonomyBatchHandler = (batch, _) =>
        {
            positionsBeforeNewGuard.Add(host.PositionsBatchCalls.Count);
            return Task.FromResult(AppliedOutcomes(batch));
        };
        Dispatch(new ServerEvent.SnapshotDelta(replacement));
        Assert(host.AutonomyBatchCalls.Count == 2 && host.AutonomyBatchCalls[1].SequenceEqual(new ulong[] { 61 })
            && positionsBeforeNewGuard.SequenceEqual(new[] { 1 }) && host.PositionsBatchCalls.Count == 2,
            "The replacement incarnation needs its own guard before its first baseline.");
        host.NativeDespawnResult = "result=superseded";
        Dispatch(new ServerEvent.SimDespawned(61, 1061));
        Dispatch(new ServerEvent.SnapshotDelta(replacement));
        Assert(host.AutonomyBatchCalls.Count == 2 && host.PositionsBatchCalls.Count == 3,
            "A delayed despawn refused by the native binding must preserve the replacement's guard.");
    }

    [Test("SnapshotAutonomyBatch.RebindFailedAliasAndNewWorldCannotReuseOldGuard")]
    private static void BatchRejectsStaleAliasAndWorld()
    {
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var engine = new MirrorEngine(host);
        var original = FirstSightSnapshot(new ulong[] { 41 });
        var changed = original with { Tick = 2, Sims = new[] { original.Sims[0] with { SimDescriptionId = 999 } } };
        void Snapshot(SimulationSnapshot s, bool full) =>
            engine.DispatchAsync(full ? new ServerEvent.FullSnapshot(s) : new ServerEvent.SnapshotDelta(s),
                CancellationToken.None).GetAwaiter().GetResult();
        Snapshot(original, true);
        host.RefuseAlias = true;
        Snapshot(changed, false);
        Assert(host.AutonomyBatchCalls.Count == 1 && host.PositionsBatchCalls.Count == 1,
            "A failed alias must withhold this actor's guard and baseline.");
        host.RefuseAlias = false;
        Snapshot(changed, false);
        Assert(host.AutonomyBatchCalls.Count == 2 && host.PositionsBatchCalls.Count == 2,
            "Retry the failed alias and establish new identity before applying its baseline.");
        Snapshot(changed with { WorldName = "Rejoined world" }, true);
        Assert(host.AutonomyBatchCalls.Count == 3, "A new world cannot use a previous world's guard.");
    }

    [Test("SnapshotAutonomyBatch.AuthoritativeEnableSurvivesSnapshotAndOwnershipTransfer")]
    private static void AuthoritativeEnableSurvivesSnapshotAndOwnershipTransfer()
    {
        foreach (bool firstSightBeforeEnable in new[] { false, true })
        {
            var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
            var engine = new MirrorEngine(host);
            var snapshot = new ServerEvent.SnapshotDelta(FirstSightSnapshot(new ulong[] { 81 }));
            void Dispatch(ServerEvent evt) => engine.DispatchAsync(evt, CancellationToken.None).GetAwaiter().GetResult();
            if (firstSightBeforeEnable) Dispatch(snapshot);
            Dispatch(new ServerEvent.SimAutonomyChanged(81, false));
            Dispatch(snapshot);
            engine.UnsuppressMirroredSimAsync(81, CancellationToken.None).GetAwaiter().GetResult();
            Assert(host.AutonomyBatchCalls.Count == (firstSightBeforeEnable ? 1 : 0)
                && host.AutonomyCalls.SequenceEqual(new[] { (81UL, false) }) && host.SnapshotGuardReleases.Count == 0
                && host.PositionsBatchCalls.Count == (firstSightBeforeEnable ? 2 : 1),
                "The server's explicit enable is authoritative whether it arrives before or after a physical guard. Ownership cleanup cannot release it twice.");
        }
    }
}
