using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
#if !CARD55_PURE
using Sims3.Gameplay.Abstracts;
using Sims3.SimIFace;
using Sims3.SimIFace.SACS;
#endif

namespace SimsOnlineServerHost
{
    // PURE C#2 handle/pin/sweep registry for EventQueueRecorder (linked into DedicatedServer.Tests under CARD55_PURE).
    internal static class EventQueueGuardRegistry
    {
        internal const int HandleCapacity = 16384;
        internal delegate bool OwnerAliveCheck(object owner);

        private sealed class PinnedEntry
        {
            internal object Owner;
            internal Delegate Permissive;
            internal Delegate Drop;
        }

        private static readonly object sSync = new object();
        private static readonly Dictionary<uint, bool> sHandles = new Dictionary<uint, bool>();
        private static readonly Queue<uint> sHandleOrder = new Queue<uint>();
        private static readonly Dictionary<uint, PinnedEntry> sPinnedReplay = new Dictionary<uint, PinnedEntry>();

        internal static int HandleCount
        {
            get
            {
                lock (sSync)
                {
                    return sHandles.Count;
                }
            }
        }

        internal static int PinnedCount
        {
            get
            {
                lock (sSync)
                {
                    return sPinnedReplay.Count;
                }
            }
        }

        internal static void RegisterHandle(uint handle)
        {
            if (handle == 0u)
            {
                return;
            }

            lock (sSync)
            {
                if (sHandles.ContainsKey(handle))
                {
                    return;
                }

                while (sHandles.Count >= HandleCapacity && sHandleOrder.Count > 0)
                {
                    sHandles.Remove(sHandleOrder.Dequeue());
                }

                sHandles[handle] = true;
                sHandleOrder.Enqueue(handle);
            }
        }

        internal static void UnregisterHandle(uint handle)
        {
            if (handle == 0u)
            {
                return;
            }

            lock (sSync)
            {
                sHandles.Remove(handle);
            }
        }

        internal static bool ContainsHandle(uint handle)
        {
            if (handle == 0u)
            {
                return false;
            }

            lock (sSync)
            {
                return sHandles.ContainsKey(handle);
            }
        }

        internal static void PinReplayQueue(uint driver, object owner, Delegate permissive, Delegate drop)
        {
            if (driver == 0u || owner == null)
            {
                return;
            }

            PinnedEntry entry = new PinnedEntry();
            entry.Owner = owner;
            entry.Permissive = permissive;
            entry.Drop = drop;
            lock (sSync)
            {
                sPinnedReplay[driver] = entry;
            }
        }

        internal static void UnpinReplayQueue(uint driver)
        {
            if (driver == 0u)
            {
                return;
            }

            lock (sSync)
            {
                sPinnedReplay.Remove(driver);
            }
        }

        internal static bool IsDriverPinned(uint driver)
        {
            if (driver == 0u)
            {
                return false;
            }

            lock (sSync)
            {
                return sPinnedReplay.ContainsKey(driver);
            }
        }

        internal static int SweepDeadPins(OwnerAliveCheck isAlive)
        {
            if (isAlive == null)
            {
                return 0;
            }

            List<uint> snapshotKeys = null;
            List<PinnedEntry> snapshotEntries = null;
            lock (sSync)
            {
                if (sPinnedReplay.Count == 0)
                {
                    return 0;
                }

                snapshotKeys = new List<uint>(sPinnedReplay.Count);
                snapshotEntries = new List<PinnedEntry>(sPinnedReplay.Count);
                foreach (KeyValuePair<uint, PinnedEntry> pair in sPinnedReplay)
                {
                    snapshotKeys.Add(pair.Key);
                    snapshotEntries.Add(pair.Value);
                }
            }

            List<uint> dead = null;
            List<PinnedEntry> deadEntries = null;
            for (int i = 0; i < snapshotKeys.Count; i++)
            {
                PinnedEntry entry = snapshotEntries[i];
                if (entry == null || !isAlive(entry.Owner))
                {
                    if (dead == null)
                    {
                        dead = new List<uint>();
                        deadEntries = new List<PinnedEntry>();
                    }
                    dead.Add(snapshotKeys[i]);
                    deadEntries.Add(entry);
                }
            }

            if (dead == null)
            {
                return 0;
            }

            int removed = 0;
            lock (sSync)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    PinnedEntry current;
                    if (sPinnedReplay.TryGetValue(dead[i], out current) && object.ReferenceEquals(current, deadEntries[i]))
                    {
                        sPinnedReplay.Remove(dead[i]);
                        removed++;
                    }
                }
            }

