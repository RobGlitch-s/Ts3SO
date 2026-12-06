using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnline.Presentation
{
    internal delegate ulong SlotObjectResolver(ulong wire);
    internal delegate bool SlotChildPredicate(ulong local);
    internal delegate void SlotChildStop(ulong local);
    internal delegate void SlotLineDropped(string line);

    // PURE production control flow, source-linked by the contract tests. The engine module
    // supplies object resolution and native stop hooks; slot execution and storage stay in
    // the pinned shell implementation.
    internal sealed class RouteSlotCoordinator
    {
        private sealed class Obligation
        {
            internal readonly ulong Owner;
            internal bool Abandoned;
            internal Obligation(ulong owner) { Owner = owner; }
        }

        private readonly RouteAttachmentOrder mOrder;
        private readonly RouteSlotReplay mReplay;
        private readonly SlotObjectResolver mResolve;
        private readonly SlotChildPredicate mIsSim;
        private readonly SlotChildStop mStop;
        private readonly Dictionary<ulong, Obligation> mByWire = new Dictionary<ulong, Obligation>();
        internal long Held;
        internal long Applied;
        internal long Fenced;
        internal long Failures;
        internal long ResetAbandoned;
        internal long StopFailures;
        internal string LastError = "-";

        internal RouteSlotCoordinator(RouteAttachmentOrder order, RouteSlotReplay replay, SlotObjectResolver resolve,
            SlotChildPredicate isSim, SlotChildStop stop)
        {
            mOrder = order;
            mReplay = replay;
            mResolve = resolve;
            mIsSim = isSim;
            mStop = stop;
        }

        private bool Fail(ulong owner, string error)
        {
            Failures++;
            LastError = error;
            if (owner != 0uL)
            {
                mOrder.Fault(owner);
                try { mStop(owner); }
                catch (Exception) { StopFailures++; }
            }

            return false;
        }

        internal bool HoldFollowing(ulong owner, string[] fields)
        {
            try
            {
                if (mOrder.IsFaulted(owner) || (!mOrder.HasRuns(owner) && mOrder.Pending(owner) == null))
                {
                    return false;
                }

                if (!mReplay.Hold(owner, string.Join("|", fields)))
                {
                    return Fail(owner, "followup-fifo-refused");
                }

                Held++;
                return true;
            }
            catch (Exception ex)
            {
                return Fail(owner, "followup:" + ex.GetType().Name);
            }
        }

        internal bool HoldingAnimations(ulong owner)
        {
            if (mOrder.HasRuns(owner) || mOrder.IsFaulted(owner)) return true;
            RouteAttachmentOrder.Fence fence = mOrder.Pending(owner);
            if (fence == null) return false;
            try { return !fence.Ready || mReplay.WaitingForTransfer(owner, fence.FirstLine); }
            catch (Exception ex) { Fail(owner, "transfer:" + ex.GetType().Name); return true; }
        }

        // The attachment side's hold cause, for the shell's CopyRecovery (piece 2, the fence clock): the pending fence's
        // id (its first slot line's wire id) while the owner's lines wait behind it with no run and no fault, else null.
        // A query only: it never fails the owner, retires the fence or releases anything.
        internal string HoldFence(ulong owner)
        {
            if (mOrder.HasRuns(owner) || mOrder.IsFaulted(owner)) return null;
            RouteAttachmentOrder.Fence fence = mOrder.Pending(owner);
            if (fence == null) return null;
            try
            {
                if (fence.Ready && !mReplay.WaitingForTransfer(owner, fence.FirstLine)) return null;
            }
            catch (Exception)
            {
                return null; // HoldingAnimations reports the transfer failure; a query does not
            }

            string[] fields = fence.FirstLine.Split('|');
            return fields.Length > 2 && fields[2].Length > 0 ? fields[2] : "?";
        }

        // Piece 4's fence rule (internal documentation, "Long gaps and unbound entities"; user decision 11-18): a
        // fence still pending past reconcile.fence-limit with no native run is settled once against the server's newest
        // slot answer for the owner. It never replays the backlog: the owner's held slot lines (T, Tx, B, U, all older
        // than or the same as the newest) and the fence's first line are superseded (superseded gets each, skip 7963);
        // with apply, the newest line alone goes through the slot path (the same ReplayProp a slot line takes); then the
        // fence goes without a fault mark, and the owner's other held lines are released in their order.
        // newest: the server's newest T, Tx, B or U line for the owner (apply only). Returns "released", "applied",
        // "apply-failed", "native" (a run or a fault holds the owner: nothing changed), "no-fence", "no-line",
        // "rebound" or "error:<type>".
        internal string SettleFence(ulong owner, string[] newest, bool apply, SlotLineDropped superseded)
        {
            try
            {
                if (mOrder.HasRuns(owner) || mOrder.IsFaulted(owner)) return "native";
                RouteAttachmentOrder.Fence fence = mOrder.Pending(owner);
                if (fence == null) return "no-fence";
                if (apply && (newest == null || newest.Length < 3
                    || (newest[1] != "T" && newest[1] != "Tx" && newest[1] != "B" && newest[1] != "U"))) return "no-line";
                if (apply && mResolve(ulong.Parse(newest[2], CultureInfo.InvariantCulture)) != owner) return "rebound";
                List<string> dropped = mReplay.DropSlotLines(owner, fence.FirstLine);
                for (int i = 0; i < dropped.Count; i++)
                {
                    if (superseded != null)
                    {
                        try { superseded(dropped[i]); }
                        catch (Exception) { /* the skip record only */ }
                    }
                }

                List<ulong> wires = new List<ulong>();
                foreach (KeyValuePair<ulong, Obligation> pair in mByWire)
                {
                    if (pair.Value.Owner == owner) wires.Add(pair.Key);
                }

                for (int i = 0; i < wires.Count; i++) mByWire.Remove(wires[i]);
                bool applied = !apply || mReplay.Replay(newest);
                if (apply && applied) Applied++;
                mOrder.SettleFence(owner);
                FencesSettled++;
                mReplay.Release(owner);
                return !apply ? "released" : applied ? "applied" : "apply-failed";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        internal long FencesSettled;

        // Piece 5's hold rule (internal documentation, piece 5 part 3): a copy held only by a slot parent (no fence,
        // no run, no fault) whose parent or slot differs from the server's past reconcile.fence-limit is settled once
        // against the server's newest slot answer. Nothing is held for such a copy, so nothing is dropped: the newest line
        // alone goes through the slot path (the same ReplayProp a slot line takes). A pending fence is the fence rule's
        // (SettleFence), never this one's. newest: the server's newest T, Tx, B or U line for the owner. Returns "applied",
        // "apply-failed", "native" (a run or a fault holds the owner: nothing changed), "fenced", "no-line", "rebound",
        // "no-parent" (the line's parent is not bound here) or "error:<type>".
        internal string SettleParent(ulong owner, string[] newest)
        {
            try
            {
                if (mOrder.HasRuns(owner) || mOrder.IsFaulted(owner)) return "native";
                if (mOrder.Pending(owner) != null) return "fenced";
                if (newest == null || newest.Length < 3
                    || (newest[1] != "T" && newest[1] != "Tx" && newest[1] != "B" && newest[1] != "U")) return "no-line";
                if ((newest[1] == "T" && newest.Length < 7) || ((newest[1] == "Tx" || newest[1] == "B") && newest.Length < 14)) return "no-line";
                if (mResolve(ulong.Parse(newest[2], CultureInfo.InvariantCulture)) != owner) return "rebound";
                if (newest[1] != "U" && Parent(newest) == 0uL) return "no-parent";
                bool applied = mReplay.Replay(newest);
                ParentsSettled++;
                if (applied) Applied++;
                return applied ? "applied" : "apply-failed";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        internal long ParentsSettled;

        // Piece 5 part 1: a fence whose server parent is absent (StreamedSet: the client never gets that object) has no
        // obligation that can ever be met. With no native run it is released as the fence rule's release does, and the
        // superseded slot lines go to parentAbsent (the shell's skip 7964 parent-absent). Returns SettleFence's answers.
        internal string ReleaseAbsentParent(ulong owner, SlotLineDropped parentAbsent)
        {
            string outcome = SettleFence(owner, null, false, parentAbsent);
            if (outcome == "released") AbsentReleased++;
            return outcome;
        }

        internal long AbsentReleased;

        internal void Reset()
        {
            // The shell may clear its FIFO after this callback. Retire the missing obligation
            // explicitly and fail-stop its child, rather than leaving invisible permanent debt.
            // A fresh module and full baseline rejoin are required after quiescence to recover.
            foreach (Obligation obligation in mByWire.Values)
            {
                if (obligation.Abandoned) continue;
                obligation.Abandoned = true;
                mOrder.RetireFence(obligation.Owner);
                ResetAbandoned++;
                Fail(obligation.Owner, "reset-abandoned-slot-requires-fresh-baseline");
            }

            ulong[] owners = mOrder.Owners();
            for (int i = 0; i < owners.Length; i++)
            {
                RouteAttachmentOrder.Run[] runs = mOrder.Runs(owners[i]);
                for (int j = 0; j < runs.Length; j++) runs[j].Cancelled = true;
            }
        }

        private ulong Parent(string[] fields)
        {
            return fields[1] == "U" ? 0uL : mResolve(ulong.Parse(fields[3], CultureInfo.InvariantCulture));
        }

        internal bool Replay(string[] fields)
        {
            ulong owner = 0uL;
            try
            {
                if (fields.Length < 3 || (fields[1] != "T" && fields[1] != "Tx" && fields[1] != "B" && fields[1] != "U")) return false;
                if ((fields[1] == "T" && fields.Length < 7) || ((fields[1] == "Tx" || fields[1] == "B") && fields.Length < 14)) return false;
                ulong wire = ulong.Parse(fields[2], CultureInfo.InvariantCulture);
                string line = string.Join("|", fields);
                Obligation obligation;
                // Find the saved obligation before resolving the new alias. Looking it up by
                // the newly resolved local id would let a rebound child bypass its old fence.
                if (mByWire.TryGetValue(wire, out obligation))
                {
                    owner = obligation.Owner;
                    if (obligation.Abandoned) return Fail(owner, "abandoned-slot-requires-fresh-baseline");
                    if (mResolve(wire) != owner) return Fail(owner, "first-slot-child-rebound");
                    RouteAttachmentOrder.Fence fence = mOrder.Pending(owner);
                    if (fence == null) return Fail(owner, "first-slot-fence-missing");
                    if (!fence.Ready || line != fence.FirstLine) return HoldFollowing(owner, fields);
                    if (mReplay.WaitingForTransfer(owner, line)) return Fail(owner, "duplicate-first-slot-before-transfer");
                    if (!mOrder.CanReplayFirst(owner, line, owner, Parent(fields))) return Fail(owner, "first-slot-parent-rebound");
                    if (!mReplay.Replay(fields) || !mOrder.AppliedFirst(owner)) return Fail(owner, "first-slot-apply-failed");
                    mByWire.Remove(wire);
                    Applied++;
                    // Later input may have been held while the released prefix was executing.
                    // Flush it only after the first actual slot call, ahead of future input.
                    mReplay.Release(owner);
                    return true;
                }

                owner = mResolve(wire);
                if (owner == 0uL || mOrder.IsFaulted(owner)) return false;
                if (mOrder.Pending(owner) != null) return Fail(owner, "slot-owner-alias-rebound");
                ulong parent = Parent(fields);
                if (fields[1] != "U" && parent == 0uL) return false;
                if (mIsSim(owner) && mOrder.HasRuns(owner))
                {
                    long sequence;
                    if (!long.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence) || sequence <= 0L)
                    {
                        return Fail(owner, "snapshot-slot-requires-native-quiescence");
                    }

                    if (!mReplay.Hold(owner, line)) return Fail(owner, "slot-fifo-refused");
                    if (!mOrder.Defer(owner, line, owner, parent)) return Fail(owner, "slot-fence-unavailable");
                    mByWire[wire] = new Obligation(owner);
                    Held++;
                    Fenced++;
                    mStop(owner); // only the routed child; never a walking parent carrying it
                    return true;
                }

                bool applied = mReplay.Replay(fields);
                if (applied) Applied++;
                return applied;
            }
            catch (Exception ex)
            {
                return Fail(owner, "slot:" + ex.GetType().Name);
            }
        }
    }
}
