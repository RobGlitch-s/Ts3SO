using System;
using System.Runtime.CompilerServices;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // The module's calls into the shell's bounded native-task recovery (piece 2: CopyRecoveryHost in the shell owns the
    // lifecycle, the held lines and the session registration; Walks decides what each answer means for a copy).
    //
    // Each call goes through Shell, a separate class, inside a try here: Mono resolves a whole method when it first runs
    // it, so in a module reloaded into an older shell without these members only Shell's one-line methods fail, the
    // failure is caught and counted, and the walk code around it runs as before (the runner's finally then releases the
    // held lines itself).
    internal static class Recovery
    {
        private static long sErrors;
        private static string sLastError = "-";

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
            sErrors++;
            sLastError = what + ":" + ex.GetType().Name;
        }

        internal static void WalkStarted(ulong sim, ulong taskId)
        {
            try { Shell.WalkStarted(sim, taskId); }
            catch (Exception ex) { Failed("walkStarted", ex); }
        }

        // False when the shell could not take the return: the caller releases the held lines itself, as before piece 2.
        internal static bool RunnerReturned(ulong sim, ulong taskId, bool lastRun)
        {
            try { Shell.RunnerReturned(sim, taskId, lastRun); return true; }
            catch (Exception ex) { Failed("runnerReturned", ex); return false; }
        }

        internal static void ServerWalkEnded(ulong sim)
        {
            try { Shell.ServerWalkEnded(sim); }
            catch (Exception ex) { Failed("serverWalkEnded", ex); }
        }

        internal static void OwnerFaulted(ulong sim)
        {
            try { Shell.OwnerFaulted(sim); }
            catch (Exception ex) { Failed("ownerFaulted", ex); }
        }

        // null when the shell has no recovery.
        internal static ulong[] Sims()
        {
            try { return Shell.Sims(); }
            catch (Exception ex) { Failed("sims", ex); return null; }
        }

        internal static int Update(ulong sim)
        {
            try { return Shell.Update(sim); }
            catch (Exception ex) { Failed("update", ex); return PresentationApi.RecoveryNone; }
        }

        internal static void Release(ulong sim)
        {
            try { Shell.Release(sim); }
            catch (Exception ex) { Failed("release", ex); }
        }

        // True when the copy's route attachment fault may be cleared now.
        internal static bool Rebaselined(ulong sim)
        {
            try { return Shell.Rebaselined(sim); }
            catch (Exception ex) { Failed("rebaselined", ex); return false; }
        }

        // recovery=...;faulted=..., or "" when the shell has none (the walk report then has no recovery field).
        internal static string Report()
        {
            try { return Shell.Report(); }
            catch (Exception ex) { Failed("report", ex); return ""; }
        }

        private static class Shell
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void WalkStarted(ulong sim, ulong taskId) { PresentationApi.RecoveryWalkStarted(sim, taskId); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void RunnerReturned(ulong sim, ulong taskId, bool lastRun) { PresentationApi.RecoveryRunnerReturned(sim, taskId, lastRun); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void ServerWalkEnded(ulong sim) { PresentationApi.RecoveryServerWalkEnded(sim); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void OwnerFaulted(ulong sim) { PresentationApi.RecoveryOwnerFaulted(sim); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static ulong[] Sims() { return PresentationApi.RecoverySims(); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static int Update(ulong sim) { return PresentationApi.RecoveryUpdate(sim); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void Release(ulong sim) { PresentationApi.RecoveryRelease(sim); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static bool Rebaselined(ulong sim) { return PresentationApi.RecoveryRebaselined(sim); }
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static string Report() { return PresentationApi.RecoveryReport(); }
        }
    }

    // Report-only notes for the fence-clock diagnosis (2026-11-18: with the fence clock on, client 2's own-plan walks
    // ended UserCanceled at the car get-out in every ride). Built only while the motion watch watches the Sim; the shell
    // members are newer than the oldest shell a module may be reloaded into, so each sits in Shell below and an older
    // shell's MissingMethodException turns every note off (Watching false). Nothing reads these notes back.
    internal static class FenceDiag
    {
        private static bool sMissing;

        // The fence clock's switch, read by Walks.HoldFence too: a module reloaded into a shell from before the switch
        // still answers no fence at 0.
        internal const string ClockTunable = "walk.recovery-fence-clock";

        internal static bool Watching(ulong id)
        {
            if (sMissing)
            {
                return false;
            }

            try { return Shell.Watching(id); }
            catch (Exception) { sMissing = true; return false; } // an older shell: no notes
        }

        // The copy's recovery record: state/fence-<id>/cause/clock on|off, or "?" when the shell cannot say.
        internal static string State(ulong id)
        {
            try { return Shell.State(id); }
            catch (Exception) { return "?"; }
        }

        // The nearest callers (Type.Method, newest first) of the method that called this, as MotionWatch.Callers lists
        // them; FenceDiag's own frames are left out.
        internal static string Callers(int max)
        {
            try
            {
                System.Diagnostics.StackTrace trace = new System.Diagnostics.StackTrace(1, false);
                System.Collections.Generic.List<string> names = new System.Collections.Generic.List<string>();
                for (int i = 0; i < trace.FrameCount && names.Count < max; i++)
                {
                    System.Reflection.MethodBase method = trace.GetFrame(i).GetMethod();
                    Type type = method == null ? null : method.DeclaringType;
                    if (type == null || type == typeof(FenceDiag))
                    {
                        continue;
                    }

                    names.Add(type.Name + "." + method.Name);
                }

                return names.Count == 0 ? "-" : string.Join("<", names.ToArray());
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static class Shell
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool Watching(ulong id) { return PresentationApi.Watching(id); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string State(ulong id) { return PresentationApi.RecoveryState(id); }
        }
    }
}
