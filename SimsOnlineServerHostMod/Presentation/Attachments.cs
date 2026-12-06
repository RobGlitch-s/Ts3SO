using System;
using System.Globalization;
using System.Reflection;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // Slot execution and FIFO storage stay in the shell. The shared coordinator orders the
    // routed child's actual native return before changing its transform parent.
    internal static class Attachments
    {
        internal static readonly RouteAttachmentOrder Order = new RouteAttachmentOrder();
        private static RouteSlotCoordinator sCoordinator;

        internal static void Start()
        {
            int active = RouteTaskCensus.CountLoaded();
            if (active != 0)
                throw new InvalidOperationException("presentation route tasks still active: " + active.ToString(CultureInfo.InvariantCulture)
                    + " (" + LiveRouteTasks() + ")");

            Assembly shell = typeof(PresentationModules).Assembly;
            Type recorder = shell.GetType("SimsOnlineServerHost.SacsRecorder");
            FieldInfo replaying = recorder == null ? null : recorder.GetField("Replaying", BindingFlags.Static | BindingFlags.NonPublic);
            if (replaying == null || replaying.FieldType != typeof(bool) || (bool)replaying.GetValue(null))
                throw new InvalidOperationException("presentation replay must be idle before module replacement");

            RouteSlotReplay replay = new RouteSlotReplay(shell.GetType("SimsOnlineServerHost.ServerHostMain"));
            replay.RequireEmptyQueues();
            sCoordinator = new RouteSlotCoordinator(Order, replay, new SlotObjectResolver(Resolve),
                new SlotChildPredicate(IsSim), new SlotChildStop(Walks.StopAttachmentRuns));
            // Every fault mark owes its owner a rebaseline (piece 2): the shell's recovery hears of it as it is set.
            Order.Faulted = new RouteOwnerFaulted(Recovery.OwnerFaulted);
        }

        // The refusal names what is still alive: owner Sim and native task id from the census, sim@task (module), at most
        // 16. The census details read more than the count does; if they cannot be read the refusal says why.
        private static string LiveRouteTasks()
        {
            try
            {
                RouteTaskDetail[] details = RouteTaskCensus.DetailsLoaded();
                CultureInfo c = CultureInfo.InvariantCulture;
                string text = "";
                for (int i = 0; i < details.Length && i < 16; i++)
                {
                    text += (i == 0 ? "" : " ") + details[i].Explain();
                }

                return details.Length > 16 ? text + " +" + (details.Length - 16).ToString(c) + " more" : text;
            }
            catch (Exception ex)
            {
                return "details unavailable: " + ex.Message;
            }
        }

        // Leak B's question, answered by the status itself: for each owner with a live run whose recovery is past Stuck
        // (Stuck or Faulted, a reset-retired run included), sim@state:lod-<high|low|?|gone>:<its runner tasks from the
        // census, "/"-joined, or no-task>. A task still loaded means the runner is parked in its route call (a); no task
        // means it was discarded without its finally (b). "-" when no owner is past Stuck. The census is read only then.
        internal static string StuckRunEvidence()
        {
            ulong[] owners = Order.Owners();
            CultureInfo c = CultureInfo.InvariantCulture;
            string text = "";
            RouteTaskDetail[] details = null;
            string unread = null;
            for (int i = 0; i < owners.Length; i++)
            {
                ulong owner = owners[i];
                string state = PresentationApi.RecoveryState(owner);
                int slash = state == null ? -1 : state.IndexOf('/');
                string name = slash < 0 ? (state ?? "") : state.Substring(0, slash);
                if (name != "Stuck" && name != "Faulted")
                {
                    continue;
                }

                if (details == null && unread == null)
                {
                    try { details = RouteTaskCensus.DetailsLoaded(); }
                    catch (Exception ex) { unread = "census-unread:" + RouteTaskCensus.Unread(ex); }
                }

                string tasks = "";
                if (details != null)
                {
                    for (int j = 0; j < details.Length; j++)
                    {
                        if (details[j].Owner == owner)
                        {
                            tasks += (tasks.Length > 0 ? "/" : "") + details[j].Explain();
                        }
                    }
                }

                string lod;
                try
                {
                    Sim sim = new ObjectGuid(owner).ObjectFromId<Sim>();
                    lod = sim == null || sim.HasBeenDestroyed ? "gone" : sim.Autonomy == null ? "?" : sim.Autonomy.GetCachedHighLODValue ? "high" : "low";
                }
                catch (Exception)
                {
                    lod = "?";
                }

                text += (text.Length > 0 ? "+" : "") + owner.ToString(c) + "@" + name + ":lod-" + lod + ":"
                    + (unread ?? (tasks.Length > 0 ? tasks : "no-task"));
            }

            return text.Length == 0 ? "-" : text.Replace(' ', '_').Replace(',', '/').Replace(';', '/').Replace('=', '-');
        }

        private static ulong Resolve(ulong wire) { return PresentationApi.ReplayObject(wire).Value; }
        private static bool IsSim(ulong local) { return new ObjectGuid(local).ObjectFromId<Sim>() != null; }
        internal static bool Replay(string[] fields) { return sCoordinator.Replay(fields); }
        internal static bool HoldFollowing(ulong owner, string[] fields) { return sCoordinator.HoldFollowing(owner, fields); }
        internal static bool HoldingAnimations(ulong owner) { return sCoordinator != null && sCoordinator.HoldingAnimations(owner); }
        internal static string HoldFence(ulong owner) { return sCoordinator == null ? null : sCoordinator.HoldFence(owner); }
        internal static void Reset() { if (sCoordinator != null) sCoordinator.Reset(); }

        // Piece 4's fence rule (RouteSlotCoordinator.SettleFence); superseded slot lines go to the shell's skip record.
        internal static string SettleFence(ulong owner, string[] newest, bool apply)
        {
            return sCoordinator == null ? "unavailable" : sCoordinator.SettleFence(owner, newest, apply, new SlotLineDropped(Reconcile.Superseded));
        }

        // Piece 5's hold rule (RouteSlotCoordinator.SettleParent): the newest slot line alone, no fence, nothing dropped.
        internal static string SettleParent(ulong owner, string[] newest)
        {
            return sCoordinator == null ? "unavailable" : sCoordinator.SettleParent(owner, newest);
        }

        // Piece 5's absent-parent release (RouteSlotCoordinator.ReleaseAbsentParent); superseded slot lines go to the
        // shell's skip 7964 parent-absent.
        internal static string ReleaseAbsentParent(ulong owner)
        {
            return sCoordinator == null ? "unavailable" : sCoordinator.ReleaseAbsentParent(owner, new SlotLineDropped(Reconcile.SupersededParentAbsent));
        }

        internal static string Report()
        {
            if (sCoordinator == null) return "unavailable";
            CultureInfo c = CultureInfo.InvariantCulture;
            return "held:" + sCoordinator.Held.ToString(c) + ",applied:" + sCoordinator.Applied.ToString(c)
                + ",fenced:" + sCoordinator.Fenced.ToString(c) + ",failures:" + sCoordinator.Failures.ToString(c)
                + ",resetAbandoned:" + sCoordinator.ResetAbandoned.ToString(c) + ",stopFailures:" + sCoordinator.StopFailures.ToString(c)
                + ",fencesSettled:" + sCoordinator.FencesSettled.ToString(c)
                + ",parentsSettled:" + sCoordinator.ParentsSettled.ToString(c) + ",absentReleased:" + sCoordinator.AbsentReleased.ToString(c)
                + ",lastError:" + sCoordinator.LastError;
        }
    }
}
