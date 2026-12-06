using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace SimsOnline.Presentation
{
    // An owner whose fault mark was just set (RouteAttachmentOrder.Faulted).
    internal delegate void RouteOwnerFaulted(ulong owner);

    // PURE: a scheduled route owns its child until its task actually returns. A watchdog's
    // generation change is not completion, and a deferred slot call keeps its admission fence
    // until that exact call reaches the existing replay implementation.
    internal sealed class RouteAttachmentOrder
    {
        // Told of every fault as it is set (the module passes it to the shell's CopyRecovery, which then owes the owner
        // a rebaseline). An exception from it is not the order's: the fault stands either way.
        internal RouteOwnerFaulted Faulted;

        internal sealed class Run
        {
            internal readonly ulong Owner;
            internal readonly int Generation;
            internal bool Cancelled;
            internal bool Finished;
            internal object NativeWork;
            internal ulong RegisteredTask;
            internal ulong ServerRouteHandle;
            internal int ExitMask = -1;
            internal bool StopSent = false;

            internal Run(ulong owner, int generation)
            {
                Owner = owner;
                Generation = generation;
            }
        }

        internal sealed class Fence
        {
            internal readonly string FirstLine;
            internal readonly ulong Child;
            internal readonly ulong Parent;
            internal bool Ready;

            internal Fence(string line, ulong child, ulong parent)
            {
                FirstLine = line;
                Child = child;
                Parent = parent;
            }
        }

        private readonly Dictionary<ulong, List<Run>> mRuns = new Dictionary<ulong, List<Run>>();
        private readonly Dictionary<ulong, Fence> mFences = new Dictionary<ulong, Fence>();
        private readonly Dictionary<ulong, bool> mFaults = new Dictionary<ulong, bool>();

        internal Run Begin(ulong owner, int generation)
        {
            if (owner == 0uL || IsFenced(owner))
            {
                return null;
            }

            List<Run> runs;
            if (!mRuns.TryGetValue(owner, out runs))
            {
                runs = new List<Run>();
                mRuns[owner] = runs;
            }

            Run run = new Run(owner, generation);
            runs.Add(run);
            return run;
        }

        internal bool Finish(Run run)
        {
            List<Run> runs;
            if (run == null || run.Finished || !mRuns.TryGetValue(run.Owner, out runs) || !runs.Remove(run))
            {
                return false;
            }

            run.Finished = true;
            run.NativeWork = null;
            if (runs.Count != 0)
            {
                return false;
            }

            mRuns.Remove(run.Owner);
            Fence fence;
            if (mFences.TryGetValue(run.Owner, out fence))
            {
                fence.Ready = true;
            }

            return true;
        }

        internal Run[] Runs(ulong owner)
        {
            List<Run> runs;
            return mRuns.TryGetValue(owner, out runs) ? runs.ToArray() : new Run[0];
        }

        internal ulong[] Owners()
        {
            ulong[] owners = new ulong[mRuns.Count];
            mRuns.Keys.CopyTo(owners, 0);
            return owners;
        }

        internal bool HasRuns(ulong owner)
        {
            return mRuns.ContainsKey(owner);
        }

        internal bool IsFenced(ulong owner)
        {
            return mFences.ContainsKey(owner) || mFaults.ContainsKey(owner);
        }

        internal bool IsFaulted(ulong owner)
        {
            return mFaults.ContainsKey(owner);
        }

        internal Fence Pending(ulong owner)
        {
            Fence fence;
            return mFences.TryGetValue(owner, out fence) ? fence : null;
        }

        // The caller first verifies admission to the shell FIFO. No fence is invented for a
        // dropped record. A refusal is recorded separately as a fault that also blocks movement.
        internal bool Defer(ulong owner, string firstLine, ulong child, ulong parent)
        {
            if (owner == 0uL || child != owner || string.IsNullOrEmpty(firstLine) || !HasRuns(owner) || IsFenced(owner))
            {
                return false;
            }

            mFences[owner] = new Fence(firstLine, child, parent);
            Run[] runs = Runs(owner);
            for (int i = 0; i < runs.Length; i++)
            {
                runs[i].Cancelled = true;
            }

            return true;
        }

        internal bool CanReplayFirst(ulong owner, string line, ulong child, ulong parent)
        {
            Fence fence = Pending(owner);
            return !IsFaulted(owner) && fence != null && fence.Ready && !HasRuns(owner)
                && fence.FirstLine == line && fence.Child == child && fence.Parent == parent;
        }

        internal bool AppliedFirst(ulong owner)
        {
            Fence fence = Pending(owner);
            return !IsFaulted(owner) && fence != null && fence.Ready && !HasRuns(owner) && mFences.Remove(owner);
        }

        internal void Fault(ulong owner)
        {
            mFaults[owner] = true;
            RouteOwnerFaulted faulted = Faulted;
            if (faulted != null)
            {
                try { faulted(owner); }
                catch (Exception) { /* the fault mark is set; only the notice was lost */ }
            }
        }

        // Removes the owner's fault mark (piece 2: faults clear). The caller clears only when the owner's recovery says
        // so (CopyRecovery.FaultCleared: every run of the owner returned and its rebaseline was applied), never on a
        // timeout. A fence the owner still has stays: this clears the mark, not an obligation. True when it was set.
        internal bool ClearFault(ulong owner)
        {
            return mFaults.Remove(owner);
        }

        internal void RetireFence(ulong owner)
        {
            mFences.Remove(owner);
            Fault(owner);
        }

        // Piece 4's fence rule (RouteSlotCoordinator.SettleFence): the obligation is met by the server's newest slot
        // answer, so the fence goes without a fault mark. Only with no run of the owner out. True when a fence went.
        internal bool SettleFence(ulong owner)
        {
            return !HasRuns(owner) && !IsFaulted(owner) && mFences.Remove(owner);
        }
    }

    // Compatibility with the already running shell. The slot operation and record storage stay
    // in their existing common boundary; this adapter adds no second slot implementation or FIFO.
    internal sealed class RouteSlotReplay
    {
        private readonly MethodInfo mReplay;
        private readonly MethodInfo mHold;
        private readonly MethodInfo mRelease;
        private readonly FieldInfo mHeld;
        private readonly FieldInfo mReleased;
        private readonly FieldInfo mHeldCount;
        private readonly FieldInfo mDroppedCount;

        internal RouteSlotReplay(Type host)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            if (host == null)
            {
                throw new InvalidOperationException("slot replay host unavailable");
            }

            mReplay = host.GetMethod("ReplayProp", flags, null, new Type[] { typeof(string[]), typeof(string) }, null);
            mHold = host.GetMethod("HoldForRoute", flags, null, new Type[] { typeof(ulong), typeof(string) }, null);
            mRelease = host.GetMethod("ReleaseHeldLines", flags, null, new Type[] { typeof(ulong) }, null);
            mHeld = host.GetField("sRouteHeldLines", flags);
            mReleased = host.GetField("sRouteReleasedLines", flags);
            mHeldCount = host.GetField("sRouteLinesHeld", flags);
            mDroppedCount = host.GetField("sRouteLinesDropped", flags);
            if (mReplay == null || mReplay.ReturnType != typeof(bool) || mHold == null || mHold.ReturnType != typeof(void)
                || mRelease == null || mRelease.ReturnType != typeof(void)
                || mHeld == null || !(mHeld.GetValue(null) is IDictionary) || mReleased == null || !(mReleased.GetValue(null) is IList)
                || mHeldCount == null || mHeldCount.FieldType != typeof(long)
                || mDroppedCount == null || mDroppedCount.FieldType != typeof(long))
            {
                throw new InvalidOperationException("slot replay compatibility contract unavailable");
            }
        }

        internal bool Replay(string[] fields)
        {
            return (bool)mReplay.Invoke(null, new object[] { fields, fields[1] });
        }

        internal void Release(ulong owner)
        {
            mRelease.Invoke(null, new object[] { owner });
        }

        // Piece 4's fence rule: removes the owner's held slot lines (T, Tx, B, U) and, from the released prefix, the
        // fence's first line, and returns what it removed (in held order) for the caller's skip record. Every other held
        // line stays where it was.
        internal List<string> DropSlotLines(ulong owner, string firstLine)
        {
            List<string> dropped = new List<string>();
            IDictionary held = mHeld.GetValue(null) as IDictionary;
            IList released = mReleased.GetValue(null) as IList;
            if (held == null || released == null) throw new InvalidOperationException("slot FIFO unavailable");
            IList ownerRows = held.Contains(owner) ? held[owner] as IList : null;
            if (ownerRows != null)
            {
                for (int i = 0; i < ownerRows.Count; i++)
                {
                    string row = ownerRows[i] as string;
                    if (IsSlotLine(row))
                    {
                        dropped.Add(row);
                        ownerRows.RemoveAt(i);
                        i--;
                    }
                }
            }

            if (firstLine != null && released.Contains(firstLine))
            {
                released.Remove(firstLine);
                dropped.Add(firstLine);
            }

            return dropped;
        }

        private static bool IsSlotLine(string row)
        {
            if (row == null)
            {
                return false;
            }

            string[] f = row.Split('|');
            return f.Length > 2 && (f[1] == "T" || f[1] == "Tx" || f[1] == "B" || f[1] == "U");
        }

        internal void RequireEmptyQueues()
        {
            IDictionary held = mHeld.GetValue(null) as IDictionary;
            IList released = mReleased.GetValue(null) as IList;
            if (held == null || released == null || held.Count != 0 || released.Count != 0)
                throw new InvalidOperationException("presentation route queues must be empty before module replacement");
        }

        // With an admitted, unique positive first record and no reset, absence from both
        // queues after native completion means the shell transferred it into its current
        // released-work prefix. Prior SACS rows in that prefix may then play before the slot.
        internal bool WaitingForTransfer(ulong owner, string line)
        {
            IDictionary held = mHeld.GetValue(null) as IDictionary;
            IList released = mReleased.GetValue(null) as IList;
            if (held == null || released == null) throw new InvalidOperationException("slot FIFO unavailable");
            IList ownerRows = held.Contains(owner) ? held[owner] as IList : null;
            return (ownerRows != null && ownerRows.Contains(line)) || released.Contains(line);
        }

        internal bool Hold(ulong owner, string line)
        {
            IDictionary held = mHeld.GetValue(null) as IDictionary;
            IList before = held == null || !held.Contains(owner) ? null : held[owner] as IList;
            int count = before == null ? 0 : before.Count;
            long accepted = (long)mHeldCount.GetValue(null);
            long dropped = (long)mDroppedCount.GetValue(null);
            if (held == null || accepted == long.MaxValue)
            {
                return false;
            }

            mHold.Invoke(null, new object[] { owner, line });
            IList after = held.Contains(owner) ? held[owner] as IList : null;
            // At most one more: a copy that waits for its stop has its superseded lines collapsed before the line
            // joins (CopyRecoveryHost.BeforeHold), and the new line is still the last.
            return after != null && after.Count >= 1 && after.Count <= count + 1 && (string)after[after.Count - 1] == line
                && (long)mHeldCount.GetValue(null) == accepted + 1L && (long)mDroppedCount.GetValue(null) == dropped;
        }
    }
}
