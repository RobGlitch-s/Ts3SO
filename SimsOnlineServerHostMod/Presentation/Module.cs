using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // The client presentation module (SimsOnlineServerHostMod/PresentationModules.cs): the stream kinds it handles, its
    // teardown and its counters. Packaged as a second script assembly (SimsOnlinePresentation) and reloadable in a running
    // client with scripts/presentation_reload.py. Code moves here kind by kind; whatever is not registered here stays
    // with the shell's built-in replay. The module's empty catches are not in the shell's DIAG_STATE swallowed= count:
    // calling a new shell member would break reloading the module into an older shell. Each says why it swallows.
    public static class Module
    {
        public static void Start()
        {
            Attachments.Start();
            IdleOwner.Start();
            PresentationModules.Register("T", new PresentationLineHandler(Attachments.Replay));
            PresentationModules.Register("Tx", new PresentationLineHandler(Attachments.Replay));
            PresentationModules.Register("B", new PresentationLineHandler(Attachments.Replay));
            PresentationModules.Register("U", new PresentationLineHandler(Attachments.Replay));
            PresentationModules.Register("Bf", new PresentationLineHandler(Moodlets.Replay));
            PresentationModules.Register("Iv", new PresentationLineHandler(Inventories.Replay));
            PresentationModules.Register("Rf", new PresentationLineHandler(Refusals.Replay));
            PresentationModules.Register("Us", new PresentationLineHandler(Uses.Replay));
            PresentationModules.Register("Ne", new PresentationLineHandler(Walks.ReplayNavEpoch));
            PresentationModules.Register("Vp", new PresentationLineHandler(ReplayVp));
            PresentationModules.Register("Rh", new PresentationLineHandler(Walks.ReplayRouteHalt));
            PresentationModules.Register("Ru", new PresentationLineHandler(Walks.ReplayRouteStyle));
            PresentationModules.Register("Rm", new PresentationLineHandler(Walks.ReplayRouteMotion));
            PresentationModules.Register("Re", new PresentationLineHandler(Walks.ReplayRouteMotionEnd));
            PresentationModules.Register("Sl", new PresentationLineHandler(Walks.ReplayStreamLeft));
            PresentationModules.Register("Vh", new PresentationLineHandler(Vehicles.Replay));
            PresentationModules.Register("Vs", new PresentationLineHandler(Vehicles.Replay));
            PresentationModules.Register("Ve", new PresentationLineHandler(Vehicles.Replay));
            // Pz and the walk kinds Rt, Rs, Rte and Rx answer with a truthful result (sync-rework piece 3) through the
            // shell's RegisterResult; a shell from before piece 3 has neither it nor ApplyResult, so it gets the bool path
            // (true only when the line applied).
            if (!RegisterResultHandlers())
            {
                PresentationModules.Register("Pz", new PresentationLineHandler(ClaimStreamPosition));
                PresentationModules.Register("Rt", new PresentationLineHandler(ClaimRoute));
                PresentationModules.Register("Rs", new PresentationLineHandler(ClaimRoute));
                PresentationModules.Register("Rte", new PresentationLineHandler(ClaimRouteEnd));
                PresentationModules.Register("Rx", new PresentationLineHandler(ClaimRouteEnd));
            }

            // Lane B: the position mirror reports a deferred Pz line that has landed. A shell without AppliedLater
            // (before lane B, or before piece 3) leaves the sink unbound, and the mirror's reports are no-ops.
            BindAppliedLater();

            // "Placed" is the shell's call after a server placement (PresentationModules.Placed), not a stream kind. The
            // literal, not the shell's constant: an older shell has no such member and never calls it.
            PresentationModules.Register("Placed", new PresentationLineHandler(Walks.ServerPlaced));
            PresentationModules.OnTick(new PresentationTick(Tick));
            PresentationModules.OnWalkState(new PresentationWalkState(WalkState));
            try
            {
                // Registered, but behind the switch walk.recovery-fence-clock (default 0, off): with the fence clock on,
                // client 2 cancelled the copy's walks at the car get-out in every ride (2-3 UserCanceled per ride, 19 of 19
                // rides rig-269..276 and 285..292, then a 12 m walk-end snap); off, none in 10 rides (277..284). Not
                // collapse (bc9e0b0a did not change it); the trigger is still unknown. At 0 neither the shell nor
                // Walks.HoldFence answers a fence, which is the build with this line commented out; 1 starts
                // the clock in a running game (scripts/tune.py) for a diagnostic ride, with the fence notes in events.txt.
                ShellHooks.OnHoldFence();
            }
            catch (Exception)
            {
                // An older shell has no OnHoldFence: its CopyRecovery has no fence clock, and nothing else changes.
            }

            try
            {
                ShellHooks.OnArrival();
            }
            catch (Exception)
            {
                // An older shell has no RegisterArrival: Rm waits the line delay and ReplayRouteMotion takes it, as before.
            }

            PresentationModules.OnReset(new PresentationReset(Reset));
            PresentationModules.OnReport(new PresentationReport(Report));
        }

        private static bool ReplayVp(string[] f)
        {
            // Vp|rt is a route point of a planned walk. A vehicle's polled pose (Vp|<vehicle>) is no longer sent: its
            // transform comes as Ob SetTransform:m, which the shell's object playout plays.
            return f != null && f.Length > 2 && f[2] == "rt" && Walks.ReplayRoutePoint(f);
        }

        private static void Tick()
        {
            Walks.Tick();
            Vehicles.Tick();
        }

        // Shell members newer than the oldest shell a module may be reloaded into, each in its own method here: Mono
        // resolves a whole method when it first runs it, so only this one-line method fails in an older shell.
        private static class ShellHooks
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void OnHoldFence() { PresentationModules.OnHoldFence(new PresentationHoldFence(Walks.HoldFence)); }

            // By reflection, with no compile-time reference to the newer type: a direct `new PresentationArrivalHandler`
            // here failed the whole Start in an older shell (MissingMethodException on its .ctor, 2026-12-05), so TS3's
            // Mono resolved it while compiling Start despite NoInlining. An older shell finds no type and skips.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void OnArrival()
            {
                Assembly shell = typeof(PresentationModules).Assembly;
                Type handler = shell.GetType("SimsOnlineServerHost.PresentationArrivalHandler", false);
                MethodInfo register = typeof(PresentationModules).GetMethod("RegisterArrival", BindingFlags.Public | BindingFlags.Static);
                MethodInfo take = typeof(Walks).GetMethod("TakeRouteMotion", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo takeEnd = typeof(Walks).GetMethod("TakeRouteMotionEnd", BindingFlags.NonPublic | BindingFlags.Static);
                if (handler == null || register == null || take == null || takeEnd == null)
                {
                    return;
                }

                // Rm and Re on one timeline: a walk's end must not land a line delay after the trajectory it ends.
                register.Invoke(null, new object[] { "Rm", Delegate.CreateDelegate(handler, take) });
                register.Invoke(null, new object[] { "Re", Delegate.CreateDelegate(handler, takeEnd) });
            }
        }

        // False on a shell without the piece-3 API. ResultHandlers is the only code that names RegisterResult,
        // PresentationApplyHandler or ApplyResult; Mono resolves it when it is first called, here, inside the try, so the
        // old shell's TypeLoadException or MissingMethodException lands in this catch, not in Start. Swallowed (not in the
        // shell's swallowed= count; see the class comment): an old shell is an expected case with a fallback.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool RegisterResultHandlers()
        {
            try
            {
                ResultHandlers.Register();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The pre-piece-3 shell's handlers.
        private static bool ClaimStreamPosition(string[] f)
        {
            return LegacyApply.Claim(Walks.ApplyStreamPosition(f));
        }

        private static bool ClaimRoute(string[] f)
        {
            return LegacyApply.Claim(Walks.ApplyRoute(f));
        }

        private static bool ClaimRouteEnd(string[] f)
        {
            return LegacyApply.Claim(Walks.ApplyRouteEnd(f));
        }

        // False on a shell without PresentationApi.AppliedLater (lane B). LaterHooks is the only code that names it, so
        // the old shell's MissingMethodException lands in this catch. Swallowed (see the class comment): an expected case,
        // and LaterApplied without a sink is a no-op.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool BindAppliedLater()
        {
            try
            {
                LaterHooks.Bind();
                return true;
            }
            catch (Exception)
            {
                LaterApplied.Bind(null);
                return false;
            }
        }

        private static class LaterHooks
        {
            // Names the shell's member in Bind itself (a stamp of 0 is a no-op in the ledger), so a missing member fails
            // here, at start, and not at the mirror's first report.
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void Bind()
            {
                PresentationApi.AppliedLater("Pz", 0uL, 0L);
                LaterApplied.Bind(new AppliedLaterSink(Forward));
            }

            private static void Forward(string channel, ulong serverId, long stamp)
            {
                PresentationApi.AppliedLater(channel, serverId, stamp);
            }
        }

        // Every use of the shell's piece-3 API; reached only through RegisterResultHandlers. A presentation module guards
        // each new shell API this way (internal documentation).
        private static class ResultHandlers
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static void Register()
            {
                PresentationModules.RegisterResult("Pz", new PresentationApplyHandler(StreamPosition));
                PresentationModules.RegisterResult("Rt", new PresentationApplyHandler(Route));
                PresentationModules.RegisterResult("Rs", new PresentationApplyHandler(Route));
                PresentationModules.RegisterResult("Rte", new PresentationApplyHandler(RouteEnd));
                PresentationModules.RegisterResult("Rx", new PresentationApplyHandler(RouteEnd));
            }

            private static ApplyResult StreamPosition(string[] f)
            {
                return ShellApply.ToResult(Walks.ApplyStreamPosition(f));
            }

            private static ApplyResult Route(string[] f)
            {
                return ShellApply.ToResult(Walks.ApplyRoute(f));
            }

            private static ApplyResult RouteEnd(string[] f)
            {
                return ShellApply.ToResult(Walks.ApplyRouteEnd(f));
            }
        }

        private static void Reset()
        {
            ClientBoundaryRoute.Receipts.Clear();
            IdleOwner.Reset();
            Moodlets.Reset();
            Inventories.Reset();
            Refusals.Reset();
            Uses.Reset();
            Walks.Reset();
            Vehicles.Reset();
        }

        private static int WalkState(ulong localSim)
        {
            return Walks.State(localSim) | (Vehicles.HoldsPosition(localSim) ? PresentationModules.WalkHoldsPlace : 0);
        }

        // Inside the shell's SACS_REPLAY 00 report: ";" starts the module's own fields (positions=, routes=).
        private static string Report()
        {
            return "moodlets:" + Moodlets.Report() + ",inventories:" + Inventories.Report() + ",refusals:" + Refusals.Report() + ",uses:" + Uses.Report() + ";vehicles=" + Vehicles.Report() + ";" + Walks.Report() + ";attachments=" + Attachments.Report() + ";idleOwner=" + IdleOwner.Report();
        }
    }
}
