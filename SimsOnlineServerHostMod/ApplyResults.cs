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
    // Truthful apply results (internal documentation, piece 3). What one stream line did on this client. The
    // contract's four outcomes; a default(ApplyResult) reads as Faulted, so a handler that forgets to answer is never
    // counted as applied. Public: the presentation module (a separate assembly) returns it.
    public enum ApplyOutcome
    {
        Applied = 1,  // the copy's native state now holds this line's effect
        Deferred = 2, // it waits on a named dependency (a client walk, an attachment, the position mirror's settle)
        Rejected = 3, // it can never apply (malformed, unbound id, not a Sim), counted with the reason
        Faulted = 4   // it tried to apply and threw
    }

    public struct ApplyResult
    {
        private readonly ApplyOutcome mOutcome;
        private readonly string mWhy;

        private ApplyResult(ApplyOutcome outcome, string why)
        {
            mOutcome = outcome;
            mWhy = why;
        }

        public ApplyOutcome Outcome
        {
            get { return mOutcome == 0 ? ApplyOutcome.Faulted : mOutcome; }
        }

        // The dependency of a Deferred result, the reason of a Rejected or Faulted one; "-" for Applied.
        public string Why
        {
            get
            {
                if (mOutcome == 0)
                {
                    return ApplyWhy.NoResult;
                }

                return string.IsNullOrEmpty(mWhy) ? "-" : mWhy;
            }
        }

        public bool IsApplied
        {
            get { return mOutcome == ApplyOutcome.Applied; }
        }

        public static ApplyResult Applied()
        {
            return new ApplyResult(ApplyOutcome.Applied, "-");
        }

        // Applied, with what made it applied (ApplyWhy.Parent: the parent owns the place); counted as appliedBy:<by>.
        public static ApplyResult AppliedBy(string by)
        {
            return new ApplyResult(ApplyOutcome.Applied, by);
        }

        public static ApplyResult Deferred(string dependency)
        {
            return new ApplyResult(ApplyOutcome.Deferred, dependency);
        }

        public static ApplyResult Rejected(string reason)
        {
            return new ApplyResult(ApplyOutcome.Rejected, reason);
        }

        public static ApplyResult Faulted(string reason)
        {
            return new ApplyResult(ApplyOutcome.Faulted, reason);
        }

        public override string ToString()
        {
            return Outcome == ApplyOutcome.Applied ? "Applied" : Outcome.ToString() + ":" + Why;
        }
    }

    // The dependency and reason names the converted handlers use, so the report and the tests share one vocabulary.
    public static class ApplyWhy
    {
        public const string NoResult = "no-result";       // default(ApplyResult)
        public const string Malformed = "malformed";       // too few fields
        public const string Unbound = "unbound";           // the server id has no local object
        public const string NotASim = "not-a-sim";         // the id resolves, but not to a Sim
        public const string ClientWalk = "client-walk";    // a client walk owns the copy's place; its end places it
        public const string Attachment = "attachment";     // a transform parent or a route attachment run owns it
        public const string Posture = "posture";           // the copy's posture owns its place for now
        public const string MirrorSettle = "mirror-settle"; // the position mirror applies it once both are at rest
        public const string Playout = "playout";           // the playout buffer releases it with its carrier
        // Lane C (the walk kinds).
        public const string NoWalk = "no-walk";            // an end line for a copy that has no walk of its own to end
        public const string Receipt = "receipt";           // a boundary route receipt the receipt store refused
        public const string RouteTask = "route-task";      // the copy's walk task could not be registered
        // Piece 5 (streamed-set entry and attachment holds).
        public const string Absent = "absent";             // a streamed Sim id unbound past the settle, never bound here
        public const string Lost = "lost";                 // a streamed Sim id unbound past the settle, bound earlier
        public const string Parented = "parented";         // a slot parent owns the copy (no fence, no run, no fault)
        public const string AttachmentRun = "attachment-run";     // a live route attachment run owns the copy
        public const string AttachmentFault = "attachment-fault"; // a fault mark holds the copy until its rebaseline
        public const string ParentAbsent = "parent-absent"; // the server's parent is absent here: the slot can never apply
        public const string Parent = "parent";             // appliedBy: the copy's parent and slot match the server's
        public const string Pending = "pending";           // received, not answered yet (a newer line after a retired one)
    }

    // One entity's watermarks on one channel (a channel is one latest-wins stream kind: Pz).
    internal struct ApplyWatermark
    {
        public bool Known;
        public long Received;          // the newest stamp the drain has seen
        public long Applied;           // the newest stamp whose effect is in native state; never above Received
        public long Retired;           // the newest stamp answered Rejected (it can never apply); never above Received
        public ApplyOutcome LastOutcome;
        public string LastWhy;
        public long GapSinceMs;        // when max(Applied, Retired) fell behind Received; -1 while it is not

        public bool HasGap
        {
            get { return Known && Applied < Received && Retired < Received; }
        }
    }

    // The drain's counters and the per-entity watermarks (piece 3).
    //
    // Rules:
    //   - Received and Applied never move backwards. A stamp older than Received (a held line released after a walk,
    //     out of order) is counted as late and moves nothing back.
    //   - Applied never passes Received. Settle counts the line as received first, so only AppliedLater can ask for more,
    //     and it is clamped and counted.
    //   - A channel is latest-wins: applying stamp s means every earlier line of that entity on that channel is
    //     superseded, so Applied = max. A channel whose lines are obligations (attachments) does not fit this rule and
    //     is not tracked here.
    //   - A stamp of 0 or less (the late-join history, seq 0) is counted but moves no watermark.
    //   - Only latest-wins channels have watermarks (Tracks: Pz). The walk kinds (Rt, Rs, Rte, Rx) are obligations,
    //     one start and one end per walk, so a later line does not supersede an earlier one: they are counted by outcome
    //     and why, and move no watermark, until a later piece gives them their own rule.
    //   - Piece 5: a Rejected line can never apply, so it moves a Retired watermark (the max of the stamps it saw) and
    //     a gap is open only while Received > max(Applied, Retired). Deferred and Faulted lines keep their gaps open (a
    //     dependency, or piece 2's record and the rebuild, owns them). A later Applied line moves Applied as before.
    //     Rejected lines on tracked channels are counted as retired:<why>; an Applied line with a cause (AppliedBy) as
    //     appliedBy:<cause>.
    //   - A presentation reset (PresentationSession.Begin) drops the watermarks: a new session may bind the same server
    //     id to a new object. The counters are telemetry and stay.
    // A line Rejected "unbound" for this server id (piece 4: the per-entity unbound tally, CopyReconcile.NoteUnbound).
    internal delegate void ApplyUnboundNote(ulong entity, long nowMs);

    internal sealed class ApplyLedger : ISessionOwned
    {
        // Piece 4's per-entity unbound tally: told of every line Rejected unbound with a nonzero entity, after it is
        // counted. Null: none. An exception from it changes nothing the ledger counted.
        internal ApplyUnboundNote OnUnbound;

        private sealed class Mark
        {
            public long Received;
            public long Applied;
            public long Retired;
            public ApplyOutcome LastOutcome = ApplyOutcome.Applied;
            public string LastWhy = "-";
            public long GapSinceMs = -1;
        }

        private readonly Dictionary<string, Dictionary<ulong, Mark>> mChannels = new Dictionary<string, Dictionary<ulong, Mark>>();
        private readonly long[] mOutcomes = new long[5];
        private readonly Dictionary<string, long> mDeferredBy = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mRejectedBy = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mFaultedBy = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mAppliedBy = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mRetiredBy = new Dictionary<string, long>();
        private long mLegacyClaims;
        private long mLegacyRefusals;
        private long mLate;
        private long mClamped;
        private long mDropped;

        public string Name
        {
            get { return "applyWatermarks"; }
        }

        internal long Count(ApplyOutcome outcome)
        {
            int i = (int)outcome;
            return i > 0 && i < mOutcomes.Length ? mOutcomes[i] : 0L;
        }

        internal long CountBy(ApplyOutcome outcome, string why)
        {
            Dictionary<string, long> by = ByFor(outcome);
            long n;
            return by != null && by.TryGetValue(Clean(why), out n) ? n : 0L;
        }

        // Lines a not yet converted handler answered with its bool: true is a claim, not a verified apply.
        internal long LegacyClaims
        {
            get { return mLegacyClaims; }
        }

        internal long LegacyRefusals
        {
            get { return mLegacyRefusals; }
        }

        internal long Late
        {
            get { return mLate; }
        }

        internal long Clamped
        {
            get { return mClamped; }
        }

        // The latest-wins channels: a newer line of the same entity supersedes every older one.
        internal static bool Tracks(string channel)
        {
            return channel == "Pz";
        }

        // A line reached the drain: the received watermark only.
        internal void Received(string channel, ulong entity, long stamp, long nowMs)
        {
            if (stamp <= 0L || !Tracks(channel))
            {
                return;
            }

            Mark mark = MarkFor(channel, entity, true);
            if (stamp <= mark.Received)
            {
                if (stamp < mark.Received)
                {
                    mLate++;
                }

                return;
            }

            if (Covered(mark) >= mark.Received)
            {
                mark.GapSinceMs = nowMs; // nothing was behind: the gap opens now
                if (mark.LastOutcome == ApplyOutcome.Rejected)
                {
                    mark.LastOutcome = ApplyOutcome.Deferred; // the newer line is not answered yet; a retired one is not its why
                    mark.LastWhy = ApplyWhy.Pending;
                }
            }

            mark.Received = stamp;
        }

        // A converted handler's answer for one line: counted by outcome and why; the watermarks move.
        internal void Settle(string channel, ulong entity, long stamp, ApplyResult result, long nowMs)
        {
            ApplyOutcome outcome = result.Outcome;
            mOutcomes[(int)outcome]++;
            Dictionary<string, long> by = ByFor(outcome);
            string why = Clean(result.Why); // once per line: the hot path
            if (outcome == ApplyOutcome.Applied)
            {
                if (why != "-")
                {
                    Add(mAppliedBy, why);
                }

                why = "-";
            }
            else if (by != null)
            {
                Add(by, why);
            }

            if (outcome == ApplyOutcome.Rejected && entity != 0uL && OnUnbound != null && why == ApplyWhy.Unbound)
            {
                try
                {
                    OnUnbound(entity, nowMs);
                }
                catch (Exception)
                {
                    // Report-only: a failing tally changes nothing counted here.
                }
            }

            if (stamp <= 0L || !Tracks(channel))
            {
                return;
            }

            Received(channel, entity, stamp, nowMs);
            Mark mark = MarkFor(channel, entity, true);
            if (stamp >= mark.Received)
            {
                mark.LastOutcome = outcome;
                mark.LastWhy = why;
            }

            if (outcome == ApplyOutcome.Applied)
            {
                MoveApplied(mark, stamp);
            }
            else if (outcome == ApplyOutcome.Rejected)
            {
                Add(mRetiredBy, why);
                if (stamp > mark.Retired)
                {
                    mark.Retired = stamp;
                }

                CloseIfCovered(mark);
            }
        }

        internal long RetiredBy(string why)
        {
            long n;
            return mRetiredBy.TryGetValue(Clean(why), out n) ? n : 0L;
        }

        internal long AppliedBy(string why)
        {
            long n;
            return mAppliedBy.TryGetValue(Clean(why), out n) ? n : 0L;
        }

        // Work a handler deferred has now landed (the mirror's settle placed the copy where line `stamp` said).
        internal void AppliedLater(string channel, ulong entity, long stamp)
        {
            if (stamp <= 0L || !Tracks(channel))
            {
                return;
            }

            Mark mark = MarkFor(channel, entity, false);
            if (mark == null)
            {
                mClamped++; // never received in this session
                return;
            }

            if (stamp > mark.Received)
            {
                mClamped++;
                stamp = mark.Received;
            }

            if (stamp >= mark.Received)
            {
                mark.LastOutcome = ApplyOutcome.Applied;
                mark.LastWhy = "-";
            }

            MoveApplied(mark, stamp);
        }

        // A handler that still returns bool (not converted yet).
        internal void Legacy(bool handled)
        {
            if (handled)
            {
                mLegacyClaims++;
            }
            else
            {
                mLegacyRefusals++;
            }
        }

        internal ApplyWatermark Watermark(string channel, ulong entity)
        {
            ApplyWatermark w = new ApplyWatermark();
            w.GapSinceMs = -1;
            w.LastWhy = "-";
            Mark mark = MarkFor(channel, entity, false);
            if (mark == null)
            {
                return w;
            }

            w.Known = true;
            w.Received = mark.Received;
            w.Applied = mark.Applied;
            w.Retired = mark.Retired;
            w.LastOutcome = mark.LastOutcome;
            w.LastWhy = mark.LastWhy;
            w.GapSinceMs = mark.GapSinceMs;
            return w;
        }

        // Entities whose applied watermark has been behind for at least minAgeMs; the oldest one is named.
        internal int OpenGaps(long nowMs, long minAgeMs, out long maxAgeMs, out string worst)
        {
            int open = 0;
            maxAgeMs = 0L;
            worst = "-";
            List<string> channels = new List<string>(mChannels.Keys);
            channels.Sort(StringComparer.Ordinal);
            for (int ci = 0; ci < channels.Count; ci++)
            {
                foreach (KeyValuePair<ulong, Mark> entry in mChannels[channels[ci]])
                {
                    Mark mark = entry.Value;
                    if (Covered(mark) >= mark.Received || mark.GapSinceMs < 0L)
                    {
                        continue;
                    }

                    long age = nowMs - mark.GapSinceMs;
                    if (age < minAgeMs)
                    {
                        continue;
                    }

                    open++;
                    if (age > maxAgeMs || worst == "-")
                    {
                        maxAgeMs = age;
                        worst = channels[ci] + "#" + entry.Key.ToString(CultureInfo.InvariantCulture) + "@"
                            + (mark.LastOutcome == ApplyOutcome.Applied ? "Applied" : mark.LastOutcome.ToString() + ":" + mark.LastWhy);
                    }
                }
            }

            return open;
        }

        // For the replay report: no ';', '|', ',' or '=' inside, so it nests as one field.
        internal string Report(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            long maxAge;
            string worst;
            int open = OpenGaps(nowMs, 0L, out maxAge, out worst);
            int tracked = 0;
            foreach (KeyValuePair<string, Dictionary<ulong, Mark>> channel in mChannels)
            {
                tracked += channel.Value.Count;
            }

            return "applied:" + Count(ApplyOutcome.Applied).ToString(c) + "/deferred:" + Count(ApplyOutcome.Deferred).ToString(c)
                + "/rejected:" + Count(ApplyOutcome.Rejected).ToString(c) + "/faulted:" + Count(ApplyOutcome.Faulted).ToString(c)
                + "/legacy:" + mLegacyClaims.ToString(c) + "+" + mLegacyRefusals.ToString(c)
                + "/late:" + mLate.ToString(c) + "/clamped:" + mClamped.ToString(c)
                + "/deferredBy:" + Describe(mDeferredBy) + "/rejectedBy:" + Describe(mRejectedBy) + "/faultedBy:" + Describe(mFaultedBy)
                + "/gaps:" + open.ToString(c) + "/tracked:" + tracked.ToString(c) + "/gapMaxMs:" + maxAge.ToString(c) + "/gapWorst:" + worst
                + "/resetDropped:" + mDropped.ToString(c) + "/appliedBy:" + Describe(mAppliedBy) + "/retired:" + Describe(mRetiredBy);
        }

        // ISessionOwned: a new session may bind the same server ids to new objects.
        public int Drop(int newGeneration)
        {
            int n = 0;
            foreach (KeyValuePair<string, Dictionary<ulong, Mark>> channel in mChannels)
            {
                n += channel.Value.Count;
            }

            mChannels.Clear();
            mDropped += n;
            return n;
        }

        private static void MoveApplied(Mark mark, long stamp)
        {
            if (stamp > mark.Applied)
            {
                mark.Applied = stamp;
            }

            CloseIfCovered(mark);
        }

        private static long Covered(Mark mark)
        {
            return mark.Applied > mark.Retired ? mark.Applied : mark.Retired;
        }

        private static void CloseIfCovered(Mark mark)
        {
            if (Covered(mark) >= mark.Received)
            {
                mark.GapSinceMs = -1L;
            }
        }

        private Mark MarkFor(string channel, ulong entity, bool create)
        {
            string key = channel ?? "-";
            Dictionary<ulong, Mark> marks;
            if (!mChannels.TryGetValue(key, out marks))
            {
                if (!create)
                {
                    return null;
                }

                marks = new Dictionary<ulong, Mark>();
                mChannels[key] = marks;
            }

            Mark mark;
            if (!marks.TryGetValue(entity, out mark))
            {
                if (!create)
                {
                    return null;
                }

                mark = new Mark();
                marks[entity] = mark;
            }

            return mark;
        }

        private Dictionary<string, long> ByFor(ApplyOutcome outcome)
        {
            if (outcome == ApplyOutcome.Deferred)
            {
                return mDeferredBy;
            }

            if (outcome == ApplyOutcome.Rejected)
            {
                return mRejectedBy;
            }

            return outcome == ApplyOutcome.Faulted ? mFaultedBy : null;
        }

        private static void Add(Dictionary<string, long> by, string key)
        {
            long n;
            by.TryGetValue(key, out n);
            by[key] = n + 1L;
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

        // Reasons come from constants and exception type names; keep the report's separators out of them. Runs once for
        // every line that did not apply (the drain's hot path): an ApplyWhy constant or a reason with no separator is
        // returned as is, so only a reason that needs a change allocates.
        internal static string Clean(string why)
        {
            if (string.IsNullOrEmpty(why))
            {
                return "-";
            }

            if (IsApplyWhy(why))
            {
                return why;
            }

            int first = -1;
            for (int i = 0; i < why.Length; i++)
            {
                if (IsSeparator(why[i]))
                {
                    first = i;
                    break;
                }
            }

            if (first < 0)
            {
                return why;
            }

            StringBuilder sb = new StringBuilder(why.Length);
            sb.Append(why, 0, first);
            for (int i = first; i < why.Length; i++)
            {
                char ch = why[i];
                sb.Append(IsSeparator(ch) ? '_' : ch);
            }

            return sb.ToString();
        }

        private static bool IsSeparator(char ch)
        {
            return ch == ';' || ch == '|' || ch == ',' || ch == '=' || ch == '/' || ch == '+' || ch == ':' || ch == ' ';
        }

        // Reference checks first: a handler passes the constant itself, so this costs a few compares and no string scan.
        private static bool IsApplyWhy(string why)
        {
            return (object)why == (object)ApplyWhy.ClientWalk || (object)why == (object)ApplyWhy.MirrorSettle
                || (object)why == (object)ApplyWhy.Attachment || (object)why == (object)ApplyWhy.Posture
                || (object)why == (object)ApplyWhy.Playout || (object)why == (object)ApplyWhy.Unbound
                || (object)why == (object)ApplyWhy.NotASim || (object)why == (object)ApplyWhy.Malformed
                || (object)why == (object)ApplyWhy.NoResult || (object)why == (object)ApplyWhy.NoWalk
                || (object)why == (object)ApplyWhy.Receipt || (object)why == (object)ApplyWhy.RouteTask
                || (object)why == (object)ApplyWhy.Absent || (object)why == (object)ApplyWhy.Lost
                || (object)why == (object)ApplyWhy.Parented || (object)why == (object)ApplyWhy.AttachmentRun
                || (object)why == (object)ApplyWhy.AttachmentFault || (object)why == (object)ApplyWhy.ParentAbsent
                || (object)why == (object)ApplyWhy.Parent || (object)why == (object)ApplyWhy.Pending || (object)why == (object)"-";
        }
    }
}
