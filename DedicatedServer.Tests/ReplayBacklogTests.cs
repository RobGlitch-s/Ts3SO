using SimsOnline.DedicatedServer.HostBridge;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("ReplayBatchGroup.OrderedHistoryCompletesBeforeNextLifecycle")]
    private static void ReplayBatchGroupOrderedHistoryCompletesBeforeNextLifecycle() =>
        ReplayHistoryThroughCoordinator().GetAwaiter().GetResult();

    private static async Task ReplayHistoryThroughCoordinator()
    {
        // Use real history and state-change line types. These must all be retained by a backlog drain.
        string[] history = Enumerable.Range(0, 1400).Select(i => $"0|P|{i}|104|fixture-param").ToArray();
        string[] update = { "1410|R|7|2|0", "1411|X|7" };
        string[][] legacy = PresentationStream.ReplayBatches(history.Concat(update).ToArray())
            .Select(frame => frame.ToArray()).ToArray();
        Assert(legacy.Length > ReplayBatchGroup.MaxBatches, "History must span multiple bounded groups.");

        var groupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new List<string[]>();
        int groupedCalls = 0;
        FakeMirrorHost host = new() { ReplayGroup = async (frames, token) =>
        {
            groupedCalls++;
            groupStarted.TrySetResult();
            await allowApply.Task.WaitAsync(token);
            delivered.AddRange(ReplayBatchGroup.Decode(ReplayBatchGroup.Encode(frames)));
            return "errors=0";
        } };
        MirrorEngine engine = new(host);
        ReceiveQueue queue = new();
        queue.TryWrite(LifecycleSpawn());
        queue.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(history)));
        queue.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(update)));
        queue.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimDespawned(7, 70)));
        queue.TryComplete();
        MirrorCoordinator coordinator = new(new CoordinatorConfig(1, 8, TimeSpan.FromSeconds(30)));
        async Task<bool> Dispatch(MirrorEngine? target, string line, bool json, CancellationToken token, Func<ClientCommand, Task> send)
        {
            var result = await target!.DispatchAsync(PublicProtocolCodec.DecodeEvent(line), token);
            Assert(result.Failed == 0, "History/lifecycle dispatch must succeed.");
            return false;
        }

        Task run = coordinator.RunAsync(queue.Reader, engine, false, CancellationToken.None, _ => Task.CompletedTask, Dispatch);
        await groupStarted.Task.WaitAsync(CoordinatorTestWait);
        Assert(host.SpawnCalls.Count == 1 && host.DespawnCalls.Count == 0, "A lifecycle control overtook its pending replay.");
        allowApply.SetResult();
        await run.WaitAsync(CoordinatorTestWait);
        delivered.AddRange(host.SacsReplayCalls.Select(frame => frame.ToArray())); // A trailing single frame stays on SACS_REPLAY.
        Assert(host.DespawnCalls.Count == 1, "The later lifecycle control must run once the replay is acknowledged.");
        Assert(delivered.Count == legacy.Length && delivered.Zip(legacy).All(pair => pair.First.SequenceEqual(pair.Second)),
            "All original frame boundaries and lines must survive.");
        Assert(groupedCalls + host.SacsReplayCalls.Count == (legacy.Length + ReplayBatchGroup.MaxBatches - 1) / ReplayBatchGroup.MaxBatches,
            "The history should take one round trip per bounded group.");
        var oldCommands = EventToBridgeCommandTranslator.Translate(new ServerEvent.SimAnimation(history));
        Assert(oldCommands.All(c => c is BridgeCommand.SacsReplay), "Hosts without the capability keep ordinary control frames.");
    }
}
