using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// SACS_RECORDER snapshot-drivers: the frozen histories of several drivers in one bridge reply
/// (DriverHistoryBatch in the mod, PresentationStream.ParseDriverBlocks and the gather in AuthoritativeSession).
/// One round trip a page was the whole cost of a history gather.
/// </summary>
internal static partial class Program
{
    // The mod's side of snapshot-drivers over a DriverHistoryPages, as SacsRecorder.SnapshotDriverFrozen pages it.
    private static string BatchReply(DriverHistoryPages pages, Dictionary<uint, List<string>> live, long cursor, string request, string token, int maxChars)
    {
        Assert(DriverHistoryBatch.TryParseRequest(request, out uint[] handles, out int[] offsets), "The request parses: " + request);
        return DriverHistoryBatch.Build(handles, offsets, maxChars, token,
            (uint handle, int offset, int chars, string key, out int next, out long at, out int dropped) =>
            {
                dropped = 0;
                if (offset == 0 && !pages.Contains(key, handle))
                {
                    pages.Capture(key, handle, cursor, live.TryGetValue(handle, out List<string>? all) ? all : new List<string>());
                }

                return pages.Page(key, handle, offset, chars, out next, out at);
            });
    }

    [Test("DriverHistoryBatch.OneReplyCarriesManyDriversAndTheCutOneResumes")]
    private static void DriverHistoryBatchOneReplyCarriesManyDrivers()
    {
        Dictionary<uint, List<string>> live = new();
        for (uint handle = 1; handle <= 40; handle++)
        {
            live[handle] = Enumerable.Range(0, (int)(handle % 7) * 9).Select(i => "0|E|" + handle + "|" + i + "|" + new string('x', 60)).ToList();
        }

        DriverHistoryPages pages = new();
        Dictionary<uint, List<string>> got = live.Keys.ToDictionary(h => h, _ => new List<string>());
        Dictionary<uint, int> offsets = live.Keys.ToDictionary(h => h, _ => 0);
        List<uint> pending = live.Keys.OrderBy(h => h).ToList();
        int replies = 0;
        while (pending.Count > 0)
        {
            List<uint> ask = pending.Take(DriverHistoryBatch.MaxDrivers).ToList();
            string report = BatchReply(pages, live, 500, DriverHistoryBatch.FormatRequest(ask, ask.Select(h => offsets[h]).ToList()), HistoryToken, 20_000);
            List<PresentationStream.DriverHistoryBlock>? blocks = PresentationStream.ParseDriverBlocks(report, HistoryToken);
            Assert(blocks != null && blocks.Count > 0 && blocks.Count <= ask.Count, "Every reply answers a prefix of its request.");
            replies++;
            for (int i = 0; i < blocks.Count; i++)
            {
                Assert(blocks[i].Handle == ask[i] && blocks[i].Cursor == 500, "Blocks come in the order asked, each with its frozen cursor.");
                Assert(blocks[i].Next < 0 || i == blocks.Count - 1, "Only the last block of a reply stops short.");
                got[blocks[i].Handle].AddRange(blocks[i].Lines);
                offsets[blocks[i].Handle] = blocks[i].Next;
                if (blocks[i].Next < 0) pending.Remove(blocks[i].Handle);
            }

            Assert(replies < 100, "The gather ends.");
        }

        Assert(live.All(pair => pair.Value.SequenceEqual(got[pair.Key])), "Every driver's history arrives whole and in order.");
        int oneAPage = live.Values.Sum(lines => PresentationStream.HistoryPages(lines));
        Assert(replies <= 6 && oneAPage >= 60, "40 drivers take " + replies + " replies, against " + oneAPage + " at a page a round trip.");

        string small = BatchReply(new DriverHistoryPages(), live, 500, "6:0,5:0,4:0", HistoryToken, 1500);
        List<PresentationStream.DriverHistoryBlock>? one = PresentationStream.ParseDriverBlocks(small, HistoryToken);
        Assert(one != null && one.Count == 1 && one[0].Handle == 6 && one[0].Lines.Count > 0 && one[0].Next == one[0].Lines.Count,
            "With no bulk slot the reply is one control slot's worth and still makes progress.");
        Assert(small.Length < 2000, "The small reply fits a control slot: " + small.Length);
    }

