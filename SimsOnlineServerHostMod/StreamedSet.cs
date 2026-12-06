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
    // What the client knows of one server id that the stream names as a Sim (internal documentation, piece 5,
    // part 1: streamed-set entry).
    internal enum StreamedClass
    {
        Bound = 0,    // ReplayObject resolves it: nothing changes
        Awaiting = 1, // unbound for less than BindSettleMs (or never seen): its lines are Rejected unbound and retired
        Absent = 2,   // unbound past the settle and never bound in this session: Rejected absent, before the handler
        Lost = 3      // unbound past the settle but bound earlier in this session: Rejected lost, listed (report-only)
    }

    internal sealed class StreamedLimits
    {
        internal long BindSettleMs = 2500; // streamed.bind-settle: the alias settle (2 s) plus one snapshot's alias chunks
        internal long ExpiryMs = 60000;    // an id leaves the table this long after its last line
        internal int Cap = 512;            // ids kept at most (the stalest is dropped)
        internal long SweepEveryMs = 1000; // expiry is swept at most this often (Note is the drain's hot path)
        internal int Worst = 5;            // ids listed in the report
    }

    // Client side: one table per session of every server id a Sim kind names (Pz, Po, Ou, An, a Lk target, a T/U
    // child), so the drain can tell a line that waits for a binding from one that can never bind.
    //
    // Use at the drain:
    //   1. Classify(id, now) before the handler: one dictionary lookup. Absent or Lost: answer the line Rejected with
    //      Why(class) (ApplyWhy.Absent or ApplyWhy.Lost) and call Note(id, kind, false, 0, now); the handler, its parse and
    //      NoteUnbound are skipped. Bound or Awaiting: run the handler.
    //   2. After the handler resolved (or failed to resolve) the id: Note(id, kind, bound, binding, now).
    //   3. Every alias change for the id (PresentationSession.Rebound, SET_SIM_ALIASES, SPAWN_SIM, DESPAWN_SIM, a rebuild's
    //      override): Rebound(id, now). A bound id starts its settle again (lost only if it stays unbound past the settle);
    //      an absent or lost id goes back to awaiting, so a late SPAWN_SIM binds it and its next line applies.
    //
    // Rules:
    //   - The settle runs from the first unbound line (or the last Rebound): alias chunk churn shorter than BindSettleMs
    //     never makes a bound Sim absent or lost.
    //   - An id is dropped ExpiryMs after its last line; at Cap ids the stalest is dropped for a new one. A dropped id
    //     starts again as awaiting.
    //   - As an ISessionOwned, Drop (PresentationSession.Begin) clears the table; the counters are telemetry and stay.
    //   - Pure: no engine types, no static state; never makes a Sim and never asks the server for one.
    // Unit tests: DedicatedServer.Tests/StreamedSetTests.cs.
    internal sealed class StreamedSet : ISessionOwned
    {
        private sealed class Entry
        {
            internal readonly ulong Id;
            internal bool Bound;
            internal bool EverBound;
            internal int Binding;            // the binding generation at the last bound line
            internal long UnboundSinceMs = -1; // -1 while bound
            internal long FirstMs;
            internal long LastMs;
            internal long Lines;

            internal Entry(ulong id)
            {
                Id = id;
            }
        }

        private readonly Dictionary<ulong, Entry> mIds = new Dictionary<ulong, Entry>();
        private readonly Dictionary<string, long> mAbsentBy = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mLostBy = new Dictionary<string, long>();
        private StreamedLimits mLimits = new StreamedLimits();
        private long mLastSweepMs = long.MinValue;
        private long mExpired;
        private long mCapped;
        private long mRebounds;
        private long mDropped;

        internal StreamedLimits Limits
        {
            get { return mLimits; }
            set { mLimits = value ?? new StreamedLimits(); }
        }

        internal int Count
        {
            get { return mIds.Count; }
        }

        // The class of a server id now, from the table alone (no resolve). An id not in the table, or one whose last
        // line is older than ExpiryMs, is Awaiting: the handler runs and Note decides.
        internal StreamedClass Classify(ulong id, long nowMs)
        {
            Entry entry;
            if (!mIds.TryGetValue(id, out entry) || nowMs - entry.LastMs > mLimits.ExpiryMs)
            {
                return StreamedClass.Awaiting;
            }

            return ClassOf(entry, nowMs);
        }

        // One line naming id as a Sim (kind: its stream kind, for the counts); bound: ReplayObject resolved it; binding:
        // the id's binding generation then (PresentationSession.BindingGeneration; 0 when not known). Returns the class
        // after the line. Absent and Lost lines are counted by kind.
        internal StreamedClass Note(ulong id, string kind, bool bound, int binding, long nowMs)
        {
            Sweep(nowMs);
            Entry entry;
            if (!mIds.TryGetValue(id, out entry) || nowMs - entry.LastMs > mLimits.ExpiryMs)
            {
                if (entry != null)
                {
                    mIds.Remove(id);
                    mExpired++;
                }

                MakeRoom();
                entry = new Entry(id);
                entry.FirstMs = nowMs;
                mIds[id] = entry;
            }

            if (bound)
            {
                entry.Bound = true;
                entry.EverBound = true;
                entry.Binding = binding;
                entry.UnboundSinceMs = -1;
            }
            else if (entry.Bound || entry.UnboundSinceMs < 0L)
            {
                entry.Bound = false;
                entry.UnboundSinceMs = nowMs;
            }

            entry.Lines++;
            entry.LastMs = nowMs;
            StreamedClass now = ClassOf(entry, nowMs);
            if (now == StreamedClass.Absent)
            {
                Add(mAbsentBy, kind);
            }
            else if (now == StreamedClass.Lost)
            {
                Add(mLostBy, kind);
            }

            return now;
        }

        // The id's alias changed. A bound id starts its settle (lost if it stays unbound past it); an absent or lost id
        // goes back to awaiting. False when the id is not in the table.
        internal bool Rebound(ulong id, long nowMs)
        {
            Entry entry;
            if (!mIds.TryGetValue(id, out entry))
            {
                return false;
            }

            mRebounds++;
            entry.Bound = false;
            entry.UnboundSinceMs = nowMs;
            return true;
        }

        // The ApplyWhy for a line of this class that never reaches its handler; null for Bound and Awaiting.
        internal static string Why(StreamedClass streamed)
        {
            if (streamed == StreamedClass.Absent)
            {
                return ApplyWhy.Absent;
            }

            return streamed == StreamedClass.Lost ? ApplyWhy.Lost : null;
        }

        internal static string ClassName(StreamedClass streamed)
        {
            switch (streamed)
            {
                case StreamedClass.Bound: return "bound";
                case StreamedClass.Awaiting: return "awaiting";
                case StreamedClass.Absent: return "absent";
                default: return "lost";
            }
        }

        internal long AbsentLines(string kind)
        {
            long n;
            return mAbsentBy.TryGetValue(kind ?? "-", out n) ? n : 0L;
        }

        internal long LostLines(string kind)
        {
            long n;
            return mLostBy.TryGetValue(kind ?? "-", out n) ? n : 0L;
        }

        // The binding generation an id had at its last bound line; -1 when it was never bound (or is not in the table).
        internal int LastBinding(ulong id)
        {
            Entry entry;
            return mIds.TryGetValue(id, out entry) && entry.EverBound ? entry.Binding : -1;
        }

        public string Name
        {
            get { return "streamedSet"; }
        }

        // ISessionOwned: a new session may bind the same server ids to new objects.
        public int Drop(int newGeneration)
        {
            int n = mIds.Count;
            mIds.Clear();
            mDropped += n;
            mLastSweepMs = long.MinValue;
            return n;
        }

        // The streamed= field body (no ';', '|', ',' or '='):
        // ids:n/bound:n/awaiting:n/absent:n/lost:n/absentBy:<kind>:n+.../lostBy:<kind>:n+.../expired:n/capped:n/
        // rebounds:n/resetDropped:n/worst:<id>:<class>:<lines>:<ageMs>+... (worst: the Worst unbound ids with the most
        // lines, ageMs since the first; a lost id adds :b<binding>). Counts through lost are now; the rest are totals.
        internal string Report(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            int bound = 0;
            int awaiting = 0;
            int absent = 0;
            int lost = 0;
            List<Entry> unbound = new List<Entry>();
            foreach (Entry entry in mIds.Values)
            {
                if (nowMs - entry.LastMs > mLimits.ExpiryMs)
                {
                    continue;
                }

                StreamedClass now = ClassOf(entry, nowMs);
                switch (now)
                {
                    case StreamedClass.Bound: bound++; break;
                    case StreamedClass.Awaiting: awaiting++; break;
                    case StreamedClass.Absent: absent++; break;
                    default: lost++; break;
                }

                if (now != StreamedClass.Bound)
                {
                    unbound.Add(entry);
                }
            }

            unbound.Sort(delegate(Entry a, Entry b)
            {
                if (a.Lines != b.Lines)
                {
                    return b.Lines.CompareTo(a.Lines);
                }

                return a.Id.CompareTo(b.Id);
            });
            StringBuilder worst = new StringBuilder();
            for (int i = 0; i < unbound.Count && i < mLimits.Worst; i++)
            {
                Entry entry = unbound[i];
                StreamedClass now = ClassOf(entry, nowMs);
                if (worst.Length > 0)
                {
                    worst.Append('+');
                }

                worst.Append(entry.Id.ToString(c)).Append(':').Append(ClassName(now)).Append(':').Append(entry.Lines.ToString(c))
                    .Append(':').Append((nowMs - entry.FirstMs).ToString(c));
                if (now == StreamedClass.Lost)
                {
                    worst.Append(":b").Append(entry.Binding.ToString(c));
                }
            }

            return "ids:" + (bound + awaiting + absent + lost).ToString(c) + "/bound:" + bound.ToString(c) + "/awaiting:"
                + awaiting.ToString(c) + "/absent:" + absent.ToString(c) + "/lost:" + lost.ToString(c)
                + "/absentBy:" + Describe(mAbsentBy) + "/lostBy:" + Describe(mLostBy) + "/expired:" + mExpired.ToString(c)
                + "/capped:" + mCapped.ToString(c) + "/rebounds:" + mRebounds.ToString(c) + "/resetDropped:" + mDropped.ToString(c)
                + "/worst:" + (worst.Length > 0 ? worst.ToString() : "-");
        }

        private StreamedClass ClassOf(Entry entry, long nowMs)
        {
            if (entry.Bound)
            {
                return StreamedClass.Bound;
            }

            if (entry.UnboundSinceMs < 0L || nowMs - entry.UnboundSinceMs < mLimits.BindSettleMs)
            {
                return StreamedClass.Awaiting;
            }

            return entry.EverBound ? StreamedClass.Lost : StreamedClass.Absent;
        }

        private void Sweep(long nowMs)
        {
            if (mLastSweepMs != long.MinValue && nowMs - mLastSweepMs < mLimits.SweepEveryMs)
            {
                return;
            }

            mLastSweepMs = nowMs;
            List<ulong> stale = null;
            foreach (Entry entry in mIds.Values)
            {
                if (nowMs - entry.LastMs > mLimits.ExpiryMs)
                {
                    if (stale == null)
                    {
                        stale = new List<ulong>();
                    }

                    stale.Add(entry.Id);
                }
            }

            if (stale == null)
            {
                return;
            }

            for (int i = 0; i < stale.Count; i++)
            {
                mIds.Remove(stale[i]);
            }

            mExpired += stale.Count;
        }

        private void MakeRoom()
        {
            if (mIds.Count < mLimits.Cap || mIds.Count == 0)
            {
                return;
            }

            Entry stalest = null;
            foreach (Entry candidate in mIds.Values)
            {
                if (stalest == null || candidate.LastMs < stalest.LastMs
                    || (candidate.LastMs == stalest.LastMs && candidate.Id < stalest.Id))
                {
                    stalest = candidate;
                }
            }

            mIds.Remove(stalest.Id);
            mCapped++;
        }

        private static void Add(Dictionary<string, long> by, string kind)
        {
            string key = ApplyLedger.Clean(kind);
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
    }
}
