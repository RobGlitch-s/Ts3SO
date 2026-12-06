using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.HostBridge;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static T ExpectReplayFailure<T>(Func<Task> run) where T : Exception
    {
        try { run().GetAwaiter().GetResult(); }
        catch (T ex) { return ex; }
        throw new Exception($"Expected {typeof(T).Name} from replay delivery.");
    }

    [Test("ReplayBatchGroup.MissingAcknowledgementStopsTheCoordinator")]
    private static void ReplayGroupMissingAcknowledgementStopsTheCoordinator()
    {
        foreach (string receipt in new[] { "timeout", "missing-report", "world-reset", "missing-fallback-report" })
        {
            List<BridgeCommand> attempts = new();
            Task<BridgeResponse> Send(BridgeCommand command, CancellationToken token)
            {
                attempts.Add(command);
                return receipt switch
                {
                    "timeout" => Task.FromException<BridgeResponse>(new TimeoutException("native reply timed out")),
                    "world-reset" => Task.FromResult(BridgeResponse.Rejected(command.CorrelationId, "World changed during SACS replay.")),
                    "missing-fallback-report" when command is BridgeCommand.SacsReplayGroup =>
                        throw new HostBridgeServer.ReplaySlotUnavailableException(),
                    _ => Task.FromResult(BridgeResponse.Accepted(command.CorrelationId)),
                };
            }

            FakeMirrorHost host = new() { ReplayGroup = async (frames, token) =>
                (await HeadlessSims3Host.DeliverReplayGroupAsync(frames, Send, token)).Report };
            MirrorEngine engine = new(host);
            MirrorCoordinator coordinator = new(new CoordinatorConfig(1, 8, TimeSpan.FromSeconds(30)));
            ReceiveQueue queue = new();
            string[] history = Enumerable.Range(0, 180).Select(i => $"0|P|{i}|104|fixture-value").ToArray();
            queue.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(history)));
            queue.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimDespawned(7, 70)));
            queue.TryComplete();
            int completed = 0;

            async Task<bool> Dispatch(MirrorEngine? mirror, string line, bool json, CancellationToken token, Func<ClientCommand, Task> send)
            {
                await mirror!.DispatchAsync(PublicProtocolCodec.DecodeEvent(line), token);
                return false;
            }

            var error = ExpectReplayFailure<ReplayAcknowledgementException>(() => coordinator.RunAsync(
                queue.Reader, engine, false, CancellationToken.None, _ => Task.CompletedTask, Dispatch,
                afterLine: (_, _) => { completed++; return Task.FromResult(false); }));
            Assert(receipt != "timeout" || error.InnerException is TimeoutException, "Lost native response keeps its cause.");
            Assert(attempts.Count == (receipt == "missing-fallback-report" ? 2 : 1) && attempts[0] is BridgeCommand.SacsReplayGroup && host.SacsReplayCalls.Count == 0,
                "An ambiguous attempt must never issue the group or individual frames again.");
            Assert(completed == 0 && host.DespawnCalls.Count == 0, "Unacknowledged history may not release held traffic or allow a despawn.");
        }
    }

    [Test("ReplayBatchGroup.PreApplyRefusalKeepsOrdinaryPerFrameFailures")]
    private static void ReplayGroupPreApplyRefusalKeepsOrdinaryPerFrameFailures()
    {
        string[][] frames = { new[] { "0|P|1" }, new[] { "1|P|2" }, new[] { "2|P|3" } };
        foreach (bool slotUnavailable in new[] { false, true })
        {
            List<string> individual = new();
            int groups = 0;
            Task<BridgeResponse> Send(BridgeCommand command, CancellationToken token)
            {
                if (command is BridgeCommand.SacsReplayGroup)
                {
                    groups++;
                    if (slotUnavailable) throw new HostBridgeServer.ReplaySlotUnavailableException();
                    return Task.FromResult(BridgeResponse.Rejected(command.CorrelationId, "SACS replay not started: invalid bulk slot"));
                }
                individual.Add(((BridgeCommand.SacsReplay)command).Lines.Single());
                return Task.FromResult(individual.Count == 2
                    ? BridgeResponse.Rejected(command.CorrelationId, "fixture frame refused")
                    : BridgeResponse.Accepted(command.CorrelationId).WithProbeReport("errors=0"));
            }

            var failure = ExpectReplayFailure<AggregateException>(() =>
                HeadlessSims3Host.DeliverReplayGroupAsync(frames, Send, CancellationToken.None));
            Assert(groups == 1 && individual.SequenceEqual(frames.Select(frame => frame.Single())),
                "Each frame must be tried in order, including the third after a confirmed second-frame refusal.");
            Assert(failure.InnerExceptions.Single().Message.Contains("fixture frame refused"), "The rejected frame remains visible.");
        }
    }

    [Test("ReplayBatchGroup.PartialApplyAndCancellationNeverRetry")]
    private static void ReplayGroupPartialApplyAndCancellationNeverRetry()
    {
        string[][] frames = { new[] { "0|P|1" }, new[] { "1|P|2" }, new[] { "2|P|3" } };
        List<BridgeCommand> attempts = new();
        Task<BridgeResponse> Partial(BridgeCommand command, CancellationToken token)
        {
            attempts.Add(command);
            return Task.FromResult(BridgeResponse.Rejected(command.CorrelationId, "SACS replay partially failed: frame 2"));
        }
        var partial = ExpectReplayFailure<InvalidOperationException>(() =>
            HeadlessSims3Host.DeliverReplayGroupAsync(frames, Partial, CancellationToken.None));
        Assert(partial.Message.Contains("partially failed") && attempts.Count == 1 && attempts[0] is BridgeCommand.SacsReplayGroup,
            "A confirmed partial apply must report the failure without retrying any frame.");

        using CancellationTokenSource cancel = new();
        attempts.Clear();
        Task<BridgeResponse> CancelDuringFallback(BridgeCommand command, CancellationToken token)
        {
            attempts.Add(command);
            if (command is BridgeCommand.SacsReplayGroup) throw new HostBridgeServer.ReplaySlotUnavailableException();
            cancel.Cancel();
            return Task.FromCanceled<BridgeResponse>(token);
        }
        var canceled = ExpectReplayFailure<OperationCanceledException>(() =>
            HeadlessSims3Host.DeliverReplayGroupAsync(frames, CancelDuringFallback, cancel.Token));
        Assert(canceled.CancellationToken == cancel.Token && attempts.Count == 2
            && attempts[1] is BridgeCommand.SacsReplay frame && frame.Lines.SequenceEqual(frames[0]),
            "Cancellation of an ordinary fallback frame stops the remaining frames and reaches the caller.");
    }
}
