using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
#if !CARD55_PURE
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.ObjectComponents;
using Sims3.SimIFace;
#endif

namespace SimsOnlineServerHost
{
    // PURE C#2 callback-pinning table and freed-object sweep policy for RouteRecorder (linked into DedicatedServer.Tests).
    internal sealed class RouteCallbackPinTable
    {
        internal const int MaxCallbacks = 256;

        private sealed class PinPair
        {
            internal Delegate Callback;
            internal Delegate Condition;
        }

        private readonly List<PinPair> mPins = new List<PinPair>();

        internal int Count { get { return mPins.Count; } }

        internal void Pin(Delegate callback, Delegate condition)
        {
            if (callback == null && condition == null)
            {
                return;
            }

            for (int i = 0; i < mPins.Count; i++)
            {
                if (Delegate.Equals(mPins[i].Callback, callback) && Delegate.Equals(mPins[i].Condition, condition))
                {
                    return;
                }
            }

            if (mPins.Count >= MaxCallbacks)
            {
                mPins.RemoveAt(0);
            }

            PinPair pair = new PinPair();
            pair.Callback = callback;
            pair.Condition = condition;
            mPins.Add(pair);
        }

        internal void Unpin(Delegate callback)
        {
            if (callback == null)
            {
                return;
            }

            for (int i = mPins.Count - 1; i >= 0; i--)
            {
                if (Delegate.Equals(mPins[i].Callback, callback))
                {
                    mPins.RemoveAt(i);
                }
            }
        }

        internal void TransferTo(RouteCallbackPinTable target)
        {
            if (target == null || object.ReferenceEquals(target, this))
            {
                return;
            }

            for (int i = 0; i < mPins.Count; i++)
            {
                target.Pin(mPins[i].Callback, mPins[i].Condition);
            }

            mPins.Clear();
        }

        internal void Clear()
        {
            mPins.Clear();
        }
    }

    internal static class RouteGuardPolicy
    {
        internal static bool IsSimAlive(bool guidValid, bool objectsValid, bool simFound, bool hasBeenDestroyed)
        {
            return guidValid && objectsValid && simFound && !hasBeenDestroyed;
        }

        internal static bool IsGameObjectAlive(bool guidValid, bool objectsValid, bool objFound, bool hasBeenDestroyed)
        {
            return guidValid && objectsValid && objFound && !hasBeenDestroyed;
        }

        internal static bool ShouldRetainStoppingRoute(bool routeNull, bool routeDisposed, bool simAlive)
        {
            return !routeNull && !routeDisposed && simAlive;
        }

        // A route whose goal is under minDistance from its Sim does not move it: the Sim turns in place (a social's turn
        // to face, the visit greeting's resident turning to the visitor). It opens like a walk, so its root is sampled
        // (Rm) until EvaluateOpenRoute ends it, but sends no Rs or Rx: the copy has no walk to start or end.
        internal static bool TurnsInPlace(float goalDistance, float minDistance)
        {
            return goalDistance < minDistance;
        }

        internal static string EvaluateOpenRoute(
            bool routeNull,
            bool routeDisposed,
            bool routeSent,
            bool simAlive,
            bool stopping,
            bool routeActive,
            bool betweenFootLegs,
            bool stillFollowing,
            long elapsedStopMs,
            long stopRestCapMs,
            out bool dropWithoutStop)
        {
            if (routeNull)
            {
                dropWithoutStop = true;
                return null;
            }

            if (routeDisposed)
            {
                dropWithoutStop = !routeSent;
                return routeSent ? "inactive" : null;
            }

            if (!simAlive)
            {
                dropWithoutStop = false;
                return "inactive";
            }

            dropWithoutStop = false;
            if (stopping)
            {
                return (!stillFollowing || elapsedStopMs > stopRestCapMs) ? "stop" : null;
            }

            if (!routeActive)
            {
                return betweenFootLegs ? null : "inactive";
            }

            return stillFollowing ? null : "arrived";
        }
    }

#if !CARD55_PURE
    // The motion boundary (docs/architecture-deep-dive/boundary-seams.md). Every walk in the game is a Sims3.SimIFace.Route, built from
    // the constructor the engine leaves in AppDomain data ("RouteCtor", cached in Route.sCtorInfo), and starts moving in
    // Route.Start(RouteAnimationSpec, RouteStartFlags): the path is planned by then, and the spec is the walk style. On the
    // server this subclass of the engine's ScriptCore.Route records, for a route a Sim follows:
    //   Rs|sim|goalX|goalY|goalZ|tag|destSlot|destObj|waypoints|startMs|style|age|gender|species|flags|route   (Start)
    //   Ru|sim|style|age|gender|species|route                                                               (walk style)
    //   Rh|sim|x|y|z|route|stopMs|mode|moved|leftBefore|leftAfter|sinceMs|sinceTicks                          (Stop taken)
    //   Rx|sim|x|y|z|route|endMs|fx|fz|by|stopMode|stopAccepted|stopMs                                       (end)
    // The first fields are the route stream's Rt/Rte, so a client walks the server's path the way it did, now from the
    // moment the server's Sim starts moving and in its walk style; nothing polls the gameplay route actions. A route
    // that does not move the Sim (under RouteMinDistance) is not sent as a walk: it is the Sim turning in place, open
    // for RouteMotionRecorder's Rm sampling from its start to its end (OpenTurn).
    internal sealed class RouteRecorder : ScriptCore.Route
    {
        // STOPGAP(boundary-recording): route-min-distance a short walk is not sent as a walk (only its turn in place, sampled as Rm); send every route.
        private const float RouteMinDistance = 0.3f;
        internal static long Starts;
        internal static long Turns;
        internal static long TurnEnds;
        internal static long Stops;
        internal static long StyleChanges;
        internal static long StopCalls;
        internal static long StopsRefused;

        private bool mSent;
        private bool mDisposed;
        private uint mCachedHandle;
        private ulong mSim;
        private int mLeg; // the leg the motion watch notes (route_fields): Starts on this Route before this one (RouteLegIndex)
        private int mStartsOnRoute; // every Start on this Route instance; never reset by a stop or an Rx
        private Vector3 mStartPosition; // where the Sim was when the walk started
        // When it started (ms, the Rs line's startMs; SimClock ticks): Rh's offset into the walk (WalkHaltTiming).
        private long mStartMs;
        private long mStartTicks;
        // The last Stop call on this walk: the game's StopMode (-1: none), whether the route took it, and when (ms).
        private bool mStopping;
        private int mStopMode = -1;
        private bool mStopAccepted;
        private long mStopMs;
        private ulong mPrivateRequest;
        private uint mAgeGenderFlags;
        // A route that does not move its Sim, open from its start to its end (OpenTurn): sampled, no Rs, Rh, Ru or Rx.
        private bool mTurnOnly;
        private readonly RouteCallbackPinTable mCallbackPins = new RouteCallbackPinTable();
        // A stopped walk still routing this long after its Stop ends where its Sim is (the slowest rest seen: 0.9 s).
        private const long StopRestCapMs = 3000L;

        public RouteRecorder()
        {
            mCachedHandle = SafeBaseHandle();
        }

        public RouteRecorder(IScriptProxy simObj, uint ageGenderFlags)
            : base(simObj, ageGenderFlags)
        {
            mAgeGenderFlags = ageGenderFlags;
            mCachedHandle = SafeBaseHandle();
        }

        private uint SafeBaseHandle()
        {
            if (mDisposed)
            {
                return mCachedHandle;
            }

            try
            {
                uint handle = base.Handle;
                if (handle != 0u)
                {
                    mCachedHandle = handle;
                }
                return handle != 0u ? handle : mCachedHandle;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return mCachedHandle;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return mCachedHandle;
            }
        }

