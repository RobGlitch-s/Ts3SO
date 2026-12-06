using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // Who asks the game's route planner for a search, and how long each search takes (sync rework research
    // 2026-11-16, measurement M1). The stall watch shows a game's simulation thread busy in the planner for seconds
    // and its stack ends before any managed frame, so it cannot say which request was being planned. RouteRecorder's
    // four plan overrides are the only managed entries into the native search; each native search is timed here and
    // put down to its caller: the mod's own copy walk (a route Walks.NewCopyRoute made: it alone sets
    // ExecutionFromNonSimTaskIsSafe) or the game's code. Counting only: no plan is changed.
    //
    // Read it with `SACS_RECORDER sidecar-status plans` (the form that reaches a server behind the Rust front door) and
    // in the recorder status (route:.../plans:...). The 2026-11-18 route census (RoutePlanCensus) adds per-Sim counts,
    // slow rows with places, options and blocker, and DIAG_STATE's bounded routePlans field.
    internal static class PlanCensus
    {
        internal const int CallerGame = 0;
        internal const int CallerCopyWalk = 1;
        private const int Callers = 2;
        private const int Entries = 4;   // RustRoutePlan.EntryPlan .. EntryReplanFromPoint

        private static readonly long[] sCount = new long[Callers * Entries];
        private static readonly long[] sTicks = new long[Callers];
        private static readonly long[] sMaxMs = new long[Callers];
        private static readonly long[] sOver100 = new long[Callers];
        private static readonly long[] sOver1000 = new long[Callers];
        private static readonly long[] sFailed = new long[Callers];

        // The slow searches (the newest RoutePlanCensus.RowsKept, with their places and route options), the per-Sim
        // counts and the obstacle-replan switch's count (2026-11-18 route census).
        internal static readonly RoutePlanCensus Census = new RoutePlanCensus();
        private static long sErrors;
        // Searches by the game's own code, by what the Sim was doing (its current interaction's type, "none", or
        // "object" for a route that is not a Sim's): which of the game's tasks still plan on a client (measurement M3).
        private static readonly Dictionary<string, long> sWhy = new Dictionary<string, long>();
        private const int WhyKept = 64;
        private const int WhyShown = 10;

        // A search this long or longer is kept as a row (the newest RoutePlanCensus.RowsKept of them).
        internal static long SlowMs { get { return (long)Tunables.Get("plan.census-slow-ms", 100f); } }

        // The obstacle-replan switch (ObstacleReplan): 1, the default, changes nothing; 0 clears the option on the server.
        internal static double ObstacleSwitch { get { return Tunables.Get(ObstacleReplan.Tunable, ObstacleReplan.Default); } }

        // DIAG_STATE's routePlans field (RoutePlanCensus.Status, at most 600 characters).
        internal static string Status()
        {
            return Census.Status(SlowMs, ObstacleSwitch);
        }

        internal static long Begin()
        {
            return DateTime.UtcNow.Ticks;
        }

        // The search that began at `began` is over. Returns its length in ms.
        internal static long End(long began, int entry, bool copyWalk, bool succeeded)
        {
            long ticks = DateTime.UtcNow.Ticks - began;
            if (ticks < 0L)
            {
                ticks = 0L;
            }

            long ms = ticks / TimeSpan.TicksPerMillisecond;
            int caller = copyWalk ? CallerCopyWalk : CallerGame;
            if (entry >= 0 && entry < Entries)
            {
                sCount[caller * Entries + entry]++;
            }

            sTicks[caller] += ticks;
            if (ms > sMaxMs[caller])
            {
                sMaxMs[caller] = ms;
            }

            if (ms >= 100L)
            {
                sOver100[caller]++;
            }

            if (ms >= 1000L)
            {
                sOver1000[caller]++;
            }

            if (!succeeded)
            {
                sFailed[caller]++;
            }

            return ms;
        }

        internal static void Why(string what)
        {
            Count(sWhy, what);
        }

        // Replans (Replan, ReplanFromPoint) by caller and the nearest game frames that asked (sims3-modernization adopt
        // page 1.5): after a portal (stairs, a ladder) the game replans from the Sim's own position only when something
        // forced it (RoutingComponent.DoRoute after ContinueAndPopPathAndReplan); a replan on a copy that the server's
        // Sim never made gives a last leg the server never walked. Key: game|copy:Entry@callers.
        private static readonly Dictionary<string, long> sReplans = new Dictionary<string, long>();

        internal static void Replan(bool copyWalk, int entry, string where)
        {
            Count(sReplans, (copyWalk ? "copy:" : "game:") + EntryName(entry) + "@" + where);
        }

        private static void Count(Dictionary<string, long> counts, string what)
        {
            if (what == null)
            {
                what = "?";
            }

            long n;
            if (counts.TryGetValue(what, out n))
            {
                counts[what] = n + 1L;
            }
            else if (counts.Count < WhyKept)
            {
                counts[what] = 1L;
            }
            else
            {
                counts.TryGetValue("other", out n);
                counts["other"] = n + 1L;
            }
        }

        // The WhyShown most counted, most first: why=Type:n/Type:n/...
        private static string WhyReport()
        {
            return Top(sWhy);
        }

        private static string Top(Dictionary<string, long> counts)
        {
            List<string> names = new List<string>(counts.Keys);
            StringBuilder text = new StringBuilder();
            for (int shown = 0; shown < WhyShown && names.Count > 0; shown++)
            {
                int best = 0;
                for (int i = 1; i < names.Count; i++)
                {
                    if (counts[names[i]] > counts[names[best]])
                    {
                        best = i;
                    }
                }

                text.Append(shown == 0 ? "" : "/").Append(names[best]).Append(':').Append(counts[names[best]].ToString(CultureInfo.InvariantCulture));
                names.RemoveAt(best);
            }

            return text.ToString();
        }

        private static readonly long[] sGated = new long[Entries];

        // A client's game search refused at the seam (RouteRecorder.ClientGameGate): no native work ran.
        internal static void Gated(int entry)
        {
            if (entry >= 0 && entry < Entries)
            {
                sGated[entry]++;
            }
        }

        internal static void Error()
        {
            sErrors++;
        }

        private static long Searches(int caller)
        {
            long n = 0L;
            for (int entry = 0; entry < Entries; entry++)
            {
                n += sCount[caller * Entries + entry];
            }

            return n;
        }

        // The copy walk's plan entries split for piece 6's authority= field (internal documentation, piece 6 part 3):
        // searches are the copy's own Plan and PlanFromPoint entries (a route search the client chose; the arm predicts 0),
        // replans its Replan and ReplanFromPoint entries (DoRoute's own mid-walk replans, which the arm allows and counts).
        // Both only grow: a presentation reset does not clear the census.
        internal static long CopySearches()
        {
            return sCount[CallerCopyWalk * Entries + RustRoutePlan.EntryPlan] + sCount[CallerCopyWalk * Entries + RustRoutePlan.EntryPlanFromPoint];
        }

        internal static long CopyReplans()
        {
            return sCount[CallerCopyWalk * Entries + RustRoutePlan.EntryReplan] + sCount[CallerCopyWalk * Entries + RustRoutePlan.EntryReplanFromPoint];
        }

        private static string CallerName(int caller)
        {
            return caller == CallerCopyWalk ? "copy" : "game";
        }

        private static string EntryName(int entry)
        {
            return RoutePlanRow.EntryName(entry);
        }

        // One caller: searches/total ms/longest ms/100 ms or more/1 s or more/not succeeded.
        private static string CallerReport(int caller)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return Searches(caller).ToString(c) + "/" + (sTicks[caller] / TimeSpan.TicksPerMillisecond).ToString(c) + "/" + sMaxMs[caller].ToString(c)
                + "/" + sOver100[caller].ToString(c) + "/" + sOver1000[caller].ToString(c) + "/" + sFailed[caller].ToString(c);
        }

        // For the recorder status: game:<n/ms/max/over100/over1000/failed>,copy:<the same>.
        internal static string Report()
        {
            return "game:" + CallerReport(CallerGame) + ",copy:" + CallerReport(CallerCopyWalk)
                + (sErrors > 0L ? ",errors:" + sErrors.ToString(CultureInfo.InvariantCulture) : "");
        }

        // For `sidecar-status plans`: a header, the counts by entry, and the newest slow searches, oldest first.
        internal static string Rows()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder text = new StringBuilder();
            text.Append("plans=").Append(Report()).Append(";slowMs=").Append(SlowMs.ToString(c)).Append(";slowSeen=").Append(Census.Seen.ToString(c))
                .Append(";obsReplan=").Append(ObstacleSwitch.ToString("0.###", c)).Append(";obsCleared=").Append(Census.Cleared.ToString(c));
            for (int caller = 0; caller < Callers; caller++)
            {
                text.Append(';').Append(CallerName(caller)).Append("Entries=");
                for (int entry = 0; entry < Entries; entry++)
                {
                    text.Append(entry == 0 ? "" : "/").Append(sCount[caller * Entries + entry].ToString(c));
                }
            }

            text.Append(";why=").Append(WhyReport());
            text.Append(";replans=").Append(Top(sReplans));
            text.Append(";gated=");
            for (int entry = 0; entry < Entries; entry++)
            {
                text.Append(entry == 0 ? "" : "/").Append(sGated[entry].ToString(c));
            }

            text.Append(";sims=").Append(Census.SimRows());
            foreach (RoutePlanRow row in Census.Rows())
            {
                text.Append(";row=").Append(row.Format());
            }

            return text.ToString();
        }
    }
}
