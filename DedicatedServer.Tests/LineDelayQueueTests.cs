using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// LineDelayQueue: the order and due times of a client's stream lines while they wait the line delay (LineDelay.cs in
/// the mod). Batches leave in the order they arrived, each its delay after it arrived, and a Sim whose walk line
/// waits counts as about to walk.
/// </summary>
internal static partial class Program
{
    [Test("LineDelayQueue.ABatchIsDueItsDelayAfterItArrived")]
    private static void LineDelayQueueABatchIsDueItsDelayAfterItArrived()
    {
        LineDelayQueue queue = new LineDelayQueue();
        queue.Add(new[] { "1|T|5|6" }, 1000, 120.0);
        Assert(queue.Waiting == 1, "The batch waits.");
        Assert(queue.Next(1119) == null, "Not before its delay has passed.");
        LineDelayQueue.Batch batch = queue.Next(1120);
        Assert(batch != null && batch.Lines[0] == "1|T|5|6" && batch.ArrivedMs == 1000, "Due at arrival plus the delay, with its arrival time.");
        Assert(queue.Waiting == 0 && queue.Next(5000) == null, "Nothing is left.");
    }

    [Test("LineDelayQueue.OneUpdateAppliesItsShareOfABacklogAndLeavesTheRestInOrder")]
    private static void LineDelayQueueOneUpdateAppliesItsShareOfABacklogAndLeavesTheRestInOrder()
    {
        // The loop LineDelay.ApplyDue runs, with each batch costing 100 ms: a burst of ten batches due together.
        LineDelayQueue queue = new LineDelayQueue();
        for (int i = 0; i < 10; i++)
        {
            queue.Add(new[] { i + "|T|5|6" }, 1000, 0.0);
        }

        List<string> applied = new List<string>();
        int updates = 0;
        while (queue.Waiting > 0 && updates < 20)
        {
            updates++;
            double spent = 0.0;
            int inThisUpdate = 0;
            while (!(LineDelayQueue.UpdateFull(spent) && queue.Peek(2000) != null))
            {
                LineDelayQueue.Batch batch = queue.Next(2000);
                if (batch == null)
                {
                    break;
                }

                applied.Add(batch.Lines[0]);
                spent += 100.0;
                inThisUpdate++;
            }

            Assert(inThisUpdate >= 1, "An update always applies its first due batch, however slow the last one was.");
            Assert(inThisUpdate <= 3, "An update stops once its batches took LineDelayQueue.UpdateApplyMs: three batches of 100 ms.");
        }

        Assert(updates == 4, "Ten batches of 100 ms take four updates, not one of a second: " + updates);
        Assert(applied.Count == 10 && applied[0] == "0|T|5|6" && applied[9] == "9|T|5|6", "Every batch applies, in arrival order.");
        Assert(!LineDelayQueue.UpdateFull(0.0) && !LineDelayQueue.UpdateFull(249.9) && LineDelayQueue.UpdateFull(250.0),
            "The share is a time, reached at UpdateApplyMs.");
    }

    [Test("LineDelayQueue.ANewerBatchNeverPassesAnOlderOne")]
    private static void LineDelayQueueANewerBatchNeverPassesAnOlderOne()
    {
        LineDelayQueue queue = new LineDelayQueue();
        queue.Add(new[] { "1|U|5" }, 1000, 120.0);
        queue.Add(new[] { "2|Ob|5|SetPosition:v|1~2~3" }, 1010, 0.0); // the delay was turned off meanwhile
        Assert(queue.Next(1050) == null, "The newer batch waits behind the older one.");
        LineDelayQueue.Batch first = queue.Next(1120);
        LineDelayQueue.Batch second = queue.Next(1120);
        Assert(first != null && first.Lines[0] == "1|U|5", "The older batch first.");
        Assert(second != null && second.Lines[0].StartsWith("2|Ob|"), "Then the newer one, due no earlier than the older.");
    }

    [Test("LineDelayQueue.AWaitingWalkLineMarksItsSim")]
    private static void LineDelayQueueAWaitingWalkLineMarksItsSim()
    {
        LineDelayQueue queue = new LineDelayQueue();
        queue.Add(new[] { "1|Rs|77|1|2|3", "2|Pz|77|1|2|3|0|0|1" }, 1000, 120.0);
        queue.Add(new[] { "3|Rs|77|4|5|6" }, 1040, 120.0);
        Assert(queue.WalkPending("77") && !queue.WalkPending("78"), "Only the Sim with a walk line.");
        queue.Next(1120);
        Assert(queue.WalkPending("77"), "A second walk line of the same Sim still waits.");
        queue.Next(1160);
        Assert(!queue.WalkPending("77"), "No walk line waits once both batches left.");
    }

    [Test("LineDelayQueue.FieldReadsWithoutSplitting")]
    private static void LineDelayQueueFieldReadsWithoutSplitting()
    {
        Assert(LineDelayQueue.Field("9|Ob|42|SetTransform:m|1~0~0", 1) == "Ob", "The kind.");
        Assert(LineDelayQueue.Field("9|Ob|42|SetTransform:m|1~0~0", 3) == "SetTransform:m", "A middle field.");
        Assert(LineDelayQueue.Field("9|Ob|42|SetTransform:m|1~0~0", 4) == "1~0~0", "The last field.");
        Assert(LineDelayQueue.Field("9|Ob", 2) == null && LineDelayQueue.Field(null, 0) == null, "A missing field is null.");
    }

