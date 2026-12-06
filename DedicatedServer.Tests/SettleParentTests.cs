using System.Collections.Generic;
using System.Linq;
using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

/// Piece 5 lane C: the slot coordinator's hold rule (RouteSlotCoordinator.SettleParent) and the absent-parent fence
/// release (RouteSlotCoordinator.ReleaseAbsentParent), internal documentation, piece 5 parts 1 and 3.
internal static partial class Program
{
    [Test("RouteSlotCoordinator.SettleParentAppliesTheNewestSlotLineWithNoFenceAndDropsNothing")]
    private static void RouteSlotCoordinatorSettleParentAppliesTheNewestSlotLineWithNoFenceAndDropsNothing()
    {
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        RouteSlotReplay replay;
        RouteSlotCoordinator flow = FenceSettleFlow(order, out replay);
        RouteAttachmentOrder.Run run = order.Begin(42, 1)!;
        Assert(flow.SettleParent(42, "85|U|42".Split('|')) == "native", "A run holds it: nothing changes.");
        Assert(order.Finish(run), "The walk returns.");
        Assert(flow.SettleParent(42, null!) == "no-line", "No line.");
        Assert(flow.SettleParent(42, "85|E|42|1".Split('|')) == "no-line", "Not a slot line.");
        Assert(flow.SettleParent(42, "85|T|42|100".Split('|')) == "no-line", "A short T line.");
        Assert(flow.SettleParent(42, "85|U|77".Split('|')) == "rebound", "Another object's line.");
        Assert(replay.Hold(42, "81|E|5|900|s1"), "A driver line held for the owner.");

        string outcome = flow.SettleParent(42, "85|U|42".Split('|'));
        Assert(outcome == "applied", "The newest line applied: " + outcome);
        Assert(flow.ParentsSettled == 1 && flow.Applied == 1 && flow.FencesSettled == 0, "Counted as a parent settle, not a fence.");
        Assert(CollapsingReplayTestHost.Holds(42) && CollapsingReplayTestHost.TakeReleased().Length == 0,
            "Nothing held is dropped or released by the hold rule.");
    }

    [Test("RouteSlotCoordinator.SettleParentLeavesAPendingFenceToTheFenceRule")]
    private static void RouteSlotCoordinatorSettleParentLeavesAPendingFenceToTheFenceRule()
    {
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        RouteSlotReplay replay;
        RouteSlotCoordinator flow = FenceSettleFlow(order, out replay);
        RouteAttachmentOrder.Run run = order.Begin(42, 1)!;
        Assert(flow.Replay("80|T|42|99|7|1|0".Split('|')), "Fenced under the walk.");
        Assert(order.Finish(run), "The walk returns.");
        Assert(flow.SettleParent(42, "85|U|42".Split('|')) == "fenced", "The fence rule owns a fenced copy.");
        Assert(order.Pending(42) != null && flow.ParentsSettled == 0, "The fence is untouched.");
    }

    [Test("RouteSlotCoordinator.AnAbsentParentReleasesTheFenceAndNamesItsSupersededLines")]
    private static void RouteSlotCoordinatorAnAbsentParentReleasesTheFenceAndNamesItsSupersededLines()
    {
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        RouteSlotReplay replay;
        RouteSlotCoordinator flow = FenceSettleFlow(order, out replay);
        const string first = "80|T|42|99|7|1|0";
        RouteAttachmentOrder.Run run = order.Begin(42, 1)!;
        Assert(flow.Replay(first.Split('|')), "Fenced on a parent the client never gets.");
        List<string> absent = new List<string>();
        Assert(flow.ReleaseAbsentParent(42, new SlotLineDropped(absent.Add)) == "native", "A run holds it: rung 3, nothing changes.");
        Assert(order.Finish(run), "The walk returns.");
        replay.Release(42);
        Assert(replay.Hold(42, "81|E|5|900|s1"), "Held behind the fence.");

        Assert(flow.ReleaseAbsentParent(42, new SlotLineDropped(absent.Add)) == "released", "Released with no run.");
        Assert(absent.SequenceEqual(new[] { first }), "The superseded line goes to the parent-absent sink: " + string.Join(" ", absent));
        Assert(order.Pending(42) == null && !order.IsFaulted(42) && flow.AbsentReleased == 1, "No fence, no fault, counted.");
        Assert(CollapsingReplayTestHost.TakeReleased().SequenceEqual(new[] { "81|E|5|900|s1" }), "The rest released in order.");
        Assert(flow.ReleaseAbsentParent(42, null!) == "no-fence" && flow.AbsentReleased == 1, "Once.");
    }
}