    [Test("DriverHistoryBatch.RepliesThatAreNotOneAreToldApartFromBrokenOnes")]
    private static void DriverHistoryBatchRepliesAreChecked()
    {
        Assert(PresentationStream.ParseDriverBlocks(null, HistoryToken) == null
            && PresentationStream.ParseDriverBlocks("recorder=on;ring=on", HistoryToken) == null,
            "A host without the verb is not a broken reply: the caller reads one driver a call.");
        Assert(PresentationStream.ParseDriverBlocks("blocks=0", HistoryToken)!.Count == 0, "An empty batch parses.");
        string head = "driver=7;lines=2;next=-1;dropped=0;snapshot=" + HistoryToken + ";cursor=12";
        foreach (string broken in new[]
        {
            "blocks=1\n" + head + "\n0|E|7|9|10", // short of lines
            "blocks=2\n" + head + "\n0|E|7|9|10\n0|R|7|9|20|0|11", // short of blocks
            "blocks=1\n" + head + "\n0|E|7|9|10\n0|R|7|9|20|0|11\nextra",
            "blocks=1\ndriver=7;lines=0;next=-1;dropped=0", // no frozen cursor
            "blocks=1\ndriver=7;lines=0;next=-1;dropped=0;snapshot=1123456789abcdef0123456789abcdef;cursor=12", // another gather's
            "blocks=x",
        })
        {
            bool refused = false;
            try { PresentationStream.ParseDriverBlocks(broken, HistoryToken); }
            catch (InvalidDataException) { refused = true; }
            Assert(refused, "A malformed batch is refused: " + broken.Replace('\n', '/'));
        }

        Assert(!DriverHistoryBatch.TryParseRequest("", out _, out _) && !DriverHistoryBatch.TryParseRequest("7", out _, out _)
            && !DriverHistoryBatch.TryParseRequest("7:-1", out _, out _)
            && !DriverHistoryBatch.TryParseRequest(string.Join(",", Enumerable.Range(1, DriverHistoryBatch.MaxDrivers + 1).Select(i => i + ":0")), out _, out _),
            "A request names each driver with its offset, and no more drivers than one reply may capture.");
        Assert(PresentationStream.HistoryPages(new List<string>()) == 1
            && PresentationStream.HistoryPages(Enumerable.Repeat(new string('x', 99), 15).ToList()) == 1
            && PresentationStream.HistoryPages(Enumerable.Repeat(new string('x', 99), 16).ToList()) == 2,
            "The page count is the one the mod's 1500-char paging gives.");
    }

    [Test("AuthoritativeSession.HistoryGatherReadsItsDriversInOneRoundTrip")]
    private static void AuthoritativeSessionHistoryGatherBatches()
    {
        InMemoryAuthoritativeHost host = new();
        AuthoritativeSession session = new(host);
        Queue<string> dumps = new(new[]
        {
            "seq=11;more=0\n11|R|7|9|19|0|11",
            "seq=14;more=0\n" + HistoryAcquire + "\n0|S|7|9|11\n12|R|7|9|20|0|11\n13|P|7|9|21\n14|X|7"
        });
        DriverHistoryPages pages = new();
        Dictionary<uint, List<string>> live = new()
        {
            [7] = new() { HistoryAcquire, "0|E|7|9|10", "0|R|7|9|20|0|11" },
            [8] = new() { "0|A|8|11|22|33|44|50000", "0|E|8|9|10" },
        };
        List<string> asked = new();
        host.SacsRecorderHandler = args =>
        {
            asked.Add(string.Join(" ", args));
            return args[0] switch
            {
                "ring-on" => "recorder=on;ring=on",
                "dump" when args[1] == PresentationStream.FromNowCursor.ToString() => "seq=10;more=0\n",
                "dump" => dumps.Count > 0 ? dumps.Dequeue() : "seq=" + args[1] + ";more=0\n",
                "snapshot" => "drivers=7,8",
                "snapshot-drivers" => BatchReply(pages, live, 12, args[1], args[2], int.Parse(args[3])),
                _ => null
            };
        };
        session.PublishPresentationAsync((_, _) => Task.FromResult(true), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 1UL), CancellationToken.None).GetAwaiter().GetResult();
        List<ServerEvent> sent = new();
        Func<IReadOnlyList<ServerEvent>, CancellationToken, Task<bool>> enqueue = (events, _) => { sent.AddRange(events); return Task.FromResult(true); };
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        session.PublishPresentationAsync(enqueue, CancellationToken.None).GetAwaiter().GetResult();
        string[] delivered = sent.OfType<ServerEvent.SimAnimation>().SelectMany(e => e.Lines).ToArray();
        Assert(delivered.SequenceEqual(new[]
            {
                HistoryAcquire, "0|E|7|9|10", "0|R|7|9|20|0|11", "0|A|8|11|22|33|44|50000", "0|E|8|9|10", "13|P|7|9|21", "14|X|7"
            }),
            "Both drivers' histories arrive in handle order, then only the calls beyond the frozen cursor: " + string.Join(" / ", delivered));
        Assert(asked.Count(a => a.StartsWith("snapshot-drivers ")) == 1 && !asked.Any(a => a.StartsWith("snapshot-driver ")),
            "Two drivers cost one round trip, not one each: " + string.Join(" / ", asked.Where(a => a.StartsWith("snapshot-driver"))));
        Assert(asked.Any(a => a.StartsWith("snapshot-drivers 7:0,8:0 ") && a.EndsWith(" " + PresentationStream.HistoryBulkChars)),
            "The request names each driver from its start and asks for a bulk reply.");
    }
}
