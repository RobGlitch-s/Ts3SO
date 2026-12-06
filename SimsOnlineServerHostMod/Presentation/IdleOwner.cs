using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // single idle/posture owner gate per phase on puppet client copies.
    // Wired into SacsRecorder's ISacsProxy seam via reflection so stream replay,
    // bootstrap/repair, and copy game code never both start Idle:Standing in the
    // same phase. Reloading into an older shell fails open gracefully.
    internal static class IdleOwner
    {
        private const int OwnerNone = 0;
        private const int OwnerBootstrap = 1;
        private const int OwnerRepair = 2;
        private const int OwnerStream = 3;

        private const int NoteAcquire = 1;
        private const int NoteRelease = 2;
        private const int NoteStopAll = 3;

        private sealed class SimPhase
        {
            internal int Owner;
            internal uint DriverHandle;
            internal long Phase;
        }

        private static readonly ulong sIdleMachine = ResourceUtils.HashString64("idle");
        private static readonly uint sStandingStateHash = ResourceUtils.HashString32("standing");
        private static readonly Dictionary<ulong, SimPhase> sPhases = new Dictionary<ulong, SimPhase>();

        private static MethodInfo sQueueValid;
        private static MethodInfo sStreamOwnsIdle;
        private static bool sStreamOwnsResolved;
        private static bool sShellMissing;

        private static long sAllowedBootstrap;
        private static long sAllowedRepair;
        private static long sAllowedStream;
        private static long sSuppressedGameIdle;
        private static long sSuppressedRepairIdle;
        private static long sSuppressedSecondDriver;
        private static long sResets;

        internal static void Start()
        {
            sPhases.Clear();
            sShellMissing = false;
            try
            {
                Assembly shell = typeof(PresentationModules).Assembly;
                Type recorder = shell.GetType("SimsOnlineServerHost.SacsRecorder");
                if (recorder == null)
                {
                    sShellMissing = true;
                    return;
                }

                BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                MethodInfo bind = recorder.GetMethod("BindIdleOwner", flags);
                sQueueValid = recorder.GetMethod("IsDriverQueueValid", flags);
                if (bind == null)
                {
                    sShellMissing = true;
                    return;
                }

                ParameterInfo[] parms = bind.GetParameters();
                if (parms.Length < 3)
                {
                    sShellMissing = true;
                    return;
                }

                Delegate gate = Delegate.CreateDelegate(parms[0].ParameterType, typeof(IdleOwner).GetMethod("OnStateCall", flags));
                Delegate note = Delegate.CreateDelegate(parms[1].ParameterType, typeof(IdleOwner).GetMethod("OnLifecycleNote", flags));
                Delegate report = Delegate.CreateDelegate(parms[2].ParameterType, typeof(IdleOwner).GetMethod("Report", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));
                bind.Invoke(null, new object[] { gate, note, report });
            }
            catch (Exception)
            {
                // An older shell without IdleGate/IdleNote leaves the gate unattached and fails open.
                sShellMissing = true;
            }
        }

        internal static void Reset()
        {
            sPhases.Clear();
            sResets++;
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "active:" + sPhases.Count.ToString(c)
                + "/boot:" + sAllowedBootstrap.ToString(c)
                + "/repair:" + sAllowedRepair.ToString(c)
                + "/stream:" + sAllowedStream.ToString(c)
                + "/suppressedGame:" + sSuppressedGameIdle.ToString(c)
                + "/suppressedRepair:" + sSuppressedRepairIdle.ToString(c)
                + "/suppressedSecond:" + sSuppressedSecondDriver.ToString(c)
                + "/resets:" + sResets.ToString(c)
                + (sShellMissing ? "/shellMissing" : string.Empty);
        }

        private static bool IsDriverAlive(uint handle)
        {
            if (handle == 0u)
            {
                return false;
            }

            if (sQueueValid == null)
            {
                return true;
            }

            try
            {
                return (bool)sQueueValid.Invoke(null, new object[] { handle });
            }
            catch (Exception)
            {
                // Older shell or reflection error: assume alive so we do not break active ownership.
                return true;
            }
        }

        private static bool IsStreamOwnedIdleSim(ulong simId)
        {
            if (simId == 0uL || !PresentationApi.PresenterOn())
            {
                return false;
            }

            try
            {
                if (!sStreamOwnsResolved)
                {
                    sStreamOwnsResolved = true;
                    Type hook = PresentationApi.PresenterHook();
                    if (hook != null)
                    {
                        sStreamOwnsIdle = hook.GetMethod("StreamOwnsIdle", BindingFlags.Public | BindingFlags.Static);
                    }
                }

                if (sStreamOwnsIdle == null)
                {
                    return false;
                }

                Sim sim = new ObjectGuid(simId).ObjectFromId<Sim>();
                if (sim == null)
                {
                    return false;
                }

                return (bool)sStreamOwnsIdle.Invoke(null, new object[] { sim });
            }
            catch (Exception)
            {
                // Presenter hook lookup/invocation failure must not disrupt animation calls.
                return false;
            }
        }

        private static SimPhase GetPhase(ulong simId)
        {
            SimPhase phase;
            if (!sPhases.TryGetValue(simId, out phase))
            {
                if (sPhases.Count >= 512)
                {
                    sPhases.Clear();
                }

                phase = new SimPhase();
                sPhases[simId] = phase;
            }

            return phase;
        }

        private static void OnLifecycleNote(ulong simId, uint driverHandle, ulong machine, int kind, bool replaying, bool isRepair)
        {
            if (kind == NoteStopAll)
            {
                SimPhase phase;
                if (simId != 0uL && sPhases.TryGetValue(simId, out phase))
                {
                    phase.Owner = OwnerNone;
                    phase.DriverHandle = 0u;
                    phase.Phase++;
                }

                return;
            }

            if (kind == NoteRelease && driverHandle != 0u)
            {
                foreach (KeyValuePair<ulong, SimPhase> entry in sPhases)
                {
                    if (entry.Value.DriverHandle == driverHandle)
                    {
                        entry.Value.Owner = OwnerNone;
                        entry.Value.DriverHandle = 0u;
                        entry.Value.Phase++;
                    }
                }

                return;
            }

            if (kind == NoteAcquire && machine == sIdleMachine && replaying && !isRepair && simId != 0uL && IsStreamOwnedIdleSim(simId))
            {
                SimPhase phase = GetPhase(simId);
                phase.Owner = OwnerStream;
                phase.DriverHandle = driverHandle;
                phase.Phase++;
            }
        }

        private static bool OnStateCall(uint driverHandle, ulong machine, ulong simId, uint stateHash, bool isEnter, bool replaying, bool isRepair)
        {
            if (machine != sIdleMachine || simId == 0uL || !IsStreamOwnedIdleSim(simId))
            {
                return false;
            }

            SimPhase phase = GetPhase(simId);
            if (phase.DriverHandle != 0u && !IsDriverAlive(phase.DriverHandle))
            {
                phase.Owner = OwnerNone;
                phase.DriverHandle = 0u;
                phase.Phase++;
            }

            if (replaying && !isRepair)
            {
                phase.Owner = OwnerStream;
                phase.DriverHandle = driverHandle;
                sAllowedStream++;
                return false;
            }

            if (isRepair)
            {
                if (phase.Owner == OwnerNone || phase.DriverHandle == 0u)
                {
                    phase.Owner = OwnerRepair;
                    phase.DriverHandle = driverHandle;
                    sAllowedRepair++;
                    return false;
                }

                sSuppressedRepairIdle++;
                if (driverHandle != phase.DriverHandle)
                {
                    sSuppressedSecondDriver++;
                }

                return true;
            }

            // Copy game code (or BootstrapStandingIdle): allow only a single initial standing bootstrap
            // when no owner exists for this phase; suppress all duplicate Idle:Standing starts.
            if (phase.Owner == OwnerNone && isEnter && stateHash == sStandingStateHash)
            {
                phase.Owner = OwnerBootstrap;
                phase.DriverHandle = driverHandle;
                sAllowedBootstrap++;
                return false;
            }

            sSuppressedGameIdle++;
            if (phase.DriverHandle != 0u && driverHandle != phase.DriverHandle)
            {
                sSuppressedSecondDriver++;
            }

            return true;
        }
    }
}
