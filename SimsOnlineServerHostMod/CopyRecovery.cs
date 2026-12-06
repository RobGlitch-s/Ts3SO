// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Where a copy is in its recovery (internal documentation, piece 2, "One lifecycle per copy").
    internal enum CopyRecoveryState
    {
        Idle,
        Running,
        StopRequested,
        Stuck,
        Confirmed,
        Faulted
    }

    // What Update asks the caller to do now.
    internal enum CopyRecoveryAction
    {
        None,
        RequestStop, // once per walk: StopClientRoute, nothing stronger
        Rebaseline   // the copy is Confirmed: release its collapsed lines, place it, then call RebaselineApplied
    }

    // What a runner's return meant.
    internal enum CopyRecoveryReturn
    {
        Unknown,      // no live or retired record holds this task: apply nothing
        StillRunning, // another run of the same walk is still live: wait for it
        Idle,         // an ordinary end: release the held lines as today
        Confirmed,    // the native confirmation after a stop (or a fault): Update now asks for the rebaseline
        Retired       // a run from before a presentation reset: its record is confirmed and nothing is applied
    }

    // The bounds, named so the caller can wire tunables to them. The defaults are the spec's.
    internal sealed class CopyRecoveryLimits
    {
        internal const long DefaultHoldLimitMs = 20000;      // today's ClientRouteMaxHold
        internal const long DefaultServerEndGraceMs = 3000;  // today's wedge grace
        internal const long DefaultConfirmLimitMs = 10000;
        internal const long DefaultStuckLimitMs = 60000;
        internal const int DefaultRepairLimit = 3;
        internal const long DefaultRepairWindowMs = 120000;

        internal long HoldLimitMs = DefaultHoldLimitMs;
        internal long ServerEndGraceMs = DefaultServerEndGraceMs;
        internal long ConfirmLimitMs = DefaultConfirmLimitMs;
        internal long StuckLimitMs = DefaultStuckLimitMs;
        internal int RepairLimit = DefaultRepairLimit;
        internal long RepairWindowMs = DefaultRepairWindowMs;
    }

    // The stair-waiter flag for a Sim in the report ("1", "0" or "?"); the caller reads it from the census.
    internal delegate string CopyStairWaiter(ulong sim);

    // The attachment side's hold cause for a Sim: the pending fence's id while its lines wait behind that fence with no
    // walk run, else null (CopyRecoveryHost asks the module through PresentationModules.HoldFence).
    internal delegate string CopyHoldFence(ulong sim);

    // Whether the fence clock is on now (ServerHostMain: the tunable walk.recovery-fence-clock, default off). Read at
    // every use, so a tune turns the clock on or off without a build. Null: on (a test's host).
    internal delegate bool CopyFenceClockOn();

    // Report-only diagnostics (the motion watch, ServerHostMain): whether this Sim is watched now, and its event note.
    // A note is built only for a watched Sim; neither changes anything the recovery decides.
    internal delegate bool CopyWatched(ulong sim);
    internal delegate void CopyNote(ulong sim, string what);

    // Client side: one lifecycle per local Sim that has a client walk or held lines (piece 2: bounded native-task
    // recovery). Pure: the caller supplies the clock (nowMs) on every call and does every native thing itself. This class
    // never wakes, cancels, destroys or completes a native task; the only native confirmation is RunnerReturned, called
    // from the runner's finally inside the native task's own body (a missing task or stack is not evidence of completion,
    // learning 2026-11-13-published-stair-waiters-do-not-establish).
    //
    //   Running       -> Idle on the last run's return; StopRequested when the walk has run HoldLimitMs, or the server's
    //                    walk ended ServerEndGraceMs ago (Update returns RequestStop, once per walk).
    //   StopRequested -> Confirmed on the last run's return; Stuck after ConfirmLimitMs.
    //   Stuck         -> Confirmed on the last run's return; Faulted after StuckLimitMs.
    //   Faulted       -> Confirmed on the last run's return; a reset (Retire) ends it.
    //   Confirmed     -> Idle when the rebaseline is applied, or Faulted when that is more than RepairLimit rebaselines
    //                    within RepairWindowMs.
    // A second hold cause, the attachment fence (NoteFence): a copy with no walk run whose lines wait behind a pending
    // RouteSlotCoordinator fence (not ready, or its first slot line not yet transferred). Its record is Running with a
    // fence id and no run, then Stuck after HoldLimitMs (reported as sim@stuck:ageMs:fence-<id>:held; its held lines
    // are kept whole: CopyRecoveryHost.Waits is false for a fence). Report-only: no stop is asked, nothing is retired, released or flushed; when the
    // fence clears (NoteFence with null) the record is Idle again and the lines release as they always did. A walk run
    // that starts (WalkStarted) or an owed rebaseline (OwnerFaulted) ends the fence cause. Stuck is final for a fence:
    // it does not escalate to Faulted.
    // Several runs per Sim are possible (by task id): a record confirms only when the last live run has returned.
    // No static state: the caller owns the instance. As an ISessionOwned its Drop retires (Retire), it never clears runs.
    // Unit tests: DedicatedServer.Tests/CopyRecoveryTests.cs.
    internal sealed class CopyRecovery : ISessionOwned
    {
        private sealed class Record
        {
            internal readonly ulong Sim;
            internal CopyRecoveryState State = CopyRecoveryState.Idle;
            internal long SinceMs;          // when State was entered
            internal long WalkStartMs;
            internal long ServerEndMs = -1; // -1: the server's walk has not ended
            internal bool StopAsked;        // RequestStop already returned for this walk
            internal bool Due;              // a rebaseline is owed (a stopped walk confirmed, or OwnerFaulted)
            internal bool Rebaselined;      // a rebaseline was applied since the last run started or fault was noted
            internal int Generation;        // the session it began in; a retired record keeps its old one
            internal int Held;
            internal string FenceId;        // not null: the copy's lines wait behind an attachment fence, no walk run
            internal long FenceStartMs;     // when the fence hold started (its clock: HoldLimitMs to Stuck)
            internal bool ReconcileAsked;   // piece 4's rung 3 asked the stop (ReconcileStop): the next Update asks it
            internal bool Clocked;          // retired by a session reset with runs out: its stop clock keeps running
            internal bool ClockPending;     // Clocked, and the clock starts at the next Update (a reset has no time)
            internal readonly List<ulong> Runs = new List<ulong>();
            internal readonly List<long> Repairs = new List<long>();
            internal readonly List<long> ReconcileRepairs = new List<long>(); // piece 4's resyncs: the shared budget

            internal Record(ulong sim)
            {
                Sim = sim;
            }
        }

        private readonly Dictionary<ulong, Record> mLive = new Dictionary<ulong, Record>();
        private readonly List<Record> mRetired = new List<Record>();
        private CopyRecoveryLimits mLimits = new CopyRecoveryLimits();
        private int mGeneration;
        private long mConfirmed;
        private long mRebaselines;
        private long mCollapsed;
        private long mRetiredConfirmed;
        private long mReconcileStops;
        private long mRetiredOne;
        private readonly Dictionary<string, long> mUnknownKinds = new Dictionary<string, long>();
        private CopyWatched mWatched;
        private CopyNote mNote;

        internal CopyRecoveryLimits Limits
        {
            get { return mLimits; }
            set { mLimits = value ?? new CopyRecoveryLimits(); }
        }

        // The motion watch's notes for the fence clock (start, id change, stuck, end). Null: none.
        internal void Watch(CopyWatched watched, CopyNote note)
        {
            mWatched = watched;
            mNote = note;
        }

        // True when a note for this Sim would be kept now (a watch runs on it). A failing query is false.
        internal bool Noting(ulong sim)
        {
            if (mWatched == null || mNote == null)
            {
                return false;
            }

            try
            {
                return mWatched(sim);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal void Say(ulong sim, string what)
        {
            if (mNote == null)
            {
                return;
            }

            try
            {
                mNote(sim, what);
            }
            catch (Exception)
            {
                // Report-only: a failing note changes nothing.
            }
        }

        internal int Generation
        {
            get { return mGeneration; }
        }

        // Native confirmations after a stop or fault (live and retired), rebaselines applied, held lines collapsed away.
        internal long ConfirmedTotal
        {
            get { return mConfirmed; }
        }

        internal long Rebaselines
        {
            get { return mRebaselines; }
        }

        internal long CollapsedTotal
        {
            get { return mCollapsed; }
        }

        internal long RetiredConfirmed
        {
            get { return mRetiredConfirmed; }
        }

        // Runs of live records still out (not yet returned).
        internal int LiveRuns
        {
            get
            {
                int runs = 0;
                foreach (Record record in mLive.Values)
                {
                    runs += record.Runs.Count;
                }

                return runs;
            }
        }

        // Runs still out of the records retired from this session generation.
        internal int RetiredRunsFrom(int generation)
        {
            int runs = 0;
            for (int i = 0; i < mRetired.Count; i++)
            {
                if (mRetired[i].Generation == generation)
                {
                    runs += mRetired[i].Runs.Count;
                }
            }

            return runs;
        }

        // Runs of retired records still out.
        internal int RetiredRuns
        {
            get
            {
                int runs = 0;
                for (int i = 0; i < mRetired.Count; i++)
                {
                    runs += mRetired[i].Runs.Count;
                }

                return runs;
            }
        }

        // The live record's state; a run a session reset retired that is Stuck or Faulted now reads through when it is
        // the more severe (Faulted over Stuck over the rest), so the reconcile still sees a copy whose old task never
        // returned.
        internal CopyRecoveryState StateOf(ulong sim)
        {
            Record record;
            CopyRecoveryState live = mLive.TryGetValue(sim, out record) ? record.State : CopyRecoveryState.Idle;
            CopyRecoveryState retired = ClockedStateOf(sim);
            if (retired == CopyRecoveryState.Faulted || (retired == CopyRecoveryState.Stuck && live != CopyRecoveryState.Faulted))
            {
                return retired;
            }

            return live;
        }

        // The most severe state of this Sim's reset-retired records with runs out: Faulted, Stuck, StopRequested, or Idle
        // when none.
        internal CopyRecoveryState ClockedStateOf(ulong sim)
        {
            CopyRecoveryState worst = CopyRecoveryState.Idle;
            for (int i = 0; i < mRetired.Count; i++)
            {
                Record retired = mRetired[i];
                if (retired.Sim != sim || !retired.Clocked || retired.Runs.Count == 0)
                {
                    continue;
                }

                if (retired.State == CopyRecoveryState.Faulted
                    || (retired.State == CopyRecoveryState.Stuck && worst != CopyRecoveryState.Faulted)
                    || (retired.State == CopyRecoveryState.StopRequested && worst == CopyRecoveryState.Idle))
                {
                    worst = retired.State;
                }
            }

            return worst;
        }

        // The Sims with a live record, and those with a reset-retired run out (its clock moves in Update), for the
        // caller's per-update loop (Update each one).
        internal ulong[] Sims()
        {
            List<ulong> clocked = new List<ulong>();
            for (int i = 0; i < mRetired.Count; i++)
            {
                Record retired = mRetired[i];
                if (retired.Clocked && retired.Runs.Count > 0 && !mLive.ContainsKey(retired.Sim) && !clocked.Contains(retired.Sim))
                {
                    clocked.Add(retired.Sim);
                }
            }

            if (clocked.Count > 0)
            {
                ulong[] all = new ulong[mLive.Count + clocked.Count];
                mLive.Keys.CopyTo(all, 0);
                clocked.CopyTo(all, mLive.Count);
                return all;
            }

            ulong[] sims = new ulong[mLive.Count];
            mLive.Keys.CopyTo(sims, 0);
            return sims;
        }

        // A client walk run started for this Sim. The first run of an Idle record starts a walk (Running, the clocks
        // reset); a run that joins a walk already under way adds to it and moves no clock.
        internal void WalkStarted(ulong sim, ulong taskId, long nowMs)
        {
            Record record = Live(sim);
            EndFence(record, nowMs, "walk run " + taskId.ToString(CultureInfo.InvariantCulture)); // a walk joins a fence-held copy: walk semantics from here, its clocks start now
            if (record.State == CopyRecoveryState.Idle || record.State == CopyRecoveryState.Confirmed)
            {
                // From Confirmed: the owed rebaseline (Due) waits for this walk's return.
                Enter(record, CopyRecoveryState.Running, nowMs);
                record.WalkStartMs = nowMs;
                record.ServerEndMs = -1;
                record.StopAsked = false;
                record.ReconcileAsked = false;
            }

            if (!record.Runs.Contains(taskId))
            {
                record.Runs.Add(taskId);
            }

            record.Rebaselined = false;
        }

        // The server's Sim ended its walk; the copy still walking ServerEndGraceMs later is asked to stop.
        internal void ServerWalkEnded(ulong sim, long nowMs)
        {
            Record record;
            if (mLive.TryGetValue(sim, out record) && record.State == CopyRecoveryState.Running && record.FenceId == null
                && record.ServerEndMs < 0)
            {
                record.ServerEndMs = nowMs;
            }
        }

        // A RouteAttachmentOrder fault was marked for this owner. Its rebaseline becomes owed: Update asks for it once
        // every run of the owner (live and retired) has returned, and FaultCleared turns true once it is applied.
        internal void OwnerFaulted(ulong sim, long nowMs)
        {
            Record record = Live(sim);
            EndFence(record, nowMs, "owner fault"); // the owed rebaseline runs from Idle (Update)
            record.Due = true;
            record.Rebaselined = false;
        }

        // The attachment side's hold cause for this copy: fenceId is the pending fence's identifier (the module's
        // RouteSlotCoordinator.HoldFence) while the copy's lines wait behind it with no walk run, or null when they do
        // not (the fence cleared, a walk runs, or a fault owns the hold). A non-null id starts the fence clock on a copy
        // that has nothing else under way (Idle, no run, no owed rebaseline); a later id keeps the clock. Null ends the
        // fence cause: the record is Idle again.
        internal void NoteFence(ulong sim, string fenceId, long nowMs)
        {
            Record record;
            bool known = mLive.TryGetValue(sim, out record);
            if (fenceId == null)
            {
                if (known)
                {
                    EndFence(record, nowMs, "cleared");
                }

                return;
            }

            if (known && record.FenceId != null)
            {
                if (record.FenceId != fenceId && Noting(sim))
                {
                    Say(sim, "fence clock id " + record.FenceId + " -> " + fenceId + ": age " + (nowMs - record.FenceStartMs).ToString(CultureInfo.InvariantCulture)
                        + " ms, recovery " + record.State.ToString() + ", held " + record.Held.ToString(CultureInfo.InvariantCulture));
                }

                record.FenceId = fenceId;
                return;
            }

            if (!WantsFence(sim))
            {
                return; // a walk, a stop or a rebaseline owns this copy
            }

            record = Live(sim);
            CopyRecoveryState before = record.State;
            record.FenceId = fenceId;
            record.FenceStartMs = nowMs;
            Enter(record, CopyRecoveryState.Running, nowMs);
            if (Noting(sim))
            {
                Say(sim, "fence clock start: fence " + fenceId + ", recovery " + before.ToString() + " -> Running, held " + record.Held.ToString(CultureInfo.InvariantCulture)
                    + ", runs " + record.Runs.Count.ToString(CultureInfo.InvariantCulture) + (record.Due ? ", rebaseline due" : ""));
            }
        }

        // The fence id while this copy is clocked for an attachment fence, else null.
        internal string FenceOf(ulong sim)
        {
            Record record;
            return mLive.TryGetValue(sim, out record) ? record.FenceId : null;
        }

        // Whether NoteFence would start a fence clock for this Sim now (the caller asks the module only then).
        internal bool WantsFence(ulong sim)
        {
            Record record;
            return !mLive.TryGetValue(sim, out record)
                || (record.FenceId == null && record.State == CopyRecoveryState.Idle && !record.Due && record.Runs.Count == 0);
        }

        // Why this copy is held, as recorded: "fence", "walk" (a live run), or "" (neither).
        internal string CauseOf(ulong sim)
        {
            Record record;
            if (!mLive.TryGetValue(sim, out record))
            {
                return string.Empty;
            }

            return record.FenceId != null ? "fence" : record.Runs.Count > 0 ? "walk" : string.Empty;
        }

        // The caller's held line count for this Sim, for the report.
        internal void NoteHeld(ulong sim, int held)
        {
            Record record;
            if (mLive.TryGetValue(sim, out record))
            {
                record.Held = held;
            }
        }

        // Moves the clock for this Sim and returns what the caller must do now.
        internal CopyRecoveryAction Update(ulong sim, long nowMs)
        {
            AdvanceClocked(sim, nowMs);
            Record record;
            if (!mLive.TryGetValue(sim, out record))
            {
                return CopyRecoveryAction.None;
            }

            if (record.FenceId != null)
            {
                // No walk to stop: past HoldLimitMs the fence-held copy is Stuck and stays so (report-only) until the
                // fence clears or a walk or a rebaseline takes the copy over.
                if (record.State == CopyRecoveryState.Running && nowMs - record.FenceStartMs >= mLimits.HoldLimitMs)
                {
                    Enter(record, CopyRecoveryState.Stuck, nowMs);
                    if (Noting(sim))
                    {
                        Say(sim, "fence clock stuck: fence " + record.FenceId + ", age " + (nowMs - record.FenceStartMs).ToString(CultureInfo.InvariantCulture)
                            + " ms, held " + record.Held.ToString(CultureInfo.InvariantCulture) + " (report-only: no stop)");
                    }
                }

                return CopyRecoveryAction.None;
            }

            switch (record.State)
            {
                case CopyRecoveryState.Running:
                    if (record.StopAsked)
                    {
                        return CopyRecoveryAction.None;
                    }

                    if (record.ReconcileAsked || nowMs - record.WalkStartMs >= mLimits.HoldLimitMs
                        || (record.ServerEndMs >= 0 && nowMs - record.ServerEndMs >= mLimits.ServerEndGraceMs))
                    {
                        record.ReconcileAsked = false;
                        record.StopAsked = true;
                        Enter(record, CopyRecoveryState.StopRequested, nowMs);
                        return CopyRecoveryAction.RequestStop;
                    }

                    return CopyRecoveryAction.None;
                case CopyRecoveryState.StopRequested:
                    if (nowMs - record.SinceMs >= mLimits.ConfirmLimitMs)
                    {
                        Enter(record, CopyRecoveryState.Stuck, nowMs);
                    }

                    return CopyRecoveryAction.None;
                case CopyRecoveryState.Stuck:
                    if (nowMs - record.SinceMs >= mLimits.StuckLimitMs)
                    {
                        Enter(record, CopyRecoveryState.Faulted, nowMs);
                    }

                    return CopyRecoveryAction.None;
                case CopyRecoveryState.Confirmed:
                    // Asked on every update until RebaselineApplied: asking again counts nothing.
                    return CopyRecoveryAction.Rebaseline;
                case CopyRecoveryState.Idle:
                    if (record.Due && record.Runs.Count == 0 && RetiredRunsOf(sim) == 0)
                    {
                        Enter(record, CopyRecoveryState.Confirmed, nowMs);
                        return CopyRecoveryAction.Rebaseline;
                    }

                    return CopyRecoveryAction.None;
                default:
                    return CopyRecoveryAction.None;
            }
        }

        // A reset-retired record of this Sim with runs out keeps its stop clock: the reset asked the stop (the module's
        // reset stops every attachment run), so it waits ConfirmLimitMs for the return, then Stuck, then Faulted after
        // StuckLimitMs, which the reconcile reads as needs-rebuild. Nothing is asked of the caller: the stop was sent.
        private void AdvanceClocked(ulong sim, long nowMs)
        {
            for (int i = 0; i < mRetired.Count; i++)
            {
                Record retired = mRetired[i];
                if (retired.Sim != sim || !retired.Clocked || retired.Runs.Count == 0)
                {
                    continue;
                }

                if (retired.ClockPending)
                {
                    retired.ClockPending = false;
                    retired.SinceMs = nowMs;
                    continue;
                }

                if (retired.State == CopyRecoveryState.StopRequested && nowMs - retired.SinceMs >= mLimits.ConfirmLimitMs)
                {
                    Enter(retired, CopyRecoveryState.Stuck, nowMs);
                }
                else if (retired.State == CopyRecoveryState.Stuck && nowMs - retired.SinceMs >= mLimits.StuckLimitMs)
                {
                    Enter(retired, CopyRecoveryState.Faulted, nowMs);
                }
            }
        }

        // The runner's finally reported this task id: the native confirmation that the task left its route call.
        internal CopyRecoveryReturn RunnerReturned(ulong sim, ulong taskId, long nowMs)
        {
            Record record;
            if (mLive.TryGetValue(sim, out record) && record.Runs.Remove(taskId))
            {
                if (record.Runs.Count > 0)
                {
                    return CopyRecoveryReturn.StillRunning;
                }

                if (record.State == CopyRecoveryState.Running && !record.Due)
                {
                    Enter(record, CopyRecoveryState.Idle, nowMs);
                    return CopyRecoveryReturn.Idle;
                }

                if (record.State == CopyRecoveryState.Running || record.State == CopyRecoveryState.StopRequested
                    || record.State == CopyRecoveryState.Stuck || record.State == CopyRecoveryState.Faulted)
                {
                    record.Due = true;
                    mConfirmed++;
                    Enter(record, CopyRecoveryState.Confirmed, nowMs);
                    return CopyRecoveryReturn.Confirmed;
                }

                return record.State == CopyRecoveryState.Confirmed ? CopyRecoveryReturn.Confirmed : CopyRecoveryReturn.Idle;
            }

            for (int i = 0; i < mRetired.Count; i++)
            {
                Record retired = mRetired[i];
                if (retired.Sim == sim && retired.Runs.Remove(taskId))
                {
                    if (retired.Runs.Count == 0)
                    {
                        mRetired.RemoveAt(i);
                        mRetiredConfirmed++;
                        mConfirmed++;
                    }

                    return CopyRecoveryReturn.Retired;
                }
            }

            return CopyRecoveryReturn.Unknown;
        }

        // The caller released the collapsed lines and placed the copy. Counts against RepairLimit: more than RepairLimit
        // rebaselines within RepairWindowMs leave the copy Faulted rather than looping.
        internal void RebaselineApplied(ulong sim, long nowMs)
        {
            Record record;
            if (!mLive.TryGetValue(sim, out record) || record.State != CopyRecoveryState.Confirmed)
            {
                return;
            }

            for (int i = record.Repairs.Count - 1; i >= 0; i--)
            {
                if (nowMs - record.Repairs[i] >= mLimits.RepairWindowMs)
                {
                    record.Repairs.RemoveAt(i);
                }
            }

            record.Repairs.Add(nowMs);
            mRebaselines++;
            record.Due = false;
            record.Rebaselined = true;
            int repairs = record.Repairs.Count + Within(record.ReconcileRepairs, nowMs, mLimits.RepairWindowMs);
            Enter(record, repairs > mLimits.RepairLimit ? CopyRecoveryState.Faulted : CopyRecoveryState.Idle, nowMs);
        }

        // ---- Piece 4 (per-copy reconciliation): rung 3 and the shared repair budget ------------------------------------

        // Rung 3: the reconciler found a mismatch while a native walk run holds the copy. The stop is asked through the
        // one stop path, as the server's walk end asks it: the next Update returns RequestStop (once per walk), and the
        // rebaseline follows the native return as for any stopped walk. True when the stop is asked now or was already
        // asked (StopRequested, Stuck); false when no walk run holds the copy (a fence-held copy, an Idle or Confirmed
        // record, no record), so the caller reports the rung as not run.
        internal bool ReconcileStop(ulong sim, long nowMs)
        {
            Record record;
            if (!mLive.TryGetValue(sim, out record) || record.FenceId != null)
            {
                return false;
            }

            if (record.State == CopyRecoveryState.StopRequested || record.State == CopyRecoveryState.Stuck)
            {
                return true;
            }

            if (record.State != CopyRecoveryState.Running || record.Runs.Count == 0 || record.StopAsked)
            {
                return false;
            }

            if (!record.ReconcileAsked)
            {
                record.ReconcileAsked = true;
                mReconcileStops++;
                if (Noting(sim))
                {
                    Say(sim, "recovery stop asked by the reconciler (rung 3) at " + nowMs.ToString(CultureInfo.InvariantCulture));
                }
            }

            return true;
        }

        internal long ReconcileStops
        {
            get { return mReconcileStops; }
        }

        // Piece 2's own rebaselines of this copy inside RepairWindowMs (the reconciler's CopyView.RecoveryRepairs).
        internal int RepairsOf(ulong sim, long nowMs)
        {
            Record record;
            return mLive.TryGetValue(sim, out record) ? Within(record.Repairs, nowMs, mLimits.RepairWindowMs) : 0;
        }

        // The reconciler's rung 2 (a targeted resync) ran on this copy: it counts against RepairLimit here too, so the
        // two pieces share one budget of RepairLimit repairs in RepairWindowMs.
        internal void NoteReconcileRepair(ulong sim, long nowMs)
        {
            Record record = Live(sim);
            for (int i = record.ReconcileRepairs.Count - 1; i >= 0; i--)
            {
                if (nowMs - record.ReconcileRepairs[i] >= mLimits.RepairWindowMs)
                {
                    record.ReconcileRepairs.RemoveAt(i);
                }
            }

            record.ReconcileRepairs.Add(nowMs);
        }

        // A line held while the copy waits (CopyRecoveryHost.AfterHold): a kind missing from the role table is kept
        // whole, and counted here by kind (at most 32 kinds), so the next mapping is read from evidence.
        internal void NoteWaitingLine(string line)
        {
            if (line == null)
            {
                return;
            }

            int first = line.IndexOf('|');
            int second = first < 0 ? -1 : line.IndexOf('|', first + 1);
            string kind = first < 0 ? string.Empty
                : second < 0 ? line.Substring(first + 1) : line.Substring(first + 1, second - first - 1);
            if (kind.Length == 0 || sRoles.ContainsKey(kind))
            {
                return;
            }

            long n;
            if (mUnknownKinds.TryGetValue(kind, out n))
            {
                mUnknownKinds[kind] = n + 1;
            }
            else if (mUnknownKinds.Count < 32)
            {
                mUnknownKinds[kind] = 1;
            }
        }

        // "kind:n+kind:n" of the unknown kinds held while a copy waited, sorted by kind; "-" when none. Each kind is made
        // safe for the walk report (no ; | , = / : + inside).
        internal string UnknownKinds()
        {
            if (mUnknownKinds.Count == 0)
            {
                return "-";
            }

            List<string> kinds = new List<string>(mUnknownKinds.Keys);
            kinds.Sort(StringComparer.Ordinal);
            string text = string.Empty;
            for (int i = 0; i < kinds.Count; i++)
            {
                string safe = kinds[i];
                string bad = ";|,=/:+";
                for (int b = 0; b < bad.Length; b++)
                {
                    safe = safe.Replace(bad[b], '_');
                }

                text += (text.Length > 0 ? "+" : string.Empty) + safe + ":" + mUnknownKinds[kinds[i]].ToString(CultureInfo.InvariantCulture);
            }

            return text;
        }

        private static int Within(List<long> stamps, long nowMs, long windowMs)
        {
            int n = 0;
            for (int i = 0; i < stamps.Count; i++)
            {
                if (nowMs - stamps[i] < windowMs)
                {
                    n++;
                }
            }

            return n;
        }

        // When the caller may clear this owner's RouteAttachmentOrder fault mark: every run of the owner (live and
        // retired) has returned and a rebaseline was applied since. Never true for a Faulted copy or an unknown owner.
        internal bool FaultCleared(ulong sim)
        {
            Record record;
            return mLive.TryGetValue(sim, out record) && record.Runs.Count == 0 && RetiredRunsOf(sim) == 0
                && !record.Due && record.Rebaselined && record.State != CopyRecoveryState.Faulted;
        }

        // A presentation reset: live records with runs out move to the retired list under their old generation (a later
        // return confirms them and applies nothing); the rest end. New records take newGeneration. Returns the live
        // runs retired, for the session's retiredNative. A retired record is not left without an owner: its stop clock
        // keeps running (AdvanceClocked), from StopRequested (the reset's stop) or from the Stuck or Faulted it had.
        internal int Retire(int newGeneration)
        {
            int runs = 0;
            foreach (Record record in mLive.Values)
            {
                if (record.Runs.Count > 0)
                {
                    runs += record.Runs.Count;
                    record.Clocked = true;
                    record.FenceId = null;
                    if (record.State != CopyRecoveryState.Stuck && record.State != CopyRecoveryState.Faulted)
                    {
                        record.State = CopyRecoveryState.StopRequested;
                        record.StopAsked = true;
                        record.ClockPending = true;
                    }

                    mRetired.Add(record);
                }
            }

            mLive.Clear();
            mGeneration = newGeneration;
            return runs;
        }

        // Piece 5's rebuild retires one copy (the old instance of a rebuilt Sim) as Retire does a session: with runs out,
        // its record moves to the retired list (a later return gives Retired and applies nothing); without, it ends. The
        // other Sims' records are untouched. Returns the runs retired (0: the record ended, or there was none).
        internal int RetireOne(ulong sim)
        {
            Record record;
            if (!mLive.TryGetValue(sim, out record))
            {
                return 0;
            }

            mLive.Remove(sim);
            mRetiredOne++;
            if (record.Runs.Count == 0)
            {
                return 0;
            }

            mRetired.Add(record);
            return record.Runs.Count;
        }

        // Runs of this Sim still out on the retired list (a retired record's task has not returned yet).
        internal int RetiredRunsFor(ulong sim)
        {
            return RetiredRunsOf(sim);
        }

        internal long RetiredOne
        {
            get { return mRetiredOne; }
        }

        public string Name
        {
            get { return "copyRecovery"; }
        }

        // ISessionOwned: retires (never clears) and returns how many records the session ended.
        public int Drop(int newGeneration)
        {
            int records = mLive.Count;
            Retire(newGeneration);
            return records;
        }

        // Held lines collapsed for this Sim: counts what the collapse dropped and notes what is left.
        internal List<string> CollapseHeld(ulong sim, List<string> heldLines, SessionLineSink dropped)
        {
            int count;
            List<string> kept = Collapse(heldLines, dropped, out count);
            mCollapsed += count;
            NoteHeld(sim, kept.Count);
            return kept;
        }

        // "running:n/stopRequested:n/stuck:n/faulted:n/confirmed:n/rebaselines:n/collapsed:n": the first four are live
        // records now, the last three are totals.
        internal string Counts()
        {
            int running = 0;
            int stopRequested = 0;
            int stuck = 0;
            int faulted = 0;
            foreach (Record record in mLive.Values)
            {
                switch (record.State)
                {
                    case CopyRecoveryState.Running: running++; break;
                    case CopyRecoveryState.StopRequested: stopRequested++; break;
                    case CopyRecoveryState.Stuck: stuck++; break;
                    case CopyRecoveryState.Faulted: faulted++; break;
                }
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            return "running:" + running.ToString(c) + "/stopRequested:" + stopRequested.ToString(c) + "/stuck:" + stuck.ToString(c)
                + "/faulted:" + faulted.ToString(c) + "/confirmed:" + mConfirmed.ToString(c) + "/rebaselines:" + mRebaselines.ToString(c)
                + "/collapsed:" + mCollapsed.ToString(c);
        }

        // Every copy that was asked to stop and has not recovered (StopRequested, Stuck or Faulted), "+"-joined:
        // sim@state:ageMs:task:held, or sim@state:ageMs:task:stairWaiter:held when stairWaiter is given. task is the
        // oldest live run's id (0 when none), or fence-<id> for a copy held by an attachment fence (NoteFence); ageMs the
        // time in the current state. "-" when none.
        internal string FaultedList(long nowMs, CopyStairWaiter stairWaiter)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            List<ulong> sims = new List<ulong>(mLive.Keys);
            sims.Sort();
            string text = string.Empty;
            for (int i = 0; i < sims.Count; i++)
            {
                Record record = mLive[sims[i]];
                if (record.State != CopyRecoveryState.StopRequested && record.State != CopyRecoveryState.Stuck
                    && record.State != CopyRecoveryState.Faulted)
                {
                    continue;
                }

                string task = record.FenceId != null ? "fence-" + record.FenceId
                    : (record.Runs.Count > 0 ? record.Runs[0] : 0uL).ToString(c);
                string entry = record.Sim.ToString(c) + "@" + StateName(record.State) + ":" + (nowMs - record.SinceMs).ToString(c)
                    + ":" + task;
                if (stairWaiter != null)
                {
                    entry += ":" + (stairWaiter(record.Sim) ?? "?");
                }

                entry += ":" + record.Held.ToString(c);
                text += (text.Length > 0 ? "+" : string.Empty) + entry;
            }

            return text.Length == 0 ? "-" : text;
        }

        // The reset-retired records with runs out, "+"-joined: sim@state:ageMs:task:gen (task: the oldest run's id; gen:
        // the session it began in; ageMs -1 before its clock starts). "-" when none.
        internal string ResetRunsList(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            string text = string.Empty;
            for (int i = 0; i < mRetired.Count; i++)
            {
                Record retired = mRetired[i];
                if (!retired.Clocked || retired.Runs.Count == 0)
                {
                    continue;
                }

                text += (text.Length > 0 ? "+" : string.Empty) + retired.Sim.ToString(c) + "@" + StateName(retired.State) + ":"
                    + (retired.ClockPending ? -1L : nowMs - retired.SinceMs).ToString(c) + ":" + retired.Runs[0].ToString(c)
                    + ":" + retired.Generation.ToString(c);
            }

            return text.Length == 0 ? "-" : text;
        }

        internal string Report(long nowMs, CopyStairWaiter stairWaiter)
        {
            return "recovery=" + Counts() + ";faulted=" + FaultedList(nowMs, stairWaiter);
        }

        internal static string StateName(CopyRecoveryState state)
        {
            switch (state)
            {
                case CopyRecoveryState.Running: return "running";
                case CopyRecoveryState.StopRequested: return "stopRequested";
                case CopyRecoveryState.Stuck: return "stuck";
                case CopyRecoveryState.Confirmed: return "confirmed";
                case CopyRecoveryState.Faulted: return "faulted";
                default: return "idle";
            }
        }

        private Record Live(ulong sim)
        {
            Record record;
            if (!mLive.TryGetValue(sim, out record))
            {
                record = new Record(sim);
                record.Generation = mGeneration;
                mLive[sim] = record;
            }

            return record;
        }

        private int RetiredRunsOf(ulong sim)
        {
            int runs = 0;
            for (int i = 0; i < mRetired.Count; i++)
            {
                if (mRetired[i].Sim == sim)
                {
                    runs += mRetired[i].Runs.Count;
                }
            }

            return runs;
        }

        private void EndFence(Record record, long nowMs, string why)
        {
            if (record.FenceId != null)
            {
                string fence = record.FenceId;
                CopyRecoveryState before = record.State;
                record.FenceId = null;
                Enter(record, CopyRecoveryState.Idle, nowMs);
                if (Noting(record.Sim))
                {
                    Say(record.Sim, "fence clock end (" + why + "): fence " + fence + ", age " + (nowMs - record.FenceStartMs).ToString(CultureInfo.InvariantCulture)
                        + " ms, recovery " + before.ToString() + " -> Idle, held " + record.Held.ToString(CultureInfo.InvariantCulture)
                        + ", runs " + record.Runs.Count.ToString(CultureInfo.InvariantCulture) + (record.Due ? ", rebaseline due" : ""));
                }
            }
        }

        private static void Enter(Record record, CopyRecoveryState state, long nowMs)
        {
            record.State = state;
            record.SinceMs = nowMs;
        }

        // ---- The collapse: bounded held work ------------------------------------------------------------------------
        //
        // Held lines are the client's replay lines, seq|kind|f2|..., in arrival order. The roles, from the replay's
        // handlers (ServerHostMain.ApplyReplayBatch: the driver switch, NoteDriverObjects, the Z and Po branches),
        // ReplaySetupCache.KeyOf, ReplayStateCache and RouteSlotCoordinator.Replay. f2 is the server driver for every
        // driver kind.
        //
        //   kind               role         the collapse
        //   A                  Acquire      kept; starts a lifetime of the driver (a re-acquire releases the old one)
        //   AS S P Ps Pn Ph    Setup        per ReplaySetupCache.KeyOf key, the latest in each stretch between kept
        //                                   lines of the lifetime; earlier ones with that key in the stretch dropped
        //   E R                State        the latest per actor (f3) of the lifetime kept, and the actor's latest E
        //                                   before it; the others dropped. An R asks for a path from the state the
        //                                   actor is in, so without its E it fails and the actor is in no state (run
        //                                   20261205-141505: a copy stood beside the chair its Sim sat on). An R with
        //                                   a bridge (f9 not 0, a hand-off between drivers) is always kept
        //   X                  Release      kept; ends a lifetime (setup and state forgotten)
        //   AW I Se Pa Co      DriverOther  kept in order; dropped only with a whole dead lifetime
        //   T Tx B U H         Obligation   slot, parent and attachment lines: kept in order, never merged
        //   Po Ou Hd           Latest       the latest per Sim (f2) kept, earlier ones dropped: posture, outfit and hands
        //                                   each name the Sim's whole current value (piece 4's piece 2 follow-up)
        //   Lk                 Latest       the latest per Sim and look-at task (f2, f4): an enter supersedes the task's
        //                                   earlier enters, and an exit supersedes them all
        //   Z                  Ordered      StopAllAnimation: kept in order
        //   anything else      Ordered      not classified, so kept (and counted by kind: NoteWaitingLine)
        //
        // A lifetime that starts with a live acquire (seq > 0) and ends with X or a later A of the same driver inside
        // the backlog was acquired and released while the walk waited: all its lines are dropped. (A seq 0 acquire is a
        // resync of a driver the client may already play; its lifetime is collapsed, never dropped.)
        private const int RoleOrdered = 0;
        private const int RoleAcquire = 1;
        private const int RoleSetup = 2;
        private const int RoleState = 3;
        private const int RoleRelease = 4;
        private const int RoleDriverOther = 5;
        private const int RoleObligation = 6;
        private const int RoleLatest = 7;

        private static readonly Dictionary<string, int> sRoles = BuildRoles();

        private static Dictionary<string, int> BuildRoles()
        {
            Dictionary<string, int> roles = new Dictionary<string, int>();
            roles["A"] = RoleAcquire;
            roles["AS"] = RoleSetup;
            roles["S"] = RoleSetup;
            roles["P"] = RoleSetup;
            roles["Ps"] = RoleSetup;
            roles["Pn"] = RoleSetup;
            roles["Ph"] = RoleSetup;
            roles["E"] = RoleState;
            roles["R"] = RoleState;
            roles["X"] = RoleRelease;
            roles["AW"] = RoleDriverOther;
            roles["I"] = RoleDriverOther;
            roles["Se"] = RoleDriverOther;
            roles["Xe"] = RoleState; // the server machine's own exit: a state like E
            roles["Pa"] = RoleDriverOther;
            roles["Co"] = RoleDriverOther;
            roles["T"] = RoleObligation;
            roles["Tx"] = RoleObligation;
            roles["B"] = RoleObligation;
            roles["U"] = RoleObligation;
            roles["H"] = RoleObligation;
            roles["Z"] = RoleOrdered;
            roles["Po"] = RoleLatest;
            roles["Ou"] = RoleLatest;
            roles["Hd"] = RoleLatest;
            roles["Lk"] = RoleLatest;
            return roles;
        }

        // The role name of a kind, for the report and the tests: ordered, acquire, setup, state, release, driverOther,
        // obligation, latest.
        internal static string RoleOf(string kind)
        {
            int role;
            if (kind == null || !sRoles.TryGetValue(kind, out role))
            {
                return "ordered";
            }

            switch (role)
            {
                case RoleAcquire: return "acquire";
                case RoleSetup: return "setup";
                case RoleState: return "state";
                case RoleRelease: return "release";
                case RoleDriverOther: return "driverOther";
                case RoleObligation: return "obligation";
                case RoleLatest: return "latest";
                default: return "ordered";
            }
        }

        // The latest-wins key of a line (kind and Sim, and the look-at task for Lk), or null when it is too short to key.
        private static string LatestKey(string[] f)
        {
            if (f.Length < 3 || f[2].Length == 0)
            {
                return null;
            }

            if (f[1] == "Lk")
            {
                return f.Length < 5 ? null : "Lk|" + f[2] + "|" + f[4];
            }

            return f[1] + "|" + f[2];
        }

        private sealed class Lifetime
        {
            internal bool LiveAcquire; // starts with an A whose seq > 0
            internal bool Ended;       // ended by X or a later A inside the backlog
            internal readonly List<int> Lines = new List<int>();
        }

        internal static List<string> Collapse(List<string> heldLines, out int dropped)
        {
            return Collapse(heldLines, null, out dropped);
        }

        // The held lines with superseded work removed, in their original relative order. droppedSink, when given, gets
        // each dropped line (the caller's skip record, site 7963). Collapse(Collapse(x)) is Collapse(x), and collapsing
        // in steps as lines arrive keeps what one collapse of the whole backlog keeps.
        internal static List<string> Collapse(List<string> heldLines, SessionLineSink droppedSink, out int dropped)
        {
            dropped = 0;
            List<string> kept = new List<string>();
            if (heldLines == null || heldLines.Count == 0)
            {
                return kept;
            }

            int count = heldLines.Count;
            string[][] fields = new string[count][];
            int[] roles = new int[count];
            bool[] keep = new bool[count];
            List<Lifetime> lifetimes = new List<Lifetime>();
            Dictionary<uint, Lifetime> open = new Dictionary<uint, Lifetime>();
            Dictionary<string, int> latestOf = new Dictionary<string, int>();
            string[] latestKeys = new string[count];
            CultureInfo c = CultureInfo.InvariantCulture;

            for (int i = 0; i < count; i++)
            {
                keep[i] = true;
                string line = heldLines[i];
                string[] f = line == null ? new string[0] : line.Split('|');
                fields[i] = f;
                int role = RoleOrdered;
                if (f.Length > 2)
                {
                    sRoles.TryGetValue(f[1], out role);
                }

                if (role == RoleLatest)
                {
                    string key = LatestKey(f);
                    roles[i] = key == null ? RoleOrdered : RoleLatest; // too short to key: kept
                    if (key != null)
                    {
                        latestOf[key] = i;
                        latestKeys[i] = key;
                    }

                    continue;
                }

                uint driver = 0u;
                if (role != RoleOrdered && role != RoleObligation && !uint.TryParse(f[2], NumberStyles.None, c, out driver))
                {
                    role = RoleOrdered; // a driver kind without a driver: not understood, so kept
                }

                roles[i] = role;
                if (role == RoleOrdered || role == RoleObligation)
                {
                    continue;
                }

                Lifetime lifetime;
                bool hasOpen = open.TryGetValue(driver, out lifetime);
                if (role == RoleAcquire)
                {
                    if (hasOpen)
                    {
                        lifetime.Ended = true; // a re-acquire releases the old handle
                    }

                    lifetime = new Lifetime();
                    long seq;
                    lifetime.LiveAcquire = long.TryParse(f[0], NumberStyles.Integer, c, out seq) && seq > 0L;
                    lifetimes.Add(lifetime);
                    open[driver] = lifetime;
                }
                else if (!hasOpen)
                {
                    lifetime = new Lifetime(); // began before the backlog
                    lifetimes.Add(lifetime);
                    open[driver] = lifetime;
                }

                lifetime.Lines.Add(i);
                if (role == RoleRelease)
                {
                    lifetime.Ended = true;
                    open.Remove(driver);
                }
            }

            for (int l = 0; l < lifetimes.Count; l++)
            {
                Lifetime lifetime = lifetimes[l];
                if (lifetime.LiveAcquire && lifetime.Ended)
                {
                    for (int j = 0; j < lifetime.Lines.Count; j++)
                    {
                        keep[lifetime.Lines[j]] = false;
                    }

                    continue;
                }

                // State: the latest per actor, the entry it starts from (the actor's latest E), and every bridged
                // request.
                Dictionary<string, int> latest = new Dictionary<string, int>();
                Dictionary<string, int> latestEnter = new Dictionary<string, int>();
                for (int j = 0; j < lifetime.Lines.Count; j++)
                {
                    int i = lifetime.Lines[j];
                    if (roles[i] == RoleState)
                    {
                        string[] f = fields[i];
                        string actor = f.Length > 3 ? f[3] : string.Empty;
                        latest[actor] = i;
                        if (f[1] == "E")
                        {
                            latestEnter[actor] = i;
                        }
                    }
                }

                for (int j = 0; j < lifetime.Lines.Count; j++)
                {
                    int i = lifetime.Lines[j];
                    if (roles[i] == RoleState)
                    {
                        string[] f = fields[i];
                        bool bridged = f[1] == "R" && f.Length > 9 && f[9] != "0" && f[9].Length > 0;
                        string actor = f.Length > 3 ? f[3] : string.Empty;
                        int enter;
                        keep[i] = bridged || latest[actor] == i || (latestEnter.TryGetValue(actor, out enter) && enter == i);
                    }
                }

                // Setup: within each stretch between kept non-setup lines, the latest per key. Walk backwards so the
                // first seen is the latest.
                Dictionary<string, bool> seen = new Dictionary<string, bool>();
                for (int j = lifetime.Lines.Count - 1; j >= 0; j--)
                {
                    int i = lifetime.Lines[j];
                    if (roles[i] != RoleSetup)
                    {
                        if (keep[i])
                        {
                            seen.Clear(); // a kept line ran with the settings before it: a new stretch
                        }

                        continue;
                    }

                    string key = ReplaySetupCache.KeyOf(fields[i][1], fields[i]);
                    if (key == null)
                    {
                        continue; // too short to key: kept
                    }

                    if (seen.ContainsKey(key))
                    {
                        keep[i] = false;
                    }
                    else
                    {
                        seen[key] = true;
                    }
                }
            }

            // Latest-wins kinds: only the newest line per key stays.
            for (int i = 0; i < count; i++)
            {
                if (roles[i] == RoleLatest && latestOf[latestKeys[i]] != i)
                {
                    keep[i] = false;
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (keep[i])
                {
                    kept.Add(heldLines[i]);
                }
                else
                {
                    dropped++;
                    if (droppedSink != null)
                    {
                        droppedSink(heldLines[i]);
                    }
                }
            }

            return kept;
        }
    }
}
