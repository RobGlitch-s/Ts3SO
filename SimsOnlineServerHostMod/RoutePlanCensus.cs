using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // One slow route search (PlanCensus, 2026-11-18 route census): who asked, from where to where, with which route
    // options, and what the plan said. Filled by RouteRecorder after the native search returns, so a fast search pays
    // nothing for it. Engine-free: positions and places arrive as text (RoutePlanCensus.Place).
    internal sealed class RoutePlanRow
    {
        internal long AtTicks;
        internal long Ms;
        internal int Entry;
        internal bool CopyWalk;
        internal ulong Sim;
        internal string Name;
        internal string Result;
        internal string From = "-";
        internal string To = "-";
        internal long Options;
        internal string Blocker = "-";
        internal string Car = "-";
        internal bool ObstacleCleared;

        internal static string EntryName(int entry)
        {
            return entry == 0 ? "Plan" : entry == 1 ? "PlanFromPoint" : entry == 2 ? "Replan" : entry == 3 ? "ReplanFromPoint" : "?";
        }

        // The first six fields are the census row from before 2026-11-18 (session_health.py reads them); the rest are
        // key=value: id=<sim id>,from=<x/y/z@lot.room.level>,to=<the same>,opt=<hex bits>,blk=<type:id>,car=<0|1:posture>,
        // obs=<keep|cleared>.
        internal string Format()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            DateTime when = new DateTime(AtTicks, DateTimeKind.Utc);
            return when.ToString("HH:mm:ss.fff", c) + "," + Ms.ToString(c) + "," + (CopyWalk ? "copy" : "game") + "," + EntryName(Entry)
                + "," + Clean(Name, 48) + "," + Clean(Result, 40) + ",id=" + Sim.ToString(c) + ",from=" + Clean(From, 60)
                + ",to=" + Clean(To, 60) + ",opt=0x" + Options.ToString("x", c) + ",blk=" + Clean(Blocker, 40)
                + ",car=" + Clean(Car, 40) + ",obs=" + (ObstacleCleared ? "cleared" : "keep");
        }

        // A field never carries a separator of the rows or the status (',' ';' '|' '=' and the line break).
        internal static string Clean(string text, int max)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "?";
            }

            StringBuilder clean = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length && clean.Length < max; i++)
            {
                char ch = text[i];
                clean.Append(ch == ',' || ch == ';' || ch == '|' || ch == '=' || ch == ' ' || ch == '\n' || ch == '\r' ? '_' : ch);
            }

            return clean.ToString();
        }
    }

    // The route census's memory: the newest RowsKept slow searches, and per Sim its searches, failed searches and slow
    // searches (the first SimsKept Sims; later ones count under id 1, "other"). Also the obstacle-replan switch's count.
    internal sealed class RoutePlanCensus
    {
        internal const int RowsKept = 32;
        internal const int SimsKept = 64;
        internal const int StatusMax = 600;
        internal const ulong OtherSims = 1uL;

        private readonly RoutePlanRow[] mRows = new RoutePlanRow[RowsKept];
        private long mSeen;
        private long mMaxMs;
        private long mPlans;
        private long mFailed;
        private long mCleared;
        private readonly Dictionary<ulong, long[]> mSims = new Dictionary<ulong, long[]>();
        private readonly Dictionary<ulong, string> mNames = new Dictionary<ulong, string>();
        private readonly List<ulong> mOrder = new List<ulong>();

        internal long Seen { get { return mSeen; } }
        internal long Cleared { get { return mCleared; } }
        internal long Plans { get { return mPlans; } }
        internal int SimCount { get { return mOrder.Count; } }

        // A search for this Sim (0: a route that is not a Sim's) ended.
        internal void Plan(ulong sim, string name, bool failed, bool slow)
        {
            mPlans++;
            if (failed)
            {
                mFailed++;
            }

            long[] counts;
            if (!mSims.TryGetValue(sim, out counts))
            {
                if (mOrder.Count >= SimsKept)
                {
                    sim = OtherSims;
                    name = "other";
                }

                if (!mSims.TryGetValue(sim, out counts))
                {
                    counts = new long[3];
                    mSims[sim] = counts;
                    mOrder.Add(sim);
                }
            }

            if (name != null && (sim != OtherSims || !mNames.ContainsKey(sim)))
            {
                mNames[sim] = name;
            }

            counts[0]++;
            if (failed)
            {
                counts[1]++;
            }

            if (slow)
            {
                counts[2]++;
            }
        }

        // Searches, failed searches and slow searches for one Sim (zeros when unknown).
        internal long[] CountsOf(ulong sim)
        {
            long[] counts;
            return mSims.TryGetValue(sim, out counts) ? (long[])counts.Clone() : new long[3];
        }

        internal void Slow(RoutePlanRow row)
        {
            mRows[(int)(mSeen % RowsKept)] = row;
            mSeen++;
            if (row.Ms > mMaxMs)
            {
                mMaxMs = row.Ms;
            }
        }

        internal void NoteCleared()
        {
            mCleared++;
        }

        // The kept rows, oldest first.
        internal List<RoutePlanRow> Rows()
        {
            List<RoutePlanRow> rows = new List<RoutePlanRow>();
            long kept = mSeen < RowsKept ? mSeen : RowsKept;
            for (long i = mSeen - kept; i < mSeen; i++)
            {
                rows.Add(mRows[(int)(i % RowsKept)]);
            }

            return rows;
        }

        // The slowest kept search that ended at or after sinceTicks (UTC), as one stall word:
        // ms.<copy|game>.entry.result.name.to (no '/',
        // ':', '=', ';' or ','), "-" when none. The client ring's re-arm reports it (RingStallWords): suite 6's STUCK
        // (client 2, 2026-12-05 14:44:13-14:44:32) was the simulation thread inside the native planner (LotPlan_Inner,
        // RoomToRoomAStar, InRoomPlan, QuadTreeCellAStar in the hang dump), and the words named no part of it.
        internal string SlowestSince(long sinceTicks)
        {
            RoutePlanRow slowest = null;
            foreach (RoutePlanRow row in Rows())
            {
                if (row != null && row.AtTicks >= sinceTicks && (slowest == null || row.Ms > slowest.Ms))
                {
                    slowest = row;
                }
            }

            if (slowest == null)
            {
                return "-";
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            return slowest.Ms.ToString(c) + "." + (slowest.CopyWalk ? "copy" : "game") + "." + RoutePlanRow.EntryName(slowest.Entry)
                + "." + Short(slowest.Result, 32) + "."
                + Short(slowest.Name, 40) + "." + Short(slowest.To, 40);
        }

        private string NameOf(ulong sim)
        {
            string name;
            if (sim == 0uL)
            {
                return "object";
            }

            return mNames.TryGetValue(sim, out name) && !string.IsNullOrEmpty(name) ? name : sim.ToString(CultureInfo.InvariantCulture);
        }

        // Every counted Sim, most slow searches first then most searches: name.searches.failed.slow joined by '/'.
        private List<ulong> Ranked()
        {
            List<ulong> ranked = new List<ulong>(mOrder);
            ranked.Sort(delegate (ulong a, ulong b)
            {
                long[] x = mSims[a];
                long[] y = mSims[b];
                int bySlow = y[2].CompareTo(x[2]);
                return bySlow != 0 ? bySlow : y[0].CompareTo(x[0]);
            });
            return ranked;
        }

        private string SimCell(ulong sim, int nameMax)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            long[] n = mSims[sim];
            return Short(NameOf(sim), nameMax) + "." + n[0].ToString(c) + "." + n[1].ToString(c) + "." + n[2].ToString(c);
        }

        // A name in a status cell: no separator of the status (',' ';' ':' '/' '.' '=' '|'), at most max characters.
        internal static string Short(string name, int max)
        {
            string clean = RoutePlanRow.Clean(name, max);
            return clean.Replace(':', '_').Replace('/', '_').Replace('.', '_');
        }

        // For `sidecar-status plans`: every counted Sim, name.searches.failed.slow joined by '/'.
        internal string SimRows()
        {
            StringBuilder text = new StringBuilder();
            foreach (ulong sim in Ranked())
            {
                text.Append(text.Length == 0 ? "" : "/").Append(SimCell(sim, 32));
            }

            return text.ToString();
        }

        // DIAG_STATE's routePlans field, at most StatusMax characters:
        // slowMs:<n>,plans:<n>,failed:<n>,slow:<n>,maxMs:<n>,obsReplan:<switch>,cleared:<n>,last:<ms>.<entry>.<result>.<name>,
        // sims:<name>.<searches>.<failed>.<slow>/... (most slow searches first; +<n> for the Sims that did not fit).
        internal string Status(long slowMs, double obstacleSwitch)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder text = new StringBuilder();
            text.Append("slowMs:").Append(slowMs.ToString(c)).Append(",plans:").Append(mPlans.ToString(c)).Append(",failed:").Append(mFailed.ToString(c))
                .Append(",slow:").Append(mSeen.ToString(c)).Append(",maxMs:").Append(mMaxMs.ToString(c))
                .Append(",obsReplan:").Append(obstacleSwitch.ToString("0.###", c)).Append(",cleared:").Append(mCleared.ToString(c));
            if (mSeen > 0L)
            {
                RoutePlanRow last = mRows[(int)((mSeen - 1L) % RowsKept)];
                text.Append(",last:").Append(last.Ms.ToString(c)).Append('.').Append(RoutePlanRow.EntryName(last.Entry)).Append('.')
                    .Append(Short(last.Result, 32)).Append('.').Append(Short(last.Name, 24));
            }

            text.Append(",sims:");
            List<ulong> ranked = Ranked();
            int shown = 0;
            for (; shown < ranked.Count; shown++)
            {
                string cell = (shown == 0 ? "" : "/") + SimCell(ranked[shown], 16);
                int rest = ranked.Count - shown - 1;
                // Room for this cell and, when Sims remain after it, the "/+n" that names them.
                int tail = rest > 0 ? 2 + rest.ToString(c).Length : 0;
                if (text.Length + cell.Length + tail > StatusMax)
                {
                    break;
                }

                text.Append(cell);
            }

            if (shown < ranked.Count)
            {
                string more = (shown == 0 ? "+" : "/+") + (ranked.Count - shown).ToString(c);
                if (text.Length + more.Length <= StatusMax)
                {
                    text.Append(more);
                }
            }

            return text.Length > StatusMax ? text.ToString(0, StatusMax) : text.ToString();
        }

        // A point as x/y/z with its place: x/y/z@lot.room.level (2026-11-18 route census).
        internal static string Place(float x, float y, float z, ulong lot, int room, int level)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return x.ToString("0.00", c) + "/" + y.ToString("0.00", c) + "/" + z.ToString("0.00", c) + "@" + lot.ToString(c) + "."
                + room.ToString(c) + "." + level.ToString(c);
        }
    }

    // The server-only obstacle-replan switch (2026-11-18): every Sim route asks the engine for one more full search
    // when a plan fails (RouteOption ReplanToFindObstacleWhenPathPlanFails, 0x100), and on the server game a failed
    // in-lot search can flood for seconds. route.server-obstacle-replan at 1 (the default) changes nothing; at 0 the
    // server game's Sim routes plan without that option (RouteRecorder, around the native call; the option is put back
    // after it). Never on a client, never on a copy walk, never on a route that is not a Sim's.
    internal static class ObstacleReplan
    {
        internal const string Tunable = "route.server-obstacle-replan";
        internal const double Default = 1.0;
        internal const long OptionBit = 0x100L;

        // Whether the switch asks this search to be looked at (no engine call needed to answer).
        internal static bool Armed(bool serverRole, bool copyWalk, double value)
        {
            return serverRole && !copyWalk && value < 0.5;
        }

        // Whether the option is cleared for this search.
        internal static bool Clears(bool serverRole, bool copyWalk, double value, bool simRoute, bool optionSet)
        {
            return Armed(serverRole, copyWalk, value) && simRoute && optionSet;
        }

        // The tunables `SACS_RECORDER sidecar-status tune` may set: the one SACS_RECORDER form the Rust front door
        // forwards once it owns recorder control, so it is limited to the route census's own numbers, and piece 6's
        // route.stream-legs (the server's half of the authority arm, internal documentation).
        internal static bool FrontDoorTunable(string name)
        {
            return name == Tunable || name == "plan.census-slow-ms" || name == "route.stream-legs";
        }
    }
}
