using System.Text.Json;
using SimsOnline.DedicatedServer.HostBridge;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Network;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("SnapshotAutonomyBoundary.NativeBatchAndReplyArePrivateToTheBridge")]
    private static void SnapshotAutonomyNativeMessagesArePrivateToTheBridge()
    {
        foreach ((string jsonKind, string wireKind) in new[]
                 {
                     ("suppress_autonomy_batch", "SuppressAutonomyBatch"),
                     ("baseline_guarded_positions", "GuardedPositions"), ("release_snapshot_guard", "ReleaseSnapshotGuard"),
                     ("autonomy_probe", "AutonomyProbe")
                 })
        {
            string json = $$"""{"$type":"{{jsonKind}}","commandId":"00000000-0000-0000-0000-000000000001","playerId":1,"simObjectIds":[42]}""";
            Assert(!PublicProtocolCodec.TryDecodeCommand(json, out _, out string? error)
                && error?.Contains("discriminator", StringComparison.OrdinalIgnoreCase) == true,
                $"{jsonKind} must be unknown to the JSON command decoder: {error}");
            bool eventRejected = false;
            try { PublicProtocolCodec.DecodeEvent(json); }
            catch (JsonException ex) when (ex.Message.Contains("discriminator", StringComparison.OrdinalIgnoreCase))
            {
                eventRejected = true;
            }
            Assert(eventRejected, $"{jsonKind} reached the JSON event surface.");

            // The line framer accepts identifiers. The typed decoder is the public verb boundary.
            foreach (string kind in new[] { wireKind, jsonKind.ToUpperInvariant() })
            {
                Assert(!PublicLineCodecV1.TryDecodeCommandValue($"CMD|1|{kind}|1|1|42", out _, out error)
                    && error == "unknown command", $"{kind} must be unknown to the public command decoder: {error}");
                Assert(!PublicLineCodecV1.TryDecodeEventValue($"EV|1|1|1|{kind}|42", out _, out error)
                    && error == "unknown event", $"{kind} must be unknown to the public event decoder: {error}");
            }
        }
    }

    [Test("SnapshotAutonomyBoundary.ServerAutonomyEventsKeepSingleActorDirection")]
    private static void SnapshotAutonomyPublicEventsKeepSingleActorDirection()
    {
        var host = new FakeMirrorHost { SupportsAutonomyBatch = true };
        var engine = new MirrorEngine(host);
        foreach (bool disabled in new[] { true, false })
        {
            string json = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAutonomyChanged(42, disabled));
            Assert(!PublicProtocolCodec.TryDecodeCommand(json, out _, out _), "Only the server publishes autonomy changes.");
            engine.DispatchAsync(PublicProtocolCodec.DecodeEvent(json), CancellationToken.None).GetAwaiter().GetResult();
        }
        Assert(host.AutonomyCalls.SequenceEqual(new[] { (42UL, true), (42UL, false) }) && host.AutonomyBatchCalls.Count == 0,
            "Both explicit state changes must reach the existing single-actor operation.");
    }

    [Test("SnapshotAutonomyBoundary.RawAdminBridgeRequiresLoopback")]
    private static void SnapshotAutonomyRawAdminBridgeRequiresLoopback()
    {
        var listener = new BridgeAdminListener(new HostBridgeServer("memory:TS3W"), "192.0.2.1:0");
        try
        {
            bool refused = false;
            try { listener.StartAsync(CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("loopback", StringComparison.OrdinalIgnoreCase))
            {
                refused = true;
            }
            Assert(refused && listener.BoundEndpoint == null, "Raw native commands require a loopback admin endpoint.");
        }
        finally { listener.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}
