using SimsOnline.DedicatedServer.Mirroring;
using SimsOnlineServerHost;
using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private const string HistoryToken = "0123456789abcdef0123456789abcdef";
    private const string HistoryAcquire = "0|A|7|11|22|33|44|50000";

    [Test("DriverHistory.SlowGatherGetsIndependentCursorCatchupDeadline")]
    private static void DriverHistoryIndependentDeadline()
    {
        long second = System.Diagnostics.Stopwatch.Frequency;
        PresentationHistoryDeadline deadline = new(0);
        Assert(deadline.Wait(true, true, 40 * second, TimeSpan.FromSeconds(30)),
            "A completed slow gather must not lose its baseline before ordered cursor catchup can start.");
        Assert(deadline.Wait(true, true, 69 * second, TimeSpan.FromSeconds(30)), "Catchup has its own bounded interval.");
        Assert(!deadline.Wait(true, true, 70 * second, TimeSpan.FromSeconds(30)), "A stalled cursor is still bounded.");
        Assert(!deadline.Wait(true, false, 71 * second, TimeSpan.FromSeconds(30)), "An aligned history is ready immediately.");
        PresentationHistoryDeadline stalled = new(0);
        Assert(!stalled.Wait(false, false, 30 * second, TimeSpan.FromSeconds(30)), "An unfinished gather retains its original deadline.");
    }

    [Test("AuthoritativeSession.FrozenHistoryCutsOverBeforeLiveRequests")]
    private static void AuthoritativeSessionFrozenHistoryCutover()
    {
        InMemoryAuthoritativeHost host = new();
        AuthoritativeSession session = new(host);
        Queue<string> dumps = new(new[]
        {
            "seq=11;more=0\n11|R|7|9|19|0|11",
            "seq=14;more=0\n" + HistoryAcquire + "\n0|S|7|9|11\n12|R|7|9|20|0|11\n13|P|7|9|21\n14|X|7"
        });
        host.SacsRecorderHandler = args => args[0] switch
        {
            "ring-on" => "recorder=on;ring=on",
            "dump" when args[1] == PresentationStream.FromNowCursor.ToString() => "seq=10;more=0\n",
            "dump" => dumps.Count > 0 ? dumps.Dequeue() : "seq=" + args[1] + ";more=0\n",
            "snapshot" => "drivers=7",
            "snapshot-driver" => "lines=3;next=-1;snapshot=" + args[3] + ";cursor=12\n" + HistoryAcquire
                + "\n0|E|7|9|10\n0|R|7|9|20|0|11",
            _ => null
        };
        session.PublishPresentationAsync((_, _) => Task.FromResult(true), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 1UL), CancellationToken.None).GetAwaiter().GetResult();
        List<ServerEvent> sent = new();
        Func<IReadOnlyList<ServerEvent>, CancellationToken, Task<bool>> enqueue = (events, _) => { sent.AddRange(events); return Task.FromResult(true); };
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        Assert(sent.Count == 0, "A finished history cannot escape before the ordered live stream reaches its cutover.");
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        string[] delivered = sent.OfType<ServerEvent.SimAnimation>().SelectMany(e => e.Lines).ToArray();
        Assert(delivered.SequenceEqual(new[] { HistoryAcquire, "0|E|7|9|10", "0|R|7|9|20|0|11", "13|P|7|9|21", "14|X|7" }),
            "The actual producer sends the entered history once, then only calls beyond its frozen cursor: " + string.Join(" / ", delivered));
    }

    [Test("DriverHistory.FrozenPagesSurviveMutationsAndRetransmission")]
    private static void DriverHistoryFrozenPages()
    {
        DriverHistoryPages pages = new();
        List<string> live = new() { HistoryAcquire, "0|E|7|9|10", "0|R|7|9|20|0|11" };
        pages.Capture(HistoryToken, 7, 100, live);
        List<string> first = pages.Page(HistoryToken, 7, 0, 1, out int next, out long cursor);
        live.Clear();
        pages.Capture(HistoryToken, 7, 200, live);
        List<string> tail = pages.Page(HistoryToken, 7, next, 1500, out next, out long secondCursor);
        Assert(cursor == 100 && secondCursor == 100 && next == -1 && first.Concat(tail).Count() == 3,
            "Every page and retried page zero refer to the same captured list/cursor.");
        string other = "1123456789abcdef0123456789abcdef";
        pages.Capture(other, 7, 300, new() { "new lifetime" });
        Assert(pages.Page(HistoryToken, 7, 0, 1500, out _, out _).Count == 3
            && pages.Page(other, 7, 0, 1500, out _, out _).Single() == "new lifetime",
            "Concurrent gathers of the same native handle cannot overwrite each other's pages.");
    }

    [Test("DriverHistory.ScopedBoundaryPagesIgnoreOtherRecipientMutations")]
    private static void DriverHistoryScopedBoundaryPages()
    {
        const uint boundary = 0xfffffff0;
        DriverHistoryPages pages = new(8);
        string scope = DriverHistoryPages.TargetScope(new ulong[] { 200, 100, 100 });
        List<string> live = new() { "0|Ob|100|SetTransform:m|old", "0|T|100|300|1|0", "0|Po|100|Sitting" };
        pages.CaptureScoped(HistoryToken, boundary, 123, live, scope);
        string[] first = pages.PageScoped(HistoryToken, boundary, "100,200", 0, live[0].Length + 1, out int next, out long cursor).ToArray();
        live.Clear(); live.Add("0|Ob|999|SetTransform:m|different-recipient");
        pages.CaptureScoped("1123456789abcdef0123456789abcdef", boundary, 150, live, "999");
        pages.CaptureScoped(HistoryToken, boundary, 200, live, scope); // Retried page zero cannot replace its instant.
        List<string> rest = pages.PageScoped(HistoryToken, boundary, scope, next, 1500, out next, out long sameCursor);
        Assert(first.Concat(rest).SequenceEqual(new[] { "0|Ob|100|SetTransform:m|old", "0|T|100|300|1|0", "0|Po|100|Sitting" })
            && cursor == 123 && sameCursor == 123 && next == -1,
            "Intervening dump/recipient state cannot mutate an explicitly scoped token's remaining boundary pages.");
        bool refused = false;
        try { pages.PageScoped(HistoryToken, boundary, "999", 0, 1500, out _, out _); } catch (ArgumentException) { refused = true; }
        Assert(refused, "A token must never reveal a previous recipient's scope under changed page arguments.");
    }

    [Test("DriverHistory.BoundaryCacheHasIndependentEightEntryBound")]
    private static void DriverHistoryBoundaryBound()
    {
        DriverHistoryPages boundary = new(8), drivers = new();
        drivers.Capture(HistoryToken, 7, 5, new() { HistoryAcquire });
        for (int i = 0; i < 9; i++) boundary.CaptureScoped(i.ToString("x32"), 0xfffffff0, i, new() { "state" }, "100");
        bool expired = false, malformed = false;
        try { boundary.PageScoped(0.ToString("x32"), 0xfffffff0, "100", 1, 1500, out _, out _); } catch (InvalidOperationException) { expired = true; }
        try { DriverHistoryPages.TargetScope(new ulong[257]); } catch (ArgumentException) { malformed = true; }
        Assert(expired && malformed && drivers.Page(HistoryToken, 7, 0, 1500, out _, out _).Single() == HistoryAcquire,
            "Boundary cache pressure cannot evict SACS histories; oversize scopes and expired continuations fail explicitly.");
    }

    [Test("DriverHistory.ScopedBoundaryStrictFrameAndWorldReset")]
    private static void DriverHistoryBoundaryFrameAndReset()
    {
        const uint boundary = 0xfffffff0;
        DriverHistoryPages pages = new(8);
        pages.CaptureScoped(HistoryToken, boundary, 3, new() { "123456", "abcdef" }, "100");
        Assert(pages.PageScoped(HistoryToken, boundary, "100", 0, 8, out int next, out _).Single() == "123456" && next == 1,
            "A scoped page must not exceed the bridge character budget with its next row.");
        bool oversized = false;
        try { pages.PageScoped(HistoryToken, boundary, "100", 0, 2, out _, out _); } catch (InvalidOperationException) { oversized = true; }
        pages.Clear();
        bool expired = false;
        try { pages.PageScoped(HistoryToken, boundary, "100", 1, 1500, out _, out _); } catch (InvalidOperationException) { expired = true; }
        Assert(oversized && expired, "Oversized rows refuse explicitly and a new world invalidates old boundary tokens.");
    }

    [Test("DriverHistory.PagesAreBoundedAndMissingPagesFail")]
    private static void DriverHistoryPageBounds()
    {
        DriverHistoryPages pages = new();
        for (int i = 0; i <= DriverHistoryPages.Capacity; i++)
            pages.Capture(i.ToString("x32"), 7, i, new() { HistoryAcquire });
        bool expired = false, malformed = false, badOffset = false;
        try { pages.Page(new string('0', 32), 7, 1, 1500, out _, out _); } catch (InvalidOperationException) { expired = true; }
        try { pages.Contains("bad", 7); } catch (ArgumentException) { malformed = true; }
        try { pages.Page(64.ToString("x32"), 7, 2, 1500, out _, out _); } catch (ArgumentException) { badOffset = true; }
        Assert(expired && malformed && badOffset, "Evicted, malformed and out-of-range snapshots refuse instead of returning mixed pages.");
    }

    [Test("DriverHistory.CutoverRemovesOnlyCoveredDriverOverlap")]
    private static void DriverHistoryCutover()
    {
        PresentationHistory history = new() { HistoryAcquire, "0|E|7|9|10", "0|R|7|9|20|0|11" };
        history.Cover(7, 100, history);
        string[] later = { "101|R|7|9|30|0|11", "90|P|8|9|10", "0|A|8|12|22|33|44|50000", "90|O|7|state" };
        string[] held = new[] { HistoryAcquire, "0|AS|7|2|3", "0|S|7|9|11", "99|R|7|9|20|0|11", "100|P|7|9|10" }.Concat(later).ToArray();
        Assert(history.FollowedBy(held).SequenceEqual(history.Concat(later)),
            "History supplies one entered driver; all newer calls and unrelated driver/object traffic remain ordered.");
    }

    [Test("DriverHistory.NewLifetimesAndLegacyStreamsArePreserved")]
    private static void DriverHistoryNewLifetimes()
    {
        PresentationHistory history = new() { HistoryAcquire };
        string[] held = { HistoryAcquire, "99|R|7|9|20|0|11" };
        Assert(history.FollowedBy(held).SequenceEqual(history.Concat(held)), "Legacy pages without cursor do not authorize filtering.");
        history.Cover(7, 100, history);
        foreach (string acquire in new[] { "101|A|7|11|22|33|44|50000", "0|A|7|12|22|33|44|50000" })
        {
            string[] lifetime = { acquire, "0|S|7|9|12", "102|R|7|9|30|0|12" };
            Assert(history.FollowedBy(lifetime).SequenceEqual(history.Concat(lifetime)),
                "A new acquire lifetime keeps its setup and requests, even when a handle is recycled.");
        }
        PresentationHistory missing = new() { "0|P|7|9|10" };
        missing.Cover(7, 100, missing);
        Assert(missing.FollowedBy(held).Count == 3, "Without an acquire the snapshot does not cover this driver.");
    }

    [Test("DriverHistory.CursorMetadataIsOptionalButStrictWhenPresent")]
    private static void DriverHistoryMetadata()
    {
        Assert(!PresentationStream.TrySnapshotCursor("lines=0;next=-1", HistoryToken, out _), "Legacy header.");
        Assert(PresentationStream.TrySnapshotCursor("lines=0;next=-1;snapshot=" + HistoryToken + ";cursor=123", HistoryToken, out long cursor)
            && cursor == 123, "Token and cursor round trip.");
        foreach (string invalid in new[] { ";cursor=123", ";snapshot=wrong;cursor=123", ";snapshot=" + HistoryToken + ";cursor=-1" })
        {
            bool refused = false;
            try { PresentationStream.TrySnapshotCursor("lines=0;next=-1" + invalid, HistoryToken, out _); }
            catch (InvalidDataException) { refused = true; }
            Assert(refused, "Present invalid metadata cannot silently fall back to legacy concatenation.");
        }
    }
}
