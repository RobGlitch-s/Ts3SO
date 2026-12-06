using System;
using System.Threading;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private sealed class FakeTarget
    {
        public bool Alive = true;
        public void Callback() { }
    }

    private delegate void NoArgDelegate();

    [Test("FreedObjectGuard.ObjectsGuardForwardAndRecord")]
    private static void TestObjectsGuardForwardAndRecord()
    {
        Assert(ObjectsGuard.CanForward(true, true, true), "valid inner with valid guid should forward");
        Assert(!ObjectsGuard.CanForward(false, true, true), "missing inner must not forward");
        Assert(!ObjectsGuard.CanForward(true, false, true), "invalid guid must not forward");
        Assert(!ObjectsGuard.CanForward(true, true, false), "invalid inner object must not forward");

        Assert(ObjectsGuard.ShouldRecord(true, true, false), "live valid object should record");
        Assert(!ObjectsGuard.ShouldRecord(true, true, true), "HasBeenDestroyed object must not record");
        Assert(!ObjectsGuard.ShouldRecord(false, true, false), "invalid guid must not record");
        Assert(!ObjectsGuard.ShouldRecord(true, false, false), "invalid inner object must not record");

        Assert(
            ObjectsGuard.TryParseRecordedObjectId("Ob|123456|0|1|2|3|4|5|6", out ulong parsed) && parsed == 123456UL,
            "should parse valid Ob| record id");
        Assert(!ObjectsGuard.TryParseRecordedObjectId("Ob|0|0|1", out _), "should reject zero id");
        Assert(!ObjectsGuard.TryParseRecordedObjectId("Wd|99|0|1", out _), "should reject non-Ob line");
        Assert(!ObjectsGuard.TryParseRecordedObjectId("", out _), "should reject empty line");
    }

    [Test("FreedObjectGuard.EventQueueHandleBoundsAndSweep")]
    private static void TestEventQueueHandleBoundsAndSweep()
    {
        EventQueueGuardRegistry.Reset();
        try
        {
            for (uint i = 1; i <= (uint)EventQueueGuardRegistry.HandleCapacity + 16; i++)
            {
                EventQueueGuardRegistry.RegisterHandle(i);
            }

            Assert(
                EventQueueGuardRegistry.HandleCount == EventQueueGuardRegistry.HandleCapacity,
                "handle table must remain bounded at HandleCapacity");
            Assert(!EventQueueGuardRegistry.ContainsHandle(1u), "oldest handles must be evicted FIFO");
            Assert(
                EventQueueGuardRegistry.ContainsHandle((uint)EventQueueGuardRegistry.HandleCapacity + 16u),
                "newest handle must remain tracked");

            EventQueueGuardRegistry.UnregisterHandle((uint)EventQueueGuardRegistry.HandleCapacity + 16u);
            Assert(
                !EventQueueGuardRegistry.ContainsHandle((uint)EventQueueGuardRegistry.HandleCapacity + 16u),
                "unregistered handle must be removed");

            var liveOwner = new FakeTarget { Alive = true };
            var disposedOwner = new FakeTarget { Alive = false };
            NoArgDelegate d1 = liveOwner.Callback;
            NoArgDelegate d2 = disposedOwner.Callback;

            EventQueueGuardRegistry.PinReplayQueue(10u, liveOwner, d1, d1);
            EventQueueGuardRegistry.PinReplayQueue(20u, disposedOwner, d2, d2);
            Assert(EventQueueGuardRegistry.PinnedCount == 2, "both replay drivers should be pinned");
            Assert(EventQueueGuardRegistry.IsDriverPinned(10u) && EventQueueGuardRegistry.IsDriverPinned(20u),
                "pinned lookup should reflect active drivers");

            int swept = EventQueueGuardRegistry.SweepDeadPins(delegate(object owner)
            {
                return owner is FakeTarget ft && ft.Alive;
            });
            Assert(swept == 1, "sweep should remove exactly 1 disposed replay queue pin");
            Assert(EventQueueGuardRegistry.PinnedCount == 1, "live replay queue pin must remain");
            Assert(EventQueueGuardRegistry.IsDriverPinned(10u), "live driver should stay pinned");
            Assert(!EventQueueGuardRegistry.IsDriverPinned(20u), "disposed driver should be unpinned");

            EventQueueGuardRegistry.UnpinReplayQueue(10u);
            Assert(EventQueueGuardRegistry.PinnedCount == 0, "unpin should clear remaining driver");

            Assert(
                EventQueueGuardRegistry.IsTargetAlive(true, false, true, true),
                "live target with valid proxy should be alive");
            Assert(
                EventQueueGuardRegistry.IsTargetAlive(false, false, false, false),
                "static delegate (null target) must be treated as alive");
            Assert(
                !EventQueueGuardRegistry.IsTargetAlive(true, true, true, true),
                "destroyed GameObject target must not be alive");
            Assert(
                !EventQueueGuardRegistry.IsTargetAlive(true, false, true, false),
                "target with invalid IScriptProxy must not be alive");
        }
        finally
        {
            EventQueueGuardRegistry.Reset();
        }
    }

    [Test("FreedObjectGuard.WorldCallbackPinAndTransientLifecycle")]
    private static void TestWorldCallbackPinAndTransientLifecycle()
    {
        WorldCallbackPinRegistry.Reset();
        try
        {
            var liveTarget = new FakeTarget { Alive = true };
            var deadTarget = new FakeTarget { Alive = false };
            NoArgDelegate liveHandler = liveTarget.Callback;
            NoArgDelegate deadHandler = deadTarget.Callback;
            NoArgDelegate staticHandler = TestObjectsGuardForwardAndRecord;

            Assert(
                WorldCallbackPinRegistry.Pin(1, liveHandler, delegate(object t) { return t is FakeTarget ft && ft.Alive; }),
                "live target callback should pin");
            Assert(
                WorldCallbackPinRegistry.Pin(1, liveHandler, delegate(object t) { return t is FakeTarget ft && ft.Alive; }),
                "duplicate live callback should succeed without growing table");
            Assert(
                !WorldCallbackPinRegistry.Pin(2, deadHandler, delegate(object t) { return t is FakeTarget ft && ft.Alive; }),
                "dead target callback must be rejected on pin");
            Assert(WorldCallbackPinRegistry.Pin(3, staticHandler), "static callback should pin");
            Assert(WorldCallbackPinRegistry.PinnedCount == 2, "expected 2 unique pinned callbacks");
            Assert(WorldCallbackPinRegistry.IsPinned(1, liveHandler), "live handler must be pinned");
            Assert(!WorldCallbackPinRegistry.IsPinned(2, deadHandler), "dead handler must not be pinned");
            Assert(WorldCallbackPinRegistry.IsPinned(3, staticHandler), "static handler must be pinned");

            liveTarget.Alive = false;
            int swept = WorldCallbackPinRegistry.SweepDead(delegate(object t)
            {
                return t == null || (t is FakeTarget ft && ft.Alive);
            });
            Assert(swept == 1, "sweep should remove destroyed instance target while keeping static callback");
            Assert(!WorldCallbackPinRegistry.IsPinned(1, liveHandler), "swept handler should be removed");
            Assert(WorldCallbackPinRegistry.IsPinned(3, staticHandler), "static handler must survive sweep");

            int slot = WorldCallbackPinRegistry.BeginTransient(staticHandler);
            Assert(slot >= 0, "transient slot must allocate");
            Assert(WorldCallbackPinRegistry.TransientCount == 1, "transient pin count should be 1");
            WorldCallbackPinRegistry.EndTransient(slot);
            Assert(WorldCallbackPinRegistry.TransientCount == 0, "transient pin count should drop to 0 on EndTransient");
        }
        finally
        {
            WorldCallbackPinRegistry.Reset();
        }
    }

    [Test("FreedObjectGuard.RouteCallbackTableAndOpenRoutePolicy")]
    private static void TestRouteCallbackTableAndOpenRoutePolicy()
    {
        var tableA = new RouteCallbackPinTable();
        var tableB = new RouteCallbackPinTable();
        var target = new FakeTarget { Alive = true };
        NoArgDelegate cb1 = target.Callback;
        NoArgDelegate cond1 = TestObjectsGuardForwardAndRecord;

        tableA.Pin(cb1, cond1);
        tableA.Pin(cb1, cond1);
        Assert(tableA.Count == 1, "duplicate route callback should not add duplicate pin");

        tableA.TransferTo(tableB);
        Assert(tableA.Count == 0, "transfer should clear source callback pins");
        Assert(tableB.Count == 1, "transfer should move pins to destination route");

        tableB.Unpin(cb1);
        Assert(tableB.Count == 0, "unpin should remove callback pin");
        tableB.Pin(cb1, null);
        tableB.Clear();
        Assert(tableB.Count == 0, "clear should drop all pins");

        Assert(RouteGuardPolicy.IsSimAlive(true, true, true, false), "valid non-destroyed Sim should be alive");
        Assert(!RouteGuardPolicy.IsSimAlive(true, true, true, true), "HasBeenDestroyed Sim must not be alive");
        Assert(!RouteGuardPolicy.IsSimAlive(true, false, true, false), "invalid Objects handle Sim must not be alive");
        Assert(RouteGuardPolicy.IsGameObjectAlive(true, true, true, false), "valid non-destroyed object should be alive");
        Assert(!RouteGuardPolicy.IsGameObjectAlive(true, true, true, true), "HasBeenDestroyed object must not be alive");

        Assert(!RouteGuardPolicy.ShouldRetainStoppingRoute(true, false, true), "null stopping route must be pruned");
        Assert(!RouteGuardPolicy.ShouldRetainStoppingRoute(false, true, true), "disposed stopping route must be pruned");
        Assert(!RouteGuardPolicy.ShouldRetainStoppingRoute(false, false, false), "destroyed Sim stopping route must be pruned");
        Assert(RouteGuardPolicy.ShouldRetainStoppingRoute(false, false, true), "live stopping route should stay retained");

        string reason = RouteGuardPolicy.EvaluateOpenRoute(
            true, false, false, true, false, true, false, true, 0L, 1000L, out bool dropWithoutStop);
        Assert(reason == null && dropWithoutStop, "null GC'd route must drop without stop");

        reason = RouteGuardPolicy.EvaluateOpenRoute(
            false, true, true, true, false, true, false, true, 0L, 1000L, out dropWithoutStop);
        Assert(reason == "inactive" && !dropWithoutStop, "disposed sent route must close as inactive");

        reason = RouteGuardPolicy.EvaluateOpenRoute(
            false, false, true, false, false, true, false, true, 0L, 1000L, out dropWithoutStop);
        Assert(reason == "inactive" && !dropWithoutStop, "destroyed Sim route must close as inactive even if active flag lingers");

        reason = RouteGuardPolicy.EvaluateOpenRoute(
            false, false, true, true, true, false, false, false, 100L, 1000L, out dropWithoutStop);
        Assert(reason == "stop" && !dropWithoutStop, "stopping route with non-following Sim should close as stop");

        reason = RouteGuardPolicy.EvaluateOpenRoute(
            false, false, true, true, true, false, false, true, 1500L, 1000L, out dropWithoutStop);
        Assert(reason == "stop" && !dropWithoutStop, "stopping route past StopRestCapMs should close as stop");

        reason = RouteGuardPolicy.EvaluateOpenRoute(
            false, false, true, true, true, false, true, true, 100L, 1000L, out dropWithoutStop);
        Assert(reason == null && !dropWithoutStop, "active between-foot-legs route should remain open");
    }

    [Test("FreedObjectGuard.EventQueueConcurrentHandleAccess")]
    private static void TestEventQueueConcurrentHandleAccess()
    {
        EventQueueGuardRegistry.Reset();
        try
        {
            const int ThreadCount = 4;
            const int Iterations = 4000;
            var startGate = new ManualResetEventSlim(false);
            Exception firstError = null;
            var threads = new Thread[ThreadCount];
            var owner = new FakeTarget { Alive = true };
            NoArgDelegate handler = owner.Callback;

            for (int t = 0; t < ThreadCount; t++)
            {
                int workerId = t;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        startGate.Wait();
                        for (int i = 0; i < Iterations; i++)
                        {
                            uint h = (uint)((i % 512) + 1);
                            if ((workerId & 1) == 0)
                            {
                                EventQueueGuardRegistry.RegisterHandle(h + (uint)(workerId * 1024));
                                EventQueueGuardRegistry.RegisterHandle(h);
                                _ = EventQueueGuardRegistry.ContainsHandle(h);
                                EventQueueGuardRegistry.PinReplayQueue(h, owner, handler, handler);
                                _ = EventQueueGuardRegistry.IsDriverPinned(h);
                            }
                            else
                            {
                                _ = EventQueueGuardRegistry.ContainsHandle(h);
                                EventQueueGuardRegistry.UnregisterHandle(h);
                                if ((i & 31) == 0)
                                {
                                    EventQueueGuardRegistry.SweepDeadPins(o => o is FakeTarget ft && !ft.Alive);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref firstError, ex, null);
                    }
                });
                threads[t].Start();
            }

            startGate.Set();
            for (int t = 0; t < ThreadCount; t++)
            {
                threads[t].Join();
            }

            Assert(firstError == null, $"concurrent handle registry threw: {firstError}");
            Assert(
                EventQueueGuardRegistry.HandleCount <= EventQueueGuardRegistry.HandleCapacity,
                "concurrent handle count exceeded HandleCapacity");
        }
        finally
        {
            EventQueueGuardRegistry.Reset();
        }
    }
}
