using SimsOnline.Presentation;
using System.Collections;

namespace SimsOnline.DedicatedServer.Tests;

// The stripped game runtime's missing-key IDictionary access raised during the
// retained-task observation. Model a throwing indexer explicitly, instead
// of relying on desktop .NET's null-returning generic dictionary adapter.
internal sealed class MissingKeyDictionary : IDictionary
{
    private readonly Hashtable values = new();
    public object this[object key]
    {
        get
        {
            if (!values.Contains(key)) throw new KeyNotFoundException("Missing key");
            return values[key];
        }
        set => values[key] = value;
    }
    public ICollection Keys => values.Keys;
    public ICollection Values => values.Values;
    public bool IsReadOnly => false;
    public bool IsFixedSize => false;
    public int Count => values.Count;
    public object SyncRoot => values.SyncRoot;
    public bool IsSynchronized => false;
    public void Add(object key, object value) => values.Add(key, value);
    public void Clear() => values.Clear();
    public bool Contains(object key) => values.Contains(key);
    public void Remove(object key) => values.Remove(key);
    public void CopyTo(Array array, int index) => values.CopyTo(array, index);
    public IDictionaryEnumerator GetEnumerator() => values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal static partial class Program
{
    [Test("RouteAttachment.OlderNativeGenerationOutlivesWatchdog")]
    private static void RouteAttachmentOlderNativeGenerationOutlivesWatchdog()
    {
        var order = new RouteAttachmentOrder();
        var old = order.Begin(42, 1)!;
        // The walk watchdog gives up generation 1 and schedules generation 2. Both tasks
        // still exist; neither a generation bump nor the newest task's return ends the old one.
        var newer = order.Begin(42, 2)!;
        Assert(order.Defer(42, "80|T|42|99|7|1|0", 42, 99), "Admitted attachment fences this child.");
        Assert(old.Cancelled && newer.Cancelled, "All unfinished child generations must stop.");
        Assert(!order.Finish(newer), "Newest return cannot release an older native task's fence.");
        Assert(!order.CanReplayFirst(42, "80|T|42|99|7|1|0", 42, 99), "Attachment stays held while the old task exists.");
        Assert(order.Finish(old), "Only the last actual return permits FIFO transfer.");
        Assert(order.CanReplayFirst(42, "80|T|42|99|7|1|0", 42, 99), "Exact first attachment can now replay.");
        Assert(!order.Finish(old), "Duplicate finally cannot release another transfer.");
    }

    [Test("RouteAttachment.ScheduledTaskAndTransferBothRemainFenced")]
    private static void RouteAttachmentScheduledTaskAndTransferBothRemainFenced()
    {
        var order = new RouteAttachmentOrder();
        var scheduled = order.Begin(42, 3)!;
        Assert(scheduled.NativeWork == null, "The task has not entered native routing.");
        Assert(order.Defer(42, "0|Tx|42|99|7|1|0|0|0|0|0|1|0|0", 42, 99), "A scheduled task also owns the child.");
        Assert(scheduled.Cancelled && order.Begin(42, 4) == null, "A late route start cannot erase the attachment fence.");
        Assert(order.Finish(scheduled), "Returning the cancelled scheduled task transfers the FIFO.");
        Assert(order.IsFenced(42) && order.Begin(42, 5) == null, "Transfer alone must not admit a route ahead of the slot call.");
        Assert(order.AppliedFirst(42), "Successful replay finally consumes the fence.");
        Assert(order.Begin(42, 6) != null, "A later detached route may start after replay.");
    }

    [Test("RouteAttachment.ChildFenceDoesNotCancelWalkingParent")]
    private static void RouteAttachmentChildFenceDoesNotCancelWalkingParent()
    {
        var order = new RouteAttachmentOrder();
        var child = order.Begin(42, 1)!;
        var parent = order.Begin(99, 1)!;
        Assert(order.Defer(42, "81|B|42|99|7|1|0|0|0|0|0|1|0|0", 42, 99), "Child is fenced.");
        Assert(child.Cancelled && !parent.Cancelled && !order.IsFenced(99), "Walking while carrying a prop must remain possible.");
        Assert(order.Finish(child), "Parent routing cannot hold the child's FIFO hostage.");
        Assert(order.CanReplayFirst(42, "81|B|42|99|7|1|0|0|0|0|0|1|0|0", 42, 99), "Only the child owns this attachment barrier.");
    }

    [Test("RouteAttachment.ReboundOrReorderedFirstSlotCannotConsumeFence")]
    private static void RouteAttachmentReboundOrReorderedFirstSlotCannotConsumeFence()
    {
        var order = new RouteAttachmentOrder();
        var run = order.Begin(42, 1)!;
        Assert(order.Defer(42, "82|T|42|99|7|1|0", 42, 99), "Attachment queued.");
        Assert(order.Finish(run), "Native task returned.");
        Assert(!order.CanReplayFirst(42, "83|U|42|99", 42, 99), "A later detach cannot consume the first attach fence.");
        Assert(!order.CanReplayFirst(42, "82|T|42|99|7|1|0", 43, 99), "A rebound child cannot receive the saved operation.");
        Assert(!order.CanReplayFirst(42, "82|T|42|99|7|1|0", 42, 100), "A rebound parent cannot receive the saved operation.");
        order.Fault(42);
        Assert(!order.CanReplayFirst(42, "82|T|42|99|7|1|0", 42, 99) && !order.AppliedFirst(42),
            "An unresolved refusal stays visible and fenced.");
    }

    private static class AttachmentReplayTestHost
    {
        private static readonly IDictionary sRouteHeldLines = new MissingKeyDictionary();
        private static readonly List<string> sRouteReleasedLines = new();
        private static long sRouteLinesHeld;
        private static long sRouteLinesDropped;
        internal static readonly List<string> Calls = new();
        internal static int Limit;
        internal static bool SkipAdmission;

        internal static void Reset(int limit)
        {
            sRouteHeldLines.Clear();
            sRouteReleasedLines.Clear();
            sRouteLinesHeld = 0;
            sRouteLinesDropped = 0;
            Calls.Clear();
            Limit = limit;
            SkipAdmission = false;
        }

        internal static string[] Held(ulong owner) => ((List<string>)sRouteHeldLines[owner]).ToArray();
        internal static long Dropped => sRouteLinesDropped;

        internal static string[] TakeReleased()
        {
            var lines = sRouteReleasedLines.ToArray();
            sRouteReleasedLines.Clear();
            return lines;
        }

        internal static void ClearPresentationQueues()
        {
            sRouteHeldLines.Clear();
            sRouteReleasedLines.Clear();
        }

        private static void ReleaseHeldLines(ulong owner)
        {
            if (sRouteHeldLines.Contains(owner))
            {
                var held = (List<string>)sRouteHeldLines[owner];
                sRouteHeldLines.Remove(owner);
                sRouteReleasedLines.AddRange(held);
            }
        }

        private static void HoldForRoute(ulong owner, string line)
        {
            if (SkipAdmission) { sRouteLinesDropped++; return; }
            if (!sRouteHeldLines.Contains(owner)) sRouteHeldLines[owner] = new List<string>();
            var held = (List<string>)sRouteHeldLines[owner];
            if (held.Count >= Limit) { sRouteLinesDropped++; return; }
            held.Add(line);
            sRouteLinesHeld++;
        }

        private static bool ReplayProp(string[] fields, string kind)
        {
            Calls.Add(kind + ":" + string.Join("|", fields));
            return fields[2] != "0";
        }
    }

    [Test("RouteAttachment.ReflectionAdapterPreservesExistingFifoAndDetectsSilentCap")]
    private static void RouteAttachmentReflectionAdapterPreservesExistingFifoAndDetectsSilentCap()
    {
        AttachmentReplayTestHost.Reset(2);
        var replay = new RouteSlotReplay(typeof(AttachmentReplayTestHost));
        const string first = "90|E|7|enter";
        const string second = "91|T|42|99|7|1|0";
        Assert(replay.Hold(42, first) && replay.Hold(42, second), "Append exact bytes to the existing owner FIFO.");
        Assert(AttachmentReplayTestHost.Held(42).SequenceEqual(new[] { first, second }), "Prior animation still precedes attachment.");
        Assert(!replay.Hold(42, "92|U|42|99") && AttachmentReplayTestHost.Dropped == 1,
            "A void HoldForRoute call that silently drops is not a successful admission.");
        Assert(AttachmentReplayTestHost.Held(42).SequenceEqual(new[] { first, second }), "Refusal does not rewrite retained records.");
        AttachmentReplayTestHost.Reset(2);
        AttachmentReplayTestHost.SkipAdmission = true;
        Assert(!replay.Hold(42, first) && AttachmentReplayTestHost.Dropped == 1,
            "A refused admission that leaves no owner queue returns false without another missing-key lookup.");
    }

    [Test("RouteAttachment.ReflectionAdapterUsesOriginalSlotResultAndAllFourKinds")]
    private static void RouteAttachmentReflectionAdapterUsesOriginalSlotResultAndAllFourKinds()
    {
        AttachmentReplayTestHost.Reset(8);
        var replay = new RouteSlotReplay(typeof(AttachmentReplayTestHost));
        foreach (var kind in new[] { "T", "Tx", "B", "U" })
        {
            var fields = new[] { "93", kind, "42", "99" };
            Assert(replay.Replay(fields), "Original slot operation's true result is returned.");
            Assert(AttachmentReplayTestHost.Calls[^1] == kind + ":93|" + kind + "|42|99", "Fields and kind remain exact.");
        }
        Assert(!replay.Replay(new[] { "94", "T", "0", "99" }), "Original operation failure cannot become acceptance.");
        var refused = false;
        try { _ = new RouteSlotReplay(typeof(string)); }
        catch (InvalidOperationException) { refused = true; }
        Assert(refused, "Missing pinned contract must fail binding.");
    }

    private sealed class SlotFixture
    {
        internal readonly RouteAttachmentOrder Order = new();
        internal readonly Dictionary<ulong, ulong> Map = new() { [42] = 42, [99] = 99 };
        internal readonly List<ulong> Stops = new();
        internal readonly RouteSlotReplay Replay;
        internal readonly RouteSlotCoordinator Flow;
        internal SlotFixture(int limit = 20)
        {
            AttachmentReplayTestHost.Reset(limit);
            Replay = new RouteSlotReplay(typeof(AttachmentReplayTestHost));
            Flow = new RouteSlotCoordinator(Order, Replay, wire => Map.GetValueOrDefault(wire),
                local => local == 42 || local == 43, Stops.Add);
        }
        internal bool Apply(string line) => Flow.Replay(line.Split('|'));
    }

    [Test("RouteAttachment.CoordinatorKeepsPrefixBeforeSlotAndFlushesLaterInput")]
    private static void RouteAttachmentCoordinatorKeepsPrefixBeforeSlotAndFlushesLaterInput()
    {
        var f = new SlotFixture();
        var run = f.Order.Begin(42, 1);
        const string prefix = "79|E|7|enter";
        const string first = "80|T|42|99|7|1|0";
        const string later = "81|U|42";
        Assert(f.Replay.Hold(42, prefix) && f.Apply(first), "Exact slot joins the existing animation FIFO.");
        Assert(f.Flow.HoldingAnimations(42) && f.Stops.SequenceEqual(new ulong[] { 42 }), "Stop only the routed child.");
        Assert(f.Order.Finish(run), "Actual final task return permits transfer.");
        Assert(f.Flow.HoldingAnimations(42), "Unreleased first slot still holds new animation input.");
        f.Replay.Release(42);
        Assert(f.Flow.HoldingAnimations(42), "Shell's released queue still owns the first slot.");
        var work = AttachmentReplayTestHost.TakeReleased();
        Assert(work.SequenceEqual(new[] { prefix, first }) && !f.Flow.HoldingAnimations(42),
            "Only after transfer may the prior animation prefix execute.");
        Assert(f.Order.IsFenced(42) && f.Apply(later), "Fresh later input cannot overtake the slot in the current prefix.");
        Assert(AttachmentReplayTestHost.Calls.Count == 0, "No native slot call before the first slot reaches replay.");
        Assert(f.Apply(work[1]) && !f.Order.IsFenced(42), "Actual original slot success consumes the fence.");
        Assert(AttachmentReplayTestHost.TakeReleased().SequenceEqual(new[] { later }), "Later held input is flushed after first slot success.");
        Assert(f.Apply(later) && AttachmentReplayTestHost.Calls.SequenceEqual(new[] { "T:" + first, "U:" + later }),
            "Native calls preserve attach before detach.");
    }

    [Test("RouteAttachment.CoordinatorRejectsChildAliasReboundBeforeResolvingNewOwner")]
    private static void RouteAttachmentCoordinatorRejectsChildAliasReboundBeforeResolvingNewOwner()
    {
        var f = new SlotFixture();
        var run = f.Order.Begin(42, 1);
        const string first = "80|T|42|99|7|1|0";
        Assert(f.Apply(first) && f.Order.Finish(run), "Original local owner holds the admitted slot.");
        f.Replay.Release(42);
        AttachmentReplayTestHost.TakeReleased();
        f.Map[42] = 43;
        Assert(!f.Apply(first) && f.Order.IsFaulted(42) && AttachmentReplayTestHost.Calls.Count == 0,
            "Rebinding the wire id cannot bypass the old owner's obligation or apply to its replacement.");
        Assert(f.Flow.LastError == "first-slot-child-rebound" && !f.Order.IsFenced(43), "Fault names the saved child, not its replacement.");

        f = new SlotFixture();
        run = f.Order.Begin(42, 1);
        Assert(f.Apply(first) && f.Order.Finish(run), "First wire alias owns the retained slot.");
        f.Map[43] = 42;
        Assert(!f.Apply("81|U|43") && f.Flow.LastError == "slot-owner-alias-rebound"
            && AttachmentReplayTestHost.Calls.Count == 0, "A second wire alias cannot bypass a local owner's existing fence.");
    }

    [Test("RouteAttachment.CoordinatorRejectsParentReboundAndPrematureDuplicate")]
    private static void RouteAttachmentCoordinatorRejectsParentReboundAndPrematureDuplicate()
    {
        foreach (var parentRebound in new[] { false, true })
        {
            var f = new SlotFixture();
            var run = f.Order.Begin(42, 1);
            const string first = "80|T|42|99|7|1|0";
            Assert(f.Apply(first) && f.Order.Finish(run), "Original slot is retained.");
            if (parentRebound)
            {
                f.Replay.Release(42);
                AttachmentReplayTestHost.TakeReleased();
                f.Map[99] = 100;
            }
            Assert(!f.Apply(first) && f.Order.IsFaulted(42) && AttachmentReplayTestHost.Calls.Count == 0,
                "A duplicate still in the FIFO or changed parent cannot consume the first slot.");
            Assert(f.Flow.LastError == (parentRebound ? "first-slot-parent-rebound" : "duplicate-first-slot-before-transfer"),
                "The refusal identifies its cause.");
        }
    }

    [Test("RouteAttachment.CoordinatorResetRetiresMissingSlotAndRetainsNativeOwnership")]
    private static void RouteAttachmentCoordinatorResetRetiresMissingSlotAndRetainsNativeOwnership()
    {
        var f = new SlotFixture();
        var run = f.Order.Begin(42, 1);
        const string first = "80|T|42|99|7|1|0";
        Assert(f.Apply(first), "First slot admitted.");
        f.Flow.Reset();
        AttachmentReplayTestHost.ClearPresentationQueues();
        Assert(f.Flow.ResetAbandoned == 1 && f.Order.Pending(42) == null && f.Order.IsFaulted(42),
            "Reset retires the lost FIFO obligation with a named fault.");
        Assert(f.Order.HasRuns(42) && run.Cancelled && !f.Apply(first), "Reset never invents a native return or replays the lost slot.");
        f.Flow.Reset();
        Assert(f.Flow.ResetAbandoned == 1 && f.Order.Finish(run), "Repeated reset remains explicit; only actual return ends ownership.");
        Assert(f.Flow.HoldingAnimations(42), "The abandoned baseline stays visibly fail-stopped.");
        var fresh = new SlotFixture();
        Assert(fresh.Apply("0|T|42|99|7|1|0"), "A fresh quiescent module may receive the full replacement baseline.");
    }

    [Test("RouteAttachment.CoordinatorRefusesCapAndSnapshotDuringActiveNativeWork")]
    private static void RouteAttachmentCoordinatorRefusesCapAndSnapshotDuringActiveNativeWork()
    {
        var f = new SlotFixture(0);
        f.Order.Begin(42, 1);
        Assert(!f.Apply("80|T|42|99|7|1|0") && f.Order.IsFaulted(42) && f.Order.Pending(42) == null,
            "Silent FIFO cap refusal is a visible fault, never an invented admitted fence.");
        Assert(AttachmentReplayTestHost.Dropped == 1 && AttachmentReplayTestHost.Calls.Count == 0, "Refused attachment never executes.");
        f = new SlotFixture();
        f.Order.Begin(42, 1);
        Assert(!f.Apply("0|T|42|99|7|1|0") && f.Flow.LastError == "snapshot-slot-requires-native-quiescence",
            "Nonunique baseline rows cannot serve as deferred first-slot identities.");
    }

    [Test("RouteAttachment.CoordinatorNeverStopsWalkingParentForProp")]
    private static void RouteAttachmentCoordinatorNeverStopsWalkingParentForProp()
    {
        var f = new SlotFixture();
        var parent = f.Order.Begin(99, 1);
        f.Map[50] = 50;
        Assert(f.Apply("80|T|50|99|7|1|0") && !parent.Cancelled && f.Stops.Count == 0,
            "A nonrouting prop may attach to its walking parent without cancelling the parent's native route.");
    }

    [Test("RouteAttachment.ModuleReplacementRefusesBothHeldAndReleasedDebt")]
    private static void RouteAttachmentModuleReplacementRefusesBothHeldAndReleasedDebt()
    {
        var f = new SlotFixture();
        f.Replay.RequireEmptyQueues();
        Assert(f.Replay.Hold(42, "80|T|42|99|7|1|0"), "A retained FIFO line exists.");
        for (var stage = 0; stage < 2; stage++)
        {
            var refused = false;
            try { f.Replay.RequireEmptyQueues(); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused, "Queued route debt must refuse module replacement.");
            f.Replay.Release(42);
        }
        AttachmentReplayTestHost.TakeReleased();
        f.Replay.RequireEmptyQueues();
    }
}
