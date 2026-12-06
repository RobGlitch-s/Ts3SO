using System.Globalization;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// The route census (2026-11-18): the server game's slow route searches as rows (a ring of the newest 32), per-Sim
/// search counts, DIAG_STATE's bounded routePlans field, and the server-only obstacle-replan switch
/// (route.server-obstacle-replan: 1 changes nothing, 0 clears ReplanToFindObstacleWhenPathPlanFails on the server's Sim
/// routes).
/// </summary>
internal static partial class Program
{
    private static RoutePlanRow CensusRow(long ms, ulong sim, string name, string result)
    {
        RoutePlanRow row = new RoutePlanRow();
        row.AtTicks = new DateTime(2026, 11, 18, 5, 4, 8, 120, DateTimeKind.Utc).Ticks;
        row.Ms = ms;
        row.Entry = 0;
        row.Sim = sim;
        row.Name = name;
        row.Result = result;
        return row;
    }

    [Test("RoutePlanCensus.TheRingKeepsTheNewest32OldestFirst")]
    private static void RoutePlanCensusTheRingKeepsTheNewest32OldestFirst()
    {
        RoutePlanCensus census = new RoutePlanCensus();
        Assert(census.Rows().Count == 0 && census.Seen == 0, "Empty at start.");
        for (int i = 0; i < 40; i++)
        {
            census.Slow(CensusRow(100 + i, 7uL, "Sam", "Failed"));
        }

        List<RoutePlanRow> rows = census.Rows();
        Assert(rows.Count == RoutePlanCensus.RowsKept && RoutePlanCensus.RowsKept == 32, "Bounded at 32: " + rows.Count);
        Assert(census.Seen == 40, "Every slow search is seen.");
        Assert(rows[0].Ms == 108 && rows[31].Ms == 139, "The newest 32, oldest first: " + rows[0].Ms + ".." + rows[31].Ms);
    }

    [Test("RoutePlanCensus.ARowKeepsTheOldSixFieldsThenItsPlaces")]
    private static void RoutePlanCensusARowKeepsTheOldSixFieldsThenItsPlaces()
    {
        RoutePlanRow row = CensusRow(2297, 9001uL, "Ladybug_Smith~PartyGo", "FailedBecauseNoPath");
        row.From = RoutePlanCensus.Place(10.5f, 0f, -3.25f, 1234uL, 2, 0);
        row.To = RoutePlanCensus.Place(20f, 0.2f, 4f, 1234uL, 0, 1);
        row.Options = 0x150L;
        row.Blocker = "Object:77";
        row.Car = "1:VehiclePosture";
        row.ObstacleCleared = true;
        string text = row.Format();
        Assert(text == "05:04:08.120,2297,game,Plan,Ladybug_Smith~PartyGo,FailedBecauseNoPath,id=9001,from=10.50/0.00/-3.25@1234.2.0,"
            + "to=20.00/0.20/4.00@1234.0.1,opt=0x150,blk=Object:77,car=1:VehiclePosture,obs=cleared", text);
        string[] cells = text.Split(',');
        Assert(cells.Length == 13 && cells[1] == "2297" && cells[5] == "FailedBecauseNoPath", "session_health reads cells 0-5.");
        RoutePlanRow bare = CensusRow(150, 0uL, "a,b;c=d|e", null!);
        Assert(bare.Format().EndsWith(",a_b_c_d_e,?,id=0,from=-,to=-,opt=0x0,blk=-,car=-,obs=keep"), "Separators are cleaned: " + bare.Format());
    }

    [Test("RoutePlanCensus.PerSimCountsOfSearchesFailedAndSlow")]
    private static void RoutePlanCensusPerSimCountsOfSearchesFailedAndSlow()
    {
        RoutePlanCensus census = new RoutePlanCensus();
        census.Plan(7uL, "Sam", false, false);
        census.Plan(7uL, "Sam", true, true);
        census.Plan(7uL, "Sam", true, false);
        census.Plan(8uL, "Pablo", false, true);
        census.Plan(0uL, null, false, false);
        long[] sam = census.CountsOf(7uL);
        Assert(sam[0] == 3 && sam[1] == 2 && sam[2] == 1, "Sam: 3 searches, 2 failed, 1 slow.");
        Assert(census.CountsOf(99uL)[0] == 0, "An unknown Sim has none.");
        Assert(census.Plans == 5, "Every search counts.");
        Assert(census.SimRows() == "Sam.3.2.1/Pablo.1.0.1/object.1.0.0", "Most slow first, then most searches: " + census.SimRows());
        for (ulong sim = 100uL; sim < 200uL; sim++)
        {
            census.Plan(sim, "S" + sim.ToString(CultureInfo.InvariantCulture), false, false);
        }

        Assert(census.SimCount == RoutePlanCensus.SimsKept + 1, "Bounded: 64 Sims and other: " + census.SimCount);
        Assert(census.CountsOf(RoutePlanCensus.OtherSims)[0] == 100 - (RoutePlanCensus.SimsKept - 3), "The rest count as other.");
    }

