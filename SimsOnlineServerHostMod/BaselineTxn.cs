// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Piece 7, part 3 (internal documentation): a client baseline (a resync, a rebuild's phase 3, an announced
    // group) as an ordered list of steps that resumes in the next update when it does not fit in this one.
    //
    // Each of these was applied whole in the batch that started it. On rig-360 piece 4's resync of Pablo, riding a
    // taxi, queued 27 lines 261 ms before a paired 333 ms client frame. The user's answer (2026-11-19): a resync waits
    // while the copy rides a buffered car (NotRiding, 20 s limit). Only the mod's own resync and rebuild are
    // transactions here; the front door's snapshot baselines are a later piece.
    //
    // Rules (unit tests in DedicatedServer.Tests/BaselineTxnTests.cs):
    //   - Steps run in order; a step is applied whole or not at all, and the cursor moves past it only when applied.
    //   - A step whose dependency does not hold is Deferred, with the dependency and the time it began to wait. Past
    //     LimitMs of waiting on it the transaction is Faulted. A Current miss (the stamp no longer holds) rejects at once.
    //   - A transaction made under a stamp that no longer holds (a reset, a rebind of its id) is Rejected before any
    //     further step runs: a stale step never applies.
    //   - The store runs the oldest transactions first, each while WorkBudget's Baseline class lets its next step run.
    //     One that waits on a dependency does not hold back the next. A reset drops them all (their remaining lines go to
    //     the skip record); a Rebound(id) rejects that id's.
    //   - A finished transaction (Applied, Rejected, Faulted) leaves the store and its owner hears it (Finished); that is
    //     where an owner charges a shared budget, once (piece 4's repair budget for a resync).

    // The one dependency a step waits on.
    internal enum TxnNeeds
    {
        None = 0,
        ObjectBound = 1,    // the object or Sim resolves (StreamedSet says bound); limit 2.5 s
        DriverAcquired = 2, // the step's driver has its handle; limit 5 s
        ParentBound = 3,    // the parent the step names is bound; limit 5 s
        NoNativeRun = 4,    // piece 2 has no live run for the copy; limit 20 s
        NotRiding = 5,      // the copy's carrier has no playout track with poses waiting; limit 20 s
        Current = 6,        // piece 1's session and binding stamp still hold; a miss rejects at once
    }

    internal enum TxnState
    {
        Pending = 0,
        Running = 1,
        Applied = 2,
        Deferred = 3,
        Rejected = 4,
        Faulted = 5,
    }

    // A group of lines or one action, applied whole.
    internal sealed class TxnStep
    {
        internal string Label;
        internal string[] Lines;      // null for an action step
        internal TxnNeeds Needs;
        internal string Key;          // what Needs names (an id, a driver)
        internal double PredictedMs;
    }

    // The game side the transactions run against.
    internal interface ITxnHost
    {
        // Does the dependency hold now?
        bool Holds(TxnNeeds needs, string key);

        // Applies one step whole. False: it failed (the transaction faults). ms: what it took (0 when not measured).
        bool Apply(BaselineTxn txn, TxnStep step, out double ms);
    }

    // A transaction ended (Applied, Rejected or Faulted): its owner hears it.
    internal delegate void TxnFinished(BaselineTxn txn);

    internal sealed class BaselineTxn
    {
        // owner: who gets the result ("resync", "rebuild", "announce"); subject: the server id it is about (Rebound);
        // stamp: piece 1's stamp it was made under (null: no stamp check).
        internal BaselineTxn(string owner, ulong subject, SessionStamp stamp)
        {
            Owner = owner;
            Subject = subject;
            Stamp = stamp;
        }

        internal readonly string Owner;
        internal readonly ulong Subject;
        internal readonly SessionStamp Stamp;
        internal object Tag; // the owner's own data

        private readonly List<TxnStep> mSteps = new List<TxnStep>();
        private int mCursor;
        private TxnState mState = TxnState.Pending;
        private TxnNeeds mWaitingOn = TxnNeeds.None;
        private long mWaitingSinceMs;
        private string mReason;
        private double mSpentMs;

        internal BaselineTxn Add(string label, string[] lines, TxnNeeds needs, string key, double predictedMs)
        {
            TxnStep step = new TxnStep();
            step.Label = label;
            step.Lines = lines;
            step.Needs = needs;
            step.Key = key;
            step.PredictedMs = predictedMs;
            mSteps.Add(step);
            return this;
        }

        internal int Count
        {
            get { return mSteps.Count; }
        }

        internal int Cursor
        {
            get { return mCursor; }
        }

        internal TxnState State
        {
            get { return mState; }
        }

        internal bool Finished
        {
            get { return mState == TxnState.Applied || mState == TxnState.Rejected || mState == TxnState.Faulted; }
        }

        // The dependency waited on while Deferred (None otherwise), and since when.
        internal TxnNeeds WaitingOn
        {
            get { return mState == TxnState.Deferred ? mWaitingOn : TxnNeeds.None; }
        }

        internal long WaitingSinceMs
        {
            get { return mWaitingSinceMs; }
        }

        // Why it was rejected or faulted (null otherwise).
        internal string Reason
        {
            get { return mReason; }
        }

        // The measured time of its applied steps.
        internal double SpentMs
        {
            get { return mSpentMs; }
        }

        // The next step's predicted cost (0 when finished).
        internal double NextCostMs
        {
            get { return Finished || mCursor >= mSteps.Count ? 0.0 : mSteps[mCursor].PredictedMs; }
        }

        // Runs the next step if its dependency holds; the state it leaves. session: the stamp check (null: none).
        internal TxnState Step(ITxnHost host, PresentationSession session, long nowMs)
        {
            double ms;
            if (Ready(host, session, nowMs))
            {
                Apply(host, out ms);
            }

            return mState;
        }

        // Can the next step run now? Not ready leaves it Deferred, or finished (Rejected, Faulted, Applied).
        internal bool Ready(ITxnHost host, PresentationSession session, long nowMs)
        {
            if (Finished)
            {
                return false;
            }

            if (mCursor >= mSteps.Count)
            {
                mState = TxnState.Applied;
                return false;
            }

            if (Stamp != null && session != null && !Stamp.Current(session))
            {
                Reject("stale");
                return false;
            }

            TxnStep step = mSteps[mCursor];
            if (step.Needs == TxnNeeds.None || (host != null && host.Holds(step.Needs, step.Key)))
            {
                return true;
            }

            if (step.Needs == TxnNeeds.Current)
            {
                Reject("stale");
                return false;
            }

            if (mState != TxnState.Deferred || mWaitingOn != step.Needs)
            {
                mWaitingOn = step.Needs;
                mWaitingSinceMs = nowMs;
            }

            mState = TxnState.Deferred;
            if (nowMs - mWaitingSinceMs >= LimitMs(step.Needs))
            {
                mState = TxnState.Faulted;
                mReason = "limit." + NeedsName(step.Needs);
            }

            return false;
        }

        // Applies the next step (Ready said yes). The state it leaves.
        internal TxnState Apply(ITxnHost host, out double ms)
        {
            ms = 0.0;
            if (Finished || mCursor >= mSteps.Count)
            {
                return mState;
            }

            TxnStep step = mSteps[mCursor];
            bool ok;
            try
            {
                ok = host != null && host.Apply(this, step, out ms);
            }
            catch (Exception)
            {
                ok = false;
            }

            mSpentMs += ms > 0.0 ? ms : 0.0;
            if (!ok)
            {
                mState = TxnState.Faulted;
                mReason = "step." + (step.Label ?? mCursor.ToString(CultureInfo.InvariantCulture));
                return mState;
            }

            mCursor++;
            mWaitingOn = TxnNeeds.None;
            mState = mCursor >= mSteps.Count ? TxnState.Applied : TxnState.Running;
            return mState;
        }

        // Ends it as Rejected (a reset, a rebind, stale). A finished transaction keeps its outcome.
        internal void Reject(string reason)
        {
            if (Finished)
            {
                return;
            }

            mState = TxnState.Rejected;
            mReason = reason;
        }

        // The result in one word or two, for reports: applied, deferred.<needs>.<ageMs>, rejected.<reason>,
        // faulted.<reason>, running.<cursor>.<count>, pending. No report separator in it.
        internal string Outcome(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            switch (mState)
            {
                case TxnState.Applied:
                    return "applied";
                case TxnState.Deferred:
                    return "deferred." + NeedsName(mWaitingOn) + "." + (nowMs - mWaitingSinceMs).ToString(c);
                case TxnState.Rejected:
                    return "rejected." + FrameLedger.Clean(mReason);
                case TxnState.Faulted:
                    return "faulted." + FrameLedger.Clean(mReason);
                case TxnState.Running:
                    return "running." + mCursor.ToString(c) + "." + mSteps.Count.ToString(c);
                default:
                    return "pending";
            }
        }

        // How long a dependency may hold a step back before the transaction faults.
        internal static long LimitMs(TxnNeeds needs)
        {
            switch (needs)
            {
                case TxnNeeds.ObjectBound:
                    return 2500L;
                case TxnNeeds.NoNativeRun:
                case TxnNeeds.NotRiding:
                    return 20000L;
                default:
                    return 5000L;
            }
        }

        internal static string NeedsName(TxnNeeds needs)
        {
            switch (needs)
            {
                case TxnNeeds.ObjectBound:
                    return "objectBound";
                case TxnNeeds.DriverAcquired:
                    return "driverAcquired";
                case TxnNeeds.ParentBound:
                    return "parentBound";
                case TxnNeeds.NoNativeRun:
                    return "noNativeRun";
                case TxnNeeds.NotRiding:
                    return "notRiding";
                case TxnNeeds.Current:
                    return "current";
                default:
                    return "none";
            }
        }

        // The lines of the steps not applied yet.
        internal List<string> RemainingLines()
        {
            List<string> lines = new List<string>();
            for (int i = mCursor; i < mSteps.Count; i++)
            {
                if (mSteps[i].Lines != null)
                {
                    lines.AddRange(mSteps[i].Lines);
                }
            }

            return lines;
        }
    }

    // Every transaction of the presentation session, run oldest first by WorkBudget's Baseline class.
    internal sealed class BaselineTxnStore : ISessionOwned
    {
        // Each line a reset or rebind drops, for the caller's skip record; null: only counted.
        internal SessionLineSink Dropped;
        // Each finished transaction (Applied, Rejected, Faulted), for its owner.
        internal TxnFinished Finished;
        // The session the stamps are checked against (null: none).
        internal PresentationSession Session;

        private readonly List<BaselineTxn> mTxns = new List<BaselineTxn>();
        private long mApplied, mRejected, mFaulted, mSteps, mDroppedTxns, mDroppedLines, mDeferrals;

        public string Name
        {
            get { return "baselineTxn"; }
        }

        internal void Add(BaselineTxn txn)
        {
            if (txn != null)
            {
                mTxns.Add(txn);
            }
        }

        internal int Waiting
        {
            get { return mTxns.Count; }
        }

        // The transactions still in the store, oldest first.
        internal IList<BaselineTxn> Transactions
        {
            get { return mTxns.AsReadOnly(); }
        }

        // One update's share: the oldest transactions' next steps while the budget lasts. A transaction that waits does
        // not hold back the others. Returns the steps applied.
        internal int Run(WorkBudget budget, ITxnHost host, long nowMs)
        {
            int applied = 0;
            bool spent = false;
            for (int i = 0; i < mTxns.Count && !spent; i++)
            {
                BaselineTxn txn = mTxns[i];
                while (!txn.Finished)
                {
                    TxnState before = txn.State;
                    if (!txn.Ready(host, Session, nowMs))
                    {
                        if (txn.State == TxnState.Deferred && before != TxnState.Deferred)
                        {
                            mDeferrals++;
                        }

                        break;
                    }

                    if (budget != null && !budget.Next(WorkBudget.Baseline, txn.NextCostMs, false))
                    {
                        spent = true;
                        break;
                    }

                    double ms;
                    TxnState state = txn.Apply(host, out ms);
                    if (budget != null)
                    {
                        budget.Spent(WorkBudget.Baseline, ms);
                    }

                    if (state == TxnState.Applied || state == TxnState.Running)
                    {
                        applied++;
                        mSteps++;
                    }
                }
            }

            Sweep(false);
            return applied;
        }

        // A new session: every transaction goes, its remaining lines to Dropped. Returns the transactions dropped.
        public int Drop(int newGeneration)
        {
            int dropped = mTxns.Count;
            for (int i = 0; i < mTxns.Count; i++)
            {
                DropLines(mTxns[i]);
            }

            mDroppedTxns += dropped;
            mTxns.Clear();
            return dropped;
        }

        // serverId's binding moved: its transactions are rejected (PresentationSession.Register's rebound hook).
        internal void Rebound(ulong serverId)
        {
            bool any = false;
            for (int i = 0; i < mTxns.Count; i++)
            {
                if (mTxns[i].Subject == serverId && !mTxns[i].Finished)
                {
                    DropLines(mTxns[i]);
                    mTxns[i].Reject("rebound");
                    any = true;
                }
            }

            if (any)
            {
                Sweep(true);
            }
        }

        // waiting:<n>/applied:<n>/rejected:<n>/faulted:<n>/deferrals:<n>/steps:<n>/dropped:<n>/droppedLines:<n>
        // /oldest:<outcome>
        internal string Report(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "waiting:" + mTxns.Count.ToString(c) + "/applied:" + mApplied.ToString(c) + "/rejected:" + mRejected.ToString(c)
                + "/faulted:" + mFaulted.ToString(c) + "/deferrals:" + mDeferrals.ToString(c) + "/steps:" + mSteps.ToString(c)
                + "/dropped:" + mDroppedTxns.ToString(c) + "/droppedLines:" + mDroppedLines.ToString(c)
                + "/oldest:" + (mTxns.Count == 0 ? "-" : mTxns[0].Outcome(nowMs));
        }

        private void DropLines(BaselineTxn txn)
        {
            List<string> lines = txn.RemainingLines();
            mDroppedLines += lines.Count;
            for (int k = 0; Dropped != null && k < lines.Count; k++)
            {
                Dropped(lines[k]);
            }
        }

        // Finished transactions leave, oldest first, and their owners hear it. linesDone: their lines were recorded.
        private void Sweep(bool linesDone)
        {
            for (int i = 0; i < mTxns.Count;)
            {
                BaselineTxn txn = mTxns[i];
                if (!txn.Finished)
                {
                    i++;
                    continue;
                }

                mTxns.RemoveAt(i);
                if (txn.State == TxnState.Applied)
                {
                    mApplied++;
                }
                else
                {
                    if (txn.State == TxnState.Rejected)
                    {
                        mRejected++;
                    }
                    else
                    {
                        mFaulted++;
                    }

                    if (!linesDone && txn.Reason != "rebound")
                    {
                        DropLines(txn);
                    }
                }

                if (Finished != null)
                {
                    Finished(txn);
                }
            }
        }
    }
}