            return removed;
        }

        internal static bool IsTargetAlive(bool hasTarget, bool isDestroyedGameObject, bool hasProxy, bool proxyValid)
        {
            if (!hasTarget)
            {
                return true;
            }

            if (isDestroyedGameObject)
            {
                return false;
            }

            if (hasProxy && !proxyValid)
            {
                return false;
            }

            return true;
        }

        internal static void Reset()
        {
            lock (sSync)
            {
                sHandles.Clear();
                sHandleOrder.Clear();
                sPinnedReplay.Clear();
            }
        }
    }

#if !CARD55_PURE
    // The SACS event boundary (internal documentation). Every state machine's events reach script through an
    // IEventQueue built from the constructor the engine leaves in AppDomain data ("EventQueueCtor", cached in the internal
    // Sims3.SimIFace.EventQueueHost.sCtorInfo): StateMachineClient.Acquire makes one per driver, and the driver's events
    // (StateEntered, BecameIdle, Interrupted, OneShotStarting/Returning, AnimationDone, the request's Result) arrive in
    // ScriptCore.EventQueue.OnNativeEvent, which calls PermissiveOnEvent first. This subclass of the engine's queue takes
    // PermissiveOnEvent for itself, notes the event (SacsRecorder.RecordEvent: a MotionWatch note while a watch runs), and
    // then calls the script's own handler unchanged, so the game sees every event as before.
    //
    // Why: a request reaches each game at a different point in its clip (2026-10-17, the shower's exit: the copy steps
    // out on its own Loop clip's end, 0-1.8 s after the server's Sim). The request time does not say when a machine
    // actually entered a state; these events do, on both sides.
    //
    // Installed by MotionWatch.Start or while the state catch-up is on (StateCatchUp, tunable sacs.catchup), and
    // uninstalled otherwise (Sync), not at startup: StateMachineClient persists its queue, so a queue of this type would
    // be written into a save. Only the machines acquired meanwhile get one (a save while such a machine is still held
    // needs the mod to load; the dev worlds are not saved after a watch).
    // The client's replay drivers (acquired by the mod, no StateMachineClient) get a queue of their own (Attach), which
    // drops events after noting them.
    internal sealed class EventQueueRecorder : ScriptCore.EventQueue, IEventQueue, IDisposable
    {
        internal static long Created;
        internal static long Events;
        internal static long Attached;

        // The persistent filters a replay driver's queue gets: what a yielding RequestState listens to, without heartbeats, and
        // script events (clip events: an outfit change, a sound, a prop).
        private static readonly uint[] sReplayFilters = ReplayFilters();

        private static uint[] ReplayFilters()
        {
            // Avoid compiler FieldRVA storage beside generated switch dictionaries (TS3 loader corruption).
            uint[] filters = new uint[8];
            filters[0] = 3u; filters[1] = 11u; filters[2] = 10u; filters[3] = 8u;
            filters[4] = 9u; filters[5] = 5u; filters[6] = 1u; filters[7] = 6u;
            return filters;
        }
        private static readonly Dictionary<uint, EventQueueRecorder> sReplayQueues = new Dictionary<uint, EventQueueRecorder>();
        private static readonly OnEventDelegate sDropDelegate = new OnEventDelegate(Drop);

        // The engine's constructor, put back when the watch ends.
        private static ConstructorInfo sOriginal;

        [Persistable(false)]
        private OnEventDelegate mScriptPermissive;

        [Persistable(false)]
        private OnEventDelegate mOwnPermissive;

        [Persistable(false)]
        private readonly uint mHandle;

        [Persistable(false)]
        private bool mDisposed;

        public EventQueueRecorder()
            : this(false)
        {
        }

        private EventQueueRecorder(bool drain)
        {
            Created++;
            try
            {
                mHandle = base.Handle;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                mHandle = 0u;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                mHandle = 0u;
            }

            EventQueueGuardRegistry.RegisterHandle(mHandle);
            mOwnPermissive = new OnEventDelegate(OnAny);
            base.PermissiveOnEvent = mOwnPermissive;
            if (drain)
            {
                base.OnEvent = sDropDelegate;
            }
        }

        ~EventQueueRecorder()
        {
            try
            {
                EventQueueGuardRegistry.UnregisterHandle(mHandle);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        public new void Dispose()
        {
            DisposeInternal();
        }

        void IDisposable.Dispose()
        {
            DisposeInternal();
        }

        private void DisposeInternal()
        {
            if (mDisposed)
            {
                return;
            }

            mDisposed = true;
            EventQueueGuardRegistry.UnregisterHandle(mHandle);
            mScriptPermissive = null;
            mOwnPermissive = null;

            try
            {
                base.PermissiveOnEvent = null;
                base.OnEvent = null;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
            }

            try
            {
                base.Dispose();
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
            }
        }

        // StateMachineClient sets this through IEventQueue (EnableSynchronousEventSupport): kept and called after the note.
        OnEventDelegate IEventQueue.PermissiveOnEvent
        {
            set { mScriptPermissive = mDisposed ? null : value; }
        }

        private static bool IsCallbackTargetAlive(object target)
        {
            if (target == null)
            {
                return true;
            }

            try
            {
                GameObject gameObj = target as GameObject;
                if (gameObj != null)
                {
                    return EventQueueGuardRegistry.IsTargetAlive(true, gameObj.HasBeenDestroyed, false, true);
                }

                IScriptProxy proxy = target as IScriptProxy;
                if (proxy != null)
                {
                    ObjectGuid id = proxy.ObjectId;
                    bool valid = id.IsValid && Objects.IsValid(id);
                    GameObject logicObj = valid ? (proxy.Target as GameObject) : null;
                    bool destroyed = logicObj != null && logicObj.HasBeenDestroyed;
                    return EventQueueGuardRegistry.IsTargetAlive(true, destroyed, true, valid);
                }

                return true;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return false;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return false;
            }
        }

        private void OnAny(IEvent evt)
        {
            if (mDisposed || evt == null)
            {
                return;
            }

            try
            {
                Events++;
                uint handle = mHandle;
                if (handle != 0u)
                {
                    SacsRecorder.RecordEvent(handle, evt);
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }

            OnEventDelegate next = mScriptPermissive;
            if (next != null && !mDisposed && IsCallbackTargetAlive(next.Target))
            {
                try
                {
                    next(evt);
                }
                catch (NullReferenceException)
                {
                    SwallowedErrors.Note();
                }
                catch (ObjectDisposedException)
                {
                    SwallowedErrors.Note();
                }
            }
        }

        private static void Drop(IEvent evt)
        {
        }

        internal static bool Owns(uint queueHandle)
        {
            return EventQueueGuardRegistry.ContainsHandle(queueHandle);
        }

        // Installed while a motion watch runs or the state catch-up is on (sacs.catchup: the server streams its machines'
        // StateEntered events, and a client reads its own); the engine's constructor otherwise. Called by MotionWatch at a
        // watch's end and by Tunables when a value changes.
        internal static void Sync()
        {
            if (MotionWatch.Active || StateCatchUp.Mode > 0)
            {
                Install();
            }
            else
            {
                Uninstall();
            }
        }

        private static FieldInfo CtorField()
        {
            Type host = typeof(StateMachineClient).Assembly.GetType("Sims3.SimIFace.EventQueueHost");
            return host == null ? null : host.GetField("sCtorInfo", BindingFlags.NonPublic | BindingFlags.Static);
        }

        internal static bool Installed
        {
            get
            {
                try
                {
                    FieldInfo field = CtorField();
                    ConstructorInfo ctor = field == null ? null : field.GetValue(null) as ConstructorInfo;
                    return ctor != null && ctor.DeclaringType == typeof(EventQueueRecorder);
                }
                catch (Exception)
                {
                    SwallowedErrors.Note();
                    return false;
                }
            }
        }

        // bisect: sacs.event-recorder=0 keeps the engine's own queue (no constructor swap, so no queue of this type
        // and no replay queues), to measure the interpreter crash with and without this recorder. The motion watch then
        // has no SACS event notes. Default 1: unchanged. Set it before the process's first watch: queues made while
        // installed outlive an uninstall, so an "off" arm needs a fresh process (Report's ever:0 at its end proves it).
        private static bool sEverInstalled;

        internal static bool Enabled
        {
            get { return Tunables.Get("sacs.event-recorder", 1.0) >= 0.5; }
        }

        internal static string Install()
        {
            try
            {
                if (!Enabled)
                {
                    Uninstall();
                    return "events=off";
                }

                if (Installed)
                {
                    return "events=on";
                }

                ConstructorInfo ctor = typeof(EventQueueRecorder).GetConstructor(Type.EmptyTypes);
                FieldInfo field = CtorField();
                if (ctor == null || field == null)
                {
                    return "events=unavailable";
                }

                ConstructorInfo original = AppDomain.CurrentDomain.GetData("EventQueueCtor") as ConstructorInfo;
                if (original != null && original.DeclaringType != typeof(EventQueueRecorder))
                {
                    sOriginal = original;
                }

                AppDomain.CurrentDomain.SetData("EventQueueCtor", ctor);
                field.SetValue(null, ctor);
                sEverInstalled = true;
                return "events=on";
            }
            catch (Exception ex)
            {
                return "events=error:" + ex.GetType().Name;
            }
        }

        // The engine's own queue back (the watch ended): machines acquired from now on get a ScriptCore.EventQueue.
        internal static void Uninstall()
        {
            try
            {
                if (!Installed)
                {
                    return;
                }

                ConstructorInfo ctor = sOriginal ?? typeof(ScriptCore.EventQueue).GetConstructor(Type.EmptyTypes);
                FieldInfo field = CtorField();
                if (ctor != null && field != null)
                {
                    AppDomain.CurrentDomain.SetData("EventQueueCtor", ctor);
                    field.SetValue(null, ctor);
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static bool IsReplayQueueAlive(object owner)
        {
            EventQueueRecorder queue = owner as EventQueueRecorder;
            return queue != null && !queue.mDisposed && queue.mHandle != 0u;
        }

        private static void SweepDisposedReplayQueues()
        {
            EventQueueGuardRegistry.SweepDeadPins(new EventQueueGuardRegistry.OwnerAliveCheck(IsReplayQueueAlive));
            if (sReplayQueues.Count == 0)
            {
                return;
            }

            List<uint> dead = null;
            foreach (KeyValuePair<uint, EventQueueRecorder> pair in sReplayQueues)
            {
                if (!IsReplayQueueAlive(pair.Value))
                {
                    if (dead == null)
                    {
                        dead = new List<uint>();
                    }
                    dead.Add(pair.Key);
                }
            }

            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    EventQueueRecorder stale;
                    if (sReplayQueues.TryGetValue(dead[i], out stale))
                    {
                        sReplayQueues.Remove(dead[i]);
                        EventQueueGuardRegistry.UnpinReplayQueue(dead[i]);
                        if (stale != null)
                        {
                            stale.Dispose();
                        }
                    }
                }
            }
        }

        // A client replay driver (acquired by the mod, so no StateMachineClient and no queue): its own queue, so its events
        // are noted like the server's. Only while installed (a watch started).
        internal static void Attach(ISacsProxy proxy, uint driver)
        {
            EventQueueRecorder queue = null;
            try
            {
                SweepDisposedReplayQueues();
                if (proxy == null || driver == 0u || !Installed || sReplayQueues.ContainsKey(driver) || sReplayQueues.Count >= 512)
                {
                    return;
                }

                queue = new EventQueueRecorder(true);
                if (queue.mHandle == 0u)
                {
                    queue.Dispose();
                    return;
                }

                EventQueueGuardRegistry.PinReplayQueue(driver, queue, queue.mOwnPermissive, sDropDelegate);
                proxy.SetEventQueue(driver, queue.mHandle);
                for (int i = 0; i < sReplayFilters.Length; i++)
                {
                    proxy.UpdateEventFilter(driver, 0u, sReplayFilters[i], 0u, EventKeyOperation.kEKOAddPersistent);
                }

                sReplayQueues[driver] = queue;
                queue = null;
                Attached++;
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
                EventQueueGuardRegistry.UnpinReplayQueue(driver);
                if (queue != null)
                {
                    queue.Dispose();
                }
            }
        }

        // After the replay driver is released.
        internal static void Detach(uint driver)
        {
            try
            {
                EventQueueGuardRegistry.UnpinReplayQueue(driver);
                EventQueueRecorder queue;
                if (sReplayQueues.TryGetValue(driver, out queue))
                {
                    sReplayQueues.Remove(driver);
                    if (queue != null)
                    {
                        queue.Dispose();
                    }
                }

                SweepDisposedReplayQueues();
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "installed:" + (Installed ? "1" : "0") + ",enabled:" + (Enabled ? "1" : "0") + ",ever:" + (sEverInstalled ? "1" : "0") + ",queues:" + Created.ToString(c) + ",events:" + Events.ToString(c)
                + ",replayQueues:" + sReplayQueues.Count.ToString(c) + "/" + Attached.ToString(c);
        }

        // The same counters as one SACS_RECORDER status field in its name=value form, which scenarios.py arms parses
        // (arms_lib.parse_status keeps only name=value pairs): eventRecorder=on|off (installed), then enabled, ever,
        // queues, events, replayQueues. Gates read e.g. end.server.eventRecorder.ever.
        internal static string StatusField()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "eventRecorder=" + (Installed ? "on" : "off") + ",enabled=" + (Enabled ? "1" : "0") + ",ever=" + (sEverInstalled ? "1" : "0")
                + ",queues=" + Created.ToString(c) + ",events=" + Events.ToString(c)
                + ",replayQueues=" + sReplayQueues.Count.ToString(c) + "/" + Attached.ToString(c);
        }
    }
#endif
}
