using System.Diagnostics;
using System.Globalization;
using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("LateJoinStall.FreshTargetGatherLeavesEstablishedStreamUnderOneSecond")]
    private static void LateJoinStallFreshTargetLeavesEstablishedStreamUnderOneSecond()
    {
        InMemoryAuthoritativeHost host = new();
        AuthoritativeSession session = new(host);
        string fromNow = PresentationStream.FromNowCursor.ToString(CultureInfo.InvariantCulture);
        TaskCompletionSource<bool> freshPageStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string?> freshPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string freshToken = "";
        Queue<string> dumps = new(new[]
        {
            "seq=10;more=0\n",
            "seq=12;more=0\n11|R|7|9|5|0|1\n12|R|8|9|5|0|2\n",
            "seq=13;more=0\n13|R|7|9|6|0|1\n"
        });
        host.SacsRecorderHandler = args => args[0] switch
        {
            "ring-on" => "recorder=on;ring=on",
            "dump" when args[1] == fromNow => "seq=10;more=0\n",
            "dump" => dumps.Count > 0 ? dumps.Dequeue() : "seq=" + args[1] + ";more=0\n",
            "snapshot" when args[1] == "1" => "drivers=4294967280,7",
            "snapshot" when args[1] == "2" => "drivers=4294967280,8",
            "snapshot-driver" when args[1] == "4294967280" => "lines=0;next=-1\n",
            "snapshot-driver" when args[1] == "7" => "lines=1;next=-1;snapshot=" + args[3] + ";cursor=10\n0|A|7|1|1|2|3|0",
            _ => null
        };
        host.SacsRecorderAsyncHandler = (args, _) =>
        {
            if (args[0] == "snapshot-driver" && args[1] == "8")
            {
                freshToken = args[3];
                freshPageStarted.TrySetResult(true);
                return freshPage.Task;
            }
            return Task.FromResult(host.SacsRecorderHandler?.Invoke(args));
        };

        List<List<string>> broadcasts = new();
        Func<IReadOnlyList<ServerEvent>, CancellationToken, Task<bool>> enqueue = (events, _) =>
        {
            broadcasts.Add(events.OfType<ServerEvent.SimAnimation>().SelectMany(e => e.Lines).ToList());
            return Task.FromResult(true);
        };

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 1uL), CancellationToken.None).GetAwaiter().GetResult();
        session.UpdateInterestLotIndex(new SimulationSnapshot(5L, "W", "S", GameSpeed.Normal,
            new List<SimSnapshot> { new(1uL, "Owner", 0uL, new Vector3Dto(0f, 0f, 0f), null, 1, null, 1000uL) },
            Array.Empty<ObjectSnapshot>()));
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        Assert(SpinWait.SpinUntil(() => !session.FreshTargetGatherRunning, TimeSpan.FromSeconds(5)), "Initial gather completes.");

        session.UpdateInterestLotIndex(new SimulationSnapshot(6L, "W", "S", GameSpeed.Normal,
            new List<SimSnapshot>
            {
                new(1uL, "Owner", 0uL, new Vector3Dto(0f, 0f, 0f), null, 1, null, 1000uL),
                new(2uL, "Visitor", 0uL, new Vector3Dto(0f, 0f, 0f), null, null, null, 1000uL)
            },
            Array.Empty<ObjectSnapshot>()));

        Stopwatch watch = Stopwatch.StartNew();
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        watch.Stop();
        Assert(watch.Elapsed < TimeSpan.FromSeconds(1), $"Established tick must stay <= 1s, took {watch.Elapsed.TotalMilliseconds:F1}ms.");
        Assert(freshPageStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult(), "Fresh target gather started.");
        Assert(broadcasts.Any(lines => lines.SequenceEqual(new[] { "11|R|7|9|5|0|1" })),
            "Established target line was delivered while fresh-target gather stayed off-loop.");

        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        Assert(broadcasts.Any(lines => lines.SequenceEqual(new[] { "13|R|7|9|6|0|1" })),
            "Subsequent established ticks stay unblocked while fresh-target history is pending.");

        freshPage.TrySetResult("lines=1;next=-1;snapshot=" + freshToken + ";cursor=11\n0|A|8|2|1|2|3|0");
        Assert(SpinWait.SpinUntil(() => !session.FreshTargetGatherRunning, TimeSpan.FromSeconds(5)), "Fresh gather completes.");
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        List<string> delivered = broadcasts.SelectMany(b => b).ToList();
        int freshHistoryIndex = delivered.IndexOf("0|A|8|2|1|2|3|0");
        int freshLiveIndex = delivered.IndexOf("12|R|8|9|5|0|2");
        Assert(freshHistoryIndex >= 0 && freshLiveIndex > freshHistoryIndex,
            "Fresh target history precedes held live lines.");
    }

    [Test("LateJoinStall.DeadlineLatchesExpiryAndRejectsNonPositiveLimits")]
    private static void LateJoinStallDeadlineLatchesExpiryAndBounds()
    {
        long second = Stopwatch.Frequency;
        PresentationHistoryDeadline zero = new(0);
        Assert(!zero.Wait(false, false, 0, TimeSpan.Zero), "Zero limit never waits.");
        Assert(!zero.Wait(true, true, 0, TimeSpan.FromSeconds(5)), "Expired deadline stays latched.");

        PresentationHistoryDeadline deadline = new(10 * second);
        Assert(deadline.Wait(false, false, 15 * second, TimeSpan.FromSeconds(10)), "Within initial gather bound.");
        Assert(!deadline.Wait(false, false, 20 * second, TimeSpan.FromSeconds(10)), "Initial gather expires at limit.");
        Assert(!deadline.Wait(true, true, 21 * second, TimeSpan.FromSeconds(10)), "Expired gather cannot resurrect for catchup.");
    }

    [Test("LateJoinStall.FollowedByDeduplicatesAllDriverKindsThroughCursor")]
    private static void LateJoinStallFollowedByDeduplicatesAllDriverKinds()
    {
        const string acq = "0|A|7|11|22|33|44|50000";
        PresentationHistory history = new() { acq, "0|E|7|9|10" };
        history.Cover(7, 100, history);
        string[] held =
        {
            "95|Se|7|10",
            "96|I|7|9",
            "97|Pa|7|9",
            "98|Co|7|9",
            "101|Se|7|20",
            "102|I|7|9",
            "103|Pa|7|9",
            "104|Co|7|9"
        };
        List<string> merged = history.FollowedBy(held);
        Assert(merged.SequenceEqual(new[] { acq, "0|E|7|9|10", "101|Se|7|20", "102|I|7|9", "103|Pa|7|9", "104|Co|7|9" }),
            "Pre-cutover I/Pa/Co/Se driver lines are omitted while post-cutover lines remain ordered: " + string.Join(" / ", merged));
    }

    [Test("LateJoinStall.SnapshotDeduplicatesAnnouncementsAndSkipsObSplit")]
    private static void LateJoinStallSnapshotContracts()
    {
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        string boundary = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "BoundaryState.cs"));
        Assert(sacs.Contains("Dictionary<ulong, bool> seenObjects = new Dictionary<ulong, bool>();", StringComparison.Ordinal)
            && sacs.Contains("Emit(lines, line, ref chars, true, seenObjects);", StringComparison.Ordinal),
            "SnapshotDriver deduplicates per-snapshot object announcements.");
        Assert(boundary.Contains("if (line.StartsWith(\"Ob|\", StringComparison.Ordinal))", StringComparison.Ordinal)
            && boundary.Contains("Dictionary<ulong, bool> announcedObjects = new Dictionary<ulong, bool>();", StringComparison.Ordinal),
            "BoundaryState.Lines skips Ob| lines before Split and deduplicates object announcements.");
    }
}
