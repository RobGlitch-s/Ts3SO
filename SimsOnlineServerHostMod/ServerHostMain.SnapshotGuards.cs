using System;
using System.Collections.Generic;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.SimIFace;
using SimsOnline.Handlers;

namespace SimsOnlineServerHost
{
    public static partial class ServerHostMain
    {
        // Only an increment taken by the batched snapshot path can be balanced by a conditional release.
        private static readonly Dictionary<ulong, Sim> sSnapshotGuardIncrements = new Dictionary<ulong, Sim>();

        private static void ReleaseSnapshotIncrement(ulong id)
        {
            Sim actor;
            if (!sSnapshotGuardIncrements.TryGetValue(id, out actor)) return;
            if (actor != null && !actor.HasBeenDestroyed && actor.Autonomy != null && !AutonomyRestrictions.IsAnyAutonomyEnabled(actor))
                actor.Autonomy.DecrementAutonomyDisabled();
            sSnapshotGuardIncrements.Remove(id);
        }

        private static void RemoveGuardedPosition(ulong id)
        {
            PendingPositionApply pending;
            if (sPendingPositionApplies != null && sPendingPositionApplies.TryGetValue(id, out pending) && pending.Guarded)
                sPendingPositionApplies.Remove(id);
        }

        private static void CancelSnapshotGuard(ulong id)
        {
            RemoveGuardedPosition(id);
            ReleaseSnapshotIncrement(id);
        }

        private static void DropSnapshotGuards()
        {
            foreach (ulong id in new List<ulong>(sSnapshotGuardIncrements.Keys)) ReleaseSnapshotIncrement(id);
        }

        private static void DropOwnedSnapshotGuards()
        {
            foreach (ulong id in new List<ulong>(sSnapshotGuardIncrements.Keys))
            {
                Sim actor = sSnapshotGuardIncrements[id];
                if (IsAuthorityOwned(id) || IsAuthorityOwned(actor.ObjectId.Value)) CancelSnapshotGuard(id);
            }
            if (sPendingPositionApplies == null) return;
            foreach (ulong id in new List<ulong>(sPendingPositionApplies.Keys))
            {
                if (!sPendingPositionApplies[id].Guarded) continue;
                Sim actor = FindSim(id);
                if (IsAuthorityOwned(id) || (actor != null && IsAuthorityOwned(actor.ObjectId.Value))) RemoveGuardedPosition(id);
            }
        }

        private static void HandleReleaseSnapshotGuard(BridgeCommand command)
        {
            ulong[] ids;
            if (sCurrentRole != "client" || command.Parts.Length != 3
                || !SnapshotAutonomyBatch.TryParseIds(command.Parts[2], out ids) || ids.Length != 1)
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "RELEASE_SNAPSHOT_GUARD requires the client role and one Sim ID."));
                return;
            }
            CancelSnapshotGuard(ids[0]);
            SendLine(BridgeCodec.Ok(command.CorrelationId));
        }

        private static bool ApplyGuardedPosition(ulong id, Vector3 target)
        {
            Sim actor = FindSim(id);
            if (actor == null) return false;
            if (IsAuthorityOwned(id) || IsAuthorityOwned(actor.ObjectId.Value)) return true;
            return SnapshotAutonomyBatch.ApplyAfterGuard(id, SuppressSnapshotAutonomy, delegate(ulong guardedId)
            {
                if (!IsRouteHeld(actor.ObjectId.Value, target))
                {
                    RepairOrphanedSocializingPosture(actor);
                    actor.SetPosition(target);
                }
            });
        }

        private static void HandleGuardedPositions(BridgeCommand command)
        {
            SnapshotAutonomyBatch.Position[] rows;
            if (!SnapshotAutonomyBatch.TryPositions(sCurrentRole, command.Parts, out rows))
            {
                SendLine(BridgeCodec.Error(command.CorrelationId, "BASELINE_GUARDED_POSITIONS requires a client and 1-16 distinct finite position rows."));
                return;
            }
            for (int i = 0; i < rows.Length; i++)
            {
                Sim actor = FindSim(rows[i].Id);
                if (IsAuthorityOwned(rows[i].Id) || (actor != null && IsAuthorityOwned(actor.ObjectId.Value)))
                {
                    SendLine(BridgeCodec.Error(command.CorrelationId, "A guarded baseline cannot write a locally authoritative Sim."));
                    return;
                }
            }
            bool complete = true;
            for (int i = 0; i < rows.Length; i++)
            {
                ulong id = rows[i].Id;
                if (IsAuthorityOwned(id)) continue;
                Vector3 target = new Vector3(rows[i].X, rows[i].Y, rows[i].Z);
                if (ApplyGuardedPosition(id, target))
                {
                    RemoveGuardedPosition(id);
                    continue;
                }
                EnqueuePendingPositionApply(id, target);
                PendingPositionApply pending;
                if (!sPendingPositionApplies.TryGetValue(id, out pending))
                {
                    complete = false;
                    continue;
                }
                pending.Guarded = true;
                pending.Generation = PresentationSession.Current.Generation;
                pending.Binding = PresentationSession.Current.BindingGeneration(id);
                sSimAliases.TryGetValue(id, out pending.Description);
            }
            SendLine(complete ? BridgeCodec.Ok(command.CorrelationId)
                : BridgeCodec.Error(command.CorrelationId, "Guarded baseline queue is full."));
        }
    }
}
