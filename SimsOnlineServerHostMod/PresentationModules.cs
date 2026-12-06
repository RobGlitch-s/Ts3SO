using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnlineServerHost
{
    // A stream line handler in a presentation module: fields of one line (seq|kind|...); true when applied.
    public delegate bool PresentationLineHandler(string[] fields);

    // A converted handler (internal documentation, piece 3): what the line did, Applied, Deferred(dependency),
    // Rejected(reason) or Faulted, in place of a bool the drain counted as applied. A kind registered both ways uses this.
    public delegate ApplyResult PresentationApplyHandler(string[] fields);

    // A line a module takes when it ARRIVES, before the shared line delay (LineDelay.Arrive), with the time it counts as
    // having arrived on the stream's timeline (LineClock.Effective). For a stream of points the module plays back itself
    // a hold later, as the playout buffer does with poses: the record of a walk (Rm). True when the module took it; false
    // leaves the line to the delay and the kind's ordinary handler.
    public delegate bool PresentationArrivalHandler(string[] fields, long atMs);

    // A module's teardown (what it built for the last session goes) and its counters for SACS_REPLAY 00.
    public delegate void PresentationReset();
    public delegate string PresentationReport();

    // A module's work on every replay batch (Walks: stopping walks that outlive the server's, the position mirror).
    public delegate void PresentationTick();

    // A module's walk state for this client's copy of a Sim (local object id), flags: WalkRunning (a client walk runs:
    // the copy's animation and posture lines wait for it), WalkHoldsPlace (the position mirrors leave the copy alone),
    // WalkMoving (it is moving on the server's path now: placements wait).
    public delegate int PresentationWalkState(ulong localSim);

    // A module's attachment-side hold cause for this client's copy of a Sim (local object id): the pending attachment
    // fence's id while the copy's lines wait behind it with no client walk run, else null (CopyRecovery clocks it).
    public delegate string PresentationHoldFence(ulong localSim);

    // The client presentation's reloadable part (scripts/presentation_reload.py, internal documentation). A module is a
    // script assembly with a public static class SimsOnline.Presentation.Module whose Start() registers line handlers by
    // stream kind (Register), a reset (OnReset) and a report (OnReport), using PresentationApi for what the shell owns
    // (object aliases, the presenter). The packaged module (a second S3SA in the mod package) starts with the shell. A
    // reload loads a newer build (its own assembly name: .NET 2 cannot unload, and a repeated name aliases the resident
    // one), resets the old module and the shell's presentation, and switches every kind to the new handlers; the client
    // then rejoins and the late-join history builds the presentation again. Kinds no module claims stay with the shell's
    // built-in replay.
    public static class PresentationModules
    {
        public const string ModuleTypeName = "SimsOnline.Presentation.Module";
        public const string PackagedAssemblyName = "SimsOnlinePresentation";

        private static readonly Dictionary<string, PresentationLineHandler> sHandlers = new Dictionary<string, PresentationLineHandler>();
        private static readonly Dictionary<string, PresentationApplyHandler> sResultHandlers = new Dictionary<string, PresentationApplyHandler>();
        private static readonly Dictionary<string, PresentationArrivalHandler> sArrivalHandlers = new Dictionary<string, PresentationArrivalHandler>();
        private static PresentationReset sReset;
        private static PresentationReport sReport;
        private static PresentationTick sTick;
        private static PresentationWalkState sWalkState;
        private static PresentationHoldFence sHoldFence;
        private static string sModule = "-";
        private static int sLoads;
        private static string sLastError = "-";

        public static void Register(string kind, PresentationLineHandler handler)
        {
            if (kind != null && handler != null)
            {
                sHandlers[kind] = handler;
            }
        }

        public static void RegisterResult(string kind, PresentationApplyHandler handler)
        {
            if (kind != null && handler != null)
            {
                sResultHandlers[kind] = handler;
            }
        }

        public static void RegisterArrival(string kind, PresentationArrivalHandler handler)
        {
            if (kind != null && handler != null)
            {
                sArrivalHandlers[kind] = handler;
            }
        }

        public static void OnReset(PresentationReset reset)
        {
            sReset = reset;
        }

        public static void OnReport(PresentationReport report)
        {
            sReport = report;
        }

        public static void OnTick(PresentationTick tick)
        {
            sTick = tick;
        }

        public static void OnWalkState(PresentationWalkState walkState)
        {
            sWalkState = walkState;
        }

        public static void OnHoldFence(PresentationHoldFence holdFence)
        {
            sHoldFence = holdFence;
        }

        // null when no module says so (a module from before the fence clock, or no fence holds the copy).
        internal static string HoldFence(ulong localSim)
        {
            try
            {
                return sHoldFence == null ? null : sHoldFence(localSim);
            }
            catch (Exception ex)
            {
                sLastError = "holdFence:" + ex.GetType().Name;
                return null;
            }
        }

        public const int WalkRunning = 1;
        public const int WalkHoldsPlace = 2;
        public const int WalkMoving = 4;

        internal static bool HasWalks
        {
            get { return sWalkState != null; }
        }

        internal static int WalkState(ulong localSim)
        {
            try
            {
                return sWalkState == null ? 0 : sWalkState(localSim);
            }
            catch (Exception ex)
            {
                sLastError = "walkState:" + ex.GetType().Name;
                return 0;
            }
        }

        internal static void Tick()
        {
            try
            {
                if (sTick != null)
                {
                    sTick();
                }
            }
            catch (Exception ex)
            {
                sLastError = "tick:" + ex.GetType().Name + ":" + ex.Message;
            }
        }

        internal static PresentationLineHandler HandlerFor(string kind)
        {
            PresentationLineHandler handler;
            return sHandlers.Count > 0 && sHandlers.TryGetValue(kind, out handler) ? handler : null;
        }

        internal static PresentationApplyHandler ResultHandlerFor(string kind)
        {
            PresentationApplyHandler handler;
            return sResultHandlers.Count > 0 && sResultHandlers.TryGetValue(kind, out handler) ? handler : null;
        }

        internal static PresentationArrivalHandler ArrivalHandlerFor(string kind)
        {
            PresentationArrivalHandler handler;
            return sArrivalHandlers.Count > 0 && kind != null && sArrivalHandlers.TryGetValue(kind, out handler) ? handler : null;
        }

        // Not a stream kind: the shell's own call after it applied a server placement of an object (an Ob line:
        // SetPosition, SetForward, SetTransform, SetRotation), with that line's fields. A module that keeps its own idea
        // of where a copy belongs (Walks: the position mirror) registers a handler for it like for a stream kind, so
        // a module without one and a shell without this call still load each other.
        public const string PlacedKind = "Placed";

        internal static void Placed(string[] fields)
        {
            PresentationLineHandler handler = HandlerFor(PlacedKind);
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(fields);
            }
            catch (Exception ex)
            {
                sLastError = "placed:" + ex.GetType().Name;
            }
        }

        // The active module's teardown (its own state); the shell's ResetPresentation is separate.
        internal static void ResetModule()
        {
            try
            {
                if (sReset != null)
                {
                    sReset();
                }
            }
            catch (Exception ex)
            {
                sLastError = "reset:" + ex.GetType().Name;
            }
        }

        // At startup: the module packaged with the shell, if the package has one.
        internal static string StartPackaged()
        {
            if (sLoads > 0)
            {
                return "module=" + sModule;
            }

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name == PackagedAssemblyName)
                {
                    return Start(assembly);
                }
            }

            return "module=none";
        }

        // A reload: a newer module build, from bytes uploaded to the bridge (DIAG_BLOB).
        internal static string Load(byte[] bytes)
        {
            Assembly assembly;
            try
            {
                assembly = Assembly.Load(bytes);
            }
            catch (Exception ex)
            {
                sLastError = "load:" + ex.GetType().Name + ":" + ex.Message;
                return "error=" + sLastError;
            }

            return Start(assembly);
        }

        private static string Start(Assembly assembly)
        {
            Type type = assembly.GetType(ModuleTypeName);
            MethodInfo start = type == null ? null : type.GetMethod("Start", BindingFlags.Public | BindingFlags.Static);
            if (start == null)
            {
                sLastError = "no " + ModuleTypeName + ".Start() in " + assembly.GetName().Name;
                return "error=" + sLastError;
            }

            // The old module's state goes with it; the shell's presentation is reset by the caller (a rejoin follows).
            ResetModule();
            Dictionary<string, PresentationLineHandler> previous = new Dictionary<string, PresentationLineHandler>(sHandlers);
            Dictionary<string, PresentationApplyHandler> previousResults = new Dictionary<string, PresentationApplyHandler>(sResultHandlers);
            Dictionary<string, PresentationArrivalHandler> previousArrivals = new Dictionary<string, PresentationArrivalHandler>(sArrivalHandlers);
            PresentationReset previousReset = sReset;
            PresentationReport previousReport = sReport;
            PresentationTick previousTick = sTick;
            PresentationWalkState previousWalkState = sWalkState;
            PresentationHoldFence previousHoldFence = sHoldFence;
            sHandlers.Clear();
            sResultHandlers.Clear();
            sArrivalHandlers.Clear();
            sReset = null;
            sReport = null;
            sTick = null;
            sWalkState = null;
            sHoldFence = null;
            try
            {
                start.Invoke(null, null);
            }
            catch (Exception ex)
            {
                sHandlers.Clear();
                foreach (KeyValuePair<string, PresentationLineHandler> entry in previous)
                {
                    sHandlers[entry.Key] = entry.Value; // a module that fails to start leaves the last one in place
                }

                sResultHandlers.Clear();
                foreach (KeyValuePair<string, PresentationApplyHandler> entry in previousResults)
                {
                    sResultHandlers[entry.Key] = entry.Value;
                }

                sArrivalHandlers.Clear();
                foreach (KeyValuePair<string, PresentationArrivalHandler> entry in previousArrivals)
                {
                    sArrivalHandlers[entry.Key] = entry.Value;
                }

                sReset = previousReset;
                sReport = previousReport;
                sTick = previousTick;
                sWalkState = previousWalkState;
                sHoldFence = previousHoldFence;

                Exception inner = ex.InnerException ?? ex;
                sLastError = "start:" + inner.GetType().Name + ":" + inner.Message;
                return "error=" + sLastError;
            }

            sModule = assembly.GetName().Name;
            sLoads++;
            List<string> kinds = new List<string>(sHandlers.Keys);
            foreach (string resultKind in sResultHandlers.Keys)
            {
                if (!sHandlers.ContainsKey(resultKind))
                {
                    kinds.Add(resultKind);
                }
            }

            kinds.Sort(StringComparer.Ordinal);
            return "module=" + sModule + ";kinds=" + string.Join(",", kinds.ToArray());
        }

        internal static string Report()
        {
            string report = "-";
            try
            {
                if (sReport != null)
                {
                    report = sReport();
                }
            }
            catch (Exception ex)
            {
                report = "report-error:" + ex.GetType().Name;
            }

            return "module=" + sModule + "/loads:" + sLoads.ToString(CultureInfo.InvariantCulture) + "/kinds:" + CountKinds().ToString(CultureInfo.InvariantCulture)
                + "/lastError:" + sLastError.Replace(';', ',').Replace('|', '/') + "/" + report;
        }

        private static int CountKinds()
        {
            int count = sHandlers.Count;
            foreach (string key in sResultHandlers.Keys)
            {
                if (!sHandlers.ContainsKey(key))
                {
                    count++;
                }
            }

            return count;
        }
    }

    // Makes a copy walk's puppet route (Walks.NewCopyRoute) for PresentationApi.LayCopyRoute.
    public delegate Route CopyRouteSource();

    // What a presentation module may use of the shell. Grows as kinds move into the module; keep it small and stable.
    public static class PresentationApi
    {
        // The copy's root motion (SimLink native 21, ROOT_MOTION): off (true) or back on. SimLink's answer: 0 off, 1000 on,
        // negative an error (ServerHostMain.RootMotion.cs); -100 when this game's SimLink has no RootMotion. Newer than
        // the oldest shell a module may be reloaded into: a module calls it only behind a guard.
        public static int RootMotion(ulong localSim, bool off)
        {
            return ServerHostMain.RootMotionSwitch(localSim, off ? 1 : 0);
        }

        // Truthful apply results (sync-rework piece 3, lane B): a line a module answered Deferred has now landed, so its
        // entity's applied watermark on that channel moves up to stamp (the line's seq, field 0; the entity is the server
        // id, field 2). Newer than the oldest shell a module may be reloaded into: a module calls it only behind a guard.
        public static void AppliedLater(string channel, ulong serverId, long stamp)
        {
            ServerHostMain.NoteAppliedLater(channel, serverId, stamp);
        }

        // Whether a pass over every copy's place runs at this batch end: true for the first batch of a simulator update
        // only (UpdatePass.cs). targets: how many copies the pass walks over, for the status line.
        public static bool MirrorPassDue(int targets)
        {
            return ServerHostMain.MirrorPassDue(targets);
        }

        // The step a module is in, for the task watchdog's report when a batch apply does not return.
        public static void Stage(string stage)
        {
            ServerHostMain.SetReplayStage(stage);
        }

        // This client's object for a server object id (its copy, or the same object under the same id).
        // The shared line delay every delayed line waits (LineDelay.DelayMs): what a module that takes lines on arrival
        // (RegisterArrival) waits before it shows them, so they line up with everything else.
        public static double LineDelayMs
        {
            get { return LineDelay.DelayMs; }
        }

        // The stream's own time: the newest clock line this client has read, in the server's milliseconds (0: none).
        public static long StreamMs
        {
            get { return LineClock.StreamMs; }
        }

        // The server Sim left the stream (Sl): the shell drops a visible state still parked for it (ParkedSimStates).
        public static void SimLeftStream(ulong serverSim)
        {
            ServerHostMain.SimLeftStream(serverSim);
        }

        public static ObjectGuid ReplayObject(ulong serverId)
        {
            return ServerHostMain.ReplayObjectForModules(serverId);
        }

        // Pair a server object this client has no object for with this client's own object (an inventory item the server
        // made at runtime): ReplayObject maps it from then on. False when either side is already mapped.
        public static bool MatchObject(ulong serverId, ObjectGuid local)
        {
            return ServerHostMain.MatchItemForModules(serverId, local);
        }

        // The fork's PresenterHook type when presenter mode is on (its display fields and delegates), else null.
        public static Type PresenterHook()
        {
            return ServerHostMain.PresenterHookForModules();
        }

        public static bool PresenterOn()
        {
            return ServerHostMain.PresenterOn();
        }

        // A puppet the server has stood up: its copy takes the standing posture (presenter mode).
        public static void StandPuppet(ulong localSim)
        {
            ServerHostMain.PresenterApplyForModules(localSim, "StandingPosture");
        }

        // The copy's own machines left dead by the replay (standing idle, the route bridge, the facial idle) start again.
        // Its one caller is the module's client walk (Walks.RunClientRoutes), so the label is set here, in the shell: a
        // module built against a new overload would fail its whole walk method on an older shell (presentation_reload).
        public static void RepairOwnMachines(ObjectGuid localSim)
        {
            string context = SacsRecorder.LocalContext;
            SacsRecorder.LocalContext = RepairLabel.Walk;
            try
            {
                ServerHostMain.RepairOwnMachines(localSim);
            }
            finally
            {
                SacsRecorder.LocalContext = context;
            }
        }

        public static bool RepairOrphanedSocializingPosture(Sim localSim)
        {
            return ServerHostMain.RepairOrphanedSocializingPosture(localSim);
        }

        // The stream lines held behind this copy's walk (its animation, posture and stop lines) play now, in order.
        public static void ReleaseHeldLines(ulong localSim)
        {
            ServerHostMain.ReleaseHeldLines(localSim);
        }

        // Bounded native-task recovery (internal documentation, piece 2; the shell's CopyRecoveryHost). The module's
        // walks report each run's native task and its return; the shell holds the lifecycle and the held lines.
        // A client walk's runner task was registered (its simulator task id, the id RouteTaskCensus reads).
        public static void RecoveryWalkStarted(ulong localSim, ulong taskId)
        {
            ServerHostMain.RecoveryWalkStarted(localSim, taskId);
        }

        // The runner's finally, inside the native task: lastRun when no other run of this copy is out. Releases the
        // copy's held lines then (collapsed when the return confirmed a stopped walk), in place of ReleaseHeldLines.
        public static void RecoveryRunnerReturned(ulong localSim, ulong taskId, bool lastRun)
        {
            ServerHostMain.RecoveryRunnerReturned(localSim, taskId, lastRun);
        }

        // The server's Sim ended the walk this copy is walking (Rte / Rx).
        public static void RecoveryServerWalkEnded(ulong localSim)
        {
            ServerHostMain.RecoveryServerWalkEnded(localSim);
        }

        // A route attachment fault was set on this copy (RouteAttachmentOrder.Fault): a rebaseline is owed.
        public static void RecoveryOwnerFaulted(ulong localSim)
        {
            ServerHostMain.RecoveryOwnerFaulted(localSim);
        }

        // The copies with a recovery record; Update each one once per update.
        public static ulong[] RecoverySims()
        {
            return ServerHostMain.RecoverySims();
        }

        public const int RecoveryNone = 0;
        public const int RecoveryStop = 1;       // ask the copy's walk to stop, through the module's one stop path
        public const int RecoveryRebaseline = 2; // RecoveryRelease, place the copy, then RecoveryRebaselined

        public static int RecoveryUpdate(ulong localSim)
        {
            return ServerHostMain.RecoveryUpdate(localSim);
        }

        // The rebaseline's release: the copy's held lines collapsed, then released in their kept order.
        public static void RecoveryRelease(ulong localSim)
        {
            ServerHostMain.ReleaseHeldLinesCollapsed(localSim);
        }

        // The rebaseline is applied. True when the copy's route attachment fault may be cleared now.
        public static bool RecoveryRebaselined(ulong localSim)
        {
            return ServerHostMain.RecoveryRebaselined(localSim);
        }

        // recovery=...;faulted=... for the module's walk report.
        public static string RecoveryReport()
        {
            return ServerHostMain.RecoveryReport();
        }

        // The server's Sim (by this client's copy) as its posture lines (Po) last said.
        public static bool ServerSimOnObject(ulong localSim)
        {
            return ServerHostMain.ServerSimInContainerPosture(localSim);
        }

        // On a seat with a containment slot: the fork's seat settle puts the copy on that slot.
        public static bool ServerSimOnSeat(ulong localSim)
        {
            return ServerHostMain.ServerSimOnSeat(localSim);
        }

        public static bool ServerSimStanding(ulong localSim)
        {
            return ServerHostMain.ServerSimIsStanding(localSim);
        }

        public static bool ServerSimRecentlyPostured(ulong localSim)
        {
            return ServerHostMain.RecentlyPostured(localSim);
        }

        // When the stream last moved one of this copy's interaction machines (an E or R line on a driver the replay
        // acquired, not the copy's own idles); DateTime.MinValue when never.
        public static DateTime StreamAnimatedUtc(ulong localSim)
        {
            return ServerHostMain.StreamAnimatedUtc(localSim);
        }

        // When the stream last moved one of this copy's non-idle posture/interaction machines (excluding idle/facial_idle).
        public static DateTime StreamPostureClipUtc(ulong localSim)
        {
            return ServerHostMain.StreamPostureClipUtc(localSim);
        }

        // When this copy's late-join history last began (its seq-0 StopAllAnimation); DateTime.MinValue when never.
        public static DateTime JoinResetUtc(ulong localSim)
        {
            return ServerHostMain.JoinResetUtc(localSim);
        }

        // The stream positions this copy (Pz): the snapshot position mirror leaves it alone for a while.
        public static void MarkStreamPositioned(ulong localSim)
        {
            ServerHostMain.MarkStreamPositioned(localSim);
        }

        // The mod path running now, for the recorders and the motion watch ("mirror Pz", "walk end snap"); null = the game.
        public static string LocalContext
        {
            get { return SacsRecorder.LocalContext; }
            set { SacsRecorder.LocalContext = value; }
        }

        // An event on a watched object (scripts/motion_watch.py).
        public static void Note(ulong obj, string what)
        {
            MotionWatch.Note(obj, what);
        }

        // Whether Note keeps an event for this object now: a costly note is built only then.
        public static bool Watching(ulong obj)
        {
            return MotionWatch.Watching(obj);
        }

        // The copy's recovery record for a note: state, fence id or "-", cause, and whether the fence clock is on.
        public static string RecoveryState(ulong localSim)
        {
            return ServerHostMain.RecoveryState(localSim);
        }

        // Per-copy reconciliation (internal documentation, piece 4; the shell's CopyReconcileHost). Newer than the
        // oldest shell a module may be reloaded into: the module calls these only through Presentation/Reconcile.cs's
        // Shell class, so an older shell turns the probe off instead of failing the walk stage.
        // The step code ReconcileObserve returns: rung (low 4 bits), field (next 4 bits), place (bit 8). 0: none.
        public const int ReconcileRungReapply = 1;
        public const int ReconcileRungResync = 2;
        public const int ReconcileRungRebaseline = 3;
        public const int ReconcileRungFenceRelease = 4;
        public const int ReconcileRungFenceApply = 5;
        public const int ReconcileFieldRoute = 0;
        public const int ReconcileFieldRouteBehind = 1;
        public const int ReconcileFieldPosition = 2;
        public const int ReconcileFieldParent = 3;
        public const int ReconcileFieldPosture = 4;
        public const int ReconcileFieldFacing = 5;
        public const int ReconcileFieldOutfit = 6;
        public const int ReconcilePlace = 1 << 8;

        // Copies other than player Sims the probe may read this tick (reconcile.budget); -1: the reconciler is off.
        public static int ReconcileBudget()
        {
            return ServerHostMain.ReconcileBudget();
        }

        // One read of a copy against the server's view of it at presentation time; the step to run now (0: none).
        public static int ReconcileObserve(ulong localSim, ulong serverId, long tick, bool exists, float x, float z, float forwardX,
            float forwardZ, string posture, ulong parentLocal, string slot, bool clientWalk, bool routing, bool seated, bool onObject,
            bool postureClip, bool attachmentRuns, string fenceId, float placedM, string placeContext, long portalLegMs, int outfit)
        {
            return ServerHostMain.ReconcileObserve(localSim, serverId, tick, exists, x, z, forwardX, forwardZ, posture, parentLocal, slot,
                clientWalk, routing, seated, onObject, postureClip, attachmentRuns, fenceId, placedM, placeContext, portalLegMs, outfit);
        }

        // The module ran the step ReconcileObserve gave (done) or could not; a failed route walk makes the next a placement.
        public static void ReconcileRepaired(ulong serverId, bool done)
        {
            ServerHostMain.ReconcileRepaired(serverId, done);
        }

        // The server's place and facing at presentation time for this Sim; false when none is known.
        public static bool ReconcileTarget(ulong serverId, out float x, out float z, out float forwardX, out float forwardZ)
        {
            return ServerHostMain.ReconcileTarget(serverId, out x, out z, out forwardX, out forwardZ);
        }

        public static bool ReconcileServerWalking(ulong serverId)
        {
            return ServerHostMain.ReconcileServerWalking(serverId);
        }

        // The server's newest T, Tx, B or U line for this Sim ("|"-joined), or null: the fence rule's FenceApply.
        public static string ReconcileSlotLine(ulong serverId)
        {
            return ServerHostMain.ReconcileSlotLine(serverId);
        }

        // A held line the fence rule superseded (the skip record, site 7963).
        public static void ReconcileSuperseded(string line)
        {
            ServerHostMain.ReconcileSuperseded(line);
        }

        // The shell's part of the pending step (posture or outfit reapply, rung 2's driver rebuild, rung 3's stop).
        public static bool ReconcileRunShell(ulong localSim, ulong serverId)
        {
            return ServerHostMain.ReconcileRunShell(localSim, serverId);
        }

        // reconcile=...;reconcileDiverged=...;... for the walk report, or "" when off.
        public static string ReconcileReport()
        {
            return ServerHostMain.ReconcileReport();
        }

        // ---- Piece 5 (internal documentation, "streamed-set entry, faulted-copy rebuild and attachment holds") ----
        // Newer than the oldest shell a module may be reloaded into: the module calls these only through a guarded Shell
        // class (as Presentation/Recovery.cs and Presentation/Reconcile.cs do), so an older shell keeps piece 4's rules.

        // The hold rule's rung in the ReconcileObserve step code (piece 5 part 3): apply only the server's newest T or U
        // for a parented copy with no fence (RouteSlotCoordinator.SettleParent), nothing held is dropped.
        public const int ReconcileRungParentSettle = 6;

        // A server id's class in this client's streamed set (StreamedSet): Bound (ReplayObject resolves it), Awaiting
        // (unbound for less than streamed.bind-settle), Absent (unbound past the settle, never bound this session), Lost
        // (unbound now, bound earlier this session). Unknown: the set has no entry for it (no Sim-kind line named it).
        public const int StreamedUnknown = -1;
        public const int StreamedBound = 0;
        public const int StreamedAwaiting = 1;
        public const int StreamedAbsent = 2;
        public const int StreamedLost = 3;

        public static int StreamedClass(ulong serverId)
        {
            return ServerHostMain.StreamedClassForModules(serverId);
        }

        // The server's parent of a Sim at presentation time T (CopyReconcileHost.ServerParent), for the `parented` why.
        // Returns ParentNone (the server's Sim has no parent at T), ParentBound (parentLocal is this client's object for
        // it), ParentAbsent (the streamed set says the parent can never bind), ParentUnbound (not bound yet: awaiting,
        // lost, or not a streamed Sim and not resolved) or ParentUnknown (the view has no slot line for this Sim).
        // parentServer: the server's parent id (0 when none); slot: the server's slot name (null when none).
        public const int ParentUnknown = -1;
        public const int ParentNone = 0;
        public const int ParentBound = 1;
        public const int ParentAbsent = 2;
        public const int ParentUnbound = 3;

        public static int ServerParent(ulong serverId, out ulong parentServer, out ulong parentLocal, out string slot)
        {
            return ServerHostMain.ServerParentForModules(serverId, out parentServer, out parentLocal, out slot);
        }

        // A held or superseded slot line the module drops for a piece 5 reason (skip site 7964): why is "parent-absent"
        // (an absent-parent fence released, its older slot lines superseded) or "rebuild" (an old instance's held lines).
        public static void ReconcileSkipped(string line, string why)
        {
            ServerHostMain.ReconcileSkipped(line, why);
        }

        // The old instance of a rebuilt copy (piece 5 part 2): hidden in place until its task returns. The module's probe,
        // walks and recovery loop leave it alone; it is no server id's copy any more.
        public static bool RebuildRetired(ulong localSim)
        {
            return ServerHostMain.RebuildRetiredForModules(localSim);
        }

        // ---- Piece 6 (internal documentation, "the client authority boundary") ----
        // Newer than the oldest shell a module may be reloaded into: the module calls these only through a guarded Shell
        // class (as Presentation/Recovery.cs does), so in an older shell the trace and the authority report are absent,
        // and the walk code around them runs as before.

        // A copy walk's route laid from the server's path with no search (ServerHostMain.LayCopyRoute): null when laid
        // (route set), else why (route null: no route). make makes the copy's puppet route, only when there is a path.
        public static string LayCopyRoute(ulong localSim, Vector3 start, Vector3 goal, string waypointField, string legsField,
            float goalTolerance, float gapMetres, CopyRouteSource make, out Route route)
        {
            return ServerHostMain.LayCopyRoute(localSim, start, goal, waypointField, legsField, goalTolerance, gapMetres, make, out route);
        }

        // The copy reacted to an obstacle on its own (the route interrupt: ObstacleEncountered, StandAndWait): counted.
        // Tails, portal steps and the snaps by placement context are counted by the shell's CopyReconcile, not here.
        public static void AuthorityReaction(ulong localSim)
        {
            ServerHostMain.AuthorityReaction(localSim);
        }

        // authority=arm:../walks:../... for the walk report (CopyAuthority.Report).
        public static string AuthorityReport()
        {
            return ServerHostMain.AuthorityReport();
        }

        // PlanCensus's copy-walk caller: plan entries other than replans (searches) and replans.
        public static long CopySearches()
        {
            return PlanCensus.CopySearches();
        }

        public static long CopyReplans()
        {
            return PlanCensus.CopyReplans();
        }

        // The follower trace (FollowTrace, shared with card 55's E3/E4; memory only, never written to a file).
        // A copy walk began: serverHandle is Rs field 16, pathField the laid path field as received (field 17 when
        // typedField, else field 9; the shell hashes it, FNV-1a, and reads the legs from a typed field), fallback the
        // named fallback or null.
        public static void TraceWalk(ulong localSim, ulong serverHandle, string pathField, bool typedField, string fallback)
        {
            ServerHostMain.TraceWalk(localSim, serverHandle, pathField, typedField, fallback);
        }

        // One step of the copy's current walk: the game tick, the copy's position, the leg it is on, and the server's
        // position at presentation time T (ReconcileTarget).
        public static void TraceStep(ulong localSim, long tick, float x, float z, int leg, float serverX, float serverZ)
        {
            ServerHostMain.TraceStep(localSim, tick, x, z, leg, serverX, serverZ);
        }

        // The copy's kept walks as the walk-trace verb prints them; positions only when asked. "" when none.
        public static string TraceRead(ulong localSim, bool positions)
        {
            return ServerHostMain.TraceRead(localSim, positions);
        }
    }
}