        private static bool SafeObjectsIsValid(ObjectGuid id)
        {
            if (!id.IsValid)
            {
                return false;
            }

            try
            {
                return Objects.IsValid(id);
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

        private static Sim SafeLookupSim(ulong simId)
        {
            return simId == 0uL ? null : SafeLookupSim(new ObjectGuid(simId));
        }

        private static Sim SafeLookupSim(ObjectGuid id)
        {
            bool guidValid = id.IsValid;
            bool objectsValid = guidValid && SafeObjectsIsValid(id);
            if (!objectsValid)
            {
                return null;
            }

            try
            {
                Sim sim = id.ObjectFromId<Sim>();
                return RouteGuardPolicy.IsSimAlive(guidValid, objectsValid, sim != null, sim != null && sim.HasBeenDestroyed) ? sim : null;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return null;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return null;
            }
        }

        private static GameObject SafeLookupGameObject(ObjectGuid id)
        {
            bool guidValid = id.IsValid;
            bool objectsValid = guidValid && SafeObjectsIsValid(id);
            if (!objectsValid)
            {
                return null;
            }

            try
            {
                GameObject obj = id.ObjectFromId<GameObject>();
                return RouteGuardPolicy.IsGameObjectAlive(guidValid, objectsValid, obj != null, obj != null && obj.HasBeenDestroyed) ? obj : null;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return null;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return null;
            }
        }

        private static bool IsDestroyedManagedObject(ObjectGuid id)
        {
            if (!id.IsValid)
            {
                return true;
            }

            try
            {
                GameObject obj = id.ObjectFromId<GameObject>();
                return obj != null && obj.HasBeenDestroyed;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return true;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return true;
            }
        }

        private static InteractionInstance SafeCurrentInteraction(Sim follower)
        {
            if (follower == null || follower.HasBeenDestroyed)
            {
                return null;
            }

            try
            {
                if (follower.InteractionQueue == null)
                {
                    return null;
                }
                return follower.InteractionQueue.GetCurrentInteraction();
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return null;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return null;
            }
        }

        private static FieldInfo CtorField()
        {
            return typeof(Sims3.SimIFace.Route).GetField("sCtorInfo", BindingFlags.NonPublic | BindingFlags.Static);
        }

        internal static bool Installed
        {
            get
            {
                try
                {
                    FieldInfo field = CtorField();
                    ConstructorInfo ctor = field == null ? null : field.GetValue(null) as ConstructorInfo;
                    return ctor != null && ctor.DeclaringType == typeof(RouteRecorder);
                }
                catch (Exception)
                {
                    SwallowedErrors.Note();
                    return false;
                }
            }
        }

        internal static string Install()
        {
            try
            {
                if (Installed)
                {
                    return "route=on";
                }

                ConstructorInfo ctor = typeof(RouteRecorder).GetConstructor(new Type[] { typeof(IScriptProxy), typeof(uint) });
                FieldInfo field = CtorField();
                if (ctor == null || field == null)
                {
                    return "route=unavailable";
                }

                AppDomain.CurrentDomain.SetData("RouteCtor", ctor);
                field.SetValue(null, ctor);
                return "route=on";
            }
            catch (Exception ex)
            {
                return "route=error:" + ex.GetType().Name;
            }
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "installed:" + (Installed ? "1" : "0") + ",starts:" + Starts.ToString(c) + ",turns:" + Turns.ToString(c) + ",turnEnds:" + TurnEnds.ToString(c) + ",stops:" + Stops.ToString(c) + ",styles:" + StyleChanges.ToString(c)
                + ",stopCalls:" + StopCalls.ToString(c) + ",stopsRefused:" + StopsRefused.ToString(c)
                + ",objectRoutes:" + sObjectPoses.Count.ToString(c) + ",objectPoses:" + sObjectPoses.Emitted.ToString(c)
                + ",objectPoseOverflow:" + sObjectPoses.Overflow.ToString(c) + ",objectPoseErrors:" + sObjectPoses.Errors.ToString(c)
                + (RustRoutePlan.Enabled ? "," + RustRoutePlan.Report() : "")
                + ",plans:" + PlanCensus.Report().Replace(',', '+').Replace(':', '=').Replace('/', '.');
        }

        // card 55: the four plan entries (the only managed callers of the route-plan ICALLs). With the switch off
        // (SACS_RECORDER rust-route-on not sent: the default) each is the engine's own, unchanged. With it on, a Sim's route
        // whose point goal has a Rust plan (RustRoutePlan.Take) is laid down as that plan's points and never searched;
        // anything else is the native search, counted by its reason (RustRoutePlan.Report).
        public override RoutePlanResult Plan()
        {
            if (mDisposed)
            {
                return new RoutePlanResult();
            }

            RoutePlanResult rust;
            if (LaidGuard(out rust))
            {
                return rust;
            }

            if (TryRustPlan(RustRoutePlan.EntryPlan, false, Vector3.Zero, out rust))
            {
                return rust;
            }

            if (ClientGameGate(RustRoutePlan.EntryPlan, out rust))
            {
                return rust;
            }

            long began = PlanCensus.Begin();
            bool cleared = ClearObstacleReplan();
            RoutePlanResult planned;
            try
            {
                planned = base.Plan();
            }
            finally
            {
                RestoreObstacleReplan(cleared);
            }

            NoteSearch(began, RustRoutePlan.EntryPlan, planned, false, Vector3.Zero, cleared);
            return planned;
        }

        public override RoutePlanResult PlanFromPoint(Vector3 startPosition)
        {
            if (mDisposed)
            {
                return new RoutePlanResult();
            }

            RoutePlanResult rust;
            if (LaidGuard(out rust))
            {
                return rust;
            }

            if (TryRustPlan(RustRoutePlan.EntryPlanFromPoint, true, startPosition, out rust))
            {
                return rust;
            }

            if (ClientGameGate(RustRoutePlan.EntryPlanFromPoint, out rust))
            {
                return rust;
            }

            long began = PlanCensus.Begin();
            bool cleared = ClearObstacleReplan();
            RoutePlanResult planned;
            try
            {
                planned = base.PlanFromPoint(startPosition);
            }
            finally
            {
                RestoreObstacleReplan(cleared);
            }

            NoteSearch(began, RustRoutePlan.EntryPlanFromPoint, planned, true, startPosition, cleared);
            return planned;
        }

        public override RoutePlanResult Replan()
        {
            if (mDisposed)
            {
                return new RoutePlanResult();
            }

            RoutePlanResult rust;
            if (LaidGuard(out rust))
            {
                return rust;
            }

            if (TryRustPlan(RustRoutePlan.EntryReplan, false, Vector3.Zero, out rust))
            {
                return rust;
            }

            if (ClientGameGate(RustRoutePlan.EntryReplan, out rust))
            {
                return rust;
            }

            long began = PlanCensus.Begin();
            bool cleared = ClearObstacleReplan();
            RoutePlanResult planned;
            try
            {
                planned = base.Replan();
            }
            finally
            {
                RestoreObstacleReplan(cleared);
            }

            NoteSearch(began, RustRoutePlan.EntryReplan, planned, false, Vector3.Zero, cleared);
            return planned;
        }

        public override RoutePlanResult ReplanFromPoint(Vector3 fromPt)
        {
            if (mDisposed)
            {
                return new RoutePlanResult();
            }

            RoutePlanResult rust;
            if (LaidGuard(out rust))
            {
                return rust;
            }

            if (TryRustPlan(RustRoutePlan.EntryReplanFromPoint, true, fromPt, out rust))
            {
                return rust;
            }

            if (ClientGameGate(RustRoutePlan.EntryReplanFromPoint, out rust))
            {
                return rust;
            }

            long began = PlanCensus.Begin();
            bool cleared = ClearObstacleReplan();
            RoutePlanResult planned;
            try
            {
                planned = base.ReplanFromPoint(fromPt);
            }
            finally
            {
                RestoreObstacleReplan(cleared);
            }

            NoteSearch(began, RustRoutePlan.EntryReplanFromPoint, planned, true, fromPt, cleared);
            return planned;
        }

        // Stage 1, game side (sync research 2026-11-16): a client's own game must not plan for a Sim the server owns; its
        // copy moves by the stream (and its copy walks, which are not gated). With client.game-plan-gate above 0 such a
        // search is refused here as FailedBecausePlannerAborted, before any native work, and counted (PlanCensus gated).
        // Only on a client in the enforce authority mode, only for a Sim it does not own, only a search from the Sim's own
        // position (Plan, Replan) while the Sim has a current interaction. Off by default.
        // For the census: the Sim's current interaction (or "none") and the nearest game callers of this search.
        private static string GameAsker(ulong sim)
        {
            Sim follower = SafeLookupSim(sim);
            InteractionInstance head = SafeCurrentInteraction(follower);
            return (head == null ? "none" : head.GetType().Name) + "@" + MotionWatch.Callers(4);
        }

        private bool ClientGameGate(int entry, out RoutePlanResult result)
        {
            result = PlanResult;
            try
            {
                if (!ServerHostMain.IsClientRole || ExecutionFromNonSimTaskIsSafe || Tunables.Get("client.game-plan-gate", 0f) <= 0f)
                {
                    return false;
                }

                // A search from another point is a query (routability, placement), never a walk the Sim starts.
                if (entry != RustRoutePlan.EntryPlan && entry != RustRoutePlan.EntryReplan)
                {
                    return false;
                }

                ulong sim = SimFollower();
                if (sim == 0uL || !ServerHostMain.ClientMayGate(sim))
                {
                    return false;
                }

                // With no current interaction the asker is a game system (the stuck check, a reset's placement, a turn):
                // refusing it makes the game think the Sim is stuck and reset it (boot claude-v18k), so it plans.
                Sim follower = SafeLookupSim(sim);
                if (SafeCurrentInteraction(follower) == null)
                {
                    return false;
                }

                RoutePlanResult refused = PlanResult;
                refused.mType = RoutePlanResultType.FailedBecausePlannerAborted;
                PlanResult = refused;
                result = refused;
                PlanCensus.Gated(entry);
                PlanCensus.Why("gated@" + GameAsker(sim));
                return true;
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw;
                }

                SwallowedErrors.Note();
                return false;
            }
        }

        // A native search just ran (PlanCensus, measurement M1 of the 2026-11-16 sync research): its length and its
        // caller. A copy walk's route is the one Walks.NewCopyRoute made; it alone sets ExecutionFromNonSimTaskIsSafe.
        // Every search counts for its Sim (RoutePlanCensus); a slow one (plan.census-slow-ms) is kept as a row with its
        // start and destination places, route options, result, blocker and car state, and is noted in the motion watch
        // when its Sim is watched (2026-11-18 route census). Counting only; never throws.
        private void NoteSearch(long began, int entry, RoutePlanResult planned, bool hasStart, Vector3 start, bool cleared)
        {
            try
            {
                bool copyWalk = ExecutionFromNonSimTaskIsSafe;
                bool succeeded = planned.Succeeded();
                long ms = PlanCensus.End(began, entry, copyWalk, succeeded);
                if (entry == RustRoutePlan.EntryReplan || entry == RustRoutePlan.EntryReplanFromPoint)
                {
                    PlanCensus.Replan(copyWalk, entry, MotionWatch.Callers(3));
                }

                ulong sim = SimFollower();
                Sim follower = SafeLookupSim(sim);
                string why = "";
                if (!copyWalk)
                {
                    why = "object";
                    if (follower != null)
                    {
                        InteractionInstance head = SafeCurrentInteraction(follower);
                        why = head == null ? "none@" + MotionWatch.Callers(4) : head.GetType().Name;
                    }

                    PlanCensus.Why(why);
                }

                bool slow = ms >= PlanCensus.SlowMs;
                string fullName = follower != null && !follower.HasBeenDestroyed && follower.FullName != null
                    ? follower.FullName.Replace(' ', '_') : null;
                PlanCensus.Census.Plan(sim, fullName, !succeeded, slow);
                if (!slow)
                {
                    return;
                }

                string name = "object";
                if (sim != 0uL)
                {
                    name = fullName ?? sim.ToString(CultureInfo.InvariantCulture);
                }

                if (why.Length > 0)
                {
                    name += "~" + why;
                }

                RoutePlanRow row = new RoutePlanRow();
                row.AtTicks = DateTime.UtcNow.Ticks;
                row.Ms = ms;
                row.Entry = entry;
                row.CopyWalk = copyWalk;
                row.Sim = sim;
                row.Name = name;
                row.Result = planned.mType.ToString();
                row.ObstacleCleared = cleared;
                FillSlowRow(row, planned, follower, hasStart, start, cleared);
                PlanCensus.Census.Slow(row);
                if (sim != 0uL)
                {
                    MotionWatch.Note(sim, "plan-slow " + row.Format());
                }
            }
            catch (Exception)
            {
                PlanCensus.Error();
            }
        }

        // The route options a slow row names (RoutePlanRow.Options): EnablePlanningAsCar, BeginAsCar,
        // ReplanToFindObstacleWhenPathPlanFails, MakeDynamicObjectAdjustments, BlockedByDynamicFootprints.
        private static readonly RouteOption[] sRowOptions = new RouteOption[]
        {
            RouteOption.EnablePlanningAsCar, RouteOption.BeginAsCar, RouteOption.ReplanToFindObstacleWhenPathPlanFails,
            RouteOption.MakeDynamicObjectAdjustments, RouteOption.BlockedByDynamicFootprints,
        };

        // The slow row's places, options, blocker and car state, read after the search. Each part stands alone: one
        // that fails leaves its field "-".
        private void FillSlowRow(RoutePlanRow row, RoutePlanResult planned, Sim follower, bool hasStart, Vector3 start, bool cleared)
        {
            bool liveFollower = follower != null && !follower.HasBeenDestroyed;
            try
            {
                if (hasStart || liveFollower)
                {
                    row.From = PlaceOf(hasStart ? start : follower.Position);
                }

                Vector3 dest;
                if (!mDisposed && GetDestPoint(out dest))
                {
                    row.To = PlaceOf(dest);
                }
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw;
                }

                SwallowedErrors.Note();
            }

            try
            {
                long bits = 0L;
                for (int i = 0; !mDisposed && i < sRowOptions.Length; i++)
                {
                    if (GetOption(sRowOptions[i]))
                    {
                        bits |= (long)sRowOptions[i];
                    }
                }

                // The switch cleared the obstacle replan for the search and put it back after: the row shows the
                // options the game asked for, and obs=cleared says what the search ran with.
                row.Options = cleared ? bits | ObstacleReplan.OptionBit : bits;
                row.Blocker = planned.mBlockerType.ToString() + ":" + planned.mBlockerObjectId.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw;
                }

                SwallowedErrors.Note();
            }

