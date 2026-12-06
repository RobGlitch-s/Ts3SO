// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests.
using System;
using System.Globalization;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // What a converted module handler did with one line (sync-rework piece 3), in the module's own type. The shell's
    // ApplyResult and PresentationApplyHandler exist only in a piece-3 shell, and the module can be reloaded into an
    // older one (scripts/presentation_reload.py). Mono resolves a whole method when it first runs it, so a handler whose
    // signature names ApplyResult would make the old shell's Register path fail too. The handlers answer with this
    // type; only ShellApply, reached behind Module's guard, converts it to the shell's ApplyResult. The ApplyWhy names
    // are constants: the compiler copies them into the module, so they need no shell member at run time.
    internal enum AnswerOutcome
    {
        Applied = 1,  // the shell's ApplyOutcome values, one for one
        Deferred = 2,
        Rejected = 3,
        Faulted = 4
    }

    internal struct ApplyAnswer
    {
        private readonly AnswerOutcome mOutcome;
        private readonly string mWhy;

        private ApplyAnswer(AnswerOutcome outcome, string why)
        {
            mOutcome = outcome;
            mWhy = why;
        }

        // A default(ApplyAnswer) reads as Faulted, as the shell's default(ApplyResult) does.
        public AnswerOutcome Outcome
        {
            get { return mOutcome == 0 ? AnswerOutcome.Faulted : mOutcome; }
        }

        public string Why
        {
            get { return mOutcome == 0 ? ApplyWhy.NoResult : (string.IsNullOrEmpty(mWhy) ? "-" : mWhy); }
        }

        public bool IsApplied
        {
            get { return mOutcome == AnswerOutcome.Applied; }
        }

        public static ApplyAnswer Applied()
        {
            return new ApplyAnswer(AnswerOutcome.Applied, "-");
        }

        // Applied, naming what made it applied (piece 5: ApplyWhy.Parent, the parent owns the place): appliedBy:<by>.
        public static ApplyAnswer AppliedBy(string by)
        {
            return new ApplyAnswer(AnswerOutcome.Applied, by);
        }

        public static ApplyAnswer Deferred(string dependency)
        {
            return new ApplyAnswer(AnswerOutcome.Deferred, dependency);
        }

        public static ApplyAnswer Rejected(string reason)
        {
            return new ApplyAnswer(AnswerOutcome.Rejected, reason);
        }

        public static ApplyAnswer Faulted(string reason)
        {
            return new ApplyAnswer(AnswerOutcome.Faulted, reason);
        }
    }

    // A pre-piece-3 shell's bool path: true only when the line applied. The old shell counts false as a skip (site
    // 7900), so a Deferred line shows there as skipped rather than applied.
    internal static class LegacyApply
    {
        internal static bool Claim(ApplyAnswer answer)
        {
            return answer.IsApplied;
        }
    }

    // Names the shell's piece-3 type: reach it only behind Module's guard (a separate class, so an old shell never
    // resolves these methods).
    internal static class ShellApply
    {
        internal static ApplyResult ToResult(ApplyAnswer answer)
        {
            switch (answer.Outcome)
            {
                case AnswerOutcome.Applied:
                    return answer.Why == "-" ? ApplyResult.Applied() : AppliedBy(answer.Why);
                case AnswerOutcome.Deferred:
                    return ApplyResult.Deferred(answer.Why);
                case AnswerOutcome.Rejected:
                    return ApplyResult.Rejected(answer.Why);
                default:
                    return ApplyResult.Faulted(answer.Why);
            }
        }

        // ApplyResult.AppliedBy is piece 5's: a piece 3 or 4 shell lacks it, so it sits in its own method (Mono resolves a
        // whole method when it first runs it) and the first MissingMethodException turns it off; the line is then plain
        // Applied, as before piece 5.
        private static bool sAppliedByMissing;

        private static ApplyResult AppliedBy(string by)
        {
            if (!sAppliedByMissing)
            {
                try { return ShellAppliedBy.Make(by); }
                catch (Exception) { sAppliedByMissing = true; } // an older shell: plain Applied from here on
            }

            return ApplyResult.Applied();
        }

        private static class ShellAppliedBy
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static ApplyResult Make(string by) { return ApplyResult.AppliedBy(by); }
        }
    }

    // Lane B: deferred work that lands later. The position mirror (Walks.SettleMirror) keeps, per copy and channel, the
    // stamp of the newest line whose target it holds, and reports it once when the copy, at rest, is where that target
    // says. The report goes to the shell's PresentationApi.AppliedLater, which an older shell lacks: Module binds the
    // sink behind its own guard, and with no sink a report is a no-op (the gap then closes only at the next line that
    // applies, as before lane B).
    internal delegate void AppliedLaterSink(string channel, ulong serverId, long stamp);

    // The stamp a mirror target owes the ledger. A stamp of 0 or less (the late-join history) is never owed.
    internal struct OwedStamp
    {
        private long mStamp;
        private bool mOwed;

        internal bool Owed
        {
            get { return mOwed; }
        }

        internal long Stamp
        {
            get { return mStamp; }
        }

        // The target now comes from this line: its stamp replaces any earlier one still owed (the channel is latest-wins).
        internal void Note(long stamp)
        {
            if (stamp > 0L)
            {
                mStamp = stamp;
                mOwed = true;
            }
        }

        internal bool Take(out long stamp)
        {
            stamp = mStamp;
            if (!mOwed)
            {
                return false;
            }

            mOwed = false;
            return true;
        }
    }

    internal static class LaterApplied
    {
        private static AppliedLaterSink sSink;
        private static long sSent;
        private static long sDropped;      // owed with no sink: an older shell
        private static long sUnavailable;  // the sink threw: the shell's member is missing or failing; unbound from then on

        internal static bool Bound
        {
            get { return sSink != null; }
        }

        internal static long Sent
        {
            get { return sSent; }
        }

        internal static long Dropped
        {
            get { return sDropped; }
        }

        internal static long Unavailable
        {
            get { return sUnavailable; }
        }

        internal static void Bind(AppliedLaterSink sink)
        {
            sSink = sink;
        }

        // Tests: forget the sink and the counters.
        internal static void Clear()
        {
            sSink = null;
            sSent = 0L;
            sDropped = 0L;
            sUnavailable = 0L;
        }

        // Reports the owed stamp, if any, once; true when the shell took it. Never throws.
        internal static bool Report(string channel, ulong serverId, ref OwedStamp owed)
        {
            long stamp;
            if (!owed.Take(out stamp))
            {
                return false;
            }

            AppliedLaterSink sink = sSink;
            if (sink == null)
            {
                sDropped++;
                return false;
            }

            try
            {
                sink(channel, serverId, stamp);
                sSent++;
                return true;
            }
            catch (Exception)
            {
                // Swallowed on purpose (the module's empty catches are not in the shell's swallowed= count; Module.cs):
                // a shell without AppliedLater is an expected case. The sink is dropped so the next report costs nothing.
                sSink = null;
                sUnavailable++;
                return false;
            }
        }

        // For the module's report: no ';', '|', ',' or '='.
        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return (sSink != null ? "on" : "off") + "/sent:" + sSent.ToString(c) + "/dropped:" + sDropped.ToString(c)
                + "/unavailable:" + sUnavailable.ToString(c);
        }
    }

    // Lane C: what each path of the walk kinds did (internal documentation, piece 3). The handlers in Walks.cs
    // (engine-bound) name the path they took; the answers live here, engine-free, so the tests read the table.
    internal enum RouteStartPath
    {
        Receipt,             // a boundary route receipt (not a native route line), stored
        ReceiptRefused,
        Unbound,
        NotASim,
        Fenced,
        FenceRefused,
        AttachmentOwnsRoot,  // a transform parent or slot owns the copy's root: no walk for this line
        NextLeg,             // the next leg of the walk the copy is on, to the same goal
        Started,             // the copy's walk task is registered
        AfterCurrent,        // the copy finishes (or stops) its current walk, then walks this one
        StartRefused,        // the attachment order would not begin a run
        StartFaulted,        // the walk task could not be registered
        VehicleHeld          // Vehicles.HoldsPosition owns this Sim; queued in sVehiclePendingRoutes
    }

    internal enum RouteEndPath
    {
        Malformed,
        Unbound,
        Fenced,
        FenceRefused,
        VehicleHeld,         // vehicle ownership holds this Sim or an older route end does not match SourceRoutes
        NoWalk,              // the copy has no walk of its own for this end
        Placed,              // the copy's walk had ended: it is at the server's end
        AttachmentOwnsRoot,  // the snap was left to an attachment
        PlaceFailed,         // the snap threw
        StillWalking         // the copy is still on its walk: its end places it
    }

    internal static class WalkAnswers
    {
        internal static ApplyAnswer RouteStart(RouteStartPath path)
        {
            switch (path)
            {
                case RouteStartPath.Receipt: return ApplyAnswer.Applied();
                case RouteStartPath.ReceiptRefused: return ApplyAnswer.Rejected(ApplyWhy.Receipt);
                case RouteStartPath.Unbound: return ApplyAnswer.Rejected(ApplyWhy.Unbound);
                case RouteStartPath.NotASim: return ApplyAnswer.Rejected(ApplyWhy.NotASim);
                case RouteStartPath.Fenced: return ApplyAnswer.Deferred(ApplyWhy.Attachment);
                case RouteStartPath.FenceRefused: return ApplyAnswer.Rejected(ApplyWhy.Attachment);
                case RouteStartPath.AttachmentOwnsRoot: return ApplyAnswer.Deferred(ApplyWhy.Attachment);
                case RouteStartPath.NextLeg: return ApplyAnswer.Applied();
                case RouteStartPath.Started: return ApplyAnswer.Applied();
                case RouteStartPath.AfterCurrent: return ApplyAnswer.Deferred(ApplyWhy.ClientWalk);
                case RouteStartPath.StartRefused: return ApplyAnswer.Rejected(ApplyWhy.Attachment);
                case RouteStartPath.StartFaulted: return ApplyAnswer.Faulted(ApplyWhy.RouteTask);
                case RouteStartPath.VehicleHeld: return ApplyAnswer.Applied();
                default: return default(ApplyAnswer);
            }
        }

        internal static ApplyAnswer RouteEnd(RouteEndPath path)
        {
            switch (path)
            {
                case RouteEndPath.Malformed: return ApplyAnswer.Rejected(ApplyWhy.Malformed);
                case RouteEndPath.Unbound: return ApplyAnswer.Rejected(ApplyWhy.Unbound);
                case RouteEndPath.Fenced: return ApplyAnswer.Deferred(ApplyWhy.Attachment);
                case RouteEndPath.FenceRefused: return ApplyAnswer.Rejected(ApplyWhy.Attachment);
                case RouteEndPath.VehicleHeld: return ApplyAnswer.Applied();
                case RouteEndPath.NoWalk: return ApplyAnswer.Rejected(ApplyWhy.NoWalk);
                case RouteEndPath.Placed: return ApplyAnswer.Applied();
                case RouteEndPath.AttachmentOwnsRoot: return ApplyAnswer.Deferred(ApplyWhy.Attachment);
                case RouteEndPath.PlaceFailed: return ApplyAnswer.Faulted(ApplyWhy.RouteTask);
                case RouteEndPath.StillWalking: return ApplyAnswer.Deferred(ApplyWhy.ClientWalk);
                default: return default(ApplyAnswer);
            }
        }
    }
}