    [Test("LineDelayQueue.RiddenVehicleKeepsTranslationAndRotationAtNativeDrain")]
    private static void LineDelayQueueRiddenVehicleKeepsTranslationAndRotationAtNativeDrain()
    {
        const string ride = "1|Vh|20|700|2820733090|ride|100";
        const string first = "2|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~1046~43~1023~1";
        const string next = "3|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~1042~43~1023~1";
        const string facingEast = "4|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~1042~43~1023~1";
        const string facingNorth = "5|Ob|700|SetTransform:m|0~0~1~0~0~1~0~0~-1~0~0~0~1042~43~1023~1";
        const string last = "6|Ob|700|SetTransform:m|0~0~1~0~0~1~0~0~-1~0~0~0~1040~43~1023~1";
        const string release = "7|Vh|20|700|2820733090|release|103";
        string[] lines = { ride, first, next, facingEast, facingNorth, last, release };

        string[] kept = LineDelayQueue.CoalesceBacklogLines(lines);
        Assert(kept.SequenceEqual(lines),
            $"A rider sees the intermediate position and heading in sequence. Retained {string.Join(" ; ", kept)}");
    }

    [Test("LineDelayQueue.GenericParentingAndVehicleEnterDoNotEstablishARide")]
    private static void LineDelayQueueGenericParentingAndVehicleEnterDoNotEstablishARide()
    {
        const string enter = "1|Vh|20|0|0|enter|99";
        const string attach = "2|T|20|700|2820733090|1|0";
        const string moving = "3|Vs|700|1000|80|43|20|-|1234";
        const string first = "4|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string last = "5|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~14~43~20~1";
        string[] kept = LineDelayQueue.CoalesceBacklogLines(new[] { enter, attach, moving, first, last });
        Assert(kept.SequenceEqual(new[] { enter, attach, moving, last }),
            "A slot attachment and a vehicle route alone retain the ordinary newest-pose policy.");
    }

    [Test("LineDelayQueue.ParkedDuplicatesAndUnrelatedObjectsStillCoalesce")]
    private static void LineDelayQueueParkedDuplicatesAndUnrelatedObjectsStillCoalesce()
    {
        const string ride = "1|Vh|20|700|2820733090|ride|99";
        const string parkedFirst = "2|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string unrelatedFirst = "3|Ob|701|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~40~43~20~1";
        const string parkedAgain = "4|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string unrelatedLast = "5|Ob|701|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~45~43~20~1";
        const string parkedLast = "6|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string release = "7|Vh|20|700|2820733090|release|103";
        string[] lines = { ride, parkedFirst, unrelatedFirst, parkedAgain, unrelatedLast, parkedLast, release };
        string[] kept = LineDelayQueue.CoalesceBacklogLines(lines);
        int parkedCount = kept.Count(line => line.Contains("|Ob|700|"));
        Assert(parkedCount > 0 && parkedCount < 3,
            "Stationary transforms with different sequence numbers still coalesce.");
        Assert(!kept.Contains(unrelatedFirst) && kept.Contains(unrelatedLast),
            "An occupied vehicle in the same batch does not change other objects' coalescing.");
        Assert(kept[0] == ride && kept[^1] == release, "Ride and release still bracket the poses.");
    }

    [Test("LineDelayQueue.RideFromAnEarlierBatchSurvivesUntilReset")]
    private static void LineDelayQueueRideFromAnEarlierBatchSurvivesUntilReset()
    {
        const string ride = "1|Vh|20|700|2820733090|ride|99";
        const string first = "2|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string second = "3|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~14~43~20~1";
        var queue = new LineDelayQueue();
        queue.Add(new[] { ride }, 1000, 20);
        Assert(queue.Next(1020).Lines.SequenceEqual(new[] { ride }), "The ride was applied in an earlier batch.");
        queue.Add(new[] { first }, 1040, 20);
        queue.Add(new[] { second }, 1041, 20);
        var beforeReset = queue.Next(1070);
        queue.CoalesceBacklogLines(beforeReset, 1070);
        Assert(beforeReset.Lines.SequenceEqual(new[] { first }) && beforeReset.ArrivedMs == 1040 && beforeReset.DueMs == 1060,
            "The first ridden pose retains its own arrival and due time.");
        var secondBeforeReset = queue.Next(1070);
        Assert(secondBeforeReset != null && secondBeforeReset.Lines.SequenceEqual(new[] { second })
            && secondBeforeReset.ArrivedMs == 1041 && secondBeforeReset.DueMs == 1061,
            "The second ridden pose remains a distinct timed batch.");

        queue.Drop(1);
        queue.Add(new[] { first }, 1100, 20);
        queue.Add(new[] { second }, 1101, 20);
        var afterReset = queue.Next(1130);
        queue.CoalesceBacklogLines(afterReset, 1130);
        Assert(afterReset.Lines.SequenceEqual(new[] { second }),
            "A new session can reuse the same IDs without inheriting the old rider.");
    }

