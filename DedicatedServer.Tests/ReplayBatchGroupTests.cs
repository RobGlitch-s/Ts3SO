using System.Text;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("ReplayBatchGroup.PreservesLegacyFrames")]
    private static void ReplayBatchGroupPreservesLegacyFrames()
    {
        string[] lines = Enumerable.Range(0, 110)
            .Select(i => $"{i}|Pz|42|11.25|6.5|22|0|0|1")
            .Append("111|P|7||café 🐾\r").Append("").Append("").ToArray();
        string[][] frames = PresentationStream.ReplayBatches(lines).Select(b => b.ToArray()).ToArray();
        Assert(frames.Length >= 2, "The fixture must span ordinary frames.");
        string[][] decoded = ReplayBatchGroup.Decode(ReplayBatchGroup.Encode(frames));
        Assert(decoded.Length == frames.Length, "The native side must see every frame boundary.");
        for (int i = 0; i < frames.Length; i++)
        {
            string[] legacy = Encoding.UTF8.GetString(Convert.FromHexString(PresentationStream.EncodeReplay(frames[i]))).Split('\n');
            Assert(decoded[i].SequenceEqual(legacy), "A grouped frame must match its original native input.");
        }

        string[][] max = Enumerable.Range(0, ReplayBatchGroup.MaxBatches)
            .Select(_ => new[] { new string('a', ReplayBatchGroup.MaxBatchBytes) }).ToArray();
        byte[] payload = ReplayBatchGroup.Encode(max);
        Assert(payload.Length == ReplayBatchGroup.MaxPayloadBytes, "All eight full-size groups must fit exactly.");
        Assert(ReplayBatchGroup.Decode(payload).Last().Single() == max.Last().Single(), "The final byte must survive.");
    }

    [Test("ReplayBatchGroup.NegotiatesExtendedLimitAndRejectsOversize")]
    private static void ReplayBatchGroupNegotiatesExtendedLimitAndRejectsOversize()
    {
        const int extended = ReplayBatchGroup.ExtendedMaxBatches;
        string caps = ReplayBatchGroup.BulkCapability + "," + ReplayBatchGroup.ExtendedCapability;
        var limit = SimsOnline.DedicatedServer.HostBridge.HostBridgeServer.ReplayBatchLimit;
        Assert(limit(true, caps) == extended && limit(true, ReplayBatchGroup.BulkCapability) == ReplayBatchGroup.MaxBatches,
            "An older mod must receive at most eight frames. A new one may receive 32.");
        Assert(limit(false, caps) == 0 && limit(true, null) == 0 && limit(true, ReplayBatchGroup.ExtendedCapability) == 0,
            "Grouped replay requires the base capability and a v11 memory layout.");
        Assert(limit(true, ReplayBatchGroup.BulkCapability + ",sacs-replay-bulk-max=320") == ReplayBatchGroup.MaxBatches,
            "An unrelated or unknown capability cannot opt a peer into the larger bound.");
        string[][] frames = Enumerable.Range(0, extended).Select(i => new[] {
            i.ToString("D2") + new string('k', ReplayBatchGroup.MaxBatchBytes - 2) }).ToArray();
        byte[] payload = ReplayBatchGroup.Encode(frames, extended);
        Assert(payload.Length == 54465 && payload.Length == ReplayBatchGroup.ExtendedMaxPayloadBytes
            && payload.Length < SimsOnline.DedicatedServer.HostBridge.BridgeSharedRegionLayout.BulkSlotPayloadMax,
            "All 32 full frames must fit the controller and native slot limits.");
        var decoded = ReplayBatchGroup.Decode(payload, extended);
        Assert(decoded.Length == extended && decoded.Zip(frames).All(pair => pair.First.SequenceEqual(pair.Second)),
            "The extended native decoder must preserve frame boundaries.");
        Assert(ReplayBatchGroup.Decode(ReplayBatchGroup.Encode(frames[..8]), extended).Length == 8,
            "An older controller must remain compatible with the new mod's decoder.");
        bool legacyRefused = false, overLimitRefused = false;
        try { ReplayBatchGroup.Decode(payload); } catch (FormatException) { legacyRefused = true; }
        try { ReplayBatchGroup.Encode(frames.Append(frames[0]).ToArray(), extended); }
        catch (ArgumentException) { overLimitRefused = true; }
        Assert(legacyRefused && overLimitRefused, "Both decoder and encoder enforce their own negotiated bounds.");
    }

    [Test("ReplayBatchGroup.RejectsMalformedOrOversizeGroups")]
    private static void ReplayBatchGroupRejectsMalformedOrOversizeGroups()
    {
        static void Reject(Action work)
        {
            try { work(); }
            catch (FormatException) { return; }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("An invalid replay batch group was accepted.");
        }

        byte[] valid = ReplayBatchGroup.Encode(new[] { new[] { "", "0|H|27|0" }, new[] { "1|X|27", "" } });
        for (int n = 0; n < valid.Length; n++)
            Reject(() => ReplayBatchGroup.Decode(valid[..n]));
        Reject(() => ReplayBatchGroup.Decode(valid.Append((byte)0).ToArray()));
        Reject(() => ReplayBatchGroup.Decode(new byte[] { 0 }));
        Reject(() => ReplayBatchGroup.Decode(new byte[] { 9 }));
        Reject(() => ReplayBatchGroup.Decode(new byte[] { 1, 255, 255 }));
        Reject(() => ReplayBatchGroup.Decode(new byte[] { 1, 1, 0, 0xff }));
        Reject(() => ReplayBatchGroup.Decode(new byte[ReplayBatchGroup.MaxPayloadBytes + 1]));
        Reject(() => ReplayBatchGroup.Encode(Array.Empty<string[]>()));
        Reject(() => ReplayBatchGroup.Encode(new string[ReplayBatchGroup.MaxBatches + 1][]));
        Reject(() => ReplayBatchGroup.Encode(new[] { Array.Empty<string>() }));
        Reject(() => ReplayBatchGroup.Encode(new[] { new[] { new string('é', ReplayBatchGroup.MaxBatchBytes / 2 + 1) } }));
    }
}
