using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Interactions;
using Sims3.SimIFace;

namespace SimsOnline.Probes
{
    // late_join.py fills this template under .omo/run/act; it never edits this source.
    public class HistoryLivenessProbe
    {
        private const string TargetIds = "";

        // Each owned machine's driver handle, with the layer that owns it (posture name and depth, standing, carry, or the
        // interaction's type), so a missing owner names its layer (suite 12, run 20261206-092025: "Thornton Wolff:541553423"
        // gave no layer to look at).
        private static Dictionary<uint, string> Owners(Sim sim, MethodInfo driverOf)
        {
            Dictionary<uint, string> owners = new Dictionary<uint, string>();
            Posture posture = sim.Posture;
            for (int depth = 0; posture != null && depth < 6; depth++)
            {
                if (posture.CurrentStateMachine != null && posture.CurrentStateMachine.IsValid)
                    owners[(uint)driverOf.Invoke(null, new object[] { posture.CurrentStateMachine })] = "posture" + depth + ":" + posture.GetType().Name;
                posture = posture.PreviousPosture;
            }
            if (sim.Standing != null && sim.Standing.CurrentStateMachine != null && sim.Standing.CurrentStateMachine.IsValid)
                owners[(uint)driverOf.Invoke(null, new object[] { sim.Standing.CurrentStateMachine })] = "standing";
            // The recorder keeps a carry machine while the Sim holds it (SacsRecorder.FinishedForHistory, d82014de):
            // the same owner here, or an idle carry layer reads as a finished driver kept by mistake.
            if (sim.CarryStateMachine != null && sim.CarryStateMachine.IsValid)
                owners[(uint)driverOf.Invoke(null, new object[] { sim.CarryStateMachine })] = "carry";
            if (sim.InteractionQueue != null)
                foreach (InteractionInstance interaction in sim.InteractionQueue.InteractionList)
                    if (interaction != null && interaction.mCurrentStateMachine != null && interaction.mCurrentStateMachine.IsValid)
                        owners[(uint)driverOf.Invoke(null, new object[] { interaction.mCurrentStateMachine })] = "interaction:" + interaction.GetType().Name;
            return owners;
        }

        // The recorder's own reading of a handle, for an example (no '|' or ',' so the probe line stays one field each).
        private static string Evidence(MethodInfo evidence, uint handle)
        {
            string text = (string)evidence.Invoke(null, new object[] { handle });
            return text.Replace(";", "/").Replace(",", "/").Replace("|", "/");
        }

        // A reflection miss or a throw reports itself: an exception left the probe's output empty and the run read only
        // "exit 1" (suite 8, run 20261206-035458: GetMethod("ActorMachines") turned ambiguous with PR 372's overload).
        public static string Run()
        {
            try
            {
                return Check();
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                return "ok=false;error=" + inner.GetType().Name + ":" + inner.Message;
            }
        }

