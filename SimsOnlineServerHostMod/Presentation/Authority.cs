using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Interactions;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // The module's calls into the shell's client authority boundary (internal documentation, piece 6): the shell
    // lays each copy walk's puppet route from the server's path with no search and counts it (CopyAuthority), and
    // FollowTrace keeps the follower trace card 55 reads. Walks does every other native thing.
    //
    // Each call goes through Shell, a separate class, inside a try here, as Recovery and Reconcile do: Mono resolves a
    // whole method when it first runs it, so in a module reloaded into an older shell without these members only Shell's
    // one-line methods fail. The first MissingMethodException (or TypeLoadException) turns the authority off for this
    // module (Available false): Lay answers "shell" with no route (the copy stands and the walk track places it); the
    // trace and the report are absent.
    internal static class Authority
    {
        private static bool sMissing;
        private static long sErrors;
        private static string sLastError = "-";

        internal static bool Available
        {
            get { return !sMissing; }
        }

        internal static long Errors
        {
            get { return sErrors; }
        }

        internal static string LastError
        {
            get { return sLastError; }
        }

        private static void Failed(string what, Exception ex)
        {
            if (ex is MissingMethodException || ex is TypeLoadException || ex is MissingFieldException)
            {
                sMissing = true; // an older shell: no authority for this module
            }

            sErrors++;
            sLastError = what + ":" + ex.GetType().Name;
        }

        // A copy walk's route laid from the server's path (PresentationApi.LayCopyRoute): null when laid (route set), else
        // why (route null). "shell": an older shell without the laid route, no route.
        internal static string Lay(ulong sim, Sims3.SimIFace.Vector3 start, Sims3.SimIFace.Vector3 goal, string waypointField, string legsField,
            float goalTolerance, float gapMetres, CopyRouteSource make, out Sims3.SimIFace.Route route)
        {
            route = null;
            EnsureClientIsolation(false);
            if (sMissing)
            {
                return "shell";
            }

            try { return Shell.Lay(sim, start, goal, waypointField, legsField, goalTolerance, gapMetres, make, out route); }
            catch (Exception ex) { Failed("lay", ex); route = null; return "shell"; }
        }

        internal static void Reaction(ulong sim)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.Reaction(sim); }
            catch (Exception ex) { Failed("reaction", ex); }
        }

        // ";authority=..." for the walk report, plus /isolation counters, or "" when the shell has none.
        internal static string Report()
        {
            EnsureClientIsolation(false);
            string extra = ";" + WorldServiceSuppression.Report() + ";isolation=" + IsolationReport();
            if (sMissing)
            {
                return extra;
            }

            try
            {
                string report = Shell.Report();
                return (string.IsNullOrEmpty(report) ? "" : ";" + report) + extra;
            }
            catch (Exception ex)
            {
                Failed("report", ex);
                return extra;
            }
        }

        // The follower trace (memory only): a copy walk began, and one step of it.
        internal static void TraceWalk(ulong sim, ulong handle, string pathField, bool typedField, string fallback)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.TraceWalk(sim, handle, pathField, typedField, fallback); }
            catch (Exception ex) { Failed("traceWalk", ex); }
        }

        internal static void TraceStep(ulong sim, long tick, float x, float z, int leg, float serverX, float serverZ)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.TraceStep(sim, tick, x, z, leg, serverX, serverZ); }
            catch (Exception ex) { Failed("traceStep", ex); }
        }

        // The server's place at presentation time T for serverId's Sim (the trace's server position); false when none.
        internal static bool ServerAt(ulong serverId, out float x, out float z)
        {
            x = 0f;
            z = 0f;
            if (sMissing || serverId == 0uL)
            {
                return false;
            }

            try { return Shell.ServerAt(serverId, out x, out z); }
            catch (Exception ex) { Failed("serverAt", ex); return false; }
        }

        // The stair or portal leg's age the probe passes as CopyView.PortalLegMs: the newer of the leg's start and the
        // climb's start (the native stair action's start: the entry step comes there), each -1 when unknown; -1 when
        // neither is known or both are ahead. CopyReconcile.PortalLegAge's rule, kept here because that class is internal
        // to the shell and PresentationApi has no forwarder for it (DedicatedServer.Tests checks the shell's copy).
        internal static long PortalLegAge(long legStartMs, long climbStartMs, long nowMs)
        {
            long start = -1L;
            if (legStartMs >= 0L && legStartMs <= nowMs)
            {
                start = legStartMs;
            }

            if (climbStartMs >= 0L && climbStartMs <= nowMs && climbStartMs > start)
            {
                start = climbStartMs;
            }

            return start < 0L ? -1L : nowMs - start;
        }

        // ---- household isolation & world-service suppression ---------------------------------------
        private const long IsolationSweepIntervalMs = 250L;
        private static bool sInitialIsolationDone;
        private static long sLastIsolationSweepMs;
        private static long sIsolationSweeps;
        private static long sIsolationLoadedPurged;
        private static long sIsolationRouteAwayPurged;
        private static long sIsolationOtherPurged;
        private static long sIsolationQueueResets;
        private static long sIsolationErrors;
        private static string sIsolationLast = "-";

        private static bool sHooksResolved;
        private static MethodInfo sAuthorityIsOwned;
        private static FieldInfo sAuthorityServerGroups;
        private static MethodInfo sPresenterIsPuppet;
        private static FieldInfo sInteractionFlagsField;

        internal static void ResetIsolation()
        {
            sInitialIsolationDone = false;
            sLastIsolationSweepMs = 0L;
            WorldServiceSuppression.Reset();
        }

        internal static string IsolationReport()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "sweeps:" + sIsolationSweeps.ToString(c)
                + ",loaded:" + sIsolationLoadedPurged.ToString(c)
                + ",routeAway:" + sIsolationRouteAwayPurged.ToString(c)
                + ",other:" + sIsolationOtherPurged.ToString(c)
                + ",resets:" + sIsolationQueueResets.ToString(c)
                + ",errors:" + sIsolationErrors.ToString(c)
                + ",last:" + sIsolationLast;
        }

        internal static void EnsureClientIsolation(bool force)
        {
            if (!PresentationApi.PresenterOn())
            {
                if (sInitialIsolationDone)
                {
                    sInitialIsolationDone = false;
                    WorldServiceSuppression.Reset();
                }

                return;
            }

            WorldServiceSuppression.EnsureClientServicesSuppressed(force);

            long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            bool initial = !sInitialIsolationDone;
            if (!force && !initial && (nowMs - sLastIsolationSweepMs) < IsolationSweepIntervalMs)
            {
                return;
            }

            sLastIsolationSweepMs = nowMs;
            SweepClientBypassInteractions(initial);
            sInitialIsolationDone = true;
        }

        private static void SweepClientBypassInteractions(bool fromLoadedSave)
        {
            sIsolationSweeps++;
            ResolveHooks();
            try
            {
                Sim[] sims = Queries.GetObjects<Sim>();
                if (sims == null || sims.Length == 0)
                {
                    return;
                }

                Household active = Household.ActiveHousehold;
                ulong activeHouseholdId = active != null ? active.HouseholdId : 0uL;
                ulong[] serverGroups = ReadServerGroups();

                for (int i = 0; i < sims.Length; i++)
                {
                    Sim sim = sims[i];
                    if (sim == null || sim.HasBeenDestroyed || sim.InteractionQueue == null)
                    {
                        continue;
                    }

                    ulong simId = sim.ObjectId.Value;
                    bool isOwnedNative = IsOwnedNativeSim(simId);
                    ulong simHouseholdId = sim.Household != null ? sim.Household.HouseholdId : 0uL;
                    SweepSimQueue(sim, isOwnedNative, fromLoadedSave, simHouseholdId, activeHouseholdId, serverGroups);
                }
            }
            catch (Exception ex)
            {
                // World query or household read failure during teardown must not break the presentation module.
                sIsolationErrors++;
                sIsolationLast = "sweep:" + ex.GetType().Name;
            }
        }

        private static void SweepSimQueue(
            Sim sim,
            bool isOwnedNative,
            bool fromLoadedSave,
            ulong simHouseholdId,
            ulong activeHouseholdId,
            ulong[] serverGroups)
        {
            InteractionQueue queue = sim.InteractionQueue;
            List<InteractionInstance> candidates = new List<InteractionInstance>();
            InteractionInstance head = queue.GetHeadInteraction();
            if (head != null)
            {
                candidates.Add(head);
            }

            InteractionInstance running = queue.RunningInteraction;
            if (running != null && !candidates.Contains(running))
            {
                candidates.Add(running);
            }

            foreach (InteractionInstance queued in queue.InteractionList)
            {
                if (queued != null && !candidates.Contains(queued))
                {
                    candidates.Add(queued);
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            bool purgedAny = false;
            bool purgedAll = true;
            for (int i = 0; i < candidates.Count; i++)
            {
                InteractionInstance inst = candidates[i];
                string key = InteractionKey(inst);
                int flags = InteractionFlagsOf(inst);
                bool serverApplied = IsGroupIn(inst.GroupId, serverGroups);
                bool purge = ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(
                    true, true, isOwnedNative, serverApplied, fromLoadedSave, flags, simHouseholdId, activeHouseholdId, key);
                if (!purge)
                {
                    purgedAll = false;
                    continue;
                }

                try
                {
                    queue.CancelInteraction(inst.Id);
                    purgedAny = true;
                    sIsolationLast = key.Length == 0 ? "-" : key.Replace(';', ',').Replace('|', '/');
                    if (ClientHouseholdIsolationGate.IsLoadedSaveSleepInteraction(key))
                    {
                        sIsolationLoadedPurged++;
                    }
                    else if (ClientHouseholdIsolationGate.IsSituationOrIdleRouteAway(key))
                    {
                        sIsolationRouteAwayPurged++;
                    }
                    else
                    {
                        sIsolationOtherPurged++;
                    }
                }
                catch (Exception ex)
                {
                    // Cancelling a stale or mid-transition interaction must not abort remaining queue checks.
                    sIsolationErrors++;
                    sIsolationLast = "cancel:" + ex.GetType().Name;
                }
            }

            // A save-loaded head (such as BedSleep) can stay locked after cancellation when its coroutine's
            // saved task stack was dropped; reset the queue so it cannot resume or block presentation.
            if (purgedAny && purgedAll && (queue.Count > 0 || queue.GetCurrentInteraction() != null))
            {
                try
                {
                    queue.OnReset();
                    sIsolationQueueResets++;
                }
                catch (Exception ex)
                {
                    // Queue reset failure on teardown is counted rather than thrown into the walk runner.
                    sIsolationErrors++;
                    sIsolationLast = "reset:" + ex.GetType().Name;
                }
            }
        }

        private static void ResolveHooks()
        {
            if (sHooksResolved)
            {
                return;
            }

            sHooksResolved = true;
            try
            {
                sInteractionFlagsField = typeof(InteractionInstance).GetField("mFlags", BindingFlags.Instance | BindingFlags.NonPublic);
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "Sims3GameplaySystems")
                    {
                        continue;
                    }

                    Type auth = asm.GetType("SimsOnline.Hooks.AuthorityHook", false);
                    if (auth != null)
                    {
                        sAuthorityIsOwned = auth.GetMethod("IsOwned", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(ulong) }, null);
                        sAuthorityServerGroups = auth.GetField("sServerGroups", BindingFlags.NonPublic | BindingFlags.Static);
                    }

                    Type pres = asm.GetType("SimsOnline.Hooks.PresenterHook", false);
                    if (pres != null)
                    {
                        sPresenterIsPuppet = pres.GetMethod("IsPuppet", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(ulong) }, null);
                    }
                    break;
                }
            }
            catch (Exception ex)
            {
                // Stock gameplay lacks fork hooks; isolation still runs using conservative puppet rules.
                sIsolationErrors++;
                sIsolationLast = "resolve:" + ex.GetType().Name;
            }
        }

        private static bool IsOwnedNativeSim(ulong simId)
        {
            try
            {
                if (sAuthorityIsOwned != null)
                {
                    return (bool)sAuthorityIsOwned.Invoke(null, new object[] { simId });
                }

                if (sPresenterIsPuppet != null)
                {
                    return !(bool)sPresenterIsPuppet.Invoke(null, new object[] { simId });
                }
            }
            catch (Exception)
            {
                // Fork hook reflection failure falls back to puppet isolation rather than leaking local actions.
                return false;
            }

            return false;
        }

        private static ulong[] ReadServerGroups()
        {
            try
            {
                if (sAuthorityServerGroups != null)
                {
                    return sAuthorityServerGroups.GetValue(null) as ulong[];
                }
            }
            catch (Exception)
            {
                // Absent/unreadable server-group ring falls back to empty array (no BedSleep/RouteAway is ever server-grouped).
                return null;
            }

            return null;
        }

        private static bool IsGroupIn(ulong groupId, ulong[] groups)
        {
            if (groupId == 0uL || groups == null)
            {
                return false;
            }

            for (int i = 0; i < groups.Length; i++)
            {
                if (groups[i] == groupId)
                {
                    return true;
                }
            }

            return false;
        }

        private static string InteractionKey(InteractionInstance instance)
        {
            if (instance == null)
            {
                return "";
            }

            if (instance.InteractionDefinition != null)
            {
                return instance.InteractionDefinition.GetType().FullName ?? "";
            }

            return instance.GetType().FullName ?? "";
        }

        private static int InteractionFlagsOf(InteractionInstance instance)
        {
            if (instance == null)
            {
                return ClientHouseholdIsolationGate.FlagNone;
            }

            try
            {
                if (sInteractionFlagsField != null)
                {
                    return Convert.ToInt32(sInteractionFlagsField.GetValue(instance), CultureInfo.InvariantCulture);
                }
            }
            catch (Exception)
            {
                // Fallback to public Autonomous property if mFlags cannot be read.
                return instance.Autonomous ? ClientHouseholdIsolationGate.FlagAutonomous : ClientHouseholdIsolationGate.FlagNone;
            }

            return instance.Autonomous ? ClientHouseholdIsolationGate.FlagAutonomous : ClientHouseholdIsolationGate.FlagNone;
        }

        private static class Shell
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string Lay(ulong sim, Sims3.SimIFace.Vector3 start, Sims3.SimIFace.Vector3 goal, string waypointField, string legsField,
                float goalTolerance, float gapMetres, CopyRouteSource make, out Sims3.SimIFace.Route route)
            {
                return PresentationApi.LayCopyRoute(sim, start, goal, waypointField, legsField, goalTolerance, gapMetres, make, out route);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void Reaction(ulong sim) { PresentationApi.AuthorityReaction(sim); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string Report() { return PresentationApi.AuthorityReport(); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void TraceWalk(ulong sim, ulong handle, string pathField, bool typedField, string fallback)
            {
                PresentationApi.TraceWalk(sim, handle, pathField, typedField, fallback);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void TraceStep(ulong sim, long tick, float x, float z, int leg, float serverX, float serverZ)
            {
                PresentationApi.TraceStep(sim, tick, x, z, leg, serverX, serverZ);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool ServerAt(ulong serverId, out float x, out float z)
            {
                float fx;
                float fz;
                return PresentationApi.ReconcileTarget(serverId, out x, out z, out fx, out fz);
            }
        }
    }
}
