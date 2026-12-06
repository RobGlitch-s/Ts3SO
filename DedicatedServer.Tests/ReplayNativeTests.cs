using ModBulk = SimsOnlineServerHost.BridgeBulkBuffer;
using ModLayout = SimsOnlineServerHost.BridgeSharedRegionLayout;

namespace SimsOnlineServerHost
{
    // In-memory backing for the native mod's source-linked bulk-slot consumer.
    internal static class BridgeMemoryBuffer
    {
        public static bool MultiSlotEnabled => true;
        public static readonly byte[] Region = new byte[ModLayout.TotalRegionSize];
    }
}

namespace SimsOnline.DedicatedServer.Tests
{
    internal static partial class Program
    {
        [Test("ReplayBatchGroup.NativeSlotCorrelationAndReuse")]
        private static void ReplayNativeSlotCorrelationAndReuse()
        {
            byte[] region = SimsOnlineServerHost.BridgeMemoryBuffer.Region;
            var frames = Enumerable.Range(0, SimsOnlineServerHost.ReplayBatchGroup.ExtendedMaxBatches)
                .Select(i => new[] { new string((char)('A' + i % 26), SimsOnlineServerHost.ReplayBatchGroup.MaxBatchBytes) }).ToArray();
            byte[] body = SimsOnlineServerHost.ReplayBatchGroup.Encode(frames, SimsOnlineServerHost.ReplayBatchGroup.ExtendedMaxBatches);
            uint crc = SimsOnlineServerHost.BridgeCrc32.Compute(body);
            Guid id = Guid.NewGuid();
            int offset = ModLayout.BulkSlotByteOffset(1);
            void Publish()
            {
                BitConverter.GetBytes(ModLayout.BulkStateCtlReady).CopyTo(region, offset);
                id.ToByteArray().CopyTo(region, offset + 8);
                BitConverter.GetBytes(body.Length).CopyTo(region, offset + 24);
                BitConverter.GetBytes(crc).CopyTo(region, offset + 28);
                body.CopyTo(region, offset + ModLayout.BulkSlotHeaderSize);
            }

            Publish();
            Assert(!ModBulk.TryConsumeCtlBulk(1, body.Length, crc, Guid.NewGuid().ToString("N"), out _),
                "An unrelated correlation must be rejected even when the length and CRC match.");
            Assert(BitConverter.ToUInt64(region, offset) == ModLayout.BulkStateCtlReady, "Leave the actual owner's slot ready.");
            Assert(ModBulk.TryConsumeCtlBulk(1, body.Length, crc, id.ToString("N"), out byte[] copy) && copy.SequenceEqual(body),
                "Accept the controller's Guid byte order and retain a private payload copy.");
            Assert(BitConverter.ToUInt64(region, offset) == ModLayout.BulkStateEmpty, "The host and controller can both reuse the slot.");

            Publish();
            region[offset + ModLayout.BulkSlotHeaderSize] ^= 4;
            Assert(!ModBulk.TryConsumeCtlBulk(1, body.Length, crc, id.ToString("N"), out _) &&
                BitConverter.ToUInt64(region, offset) == ModLayout.BulkStateEmpty, "A corrupt matching slot must be relinquished.");
            Publish();
            Assert(!ModBulk.TryConsumeCtlBulk(1, body.Length + 1, crc, id.ToString("N"), out _) &&
                BitConverter.ToUInt64(region, offset) == ModLayout.BulkStateEmpty, "A matching slot with the wrong length must be relinquished.");
            Publish();
            Assert(ModBulk.TryConsumeCtlBulk(1, body.Length, crc, out _) &&
                BitConverter.ToUInt64(region, offset) == ModLayout.BulkStateCtlConsumed, "Ordinary uploads retain their existing consumption state.");
        }

        [Test("ReplayBatchGroup.NativePartialFailureContinuesSuffix")]
        private static void ReplayNativePartialFailureContinuesSuffix()
        {
            string[] inputs = { "a", "b", "c", "d" };
            var replay = new SimsOnlineServerHost.PendingBulkReplay("test", inputs.Select(x => new[] { x }).ToArray());
            var observed = new List<string>();
            string Apply(string[] frame)
            {
                observed.Add(frame[0]);
                if (frame[0] == "b" || frame[0] == "c") throw new InvalidOperationException(frame[0]);
                return frame[0];
            }
            replay.ApplyNext(Apply);
            replay.ApplyNext(Apply);
            Assert(!replay.Complete && replay.FirstFailure == "frame 2: b", "A failed prefix leaves the suffix pending across ticks.");
            while (!replay.Complete) replay.ApplyNext(Apply);
            Assert(observed.SequenceEqual(inputs) && replay.Report == "d" && replay.FirstFailure == "frame 2: b",
                "Every attempted frame runs once, including later frames after multiple failures.");
        }
    }
}