    [Test("LineDelayQueue.DirectBoardingAndDismountDoNotReclassifyWaitingPoses")]
    private static void LineDelayQueueDirectBoardingAndDismountDoNotReclassifyWaitingPoses()
    {
        const string approachFirst = "1|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~2~43~20~1";
        const string approachSecond = "2|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~6~43~20~1";
        const string ride = "3|Vh|20|700|2820733090|ride|99";
        const string riddenFirst = "4|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string riddenSecond = "5|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~14~43~20~1";
        const string dismount = "6|U|20|700";
        const string emptyFirst = "7|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~18~43~20~1";
        const string emptySecond = "8|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~22~43~20~1";
        var queue = new LineDelayQueue();
        queue.Add(new[] { approachFirst }, 980, 120);
        queue.Add(new[] { approachSecond }, 990, 120);
        queue.ObserveDirect(new[] { ride });
        queue.Add(new[] { riddenFirst }, 1000, 120);
        queue.Add(new[] { riddenSecond }, 1010, 120);
        queue.ObserveDirect(new[] { dismount });
        queue.Add(new[] { emptyFirst }, 1020, 120);
        queue.Add(new[] { emptySecond }, 1030, 120);

        var beforeBoarding = queue.Next(1200);
        queue.CoalesceBacklogLines(beforeBoarding, 1200);
        Assert(beforeBoarding.Lines.SequenceEqual(new[] { approachSecond }),
            "A later direct ride does not turn earlier waiting poses into occupied motion.");
        var beforeDismount = queue.Next(1200);
        queue.CoalesceBacklogLines(beforeDismount, 1200);
        Assert(beforeDismount.Lines.SequenceEqual(new[] { riddenFirst })
            && beforeDismount.ArrivedMs == 1000 && beforeDismount.DueMs == 1120,
            "The first pose keeps the time at which it arrived while occupied.");
        var lastRide = queue.Next(1200);
        Assert(lastRide != null && lastRide.Lines.SequenceEqual(new[] { riddenSecond })
            && lastRide.ArrivedMs == 1010 && lastRide.DueMs == 1130,
            "The next ridden pose keeps its own time before the later direct dismount.");
        var afterDismount = queue.Next(1200);
        queue.CoalesceBacklogLines(afterDismount, 1200);
        Assert(afterDismount.Lines.SequenceEqual(new[] { emptySecond }),
            "Poses received after dismount independently use newest-pose coalescing.");
    }

    [Test("LineDelayQueue.OrdinaryPoseFoldsAcrossTimedVehicleBatches")]
    private static void LineDelayQueueOrdinaryPoseFoldsAcrossTimedVehicleBatches()
    {
        const string ride = "1|Vh|20|700|2820733090|ride|99";
        const string riderFirst = "2|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~10~43~20~1";
        const string otherFirst = "3|Pz|40|100|43|80|0|0|1";
        const string riderSecond = "4|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~14~43~20~1";
        const string otherSecond = "5|Pz|40|101|43|80|0|0|1";
        var queue = new LineDelayQueue();
        queue.ObserveDirect(new[] { ride });
        queue.Add(new[] { riderFirst, otherFirst }, 1000, 120);
        queue.Add(new[] { riderSecond, otherSecond }, 1030, 120);

        var first = queue.Next(1200);
        queue.CoalesceBacklogLines(first, 1200);
        Assert(first.Lines.SequenceEqual(new[] { riderFirst }) && first.ArrivedMs == 1000 && first.DueMs == 1120,
            "The superseded ordinary pose is removed while the earlier vehicle pose keeps its batch time.");
        var second = queue.Next(1200);
        Assert(second != null && second.Lines.SequenceEqual(new[] { riderSecond, otherSecond })
            && second.ArrivedMs == 1030 && second.DueMs == 1150,
            "The newer ordinary pose survives after the newer vehicle pose in their original batch.");
    }

    [Test("LineDelayQueue.ClearDropsWaitingBatchesAndPendingWalks")]
    private static void LineDelayQueueClearDropsWaitingBatchesAndPendingWalks()
    {
        LineDelayQueue queue = new LineDelayQueue();
        int sinkCount = 0;
        queue.Dropped = _ => sinkCount++;
        queue.Add(new[] { "1|Rs|77|1|2|3", "2|Pz|77|1|2|3|0|0|1" }, 1000, 120.0);
        queue.Add(new[] { "3|Ob|42|SetPosition:v|1~2~3" }, 1020, 120.0);
        Assert(queue.Waiting == 2 && queue.WalkPending("77"), "Both batches wait before reset.");
        int dropped = queue.Drop(1);
        Assert(dropped == 3 && sinkCount == 3 && queue.Generation == 1 && queue.Waiting == 0 && !queue.WalkPending("77") && queue.Next(5000) == null,
            "Drop drops every waiting line, updates generation, and clears pending walkers.");
    }
}
