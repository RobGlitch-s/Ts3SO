// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // The phases of one rebuild of a Faulted copy (internal documentation, piece 5, part 2), in order. Each has a
    // time limit; a limit passed, or a phase reported not done, is failed:<phase>.
    internal enum RebuildPhase
    {
        None = 0,
        Make = 1,     // copy the client's own description under a client-local id, instantiate it out of view
        Bind = 2,     // the FindSim override to the new Sim, PresentationSession.Rebound(serverId), drop the old held lines
        Baseline = 3, // rung 2's resync on the new Sim (placement at T, newest Po, Ou, T/U), then show it
        Retire = 4,   // CopyRecovery.RetireOne(old), hide the old instance in place, out of the probe and recovery loop
        Done = 5,
        Failed = 6
    }

    internal sealed class RebuildLimits
    {
        internal long AfterMs = 5000;        // rebuild.after: Faulted this long first, so a return in flight lands first
        internal long StreamedMs = 15000;    // the server id is streamed: a Pz within this
        internal long MakeMs = 5000;
        internal long BindMs = 2000;
        internal long BaselineMs = 5000;
        internal long RetireMs = 2000;
        internal int InFlight = 1;           // rebuilds in flight per client
        internal int OldAlive = 2;           // old instances alive at once (alive until their task returns)
        internal long CooldownMs = 600000;   // one rebuild per server id per 10 minutes
        internal int Limit = 4;              // rebuild.limit: per client session (a presentation reset does not refill it)
    }

    // What the caller knows of one copy when it asks for a rebuild. A class so the caller can keep and refill one.
    internal sealed class RebuildCandidate
    {
        public ulong Sim;
        public bool NeedsRebuild;     // CopyReconcile.NeedsRebuild(sim)
        public long FaultedMs = -1;   // CopyReconcile.FaultedAgeMs(sim, now): how long it has been Faulted; -1: not
        public bool Bound;            // the server id is bound to the copy
        public long PzAgeMs = -1;     // ms since the server id's last Pz; -1: none in this session
        public bool Selectable;       // the DESPAWN_SIM rules: never a selectable copy
        public bool AuthorityOwned;   // or one the authority owns
        public bool Resetting;        // a presentation reset is under way
        public int Held;              // held lines (for the report)
    }

    // One step for the executor (ServerHostMain). Phase None: nothing to run (Refused names why, or null when the copy
    // was simply not a candidate). Failed: the rebuild ended at FailedPhase; the old copy stays Faulted and bound.
    internal struct RebuildStep
    {
        public ulong Sim;
        public RebuildPhase Phase;
        public RebuildPhase FailedPhase; // the phase that failed (Phase Failed only)
        public string Refused;           // why no rebuild started (gate, budget, cooldown, old-alive, ...); null: none
        public bool AppliedLater;        // the new Sim is placed: call ApplyLedger.AppliedLater("Pz", sim, received) now
        public bool DestroyNew;          // destroy the new Sim (made, and failed or despawned)
        public bool Unbind;              // drop the override and rebind the old copy (failed after Bind)
        public long DeadlineMs;          // the running phase's time limit (absolute, client clock)

        public bool Any
        {
            get { return Phase != RebuildPhase.None; }
        }
    }

    // Client side: the bounds and phases of the rebuild of Faulted copies (user decision 11-18: a new local Sim from a
    // client-local copy of the description, then a rebind; the old instance is hidden in place and keeps its task).
    // Pure: it decides and counts; the executor runs each phase and reports it through Phase. It never wakes, cancels,
    // destroys or completes a native task: an old instance is destroyed only after OldReturned says its last run
    // returned.
    //
    // Gate: false (the default) keeps every rebuild off, refused "gate". It turns on only once lane B's engine check
    // (can a description be copied under a new id and instantiated while the original's Sim lives) says yes.
    //
    // Eligibility (Refusal): NeedsRebuild, Faulted for AfterMs, bound, a Pz within StreamedMs, not selectable, not
    // authority-owned, no reset under way. Bounds: InFlight, OldAlive, the per-id CooldownMs (from each start, so a copy
    // that faults every time stops at the budget), Limit per client session. A refusal is the step's Refused and is kept
    // for the report.
    //
    // Afterwards: Despawn (DESPAWN_SIM for the server id) destroys the new Sim and drops the override, and ends a rebuild
    // in flight. A presentation reset (Drop) keeps the overrides and the old instances still alive (they are retired
    // records); a rebuild in flight before its Bind is done fails as failed:reset (the next Next returns that step).
    // Unit tests: DedicatedServer.Tests/CopyRebuildTests.cs.
    internal sealed class CopyRebuild : ISessionOwned
    {
        private sealed class Run
        {
            internal readonly ulong Sim;
            internal RebuildPhase Phase = RebuildPhase.Make;
            internal long StartedMs;
            internal long PhaseAtMs;
            internal bool Made;
            internal bool BoundNew;
            internal bool ResetAbort;

            internal Run(ulong sim)
            {
                Sim = sim;
            }
        }

        private sealed class OldInstance
        {
            internal readonly ulong Sim;
            internal readonly ulong Local;
            internal readonly long SinceMs;

            internal OldInstance(ulong sim, ulong local, long sinceMs)
            {
                Sim = sim;
                Local = local;
                SinceMs = sinceMs;
            }
        }

        private readonly Dictionary<ulong, Run> mRuns = new Dictionary<ulong, Run>();
        private readonly Dictionary<ulong, long> mLastStart = new Dictionary<ulong, long>();
        private readonly Dictionary<ulong, bool> mOverrides = new Dictionary<ulong, bool>();
        private readonly Dictionary<ulong, string> mRefusals = new Dictionary<ulong, string>();
        private readonly List<OldInstance> mOld = new List<OldInstance>();
        private readonly Dictionary<string, long> mFailed = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mRefused = new Dictionary<string, long>();
        private RebuildLimits mLimits = new RebuildLimits();
        private bool mGate;
        private int mStarted;
        private long mMade;
        private long mDropped;
        private long mOldEnded;

        internal RebuildLimits Limits
        {
            get { return mLimits; }
            set { mLimits = value ?? new RebuildLimits(); }
        }

        // Lane B's engine check. False: no rebuild starts (refused "gate"); a rebuild in flight still runs to its end.
        internal bool Gate
        {
            get { return mGate; }
            set { mGate = value; }
        }

        internal int Started
        {
            get { return mStarted; }
        }

        internal long Made
        {
            get { return mMade; }
        }

        internal int InFlight
        {
            get { return mRuns.Count; }
        }

        internal int OldAlive
        {
            get { return mOld.Count; }
        }

        internal long FailedOf(RebuildPhase phase)
        {
            long n;
            return mFailed.TryGetValue(PhaseName(phase), out n) ? n : 0L;
        }

        internal long RefusedOf(string why)
        {
            long n;
            return mRefused.TryGetValue(why ?? "-", out n) ? n : 0L;
        }

        // Why this copy may not start a rebuild now; null: it may. The bounds are checked after eligibility.
        internal string Refusal(RebuildCandidate c, long nowMs)
        {
            if (c == null || !c.NeedsRebuild || c.FaultedMs < 0L)
            {
                return "not-faulted";
            }

            if (!mGate)
            {
                return "gate";
            }

            if (c.Resetting)
            {
                return "reset";
            }

            if (c.FaultedMs < mLimits.AfterMs)
            {
                return "wait";
            }

            if (!c.Bound)
            {
                return "unbound";
            }

            if (c.PzAgeMs < 0L || c.PzAgeMs > mLimits.StreamedMs)
            {
                return "not-streamed";
            }

            if (c.Selectable)
            {
                return "selectable";
            }

            if (c.AuthorityOwned)
            {
                return "authority";
            }

            if (mStarted >= mLimits.Limit)
            {
                return "budget";
            }

            long last;
            if (mLastStart.TryGetValue(c.Sim, out last) && nowMs - last < mLimits.CooldownMs)
            {
                return "cooldown";
            }

            if (mRuns.Count >= mLimits.InFlight)
            {
                return "in-flight";
            }

            if (mOld.Count >= mLimits.OldAlive)
            {
                return "old-alive";
            }

            return null;
        }

        // The step for this copy now. A rebuild in flight for it: its current phase, or Failed when the phase's limit has
        // passed (or a reset ended it before Bind). Otherwise a new rebuild starts at Make when Refusal allows, else
        // Phase None with Refused.
        internal RebuildStep Next(RebuildCandidate c, long nowMs)
        {
            RebuildStep step = new RebuildStep();
            if (c == null)
            {
                return step;
            }

            step.Sim = c.Sim;
            Run run;
            if (mRuns.TryGetValue(c.Sim, out run))
            {
                if (run.ResetAbort)
                {
                    return Fail(run, "reset");
                }

                if (nowMs - run.PhaseAtMs > LimitOf(run.Phase))
                {
                    return Fail(run, PhaseName(run.Phase));
                }

                return StepOf(run);
            }

            string refused = Refusal(c, nowMs);
            if (refused != null)
            {
                step.Refused = refused;
                if (refused != "not-faulted")
                {
                    string was;
                    if (!mRefusals.TryGetValue(c.Sim, out was) || was != refused)
                    {
                        Bump(mRefused, refused);
                    }

                    mRefusals[c.Sim] = refused;
                }

                return step;
            }

            mRefusals.Remove(c.Sim);
            run = new Run(c.Sim);
            run.StartedMs = nowMs;
            run.PhaseAtMs = nowMs;
            mRuns[c.Sim] = run;
            mLastStart[c.Sim] = nowMs;
            mStarted++;
            return StepOf(run);
        }

        // The executor ran phase for sim: done or not. Bind: dropped is how many of the old instance's held lines it
        // dropped (skip 7964 rebuild). Returns the next step (Failed when not done or late; Done after Retire). A report
        // for a phase that is not the running one changes nothing and returns the running step.
        internal RebuildStep Phase(ulong sim, RebuildPhase phase, bool done, int dropped, long nowMs)
        {
            RebuildStep step = new RebuildStep();
            step.Sim = sim;
            Run run;
            if (!mRuns.TryGetValue(sim, out run))
            {
                return step;
            }

            if (phase != run.Phase)
            {
                return StepOf(run);
            }

            if (!done || nowMs - run.PhaseAtMs > LimitOf(run.Phase) || run.ResetAbort)
            {
                return Fail(run, run.ResetAbort ? "reset" : PhaseName(run.Phase));
            }

            switch (run.Phase)
            {
                case RebuildPhase.Make:
                    run.Made = true;
                    run.Phase = RebuildPhase.Bind;
                    break;
                case RebuildPhase.Bind:
                    run.BoundNew = true;
                    mOverrides[sim] = true;
                    if (dropped > 0)
                    {
                        mDropped += dropped;
                    }

                    run.Phase = RebuildPhase.Baseline;
                    break;
                case RebuildPhase.Baseline:
                    run.Phase = RebuildPhase.Retire;
                    run.PhaseAtMs = nowMs;
                    step = StepOf(run);
                    step.AppliedLater = true; // only now: the new Sim is placed at the server's newest Pz
                    return step;
                case RebuildPhase.Retire:
                    mRuns.Remove(sim);
                    mMade++;
                    step.Phase = RebuildPhase.Done;
                    return step;
            }

            run.PhaseAtMs = nowMs;
            return StepOf(run);
        }

        // At Retire: the old instance (its local object id) is retired. runsOut: its native task has not returned, so it
        // stays alive and hidden in place until OldReturned; false: it has no run left and is destroyed now.
        internal void Retired(ulong sim, ulong oldLocal, bool runsOut, long nowMs)
        {
            if (!runsOut)
            {
                mOldEnded++;
                return;
            }

            for (int i = 0; i < mOld.Count; i++)
            {
                if (mOld[i].Local == oldLocal)
                {
                    return;
                }
            }

            mOld.Add(new OldInstance(sim, oldLocal, nowMs));
        }

        // The old instance's last run returned: true when it was tracked (the caller destroys it now; no task is left).
        internal bool OldReturned(ulong oldLocal)
        {
            for (int i = 0; i < mOld.Count; i++)
            {
                if (mOld[i].Local == oldLocal)
                {
                    mOld.RemoveAt(i);
                    mOldEnded++;
                    return true;
                }
            }

            return false;
        }

        internal int OldAliveOf(ulong sim)
        {
            int n = 0;
            for (int i = 0; i < mOld.Count; i++)
            {
                if (mOld[i].Sim == sim)
                {
                    n++;
                }
            }

            return n;
        }

        // The FindSim override: true while sim is bound to a rebuilt Sim (ahead of sSimAliases).
        internal bool Overrides(ulong sim)
        {
            return mOverrides.ContainsKey(sim);
        }

        // DESPAWN_SIM for the server id. Ends a rebuild in flight (counted failed:despawn) and drops the override. True:
        // a new Sim exists (made by a rebuild) and the caller destroys it.
        internal bool Despawn(ulong sim, long nowMs)
        {
            bool destroy = false;
            Run run;
            if (mRuns.TryGetValue(sim, out run))
            {
                destroy = run.Made;
                mRuns.Remove(sim);
                Bump(mFailed, "despawn");
            }

            if (mOverrides.Remove(sim))
            {
                destroy = true;
            }

            mRefusals.Remove(sim);
            return destroy;
        }

        // The copy's rebuild phase for reconcileRebuild: make, bind, baseline, retire, rebuilt (override, done), the last
        // refusal (budget, cooldown, old-alive, gate, ...), or faulted.
        internal string PhaseOf(ulong sim)
        {
            Run run;
            if (mRuns.TryGetValue(sim, out run))
            {
                return PhaseName(run.Phase);
            }

            string refused;
            if (mRefusals.TryGetValue(sim, out refused))
            {
                return refused;
            }

            return mOverrides.ContainsKey(sim) ? "rebuilt" : "faulted";
        }

        // Server ids with a rebuild in flight, sorted (the reconcile report lists them even once their Faulted record is
        // gone after the Bind's generation bump).
        internal List<ulong> InFlightSims()
        {
            List<ulong> sims = new List<ulong>(mRuns.Keys);
            sims.Sort();
            return sims;
        }

        internal static string PhaseName(RebuildPhase phase)
        {
            switch (phase)
            {
                case RebuildPhase.Make: return "make";
                case RebuildPhase.Bind: return "bind";
                case RebuildPhase.Baseline: return "baseline";
                case RebuildPhase.Retire: return "retire";
                case RebuildPhase.Done: return "done";
                case RebuildPhase.Failed: return "failed";
                default: return "none";
            }
        }

        public string Name
        {
            get { return "copyRebuild"; }
        }

        // ISessionOwned: overrides, old instances, cooldowns and the budget stay (the server id still names the rebuilt
        // Sim). A rebuild in flight before its Bind is done is ended: the next Next returns failed:reset. Returns how
        // many it ended.
        public int Drop(int newGeneration)
        {
            int n = 0;
            foreach (Run run in mRuns.Values)
            {
                if (!run.BoundNew && !run.ResetAbort)
                {
                    run.ResetAbort = true;
                    n++;
                }
            }

            return n;
        }

        // The rebuilds= field body (no ';', '|', ',' or '='):
        // made:n/failed:<phase>:n+.../dropped:n/oldAlive:n/budget:n/inFlight:n/refused:<why>:n+...
        // budget: rebuilds left in the client session; dropped: old held lines dropped at Bind.
        internal string Report(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            int left = mLimits.Limit - mStarted;
            return "made:" + mMade.ToString(c) + "/failed:" + Describe(mFailed) + "/dropped:" + mDropped.ToString(c)
                + "/oldAlive:" + mOld.Count.ToString(c) + "/budget:" + (left > 0 ? left : 0).ToString(c)
                + "/inFlight:" + mRuns.Count.ToString(c) + "/refused:" + Describe(mRefused);
        }

        private RebuildStep StepOf(Run run)
        {
            RebuildStep step = new RebuildStep();
            step.Sim = run.Sim;
            step.Phase = run.Phase;
            step.DeadlineMs = run.PhaseAtMs + LimitOf(run.Phase);
            return step;
        }

        private RebuildStep Fail(Run run, string why)
        {
            RebuildStep step = new RebuildStep();
            step.Sim = run.Sim;
            step.Phase = RebuildPhase.Failed;
            step.FailedPhase = run.Phase;
            step.DestroyNew = run.Made;
            step.Unbind = run.BoundNew;
            mRuns.Remove(run.Sim);
            mOverrides.Remove(run.Sim);
            Bump(mFailed, why);
            return step;
        }

        private long LimitOf(RebuildPhase phase)
        {
            switch (phase)
            {
                case RebuildPhase.Make: return mLimits.MakeMs;
                case RebuildPhase.Bind: return mLimits.BindMs;
                case RebuildPhase.Baseline: return mLimits.BaselineMs;
                case RebuildPhase.Retire: return mLimits.RetireMs;
                default: return 0L;
            }
        }

        private static void Bump(Dictionary<string, long> counts, string key)
        {
            long n;
            counts.TryGetValue(key, out n);
            counts[key] = n + 1L;
        }

        private static string Describe(Dictionary<string, long> by)
        {
            if (by.Count == 0)
            {
                return "-";
            }

            List<string> keys = new List<string>(by.Keys);
            keys.Sort(StringComparer.Ordinal);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < keys.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append('+');
                }

                sb.Append(keys[i]).Append(':').Append(by[keys[i]].ToString(CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }
    }
}
