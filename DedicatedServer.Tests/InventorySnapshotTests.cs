using System.Collections.Generic;
using System.Linq;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("InventorySet.SnapshotWithdrawsOversizedMembershipAndRecovers")]
    private static void InventorySnapshotWithdrawsOversizedMembershipAndRecovers()
    {
        var cache = new InventorySet.SnapshotCache(2);
        var owners = new ulong[] { 10 };
        cache.Record(10, 1, "Iv|10|11|Book");
        Assert(cache.Lines(owners, null!).Single() == "Iv|10|11|Book", "The initial complete set is available to a joiner.");
        cache.Record(10, InventorySet.MaxItems + 1, "Iv|10|11|Book");
        Assert(cache.Lines(owners, null!).Count == 0, "Overflow must withdraw the old smaller set, not remove the joiner's current items using stale state.");
        cache.Record(10, 0, "Iv|10|-");
        Assert(cache.Lines(owners, null!).Single() == "Iv|10|-", "A later complete empty set must be replayable after overflow.");
        cache.Record(10, -1, null!);
        Assert(cache.Lines(owners, null!).Count == 0, "An unreadable current inventory also withdraws the previous snapshot.");
    }

    [Test("InventorySet.SnapshotOrdersParentsAfterTheirLaterChanges")]
    private static void InventorySnapshotOrdersParentsAfterTheirLaterChanges()
    {
        var cache = new InventorySet.SnapshotCache(3);
        cache.Record(20, 1, "Iv|20|30|Container");
        cache.Record(30, 1, "Iv|30|40|Book");
        cache.Record(10, 1, "Iv|10|20|Container");
        var depths = new Dictionary<ulong, int> { { 10, 0 }, { 20, 1 }, { 30, 2 } };
        Assert(cache.Lines(new ulong[] { 30, 20, 10 }, depths).SequenceEqual(new[]
        {
            "Iv|10|20|Container", "Iv|20|30|Container", "Iv|30|40|Book"
        }), "A late parent change must not put it after its descendants in the joining snapshot.");
        Assert(cache.Lines(new ulong[] { 20 }, depths).Single() == "Iv|20|30|Container", "Only requested owners reach the snapshot.");
    }

    [Test("InventorySet.SnapshotForgetsOwnersAndBoundsRetainedState")]
    private static void InventorySnapshotForgetsOwnersAndBoundsRetainedState()
    {
        var cache = new InventorySet.SnapshotCache(1);
        var owners = new ulong[] { 10, 20 };
        cache.Record(10, 1, "Iv|10|11");
        cache.Record(20, 0, "Iv|20|-");
        cache.Record(10, 0, "Iv|10|-");
        Assert(cache.Lines(owners, null!).SequenceEqual(new[] { "Iv|10|-" }), "Capacity blocks new owners but permits updating the existing owner.");
        cache.Forget(10);
        Assert(cache.Lines(owners, null!).Count == 0, "An owner leaving the watch cannot replay its old membership.");
        cache.Record(20, 0, "Iv|20|-");
        Assert(cache.Lines(owners, null!).Single() == "Iv|20|-", "Forgetting an owner releases capacity.");
    }
}