            try
            {
                if (liveFollower && !follower.HasBeenDestroyed)
                {
                    GameObject parentObj = follower.Parent as GameObject;
                    bool inVehicle = (parentObj == null || !parentObj.HasBeenDestroyed)
                        && follower.Parent is Sims3.Gameplay.Objects.Vehicles.Vehicle;
                    row.Car = (inVehicle ? "1:" : "0:") + (follower.Posture != null ? follower.Posture.GetType().Name : "none");
                }
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw;
                }

                SwallowedErrors.Note();
            }
        }

        private static string PlaceOf(Vector3 point)
        {
            LotLocation location = LotLocation.Invalid;
            ulong lot = World.GetLotLocation(point, ref location);
            return RoutePlanCensus.Place(point.x, point.y, point.z, lot, location.mRoom, location.mLevel);
        }

        // The obstacle-replan switch (ObstacleReplan, route.server-obstacle-replan): on the server game, with the switch
        // at 0, a Sim route that asks for ReplanToFindObstacleWhenPathPlanFails plans without it. True when it was
        // cleared; RestoreObstacleReplan puts it back after the search. At the default (1) no engine call is made.
        private bool ClearObstacleReplan()
        {
            try
            {
                bool server = ServerHostMain.IsServerRole;
                bool copyWalk = ExecutionFromNonSimTaskIsSafe;
                double value = PlanCensus.ObstacleSwitch;
                if (!ObstacleReplan.Armed(server, copyWalk, value))
                {
                    return false;
                }

                bool simRoute = SimFollower() != 0uL;
                bool optionSet = simRoute && GetOption(RouteOption.ReplanToFindObstacleWhenPathPlanFails);
                if (!ObstacleReplan.Clears(server, copyWalk, value, simRoute, optionSet))
                {
                    return false;
                }

                SetOption(RouteOption.ReplanToFindObstacleWhenPathPlanFails, false);
                PlanCensus.Census.NoteCleared();
                return true;
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw;
                }

                SwallowedErrors.Note();
                return false;
            }
        }

        private void RestoreObstacleReplan(bool cleared)
        {
            if (!cleared)
            {
                return;
            }

            try
            {
                SetOption(RouteOption.ReplanToFindObstacleWhenPathPlanFails, true);
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw;
                }

                SwallowedErrors.Note();
            }
        }

        // ---- A copy walk's laid route (2026-12-06, docs/design/client-walks-without-search.md) ----------------------
        // A client's copy walk is the server's path laid here, at the RouteCtor seam, with no search: CopyRoutePath decides
        // the pieces from the Rs line's fields 17 and 9, this layer puts them down the G1b way (InsertCustomPathAtIndex for
        // a walking path, each of the server's door or stair paths typed as the server had it: PortalPath), then replans off
        // and the plan result Succeeded. DoRoute walks it and never plans (RoutingComponent.cs:519-548). A search asked of
        // a laid route later (a replan, an interaction's own Plan) is refused at the four plan entries: the laid plan
        // answers it, counted in LaidSearches (authority=.../laidSearches:n).
        private bool mLaid;
        private static long sLaidSearches;

        internal static long LaidSearches
        {
            get { return sLaidSearches; }
        }

        private bool LaidGuard(out RoutePlanResult result)
        {
            result = PlanResult;
            if (!mLaid)
            {
                return false;
            }

            sLaidSearches++;
            return true;
        }

        // The layer CopyRoutePath.Build lays this route through. serverToLocal maps the server's portal object ids.
        internal ICopyRouteLayer CopyLayer(CopyObjectMap serverToLocal)
        {
            return new LaidLayer(this, serverToLocal);
        }

        internal delegate ObjectGuid CopyObjectMap(ulong serverId);

        private static Vector3 At(double[] p)
        {
            return new Vector3((float)p[0], (float)p[1], (float)p[2]);
        }

        private sealed class LaidLayer : ICopyRouteLayer
        {
            private const float EntryMetres = 0.10f; // the laid portal path starts where the server's did
            private readonly RouteRecorder mRoute;
            private readonly CopyObjectMap mMap;
            private string mWhy = "-";

            internal LaidLayer(RouteRecorder route, CopyObjectMap map)
            {
                mRoute = route;
                mMap = map;
            }

            public string Why
            {
                get { return mWhy; }
            }

            private bool Refuse(string why)
            {
                mWhy = why;
                mRoute.ClearPaths();
                return false;
            }

            public bool Walk(double[] points)
            {
                Vector3[] path = new Vector3[points.Length / 3];
                for (int i = 0; i < path.Length; i++)
                {
                    path[i] = new Vector3((float)points[i * 3], (float)points[i * 3 + 1], (float)points[i * 3 + 2]);
                }

                return mRoute.InsertCustomPathAtIndex(mRoute.GetNumPaths(), path, false, true, PathType.SimPath) || Refuse("walk");
            }

            // One of the server's door or stair paths, laid as the server's route had it: a one-path route made for the
            // same follower holds the path, typed with the door's id and portal start (PathData, as DoPortal types its lane
            // path), and goes in after the paths laid so far (InsertRouteSubPathsAtIndex). The engine's own insert
            // (InsertPortalSubPathAtIndex) gave a door a path of no length on a copy, and a door leg of two paths, so the
            // door action walked nothing (suite 12: 0.00 m on every copy door leg, root motion on or off).
            public bool PortalPath(ulong portalObject, uint type, double[] portalStart, double[] start, double[] end)
            {
                ObjectGuid id = mMap == null ? new ObjectGuid(portalObject) : mMap(portalObject);
                GameObject obj = SafeLookupGameObject(id);
                if (obj == null || obj.PortalComponent == null)
                {
                    return Refuse("portal-gone");
                }

                Sims3.SimIFace.Route one = Sims3.SimIFace.Route.Create(mRoute.Follower, mRoute.FollowerAgeGenderSpecies);
                if (one == null)
                {
                    return Refuse("portal-route");
                }

                PathType pathType = (PathType)type;
                if (!one.InsertCustomPathAtIndex(0u, new Vector3[] { At(start), At(end) }, false, false, pathType) || one.GetNumPaths() != 1u)
                {
                    return Refuse("portal-path");
                }

                PathData data = one.GetPathData(0u);
                data.PathType = pathType;
                data.ObjectId = id;
                data.PortalStartPos = At(portalStart);
                one.SetPathData(ref data);
                uint before = mRoute.GetNumPaths();
                mRoute.InsertRouteSubPathsAtIndex(before, one);
                if (mRoute.GetNumPaths() != before + 1u)
                {
                    return Refuse("portal-insert");
                }

                bool typed = false;
                for (uint i = before; i < mRoute.GetNumPaths(); i++)
                {
                    PathData path = mRoute.GetPathData(i);
                    if (path.PathType == PathType.PortalPath || path.PathType == PathType.PortalTraversalPath)
                    {
                        if (path.ObjectId != id)
                        {
                            return Refuse("portal-identity");
                        }

                        typed = true;
                    }
                    else if (path.PathType != PathType.SimPath)
                    {
                        return Refuse("portal-type");
                    }
                }

                if (!typed)
                {
                    return Refuse("portal-untyped");
                }

                Vector3 inserted = Vector3.Invalid;
                mRoute.GetPathStartPoint(before, ref inserted);
                if ((inserted - At(start)).Length() > EntryMetres)
                {
                    return Refuse("portal-entry");
                }

                return true;
            }

            public bool Finish(double[] goal)
            {
                if (mRoute.GetNumPaths() == 0u)
                {
                    return Refuse("empty");
                }

                mRoute.ReplanAllowed = false;
                RoutePlanResult planned = mRoute.PlanResult;
                planned.mType = RoutePlanResultType.Succeeded;
                planned.mDestination = At(goal);
                mRoute.PlanResult = planned;
                mRoute.mLaid = true;
                return true;
            }
        }

        // The G1b pattern (card 55 section I.1, scratch/InsertCustomRouteProbe.cs): the plan's points as one SimPath, replans off,
        // the plan result set to Succeeded by hand; the Sim's own DoRoute then walks it without the native search. False:
        // the caller runs the native planner. Never throws (a fault falls back to native and is noted).
        private bool TryRustPlan(int entry, bool hasStart, Vector3 start, out RoutePlanResult result)
        {
            result = PlanResult;
            if (!RustRoutePlan.Enabled)
            {
                return false;
            }
            if (RustLiveSimNavBuilder.Active)
            {
                ulong requestId = 0;
                try
                {
                    ulong sim = SimFollower();
                    Vector3 goal;
                    if (sim == 0 || !GetDestPoint(out goal)) return PrivateFailure(out result);
                    if (mPrivateRequest != 0 && GetNumPaths() > 0) { result = PlanResult; return true; }
                    Vector3 from = hasStart ? start : SimPosition(sim);
                    RustPrivateNavigation.Envelope envelope = RustLiveSimNavBuilder.RequestAndWait(sim, from, goal, out requestId);
                    if (envelope == null) return PrivateFailure(out result);
                    if (!RustPrivateNavigation.BuildTypedRoute(envelope, new PrivateBuilder(this))) return PrivateFailure(out result);
                    if (GetNumPaths() == 0)
                    {
                        int[] target = envelope.Legs[envelope.Legs.Length - 1].To;
                        if (!InsertCustomPathAtIndex(0, new Vector3[] { from, Metres(target) }, false, true, PathType.SimPath))
                            return PrivateFailure(out result);
                    }
                    ReplanAllowed = false;
                    RoutePlanResult planned = PlanResult; planned.mType = RoutePlanResultType.Succeeded;
                    PlanResult = planned; result = planned; mSim = sim; mPrivateRequest = requestId;
                    RustLiveSimNavBuilder.BindRoute(requestId, this);
                    RustRoutePlan.Count(entry, RustRoutePlan.UseRust);
                    requestId = 0;
                    return true;
                }
                catch (Exception e)
                {
                    if (RustRoutePlan.MustRethrow(e)) throw;
                    if (e is FormatException && e.Message.StartsWith("UNSUPPORTED_STAIR_", StringComparison.Ordinal))
                        RustLiveSimNavBuilder.StopUnsupportedStair(e.Message);
                    SwallowedErrors.Note();
                    return PrivateFailure(out result);
                }
                finally { if (requestId != 0) RustLiveSimNavBuilder.Cancel(requestId); }
            }

            try
            {
                ulong sim = SimFollower();
                Vector3 goal = Vector3.Zero;
                bool hasGoal = sim != 0uL && GetDestPoint(out goal);
                bool hasPath = hasGoal && GetNumPaths() > 0u;
                float[] plan = hasGoal && !hasPath ? RustRoutePlan.Take(sim, goal.x, goal.z) : null;
                if (plan == null && hasGoal && !hasPath)
                {
                    // Card 55 R3: ask the controller for this walk's plan and yield until it is offered, declined or the
                    // timeout passes. Off a yielding thread RequestAndWait returns null at once (native search, noPlan).
                    Vector3 from = hasStart ? start : SimPosition(sim);
                    plan = RustRoutePlan.RequestAndWait(sim, from.x, from.y, from.z, goal.x, goal.y, goal.z,
                        Tunables.Get("route.rust.wait.seconds", 0.75), YieldEnv.Instance);
                }

                int decision = RustRoutePlan.Decide(true, sim != 0uL, hasGoal, hasPath, plan);
                if (decision == RustRoutePlan.UseRust)
                {
                    Vector3[] points = new Vector3[plan.Length / 3];
                    for (int i = 0; i < points.Length; i++)
                    {
                        points[i] = new Vector3(plan[i * 3], plan[i * 3 + 1], plan[i * 3 + 2]);
                    }

                    if (InsertCustomPathAtIndex(0u, points, false, true, PathType.SimPath))
                    {
                        ReplanAllowed = false;
                        RoutePlanResult planned = PlanResult;
                        planned.mType = RoutePlanResultType.Succeeded;
                        PlanResult = planned;
                        result = planned;
                    }
                    else
                    {
                        decision = RustRoutePlan.FallbackInsertFailed;
                    }
                }

                RustRoutePlan.Count(entry, decision);
                return decision == RustRoutePlan.UseRust;
            }
            catch (Exception e)
            {
                if (RustRoutePlan.MustRethrow(e))
                {
                    throw; // a Sim reset or abort out of Simulator.Sleep: the engine's, not ours to swallow
                }

                SwallowedErrors.Note();
                return false;
            }
        }

        private bool PrivateFailure(out RoutePlanResult result)
        {
            RetirePrivatePlan();
            ClearPaths();
            result = PlanResult; result.mType = RoutePlanResultType.Failed; PlanResult = result;
            return true; // An active trusted attachment never falls through to native Plan*.
        }
        private static Vector3 Metres(int[] cm) { return new Vector3(cm[0] / 100f, cm[1] / 100f, cm[2] / 100f); }
        private sealed class PrivateBuilder : RustPrivateNavigation.IRouteBuilder
        {
            private readonly RouteRecorder mRoute;
            internal PrivateBuilder(RouteRecorder route) { mRoute = route; }
            public bool SubPath(RustPrivateNavigation.Leg leg)
            {
                return mRoute.InsertCustomPathAtIndex(mRoute.GetNumPaths(), new Vector3[] { Metres(leg.From), Metres(leg.To) },
                    false, true, PathType.SimPath);
            }
            public bool Portal(RustPrivateNavigation.Leg approach, RustPrivateNavigation.Leg through, RustPrivateNavigation.Leg exit)
            {
                ObjectGuid id = new ObjectGuid(through.Object);
                GameObject obj = SafeLookupGameObject(id);
                PortalComponent portal = obj == null ? null : obj.PortalComponent;
                if (portal == null) throw new FormatException("portal object unavailable");
                Slot[] pair = portal.GetSlotsForLaneIndex(0);
                if (pair == null || pair.Length != 2 ||
                    !(((uint)pair[0] == through.EntrySlot && (uint)pair[1] == through.ExitSlot) ||
                    ((uint)pair[1] == through.EntrySlot && (uint)pair[0] == through.ExitSlot)))
                    throw new FormatException("portal slots changed");
                Vector3 entry = Slots.GetPositionOfSlot(id, through.EntrySlot, mRoute.mAgeGenderFlags, false);
                Vector3 landing = Slots.GetPositionOfSlot(id, through.ExitSlot, mRoute.mAgeGenderFlags, true);
                if (!mRoute.InsertCustomPathAtIndex(mRoute.GetNumPaths(), new Vector3[] { Metres(approach.From), entry },
                    false, true, PathType.SimPath)) return false;
                uint before = mRoute.GetNumPaths();
                if (!mRoute.InsertPortalSubPathAtIndex(before, id) || mRoute.GetNumPaths() <= before)
                    throw new FormatException(through.PathType == 0x80000001u ? "UNSUPPORTED_STAIR_INSERT_REFUSED" : "portal insertion refused");
                bool typed = false;
                string unsupported = through.PathType == 0x80000001u ? "UNSUPPORTED_STAIR_" : "portal ";
                for (uint i = before; i < mRoute.GetNumPaths(); i++)
                {
                    PathData path = mRoute.GetPathData(i);
                    if (path.PathType == PathType.PortalPath || path.PathType == PathType.PortalTraversalPath)
                    {
                        if (path.ObjectId != id) throw new FormatException(unsupported + "IDENTITY_MISMATCH");
                        typed = true;
                    }
                    else if (path.PathType != PathType.SimPath)
                        throw new FormatException(unsupported + "INSERTED_PATH_TYPE");
                }
                if (!typed) throw new FormatException(through.PathType == 0x80000001u ?
                    "UNSUPPORTED_STAIR_TYPED_PATH_SHAPE" : "portal typed path missing");
                Vector3 insertedEntry = Vector3.Invalid;
                mRoute.GetPathStartPoint(before, ref insertedEntry);
                if ((insertedEntry - entry).Length() > 0.10f) throw new FormatException(unsupported + "ENTRY_MISMATCH");
                return mRoute.InsertCustomPathAtIndex(mRoute.GetNumPaths(), new Vector3[] { landing, Metres(exit.To) },
                    false, true, PathType.SimPath);
            }
        }
        internal bool PrivateFinished
        {
            get
            {
                if (mDisposed)
                {
                    return true;
                }

                try { return !IsActive || !StillFollowing(mSim); }
                catch (NullReferenceException) { SwallowedErrors.Note(); return true; }
                catch (ObjectDisposedException) { SwallowedErrors.Note(); return true; }
            }
        }

        internal void RevokePrivatePlan()
        {
            mPrivateRequest = 0;
            if (!mDisposed)
            {
                try { Stop(StopMode.kStop_Hard); }
                catch (NullReferenceException) { SwallowedErrors.Note(); }
                catch (ObjectDisposedException) { SwallowedErrors.Note(); }
            }
        }

        internal void RetirePrivatePlan()
        {
            ulong id = mPrivateRequest; mPrivateRequest = 0;
            RustLiveSimNavBuilder.Cancel(id);
        }

        public override void RegisterCallback(RouteCallback callback, RouteCallbackType triggerType, RouteCallbackCondition triggerCondition)
        {
            if (mDisposed)
            {
                return;
            }

            mCallbackPins.Pin(callback, triggerCondition);
            try { base.RegisterCallback(callback, triggerType, triggerCondition); }
            catch (NullReferenceException) { SwallowedErrors.Note(); }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); }
        }

        public override void UnregisterCallback(RouteCallback callback)
        {
            mCallbackPins.Unpin(callback);
            if (mDisposed)
            {
                return;
            }

            try { base.UnregisterCallback(callback); }
            catch (NullReferenceException) { SwallowedErrors.Note(); }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); }
        }

        public override void TransferCallbacksTo(Sims3.SimIFace.Route targetRoute)
        {
            if (mDisposed)
            {
                return;
            }

            RouteRecorder target = targetRoute as RouteRecorder;
            if (target != null && !target.mDisposed)
            {
                mCallbackPins.TransferTo(target.mCallbackPins);
            }

            try { base.TransferCallbacksTo(targetRoute); }
            catch (NullReferenceException) { SwallowedErrors.Note(); }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); }
        }

        public override void ClearDestinationList()
        {
            if (mDisposed)
            {
                return;
            }

            base.ClearDestinationList();
        }

        public override void AddDestination(RouteDestination destination)
        {
            if (mDisposed)
            {
                return;
            }

            base.AddDestination(destination);
        }

        private void CleanupOpenAndStopping()
        {
            if (mSim == 0uL)
            {
                return;
            }

            RouteRecorder held;
            if (Stopping.TryGetValue(mSim, out held) && ReferenceEquals(held, this))
            {
                Stopping.Remove(mSim);
            }

            WeakReference open;
            if (Open.TryGetValue(mSim, out open) && ReferenceEquals(open.Target, this))
            {
                Open.Remove(mSim);
            }
        }

        public override void Dispose()
        {
            if (mDisposed)
            {
                return;
            }

            try
            {
                sObjectPoses.Finish(this);
                RetirePrivatePlan();
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }

            mDisposed = true;
            try
            {
                if (mSent)
                {
                    OnStopped("inactive");
                }
                else
                {
                    CleanupOpenAndStopping();
                }

                mCallbackPins.Clear();
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
            finally
            {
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
        }

        // Routes can change followers at a vehicle/subpath boundary. Observe the current
        // native owner, rather than the Sim that originally constructed the route.
        public override IScriptProxy Follower
        {
            get
            {
                if (mDisposed)
                {
                    return null;
                }

                try { return base.Follower; }
                catch (NullReferenceException) { SwallowedErrors.Note(); return null; }
                catch (ObjectDisposedException) { SwallowedErrors.Note(); return null; }
            }
            set
            {
                if (mDisposed)
                {
                    return;
                }

                sObjectPoses.Finish(this);
                base.Follower = value;
                WatchRoutedObject();
            }
        }

        private static readonly RoutedObjectPoseCapture sObjectPoses = new RoutedObjectPoseCapture(128,
            new RoutedObjectPoseCapture.PoseReader(ReadObjectPose), new RoutedObjectPoseCapture.PoseWriter(ObjectsRecorder.RecordObservedTransform));
        private static bool sObjectPoseTask;

        private static bool ReadObjectPose(object source, out ulong owner, out string pose, out bool active)
        {
            owner = 0uL; pose = null; active = false;
            RouteRecorder route = source as RouteRecorder;
            if (route == null || route.mDisposed || !ServerHostMain.IsServerRole || !SacsRecorder.RingEnabled) return false;
            IScriptProxy follower;
            try { follower = route.Follower; }
            catch (NullReferenceException) { SwallowedErrors.Note(); return false; }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); return false; }
            if (follower == null) return false;
            ObjectGuid id;
            try { id = follower.ObjectId; }
            catch (NullReferenceException) { SwallowedErrors.Note(); return false; }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); return false; }
            if (!SafeObjectsIsValid(id) || SafeLookupSim(id) != null || IsDestroyedManagedObject(id)) return false;
            owner = id.Value;
            pose = BoundaryState.CurrentTransform(owner);
            try { active = !route.mDisposed && route.IsActive; }
            catch (NullReferenceException) { SwallowedErrors.Note(); active = false; }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); active = false; }
            return pose != null;
        }

        private void WatchRoutedObject()
        {
            try
            {
                if (mDisposed || !ServerHostMain.IsServerRole || !SacsRecorder.RingEnabled || !ServerHostMain.RouteStreamOn || !IsActive) return;
                IScriptProxy follower = Follower;
                if (follower == null) return;
                ObjectGuid id = follower.ObjectId;
                if (!SafeObjectsIsValid(id) || SafeLookupSim(id) != null || IsDestroyedManagedObject(id)) return;
                if (sObjectPoses.Watch(this) && !sObjectPoseTask)
                {
                    Simulator.AddObject((object)new ObjectPoseTask());
                    sObjectPoseTask = true;
                }
            }
            catch (Exception) { SwallowedErrors.Note(); }
        }

        // Runs in polling and SimLink modes, independently of push-on and push stride.
        private sealed class ObjectPoseTask : Sims3.SimIFace.Task
        {
            public override void Simulate()
            {
                try
                {
                    if (!ServerHostMain.IsServerRole || !SacsRecorder.RingEnabled || !ServerHostMain.RouteStreamOn)
                        sObjectPoses.Clear();
                    else
                        sObjectPoses.Tick();
                }
                catch (Exception)
                {
                    SwallowedErrors.Note();
                    sObjectPoses.Clear();
                }

                if (sObjectPoses.Count == 0)
                {
                    sObjectPoseTask = false;
                    if (ObjectId.IsValid)
                    {
                        Simulator.DestroyObject(ObjectId);
                    }
                }
            }
        }

        // The walk's own events for the motion watch (scripts/motion_watch.py route_fields): a no-op unless a watch is on.
        private void WatchNote(string what)
        {
            WatchNote(mSim, what);
        }

        private static void WatchNote(ulong sim, string what)
        {
            try
            {
                MotionWatch.Note(sim, what);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        private static Vector3 SimPosition(ulong sim)
        {
            Sim s = SafeLookupSim(sim);
            if (s == null)
            {
                return Vector3.Zero;
            }

            try { return s.Position; }
            catch (NullReferenceException) { SwallowedErrors.Note(); return Vector3.Zero; }
            catch (ObjectDisposedException) { SwallowedErrors.Note(); return Vector3.Zero; }
        }

        // The engine side of RustRoutePlan.RequestAndWait: yielding is allowed only inside a Sim task (CheckYieldingContext
        // false never throws), and one yield is Simulator.Sleep(0): run again next scheduler pass.
        internal sealed class YieldEnv : RustRoutePlan.IWaitEnv, RustRoutePlan.IWaitCaller
        {
            public static readonly YieldEnv Instance = new YieldEnv();

            public ulong CallerTask
            {
                get { return Simulator.CurrentTask.Value; }
            }

            public bool CanYield
            {
                get { return Simulator.CheckYieldingContext(false); }
            }

            public DateTime UtcNow
            {
                get { return DateTime.UtcNow; }
            }

            public void Yield()
            {
                Simulator.Sleep(0u);
            }
        }

        // A route's paths as one field: "n: Type start-to-end metres; ..." (the door-leg reading, 2026-12-06). The engine's
        // door action (PortalRouteThroughAction.DoPortal) lays its lane crossing only on a leg with more than two paths,
        // and otherwise walks the paths it has; the server's door legs moved its Sim 1.65 m, the copy's 0 m. This names
        // what each side's leg held.
        private static string PathList(Route route)
        {
            try
            {
                if (route == null)
                {
                    return "-";
                }

                CultureInfo c = CultureInfo.InvariantCulture;
                uint n = route.GetNumPaths();
                System.Text.StringBuilder text = new System.Text.StringBuilder(n.ToString(c) + ":");
                for (uint i = 0; i < n && i < 8u; i++)
                {
                    Vector3 a = Vector3.Invalid;
                    Vector3 b = Vector3.Invalid;
                    route.GetPathStartPoint(i, ref a);
                    route.GetPathEndPoint(i, ref b);
                    text.Append(i == 0 ? " " : "; ").Append(route.GetPathData(i).PathType.ToString()).Append(' ')
                        .Append((b - a).Length().ToString("F2", c));
                }

                return text.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string Spec(RouteAnimationSpec spec)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return spec.mStyleNameHash.ToString(c) + "|" + spec.mAge.ToString(c) + "|" + spec.mGender.ToString(c) + "|" + spec.mSpecies.ToString(c);
        }

        private ulong SimFollower()
        {
            if (mDisposed)
            {
                return 0uL;
            }

            try
            {
                IScriptProxy follower = Follower;
                if (follower == null)
                {
                    return 0uL;
                }

                ObjectGuid id = follower.ObjectId;
                return SafeLookupSim(id) != null ? id.Value : 0uL;
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
                return 0uL;
            }
        }

        // A path the Sim covers on foot: a walk, or a portal it walks or animates through (a door, stairs).
        private static bool FootPath(PathType type)
        {
            return type == PathType.SimPath || type == PathType.PortalPath || type == PathType.PortalTraversalPath;
        }

        // Where the walk this Start begins ends on foot. A route to another lot is a walk to a car, the ride, and a
        // walk from where the car stops: its destination is on the far lot. A copy sent there planned its own walk
        // across the world, left the server's path, ran about 10 m past the boarding point and was stopped and placed
        // back (two-lots-travel-stability, 2026-11-15). The paths before the first one not covered on foot are this
        // walk, and it ends where the last of them ends. A route on foot throughout keeps its destination.
        private Vector3 FootGoal(Vector3 destination)
        {
            try
            {
                uint paths = GetNumPaths();
                for (uint p = 0; p < paths; p++)
                {
                    if (FootPath(GetPathData(p).PathType))
                    {
                        continue;
                    }

                    if (p == 0)
                    {
                        break; // nothing on foot before it
                    }

                    Vector3 end = destination;
                    GetPathEndPoint(p - 1, ref end);
                    return end;
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }

            return destination;
        }

        // Between two legs of one route (a Sim on stairs, or passing a door, between two walks) the native route reads
        // inactive while its Sim still follows it: the walk is not over. Ending it there stopped the copy on the stairs
        // and started the next leg as a new walk, in the wrong style on one client (two-lots-travel-stability,
        // 2026-11-15). It is over when the Sim no longer routes, no path is left, or the next path is not on foot (a car).
        private bool BetweenFootLegs(ulong sim)
        {
            if (mDisposed)
            {
                return false;
            }

            return StillFollowing(sim) && GetNumPaths() > 0 && FootPath(GetPathData(0u).PathType);
        }

        private ulong SafeDestObjectId()
        {
            if (mDisposed)
            {
                return 0uL;
            }

            try
            {
                if (DestObjInvalid)
                {
                    return 0uL;
                }

                IHasScriptProxy destObj = DestObj;
                if (destObj == null)
                {
                    return 0uL;
                }

                GameObject gameObj = destObj as GameObject;
                if (gameObj != null && gameObj.HasBeenDestroyed)
                {
                    return 0uL;
                }

                IScriptProxy proxy = destObj.Proxy;
                if (proxy == null)
                {
                    return 0uL;
                }

                ObjectGuid id = proxy.ObjectId;
                return SafeObjectsIsValid(id) ? id.Value : 0uL;
            }
            catch (NullReferenceException)
            {
                SwallowedErrors.Note();
                return 0uL;
            }
            catch (ObjectDisposedException)
            {
                SwallowedErrors.Note();
                return 0uL;
            }
        }

        private void OnStart(RouteAnimationSpec animSpec, RouteStartFlags flags)
        {
            if (mPrivateRequest != 0) RustLiveSimNavBuilder.Started(mPrivateRequest);
            if (mDisposed)
            {
                return;
            }

            try
            {
                if (!SacsRecorder.RingEnabled || !ServerHostMain.RouteStreamOn)
                {
                    return;
                }

                ulong sim = SimFollower();
                if (sim == 0uL)
                {
                    VehicleRecorder.Start(this);
                    return;
                }

                EndStoppedWalk(sim); // a stopped walk still open ends before the Sim's next walk starts

                RoutePlanResult plan = PlanResult;
                Sim follower = SafeLookupSim(sim);
                Vector3 goal = FootGoal(plan.mDestination);
                if (!plan.Succeeded() || follower == null)
                {
                    return;
                }

                if (RouteGuardPolicy.TurnsInPlace((goal - follower.Position).Length(), RouteMinDistance))
                {
                    OpenTurn(sim);
                    return;
                }

                CultureInfo c = CultureInfo.InvariantCulture;
                ulong destObj = SafeDestObjectId();
                uint handle = SafeBaseHandle();

                mSim = sim;
                mSent = true;
                mTurnOnly = false;
                mStartPosition = follower.Position;
                mStartMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                mStartTicks = Sims3.Gameplay.Utilities.SimClock.CurrentTicks;
                mStopping = false;
                mStopMode = -1;
                mStopAccepted = false;
                mStopMs = 0L;
                Starts++;
                Open[sim] = new WeakReference(this);
                string line = "Rs|" + sim.ToString(c) + "|" + goal.x.ToString("F3", c) + "|" + goal.y.ToString("F3", c) + "|" + goal.z.ToString("F3", c)
                    + "|" + plan.mDestinationTag.ToString(c) + "|" + plan.mDestSlotNameHash.ToString(c) + "|" + destObj.ToString(c)
                    // Field 9 for every walk, to a point, an object or a slot: the segment ends, sampled from the planned
                    // route when they stop short of the goal. Slot walks used to send the bare segment ends, which can stop
                    // metres short (suite 8 carry-paper: 2.9 m before the outdoor bin), and a copy lays no path that ends
                    // off its goal.
                    + "|" + ServerHostMain.FootWaypointsForStream(this, sim, mStartPosition, goal) + "|" + mStartMs.ToString(c)
                    + "|" + Spec(animSpec) + "|" + ((uint)flags).ToString(c) + "|" + handle.ToString(c)
                    + "|" + ServerHostMain.RoutePathsForStream(this);
                SacsRecorder.RingLine(line);
                mLeg = RouteLegIndex.OnStart(mStartsOnRoute);
                mStartsOnRoute++;
                WatchNote("route start leg=" + mLeg.ToString(c) + " style=" + Spec(animSpec) + " paths=" + GetNumPaths().ToString(c)
                    + " [" + PathList(this) + "]");
                BoundaryState.Remember(line, 2); // the walk under way, for a late joiner, until it ends
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // A route that does not move the Sim is the Sim turning in place: a social's turn to face, the visit greeting's
        // resident turning to the visitor. It is open for as long as it runs, like a walk, so RouteMotionRecorder samples
        // the Sim's root every update (Rm: a fixed place, the facing as the follower turns it), and it ends where a walk
        // ends: PublishEnds once the route is inactive or its FollowRouteAction is gone, or Dispose. Never on a timer.
        // No Rs, Rh, Ru or Rx: the copy has no walk to start, stop or end; the client's walk track plays the record's
        // facing for a copy that is not routing.
        // It replaced Rn (the final facing only, when the plan named one), which the client gave to the rest mirror:
        // suite 20261205-222342 social-chat, the copy started no turn until its walk and then turned 60 deg in 27 ms;
        // carry-paper, fridge-snack and shower, 9 turns in place with no facing in the plan and nothing sent.
        private void OpenTurn(ulong sim)
        {
            if (mDisposed)
            {
                return;
            }

            mSim = sim;
            mSent = true;
            mTurnOnly = true;
            mStopping = false;
            mStopMode = -1;
            mStopAccepted = false;
            mStopMs = 0L;
            mStartMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            Turns++;
            Open[sim] = new WeakReference(this);
            RouteMotionRecorder.SampleOne(sim); // where the turn starts from, if the record has not got it yet
            WatchNote("route turn in place");
        }

        public override bool Start(RouteAnimationSpec animSpec, RouteStartFlags routeStartFlags)
        {
            if (mDisposed)
            {
                return false;
            }

            OnStart(animSpec, routeStartFlags);
            bool started = base.Start(animSpec, routeStartFlags);
            if (started) WatchRoutedObject();
            return started;
        }

        public override bool Start(RouteAnimationSpec animSpec, uint[] slaveAnimSpecsPacked, ulong[] slaveRoutingObjects, bool bSlavesRoute, RouteStartFlags routeStartFlags)
        {
            if (mDisposed)
            {
                return false;
            }

            OnStart(animSpec, routeStartFlags);
            bool started = base.Start(animSpec, slaveAnimSpecsPacked, slaveRoutingObjects, bSlavesRoute, routeStartFlags);
            if (started) WatchRoutedObject();
            return started;
        }

        public override void UpdateRouteAnimationSpec(ObjectGuid simObjId, RouteAnimationSpec rSpec)
        {
            if (mDisposed)
            {
                return;
            }

            base.UpdateRouteAnimationSpec(simObjId, rSpec);
            OnStyle(rSpec);
        }

        public override void UpdateRouteAnimationSpec(ObjectGuid simObjId, RouteAnimationSpec rSpec, uint[] slaveAnimSpecsPacked, ulong[] slaveRoutingObjects)
        {
            if (mDisposed)
            {
                return;
            }

            base.UpdateRouteAnimationSpec(simObjId, rSpec, slaveAnimSpecsPacked, slaveRoutingObjects);
            OnStyle(rSpec);
        }

        private void OnStyle(RouteAnimationSpec spec)
        {
            try
            {
                if (!mDisposed && mSent && !mTurnOnly && SacsRecorder.RingEnabled)
                {
                    StyleChanges++;
                    WatchNote("route style leg=" + mLeg.ToString(CultureInfo.InvariantCulture) + " style=" + Spec(spec));
                    SacsRecorder.RingLine("Ru|" + mSim.ToString(CultureInfo.InvariantCulture) + "|" + Spec(spec) + "|" + SafeBaseHandle().ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        public override bool Stop(StopMode stopMode)
        {
            if (mDisposed)
            {
                return false;
            }

            float before = Remaining();
            bool stopped = base.Stop(stopMode);
            mRemainingBefore = before;
            mRemainingAfter = Remaining();
            OnStopCall(stopMode, stopped);
            return stopped;
        }

        // The route's distance left (Route.GetDistanceRemaining), -1 when it cannot say, sent around a Stop call. It does
        // not say where a stopped Sim rests: two-hud 2026-10-21 read 0.667 m before and after every Stop, also 0.29 m
        // into the 0.667 m walk (the planned length, it seems).
        private float Remaining()
        {
            if (mDisposed)
            {
                return -1f;
            }

            try
            {
                return GetDistanceRemaining();
            }
            catch (Exception)
            {
                // Native route handle may be inactive or disposed when querying remaining distance.
                return -1f;
            }
        }

        private float mRemainingBefore = -1f;
        private float mRemainingAfter = -1f;

        // A Sim the game stops does not stand still at the call: two-hud 2026-10-21, the server's Pablo walked on 0.22 m
        // (twice) and 0.53 m to his goal after Stop, so an end line sent at the call put both copies where he never
        // stayed, and they were snapped back about 0.5 m. A stopped walk stays open (held here, so it is not collected
        // first) and PublishEnds sends its end where the Sim comes to rest, with the stop's mode, whether the route took
        // it, and when it came. A refused stop leaves the walk running; its end line still carries the call.
        // How far the Sim walks on depends on where in its walk the stop came (two-hud, a Soft stop from the HUD cancel's
        // exit reason, ScriptAdaptor.RouteExitReasonsAddedCallback): before the first step it played the start clip and
        // stopped 0.22 m on (three runs), after it the Sim walked on to the goal (three runs). So an accepted stop is sent
        // at the call too, for the copy to stop the same way at the same point of its own walk:
        //   Rh|sim|x|y|z|route|stopMs|mode|moved|leftBefore|leftAfter|sinceMs|sinceTicks   (moved: metres from where the walk
        //   began; left: GetDistanceRemaining just before and after the call; since: how far into the walk the call came,
        //   in ms and SimClock ticks, for the copy to stop at the same point of its own walk: WalkHaltTiming)
        private void OnStopCall(StopMode stopMode, bool stopped)
        {
            if (stopped) RetirePrivatePlan();
            try
            {
                if (mDisposed || !mSent || mTurnOnly)
                {
                    return; // a turn in place ends where its route ends (PublishEnds), stopped or not
                }

                StopCalls++;
                if (!stopped)
                {
                    StopsRefused++;
                }

                mStopMode = (int)stopMode;
                mStopAccepted = stopped;
                mStopMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                if (stopped)
                {
                    mStopping = true;
                    Stopping[mSim] = this;
                    if (SacsRecorder.RingEnabled)
                    {
                        Sim follower = SafeLookupSim(mSim);
                        Vector3 at = follower == null ? mStartPosition : follower.Position;
                        CultureInfo c = CultureInfo.InvariantCulture;
                        SacsRecorder.RingLine("Rh|" + mSim.ToString(c) + "|" + at.x.ToString("F3", c) + "|" + at.y.ToString("F3", c) + "|" + at.z.ToString("F3", c)
                            + "|" + SafeBaseHandle().ToString(c) + "|" + mStopMs.ToString(c) + "|" + mStopMode.ToString(c) + "|" + (at - mStartPosition).Length().ToString("F3", c)
                            + "|" + mRemainingBefore.ToString("F3", c) + "|" + mRemainingAfter.ToString("F3", c)
                            + WalkHaltTiming.Fields(mStopMs - mStartMs, Sims3.Gameplay.Utilities.SimClock.CurrentTicks - mStartTicks));
                        WatchNote("route halt leg=" + mLeg.ToString(c) + " mode=" + mStopMode.ToString(c));
                    }
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // The Sim's stopped walk, if one is still open, ends now (where the Sim is): before its next walk's start line.
        private static void EndStoppedWalk(ulong sim)
        {
            RouteRecorder stopped;
            if (Stopping.TryGetValue(sim, out stopped))
            {
                if (stopped == null)
                {
                    Stopping.Remove(sim);
                    return;
                }

                stopped.OnStopped(stopped.mDisposed ? "inactive" : "stop");
            }
        }

        // A walk that ended: stopped and at rest, or arrived (no Stop call). PublishEnds sees both; by: what ended it
        // (stop, inactive, arrived).
        internal void OnStopped(string by)
        {
            RetirePrivatePlan();
            try
            {
                CleanupOpenAndStopping();

                if (!mSent || !SacsRecorder.RingEnabled)
                {
                    return;
                }

                mSent = false;
                mStopping = false;
                if (mTurnOnly)
                {
                    mTurnOnly = false;
                    TurnEnds++;
                    RouteMotionRecorder.SampleOne(mSim); // the turn's last facing
                    WatchNote("route turn end by=" + by);
                    return;
                }

                Stops++;
                BoundaryState.ForgetKey("Rs|" + mSim.ToString(CultureInfo.InvariantCulture));

                RouteMotionRecorder.SampleOne(mSim); // the walk's last pose goes out before its end (Rx)
                Sim follower = SafeLookupSim(mSim);
                Vector3 end = follower == null ? Vector3.Zero : follower.Position;
                Vector3 forward = follower == null ? Vector3.Zero : follower.ForwardVector;
                CultureInfo c = CultureInfo.InvariantCulture;
                // Rx|sim|x|y|z|route|ms|fx|fz|by|stopMode|stopAccepted|stopMs: where and facing which way the server's Sim
                // stopped, what ended it, and the walk's last Stop call (-1|0|0: none).
                SacsRecorder.RingLine("Rx|" + mSim.ToString(c) + "|" + end.x.ToString("F3", c) + "|" + end.y.ToString("F3", c) + "|" + end.z.ToString("F3", c)
                    + "|" + SafeBaseHandle().ToString(c) + "|" + (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond).ToString(c)
                    + "|" + forward.x.ToString("F4", c) + "|" + forward.z.ToString("F4", c) + "|" + by
                    + "|" + mStopMode.ToString(c) + "|" + (mStopAccepted ? "1" : "0") + "|" + mStopMs.ToString(c));
                WatchNote("route end leg=" + mLeg.ToString(c) + " by=" + by);
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }

        // Stopped walks not yet at rest, by Sim (strong: a stopped route can be dropped by the game before its Sim rests).
        private static readonly Dictionary<ulong, RouteRecorder> Stopping = new Dictionary<ulong, RouteRecorder>();

        // Whether the Sim still has a route action (RoutingComponent.IsRouting): false once its FollowRouteAction finished.
        private static bool StillFollowing(ulong simId)
        {
            Sim sim = SafeLookupSim(simId);
            if (sim == null)
            {
                return false;
            }

            try
            {
                RoutingComponent routing = sim.RoutingComponent;
                return routing != null && routing.IsRouting;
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

        // Sims whose recorded walk is still open (Start sent, no end yet; a stopped walk until its Sim rests), by Sim.
        private static readonly Dictionary<ulong, WeakReference> Open = new Dictionary<ulong, WeakReference>();

        // The Sims with an open walk, into `into` (cleared first): RouteMotionRecorder samples them every update.
        internal static void OpenSims(List<ulong> into)
        {
            into.Clear();
            foreach (ulong sim in Open.Keys)
            {
                into.Add(sim);
            }
        }

        private static void SweepStaleStopping()
        {
            if (Stopping.Count == 0)
            {
                return;
            }

            List<RouteRecorder> staleRoutes = null;
            List<ulong> nullSims = null;
            foreach (KeyValuePair<ulong, RouteRecorder> pair in Stopping)
            {
                RouteRecorder held = pair.Value;
                bool simAlive = SafeLookupSim(pair.Key) != null;
                if (!RouteGuardPolicy.ShouldRetainStoppingRoute(held == null, held != null && held.mDisposed, simAlive))
                {
                    if (held == null)
                    {
                        if (nullSims == null) nullSims = new List<ulong>();
                        nullSims.Add(pair.Key);
                    }
                    else
                    {
                        if (staleRoutes == null) staleRoutes = new List<RouteRecorder>();
                        staleRoutes.Add(held);
                    }
                }
            }

            if (nullSims != null)
            {
                for (int i = 0; i < nullSims.Count; i++)
                {
                    Stopping.Remove(nullSims[i]);
                }
            }

            if (staleRoutes != null)
            {
                for (int i = 0; i < staleRoutes.Count; i++)
                {
                    staleRoutes[i].OnStopped("inactive");
                }
            }
        }

        // Every push observe (~250 ms): a walk that arrived ends without a Stop call. It has ended when its route goes
        // inactive, or when its Sim no longer follows a route: the script's FollowRouteAction wakes on arrival, runs
        // PostRoute and is popped, while the native route can stay active for seconds (a dining chair: 4 s into the sit,
        // so a client held the sit behind a walk that was over and then played it 4 s late, compressed).
        // A route collected while open ends too.
        internal static void PublishEnds()
        {
            SweepStaleStopping();
            if (Open.Count == 0)
            {
                return;
            }

            List<RouteRecorder> ended = new List<RouteRecorder>();
            List<string> endedBy = new List<string>();
            List<ulong> lost = new List<ulong>();
            long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            foreach (KeyValuePair<ulong, WeakReference> pair in Open)
            {
                RouteRecorder route = pair.Value.Target as RouteRecorder;
                bool simAlive = SafeLookupSim(pair.Key) != null;
                string by = null;
                bool dropWithoutStop = false;
                try
                {
                    bool routeDisposed = route != null && route.mDisposed;
                    bool routeSent = route != null && route.mSent;
                    bool stopping = route != null && route.mStopping;
                    bool routeActive = route != null && !routeDisposed && route.IsActive;
                    bool stillFollowing = simAlive && StillFollowing(pair.Key);
                    bool betweenFootLegs = route != null && !routeDisposed && !stopping && !routeActive && simAlive && route.BetweenFootLegs(pair.Key);
                    long elapsedStopMs = route != null ? nowMs - route.mStopMs : 0L;

                    by = RouteGuardPolicy.EvaluateOpenRoute(
                        route == null,
                        routeDisposed,
                        routeSent,
                        simAlive,
                        stopping,
                        routeActive,
                        betweenFootLegs,
                        stillFollowing,
                        elapsedStopMs,
                        StopRestCapMs,
                        out dropWithoutStop);
                }
                catch (Exception)
                {
                    SwallowedErrors.Note();
                    by = "inactive";
                }

                if (dropWithoutStop)
                {
                    lost.Add(pair.Key);
                }
                else if (by != null && route != null)
                {
                    ended.Add(route);
                    endedBy.Add(by);
                }
            }

            for (int i = 0; i < ended.Count; i++)
            {
                ended[i].OnStopped(endedBy[i]);
            }

            for (int i = 0; i < lost.Count; i++)
            {
                Open.Remove(lost[i]);
            }
        }
    }
#endif
}
