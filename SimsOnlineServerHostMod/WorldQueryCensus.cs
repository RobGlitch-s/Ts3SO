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
    // Piece 7, part 4 (internal documentation): IWorld calls timed by managed caller, fed by the generated
    // WorldRecorder (lane D).
    //
    // In the p3g and p3h stall reports the server's long frames were mostly routing queries (lot cell searches,
    // terrain routability) with no managed plan call above them, so PlanCensus cannot name who asked. The census times
    // the world queries themselves by caller. gap_attrib.py pairs its slow rows with the stall records by time: a stall
    // inside a row names a managed requester; one outside every row is the game's own native work.
    //
    // Rules (unit tests in DedicatedServer.Tests/WorldQueryCensusTests.cs):
    //   - Every call counts under its caller (the first CallersKept callers; later ones count under "other").
    //   - A call of SlowMs or more is a slow row; the RowsKept newest rows are kept, newest last.
    //   - The report is one field: names lose ':' ';' '|' ',' '=' '/' '+' and blanks (FrameLedger.Clean).
    internal static class WorldQueryCensus
    {
        internal const int RowsKept = 16;
        internal const int CallersKept = 32;
        internal const string OtherCaller = "other";

        // A call of query (the IWorld member) by caller (the managed caller's name) took ms, at atTicks (UTC ticks).
        internal static void Note(string query, string caller, double ms, long atTicks)
        {
            Tally.Note(query, caller, ms, atTicks);
        }

        // n:<calls>/slow:<n>/maxMs:<ms>/slowMs:<threshold>/callers:<caller>:<calls>:<slow>:<maxMs>+...
        // /rows:<HHmmssfff>:<ms>:<query>:<caller>+...  One field: no ';' '|' ',' '='.
        internal static string Report()
        {
            return Tally.Report();
        }

        // The slow-row threshold (world.census-slow-ms, 20).
        internal static double SlowMs
        {
            get { return Tally.SlowMs; }
            set { Tally.SlowMs = value; }
        }

        internal static void Reset()
        {
            Tally = new WorldQueryTally();
        }

        internal static WorldQueryTally Tally = new WorldQueryTally();
    }

    // The census's memory (an instance, so the tests own theirs).
    internal sealed class WorldQueryTally
    {
        internal double SlowMs = 20.0;

        internal sealed class Row
        {
            internal long AtTicks;
            internal double Ms;
            internal string Query;
            internal string Caller;
        }

        private sealed class Caller
        {
            internal long Calls;
            internal long Slow;
            internal double MaxMs;
        }

        private readonly Dictionary<string, Caller> mCallers = new Dictionary<string, Caller>();
        private readonly List<string> mCallerOrder = new List<string>();
        private readonly List<Row> mRows = new List<Row>();
        private long mCalls;
        private long mSlow;
        private double mMaxMs;

        internal long Calls
        {
            get { return mCalls; }
        }

        internal long Slow
        {
            get { return mSlow; }
        }

        // The kept slow rows, oldest first.
        internal IList<Row> Rows
        {
            get { return mRows.AsReadOnly(); }
        }

        internal long CallsBy(string caller)
        {
            Caller entry;
            return mCallers.TryGetValue(FrameLedger.Clean(caller), out entry) ? entry.Calls : 0L;
        }

        internal void Note(string query, string caller, double ms, long atTicks)
        {
            if (double.IsNaN(ms) || ms < 0.0)
            {
                ms = 0.0;
            }

            string who = FrameLedger.Clean(caller);
            Caller entry;
            if (!mCallers.TryGetValue(who, out entry))
            {
                if (mCallerOrder.Count >= WorldQueryCensus.CallersKept)
                {
                    who = WorldQueryCensus.OtherCaller;
                }

                if (!mCallers.TryGetValue(who, out entry))
                {
                    entry = new Caller();
                    mCallers[who] = entry;
                    mCallerOrder.Add(who);
                }
            }

            mCalls++;
            entry.Calls++;
            if (ms > entry.MaxMs)
            {
                entry.MaxMs = ms;
            }

            if (ms > mMaxMs)
            {
                mMaxMs = ms;
            }

            if (ms < SlowMs)
            {
                return;
            }

            mSlow++;
            entry.Slow++;
            Row row = new Row();
            row.AtTicks = atTicks;
            row.Ms = ms;
            row.Query = FrameLedger.Clean(query);
            row.Caller = who;
            mRows.Add(row);
            if (mRows.Count > WorldQueryCensus.RowsKept)
            {
                mRows.RemoveAt(0);
            }
        }

        internal string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder text = new StringBuilder();
            text.Append("n:").Append(mCalls.ToString(c)).Append("/slow:").Append(mSlow.ToString(c)).Append("/maxMs:")
                .Append(mMaxMs.ToString("F1", c)).Append("/slowMs:").Append(SlowMs.ToString("F0", c)).Append("/callers:");
            for (int i = 0; i < mCallerOrder.Count; i++)
            {
                Caller entry = mCallers[mCallerOrder[i]];
                text.Append(i == 0 ? "" : "+").Append(mCallerOrder[i]).Append(':').Append(entry.Calls.ToString(c)).Append(':')
                    .Append(entry.Slow.ToString(c)).Append(':').Append(entry.MaxMs.ToString("F1", c));
            }

            text.Append("/rows:");
            for (int i = 0; i < mRows.Count; i++)
            {
                Row row = mRows[i];
                DateTime when = new DateTime(row.AtTicks < 0L ? 0L : row.AtTicks, DateTimeKind.Utc);
                text.Append(i == 0 ? "" : "+").Append(when.ToString("HHmmssfff", c)).Append(':').Append(row.Ms.ToString("F1", c))
                    .Append(':').Append(row.Query).Append(':').Append(row.Caller);
            }

            return text.ToString();
        }
    }
}
