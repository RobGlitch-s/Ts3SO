using System;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// WorldQueryCensus (piece 7, part 4): IWorld calls counted by managed caller, slow rows at the threshold, the newest
/// 16 kept, the report as one field.
/// </summary>
internal static partial class Program
{
    // Test 14.
    [Test("WorldQueryCensus.CountsByCallerSlowRowsAndTheReport")]
    private static void WorldQueryCensusCountsByCallerSlowRowsAndTheReport()
    {
        WorldQueryTally tally = new WorldQueryTally();
        long at = new DateTime(2026, 11, 19, 8, 55, 21, 250, DateTimeKind.Utc).Ticks;
        tally.Note("IsRoutable", "Sims3.Gameplay.Lot.FindCell", 3.0, at);
        tally.Note("IsRoutable", "Sims3.Gameplay.Lot.FindCell", 19.9, at);
        tally.Note("FindGoodLocation", "GoalEval", 20.0, at);
        Assert(tally.Calls == 3 && tally.CallsBy("Sims3.Gameplay.Lot.FindCell") == 2 && tally.CallsBy("GoalEval") == 1, "Counted by caller.");
        Assert(tally.Slow == 1 && tally.Rows.Count == 1 && tally.Rows[0].Query == "FindGoodLocation", "20 ms is slow; 19.9 is not.");

        for (int i = 0; i < 20; i++)
        {
            tally.Note("GetRoomId", "q" + i, 25.0 + i, at + i * TimeSpan.TicksPerMillisecond);
        }

        Assert(tally.Rows.Count == WorldQueryCensus.RowsKept && tally.Rows[0].Caller == "q4" && tally.Rows[15].Caller == "q19",
            "The 16 newest rows, oldest first.");

        // Callers past the cap count under other.
        WorldQueryTally many = new WorldQueryTally();
        for (int i = 0; i < WorldQueryCensus.CallersKept + 5; i++)
        {
            many.Note("IsRoutable", "c" + i, 1.0, at);
        }

        Assert(many.CallsBy(WorldQueryCensus.OtherCaller) == 5 && many.CallsBy("c0") == 1, "Five late callers under other.");

        // The report is one field.
        WorldQueryTally small = new WorldQueryTally();
        small.Note("Is:Routable", "Lot, FindCell=a|b;c/d+e", 203.0, at);
        small.Note("IsRoutable", "game", 1.0, at);
        string report = small.Report();
        Assert(report.IndexOf(';') < 0 && report.IndexOf('|') < 0 && report.IndexOf(',') < 0 && report.IndexOf('=') < 0 && report.IndexOf(' ') < 0,
            "No separator in the report: " + report);
        Assert(report == "n:2/slow:1/maxMs:203.0/slowMs:20/callers:Lot..FindCell.a.b.c.d.e:1:1:203.0+game:1:0:1.0"
            + "/rows:085521250:203.0:Is.Routable:Lot..FindCell.a.b.c.d.e", report);

        // The static facade the generated WorldRecorder calls.
        WorldQueryCensus.Reset();
        WorldQueryCensus.Note("IsRoutable", "x", 30.0, at);
        Assert(WorldQueryCensus.Report().StartsWith("n:1/slow:1/"), WorldQueryCensus.Report());
        WorldQueryCensus.Reset();
    }
}
