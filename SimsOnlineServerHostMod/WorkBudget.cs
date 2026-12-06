// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Piece 7, part 1 (internal documentation): a client's deferrable work per update, paid in measured ms.
    //
    // A client applied every due delayed batch in one update (up to 512) and announcements by object count, though one
    // object's lines cost from almost nothing to tens of ms (Z and An about 2 ms each, 11-16). The budget gives each
    // update AllowanceMs of deferrable work and lets the rest wait, a bounded time: the user accepted up to 150 ms more
    // lateness for a line (2026-11-19).
    //
    // Use, once per update:
    //   budget.Begin();
    //   while (an item waits) {
    //       if (!budget.Next(WorkBudget.Due, WorkBudget.PredictMs(lines, ledger), lateByMs > budget.LateMs)) break;
    //       ... apply the item whole ...
    //       budget.Spent(WorkBudget.Due, measuredMs);
    //   }
    //
    // Rules (unit tests in DedicatedServer.Tests/WorkBudgetTests.cs):
    //   - Off (budget.on 0): every Next says yes, so the caller does what it did before piece 7.
    //   - The budget is checked between items, never inside one: an item that runs is applied whole.
    //   - The first item of each class in an update always runs, so every queue moves each update.
    //   - An overdue item (past budget.late-ms, or an announcement past its age limit) always runs, counted forced.
    //   - Any other item runs only if its predicted cost fits what is left; else it waits, counted, and the caller stops
    //     that class for this update (only the tail of a queue waits, so the order holds).
    //   - Next reserves the predicted cost; Spent replaces the class's reservations with the measured time.
    //   - Work that is never deferred (the playout, transforms on arrival, clock lines) is not charged here.
    internal sealed class WorkBudget
    {
        // The classes, in the order the update spends them.
        internal const int Due = 0;       // due delayed batches (LineDelay.ApplyDue)
        internal const int Announce = 1;  // announcement groups (AnnounceSpread)
        internal const int Baseline = 2;  // repair and baseline steps (BaselineTxnStore)
        internal const int Classes = 3;

        // budget.on: off, every Next says yes (the behaviour before piece 7).
        internal bool On;
        // budget.client-ms: the mod's deferrable work per update.
        internal double AllowanceMs = 10.0;
        // budget.late-ms: a batch this far past its due time applies anyway (forced).
        internal double LateMs = 150.0;

        private double mUsedMs;
        private readonly double[] mReservedMs = new double[Classes];
        private readonly bool[] mRanThisUpdate = new bool[Classes];
        private readonly long[] mRan = new long[Classes];
        private readonly long[] mWaited = new long[Classes];
        private readonly long[] mForced = new long[Classes];
        private long mUpdates;
        private double mOverMaxMs;

        // A new update: the allowance is whole again.
        internal void Begin()
        {
            NoteOver();
            mUsedMs = 0.0;
            for (int i = 0; i < Classes; i++)
            {
                mReservedMs[i] = 0.0;
                mRanThisUpdate[i] = false;
            }

            mUpdates++;
        }

        // May an item of workClass with this predicted cost run now? overdue: past its lateness or age limit (it runs,
        // counted forced). The first item of each class in an update always runs. A yes reserves predictedMs until
        // Spent replaces it with the measured time.
        internal bool Next(int workClass, double predictedMs, bool overdue)
        {
            int cls = Class(workClass);
            double cost = predictedMs > 0.0 && !double.IsNaN(predictedMs) ? predictedMs : 0.0;
            if (On && !overdue && mRanThisUpdate[cls] && cost > LeftMs)
            {
                mWaited[cls]++;
                return false;
            }

            if (On && overdue)
            {
                mForced[cls]++;
            }

            mRan[cls]++;
            mRanThisUpdate[cls] = true;
            mReservedMs[cls] += cost;
            mUsedMs += cost;
            return true;
        }

        // The measured ms of what workClass ran since its last Spent (replaces the reservations Next made).
        internal void Spent(int workClass, double actualMs)
        {
            int cls = Class(workClass);
            double actual = actualMs > 0.0 && !double.IsNaN(actualMs) ? actualMs : 0.0;
            mUsedMs += actual - mReservedMs[cls];
            mReservedMs[cls] = 0.0;
            if (mUsedMs < 0.0)
            {
                mUsedMs = 0.0;
            }
        }

        // What is left of this update's allowance (never below 0).
        internal double LeftMs
        {
            get { return AllowanceMs - mUsedMs > 0.0 ? AllowanceMs - mUsedMs : 0.0; }
        }

        // What this update has used so far (reserved and measured).
        internal double UsedMs
        {
            get { return mUsedMs; }
        }

        internal long Ran(int workClass)
        {
            return mRan[Class(workClass)];
        }

        internal long Waited(int workClass)
        {
            return mWaited[Class(workClass)];
        }

        internal long Forced(int workClass)
        {
            return mForced[Class(workClass)];
        }

        // The predicted cost of these lines: the sum of their kinds' running costs (costs null: the seeds).
        internal static double PredictMs(IList<string> lines, FrameLedger costs)
        {
            if (lines == null)
            {
                return 0.0;
            }

            double us = 0.0;
            for (int i = 0; i < lines.Count; i++)
            {
                string kind = FrameLedger.Clean(LineKindCounts.KindOf(lines[i]));
                us += costs != null ? costs.KindCostUs(kind) : FrameLedger.SeedUs(kind);
            }

            return us / 1000.0;
        }

        // on:<0|1>/ms:<allowance>/late:<ms>/updates:<n>/ran:<due>.<announce>.<baseline>/waited:.../forced:...
        // /overMax:<ms> (the most an update went past its allowance).
        internal string Report()
        {
            NoteOver();
            CultureInfo c = CultureInfo.InvariantCulture;
            return "on:" + (On ? "1" : "0") + "/ms:" + AllowanceMs.ToString("F1", c) + "/late:" + LateMs.ToString("F0", c)
                + "/updates:" + mUpdates.ToString(c) + "/ran:" + Join(mRan) + "/waited:" + Join(mWaited) + "/forced:" + Join(mForced)
                + "/overMax:" + mOverMaxMs.ToString("F1", c);
        }

        private void NoteOver()
        {
            if (mUsedMs - AllowanceMs > mOverMaxMs)
            {
                mOverMaxMs = mUsedMs - AllowanceMs;
            }
        }

        private static string Join(long[] values)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            string text = "";
            for (int i = 0; i < values.Length; i++)
            {
                text += (i == 0 ? "" : ".") + values[i].ToString(c);
            }

            return text;
        }

        private static int Class(int workClass)
        {
            return workClass < 0 || workClass >= Classes ? Baseline : workClass;
        }
    }
}