    [Test("RoutePlanCensus.TheStatusFieldIsBoundedAndNamesTheLastSlowSearch")]
    private static void RoutePlanCensusTheStatusFieldIsBoundedAndNamesTheLastSlowSearch()
    {
        RoutePlanCensus census = new RoutePlanCensus();
        Assert(census.Status(100, 1.0) == "slowMs:100,plans:0,failed:0,slow:0,maxMs:0,obsReplan:1,cleared:0,sims:", census.Status(100, 1.0));
        census.Plan(7uL, "Sam_Smith", true, true);
        census.Slow(CensusRow(4012, 7uL, "Sam_Smith~GoHere", "FailedBecauseNoPath"));
        census.NoteCleared();
        string status = census.Status(100, 0.0);
        Assert(status == "slowMs:100,plans:1,failed:1,slow:1,maxMs:4012,obsReplan:0,cleared:1,last:4012.Plan.FailedBecauseNoPath.Sam_Smith~GoHere,"
            + "sims:Sam_Smith.1.1.1", status);
        for (ulong sim = 100uL; sim < 164uL; sim++)
        {
            census.Plan(sim, "A_Very_Long_Sim_Name_" + sim.ToString(CultureInfo.InvariantCulture), false, false);
        }

        status = census.Status(100, 1.0);
        Assert(status.Length <= RoutePlanCensus.StatusMax, "At most 600 characters: " + status.Length);
        Assert(status.IndexOf(';') < 0 && status.IndexOf('=') < 0 && status.IndexOf('|') < 0, "No DIAG_STATE separator: " + status);
        string tail = status.Substring(status.LastIndexOf('/') + 1);
        Assert(tail.StartsWith("+") && int.Parse(tail.Substring(1), CultureInfo.InvariantCulture) > 0, "The Sims left out are counted: " + tail);
    }

    [Test("ObstacleReplan.TheDefaultChangesNothingAndOnlyTheServerSimRoutesClear")]
    private static void ObstacleReplanTheDefaultChangesNothingAndOnlyTheServerSimRoutesClear()
    {
        Assert(ObstacleReplan.Default == 1.0 && ObstacleReplan.Tunable == "route.server-obstacle-replan" && ObstacleReplan.OptionBit == 0x100L,
            "Default 1, the 0x100 option.");
        Assert((double)(float)ObstacleReplan.Default == ObstacleReplan.Default, "The default is float32-exact.");
        Assert(!ObstacleReplan.Armed(true, false, ObstacleReplan.Default), "At the default nothing is looked at.");
        Assert(!ObstacleReplan.Clears(true, false, 1.0, true, true), "At 1 a server Sim route keeps the option.");
        Assert(ObstacleReplan.Clears(true, false, 0.0, true, true), "At 0 a server Sim route plans without it.");
        Assert(!ObstacleReplan.Clears(false, false, 0.0, true, true), "Never on a client.");
        Assert(!ObstacleReplan.Clears(true, true, 0.0, true, true), "Never on a copy walk.");
        Assert(!ObstacleReplan.Clears(true, false, 0.0, false, true), "Never on a route that is not a Sim's.");
        Assert(!ObstacleReplan.Clears(true, false, 0.0, true, false), "Nothing to clear when the route did not ask for it.");
        Assert(!ObstacleReplan.Armed(true, false, 2.0), "Any other value above 0.5 changes nothing.");
    }

    [Test("ObstacleReplan.OnlyTheCensusTunablesPassTheFrontDoorForm")]
    private static void ObstacleReplanOnlyTheCensusTunablesPassTheFrontDoorForm()
    {
        Assert(ObstacleReplan.FrontDoorTunable("route.server-obstacle-replan") && ObstacleReplan.FrontDoorTunable("plan.census-slow-ms"),
            "The census's own tunables.");
        Assert(ObstacleReplan.FrontDoorTunable("route.stream-legs"), "Piece 6's server half of the authority arm.");
        Assert(!ObstacleReplan.FrontDoorTunable("sacs.keyed-picks") && !ObstacleReplan.FrontDoorTunable("") && !ObstacleReplan.FrontDoorTunable("route"),
            "Nothing else.");
    }

    // Suite 6 (20261206-011727), client 2 STUCK 14:44:13-14:44:32: the hang dump had the simulation thread inside the
    // native planner, and the re-arm's stall words, read after it, named nothing. They now carry the slowest search
    // since the ring was last armed.
    [Test("RoutePlanCensus.TheReArmNamesTheSlowestSearchSinceItWasArmed")]
    private static void RoutePlanCensusTheReArmNamesTheSlowestSearchSinceItWasArmed()
    {
        var census = new RoutePlanCensus();
        Assert(census.SlowestSince(0L) == "-", "no slow search: -");
        RoutePlanRow before = CensusRow(30000, 7uL, "Old Search", "Failed");
        census.Slow(before);
        long armed = before.AtTicks + 1L;
        Assert(census.SlowestSince(armed) == "-", "one from before the ring was armed does not count");

        RoutePlanRow small = CensusRow(400, 8uL, "Sam", "Succeeded");
        small.AtTicks = armed + 10L;
        census.Slow(small);
        RoutePlanRow big = CensusRow(19120, 9uL, "Jennifer Martinez~RouteAway", "FailedBecauseNoPathToDestination");
        big.AtTicks = armed + 20L;
        big.CopyWalk = true;
        big.Entry = 1;
        big.To = "968.0/42.9/1076.0@18031287978496800000.0.0";
        census.Slow(big);
        string word = census.SlowestSince(armed);
        Assert(word.StartsWith("19120.copy.PlanFromPoint.FailedBecauseNoPathToDestination.Jennifer_Martinez~RouteAway.", StringComparison.Ordinal),
            "the slowest since: ms, copy or game, entry, result, who asked: " + word);
        Assert(word.IndexOfAny(new[] { '/', ':', '=', ';', ',', ' ' }) < 0, "one stall word: " + word);

        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(main.Contains("+ \"/slowPlan:\" + PlanCensus.Census.SlowestSince(sRingArmedTicks)"), "RingStallWords carries it");
        int handler = main.IndexOf("string stall = RingStallWords(); // before the new ring task", StringComparison.Ordinal);
        Assert(handler > 0 && main.IndexOf("sRingArmedTicks = DateTime.UtcNow.Ticks;", handler, StringComparison.Ordinal) - handler < 200,
            "and the re-arm restarts its window after reading it");
    }
}