        private static string Check()
        {
            Type recorder = null;
            Type shadow = null;
            Type host = null;
            Type boundary = null;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (recorder == null) recorder = assembly.GetType("SimsOnlineServerHost.SacsRecorder");
                if (shadow == null) shadow = assembly.GetType("SimsOnlineServerHost.SimLinkShadow");
                if (host == null) host = assembly.GetType("SimsOnlineServerHost.ServerHostMain");
                if (boundary == null) boundary = assembly.GetType("SimsOnlineServerHost.BoundaryState");
            }
            if (recorder == null || shadow == null || host == null) return "ok=false;error=no recorder";
            BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            int version = (int)shadow.GetProperty("NativeVersion", flags).GetValue(null, null);
            if (version < 16) return "ok=false;native=" + version;
            MethodInfo finished = shadow.GetMethod("HasNoPendingWork", flags);
            // ActorMachines(ulong): the server's rows (PR 372 added an overload for a client's exited copies).
            MethodInfo machines = recorder.GetMethod("ActorMachines", flags, null, new Type[] { typeof(ulong) }, null);
            // The recorder's own ownership (owned=1), which also counts a machine whose acquiring interaction still runs
            // (PR 370: a DJ turntable or a shower loops with nothing pending and is in no posture chain).
            MethodInfo evidence = recorder.GetMethod("DriverEvidence", flags);
            MethodInfo snapshot = recorder.GetMethod("SnapshotDrivers", flags);
            MethodInfo adopt = host.GetMethod("AdoptTargetDrivers", flags);
            MethodInfo driverOf = host.GetMethod("DriverHandleOf", flags);
            if (machines == null || evidence == null || finished == null || snapshot == null || adopt == null || driverOf == null)
                return "ok=false;error=a recorder member is missing";
            int active = 0, owned = 0, excluded = 0, unknown = 0, violations = 0;
            int missingOwned = 0, missingActive = 0, retainedFinished = 0;
            string examples = "";
            Dictionary<uint, bool> allOwners = new Dictionary<uint, bool>();
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
                foreach (uint owner in Owners(sim, driverOf).Keys)
                    allOwners[owner] = true;
            FieldInfo lastTargets = boundary.GetField("LastTargets", flags);
            object previousTargets = lastTargets.GetValue(null);
            try
            {
            foreach (Sim sim in Sims3.Gameplay.Queries.GetObjects<Sim>())
            {
                string id = sim.ObjectId.Value.ToString(CultureInfo.InvariantCulture);
                if (TargetIds.Length > 0 && !TargetIds.Contains("," + id + ",")) continue;
                Dictionary<ulong, bool> targets = new Dictionary<ulong, bool>();
                targets[sim.ObjectId.Value] = true;
                adopt.Invoke(null, new object[] { targets, true });
                List<uint> selected = (List<uint>)snapshot.Invoke(null, new object[] { targets });
                List<string> rows = (List<string>)machines.Invoke(null, new object[] { sim.ObjectId.Value });
                Dictionary<uint, string> owners = Owners(sim, driverOf);
                foreach (KeyValuePair<uint, string> owner in owners)
                    if (owner.Key != 0u && !selected.Contains(owner.Key))
                    {
                        violations++;
                        missingOwned++;
                        if (missingOwned <= 6)
                            examples += sim.FullName + ":" + owner.Key + ":" + owner.Value + ":" + Evidence(evidence, owner.Key) + ",";
                    }
                foreach (string row in rows)
                {
                    string[] f = row.Split('|');
                    if (f[4] != "0" || f[5] != "1") continue;
                    uint handle = uint.Parse(f[0], CultureInfo.InvariantCulture);
                    int state = (int)finished.Invoke(null, new object[] { handle });
                    bool kept = selected.Contains(handle);
                    bool recorderOwned = ((string)evidence.Invoke(null, new object[] { handle })).Contains(";owned=1;");
                    if (allOwners.ContainsKey(handle) || recorderOwned)
                    {
                        owned++;
                        if (!kept)
                        {
                            violations++;
                            missingOwned++;
                            if (missingOwned <= 6)
                                examples += sim.FullName + ":" + handle + ":row " + f[1] + ":" + Evidence(evidence, handle) + ",";
                        }
                    }
                    else if (state == 1)
                    {
                        excluded++;
                        if (kept)
                        {
                            violations++;
                            retainedFinished++;
                            if (retainedFinished <= 6) examples += sim.FullName + ":kept-finished:" + handle + ":" + f[1] + ",";
                        }
                    }
                    else if (state == 0)
                    {
                        active++;
                        if (!kept) { violations++; missingActive++; }
                    }
                    else unknown++;
                }
            }
            }
            finally
            {
                lastTargets.SetValue(null, previousTargets);
            }
            return "ok=" + (active + owned > 0 && violations == 0 ? "true" : "false")
                + ";native=" + version + ";activeKept=" + active + ";ownedKept=" + owned
                + ";finishedExcluded=" + excluded + ";unknown=" + unknown + ";violations=" + violations
                + ";missingOwned=" + missingOwned + ";missingActive=" + missingActive
                + ";retainedFinished=" + retainedFinished + ";examples=" + examples;
        }
    }
}
