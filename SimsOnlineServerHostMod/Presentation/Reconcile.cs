using System;
using System.Collections.Generic;
using System.Globalization;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // The module's calls into the shell's per-copy reconciliation (internal documentation, piece 4: the shell's
    // CopyReconcileHost owns the comparator, the server's view at presentation time and the shell's rungs; Walks reads
    // each copy in the walks:reconcile stage and runs the module's rungs).
    //
    // Each call goes through Shell, a separate class, inside a try here, as Recovery does: Mono resolves a whole method
    // when it first runs it, so in a module reloaded into an older shell without these members only Shell's one-line
    // methods fail. The first MissingMethodException (or TypeLoadException) turns the probe off for this module
    // (Available false); other failures are counted and the walk stage goes on.
    //
    // One module-side record lives here: placements. The module's own placement sites (mirror Pz, posture snap, the
    // reconciler's own) note how far they moved a copy and in what context, and the next probe read of that copy takes
    // it (the comparator's snap flag).
    internal static class Reconcile
    {
        private sealed class Placed
        {
            internal float Meters;
            internal string Context;
        }

        private static bool sMissing;
        private static long sErrors;
        private static string sLastError = "-";
        private static long sPlacements;
        private static readonly Dictionary<ulong, Placed> sPlaced = new Dictionary<ulong, Placed>();

        internal static bool Available
        {
            get { return !sMissing; }
        }

        private static void Failed(string what, Exception ex)
        {
            if (ex is MissingMethodException || ex is TypeLoadException || ex is MissingFieldException)
            {
                sMissing = true; // an older shell: the probe is off for this module
            }

            sErrors++;
            sLastError = what + ":" + ex.GetType().Name;
        }

        // A reset (Walks.Reset): placements in flight are forgotten.
        internal static void Reset()
        {
            sPlaced.Clear();
        }

        // -1: off (or an older shell).
        internal static int Budget()
        {
            if (sMissing)
            {
                return -1;
            }

            try { return Shell.Budget(); }
            catch (Exception ex) { Failed("budget", ex); return -1; }
        }

        internal static int Observe(ulong localSim, ulong serverId, long tick, bool exists, float x, float z, float forwardX,
            float forwardZ, string posture, ulong parentLocal, string slot, bool clientWalk, bool routing, bool seated, bool onObject,
            bool postureClip, bool attachmentRuns, string fenceId, float placedM, string placeContext, long portalLegMs, int outfit)
        {
            if (sMissing)
            {
                return 0;
            }

            try
            {
                return Shell.Observe(localSim, serverId, tick, exists, x, z, forwardX, forwardZ, posture, parentLocal, slot, clientWalk,
                    routing, seated, onObject, postureClip, attachmentRuns, fenceId, placedM, placeContext, portalLegMs, outfit);
            }
            catch (Exception ex)
            {
                Failed("observe", ex);
                return 0;
            }
        }

        internal static void Repaired(ulong serverId, bool done)
        {
            try { Shell.Repaired(serverId, done); }
            catch (Exception ex) { Failed("repaired", ex); }
        }

        internal static bool ServerWalking(ulong serverId)
        {
            try { return Shell.ServerWalking(serverId); }
            catch (Exception ex) { Failed("serverWalking", ex); return false; }
        }

        internal static string SlotLine(ulong serverId)
        {
            try { return Shell.SlotLine(serverId); }
            catch (Exception ex) { Failed("slotLine", ex); return null; }
        }

        internal static void Superseded(string line)
        {
            try { Shell.Superseded(line); }
            catch (Exception ex) { Failed("superseded", ex); }
        }

        internal static bool RunShell(ulong localSim, ulong serverId)
        {
            try { return Shell.RunShell(localSim, serverId); }
            catch (Exception ex) { Failed("runShell", ex); return false; }
        }

        // ---- Piece 5 (the shell's newer members; a piece 4 shell lacks them) -------------------------------------------
        //
        // Their own switch: the first MissingMethodException turns only these off (Piece5Available false), so a module
        // reloaded into a piece 4 shell keeps piece 4's probe and rules: no parented Applied, no SettleParent rung (the
        // shell never asks for it), no absent-parent release, and no retired old instances (there are none).

        private static bool sPiece5Missing;

        internal static bool Piece5Available
        {
            get { return !sPiece5Missing && !sMissing; }
        }

        private static void Piece5Failed(string what, Exception ex)
        {
            if (ex is MissingMethodException || ex is TypeLoadException || ex is MissingFieldException)
            {
                sPiece5Missing = true;
            }

            sErrors++;
            sLastError = what + ":" + ex.GetType().Name;
        }

        // The server's parent of serverId's Sim at T (PresentationApi.ServerParent): one of the Parent* states, or
        // ParentUnknown when the shell cannot say. parentLocal: this client's object for the server's parent (0 if none).
        internal static int ServerParent(ulong serverId, out ulong parentServer, out ulong parentLocal, out string slot)
        {
            parentServer = 0uL;
            parentLocal = 0uL;
            slot = null;
            if (!Piece5Available)
            {
                return PresentationApi.ParentUnknown;
            }

            try { return Shell.ServerParent(serverId, out parentServer, out parentLocal, out slot); }
            catch (Exception ex) { Piece5Failed("serverParent", ex); return PresentationApi.ParentUnknown; }
        }

        // The attachment hold's why (the shell's AttachmentHold.Decide, piece 5 part 3), or null when the shell cannot say
        // (a piece 4 shell) or nothing holds the copy; the caller then answers as piece 4 did.
        internal static string HoldWhy(bool fence, bool fault, bool runs, bool parented, ulong copyParent, string copySlot,
            bool serverKnown, ulong serverParent, string serverSlot)
        {
            if (!Piece5Available)
            {
                return null;
            }

            try { return Shell.HoldWhy(fence, fault, runs, parented, copyParent, copySlot, serverKnown, serverParent, serverSlot); }
            catch (Exception ex) { Piece5Failed("holdWhy", ex); return null; }
        }

        // The old instance of a rebuilt copy (piece 5 part 2): the probe, the mirror and the walks leave it alone.
        internal static bool RebuildRetired(ulong localSim)
        {
            if (!Piece5Available)
            {
                return false;
            }

            try { return Shell.RebuildRetired(localSim); }
            catch (Exception ex) { Piece5Failed("rebuildRetired", ex); return false; }
        }

        // An absent-parent fence's superseded slot line: the shell's skip 7964 parent-absent. A piece 4 shell has no
        // 7964: the line goes to its 7963 superseded record instead, so it is still counted.
        internal static void SupersededParentAbsent(string line)
        {
            if (Piece5Available)
            {
                try
                {
                    Shell.Skipped(line, ApplyWhy.ParentAbsent);
                    return;
                }
                catch (Exception ex)
                {
                    Piece5Failed("skipped", ex);
                }
            }

            Superseded(line);
        }

        // ";reconcile=...;..." for the walk report (each a section of its own), or "" when off or unavailable.
        internal static string Report()
        {
            string report = "";
            if (!sMissing)
            {
                try { report = Shell.Report(); }
                catch (Exception ex) { Failed("report", ex); }
            }

            if (string.IsNullOrEmpty(report))
            {
                return "";
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            return ";" + report + ";reconcileProbe=placements:" + sPlacements.ToString(c)
                + "/errors:" + sErrors.ToString(c) + "/lastError:" + sLastError.Replace(';', ',').Replace('|', '/').Replace('=', '-');
        }

        // The outfit key the shell compares (CopyReconcileHost.OutfitKey; the module cannot name the shell's type).
        internal static int OutfitKey(uint category, int index)
        {
            return (int)((category & 0x7FFFFFu) * 64u) + (index & 63);
        }

        // ---- Placements ------------------------------------------------------------------------------------------------

        // A module placement moved this copy meters (the largest since the last probe read wins).
        internal static void NotePlaced(ulong localSim, float meters, string context)
        {
            Placed placed;
            if (sPlaced.TryGetValue(localSim, out placed) && placed.Meters >= meters)
            {
                return;
            }

            placed = new Placed();
            placed.Meters = meters;
            placed.Context = context;
            sPlaced[localSim] = placed;
        }

        internal static void NoteReconcilePlacement()
        {
            sPlacements++;
        }

        internal static float TakePlaced(ulong localSim, out string context)
        {
            Placed placed;
            if (!sPlaced.TryGetValue(localSim, out placed))
            {
                context = null;
                return 0f;
            }

            sPlaced.Remove(localSim);
            context = placed.Context;
            return placed.Meters;
        }

        private static class Shell
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static int Budget() { return PresentationApi.ReconcileBudget(); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static int Observe(ulong localSim, ulong serverId, long tick, bool exists, float x, float z, float forwardX,
                float forwardZ, string posture, ulong parentLocal, string slot, bool clientWalk, bool routing, bool seated, bool onObject,
                bool postureClip, bool attachmentRuns, string fenceId, float placedM, string placeContext, long portalLegMs, int outfit)
            {
                return PresentationApi.ReconcileObserve(localSim, serverId, tick, exists, x, z, forwardX, forwardZ, posture, parentLocal,
                    slot, clientWalk, routing, seated, onObject, postureClip, attachmentRuns, fenceId, placedM, placeContext, portalLegMs, outfit);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void Repaired(ulong serverId, bool done) { PresentationApi.ReconcileRepaired(serverId, done); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool ServerWalking(ulong serverId) { return PresentationApi.ReconcileServerWalking(serverId); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string SlotLine(ulong serverId) { return PresentationApi.ReconcileSlotLine(serverId); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void Superseded(string line) { PresentationApi.ReconcileSuperseded(line); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool RunShell(ulong localSim, ulong serverId) { return PresentationApi.ReconcileRunShell(localSim, serverId); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string Report() { return PresentationApi.ReconcileReport(); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static int ServerParent(ulong serverId, out ulong parentServer, out ulong parentLocal, out string slot)
            {
                return PresentationApi.ServerParent(serverId, out parentServer, out parentLocal, out slot);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool RebuildRetired(ulong localSim) { return PresentationApi.RebuildRetired(localSim); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string HoldWhy(bool fence, bool fault, bool runs, bool parented, ulong copyParent, string copySlot,
                bool serverKnown, ulong serverParent, string serverSlot)
            {
                return AttachmentHold.Decide(fence, fault, runs, parented, copyParent, copySlot, serverKnown, serverParent, serverSlot);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void Skipped(string line, string why) { PresentationApi.ReconcileSkipped(line, why); }
        }
    }
}
