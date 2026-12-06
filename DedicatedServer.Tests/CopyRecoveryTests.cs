using System.Globalization;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyRecovery (internal documentation, piece 2: bounded native-task recovery): one lifecycle per copy with a fake
/// clock, the stop asked once per walk, the repair limit, the collapse of held lines, the collapse replayed through
/// ReplayStateCache, and when a RouteAttachmentOrder fault may clear. Spec tests 1, 2, 3, 4, 5 and 7.
/// </summary>
internal static partial class Program
{
    private const ulong CopySim = 9001uL;

    // ---- 1. Every transition, with the limits ----------------------------------------------------------------------

    [Test("CopyRecovery.RunningReturnsToIdleOnAnOrdinaryReturn")]
    private static void CopyRecoveryRunningReturnsToIdleOnAnOrdinaryReturn()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 1000);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Running, "A walk start is Running.");
        Assert(recovery.Update(CopySim, 1000 + CopyRecoveryLimits.DefaultHoldLimitMs - 1) == CopyRecoveryAction.None, "No stop before HoldLimitMs.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 2000) == CopyRecoveryReturn.Idle, "An ordinary return is Idle.");
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Idle, "Back to Idle.");
        Assert(recovery.Update(CopySim, 99999) == CopyRecoveryAction.None, "An Idle copy asks nothing.");
        Assert(recovery.ConfirmedTotal == 0 && recovery.Rebaselines == 0, "An ordinary end is no confirmation and no rebaseline.");
    }

    [Test("CopyRecovery.HoldLimitRequestsTheStop")]
    private static void CopyRecoveryHoldLimitRequestsTheStop()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 1000);
        Assert(recovery.Update(CopySim, 1000 + 19999) == CopyRecoveryAction.None, "Not at HoldLimitMs - 1.");
        Assert(recovery.Update(CopySim, 1000 + 20000) == CopyRecoveryAction.RequestStop, "The stop at HoldLimitMs.");
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.StopRequested, "Stop requested.");
    }

    [Test("CopyRecovery.ServerEndGraceRequestsTheStop")]
    private static void CopyRecoveryServerEndGraceRequestsTheStop()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 1000);
        recovery.ServerWalkEnded(CopySim, 5000);
        Assert(recovery.Update(CopySim, 5000 + 2999) == CopyRecoveryAction.None, "Not at ServerEndGraceMs - 1.");
        Assert(recovery.Update(CopySim, 5000 + 3000) == CopyRecoveryAction.RequestStop, "The stop at ServerEndGraceMs.");
        recovery.ServerWalkEnded(CopySim, 9000);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.StopRequested, "A second server end changes nothing.");
    }

    [Test("CopyRecovery.AReturnJustInsideConfirmLimitConfirms")]
    private static void CopyRecoveryAReturnJustInsideConfirmLimitConfirms()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        Assert(recovery.Update(CopySim, 20000) == CopyRecoveryAction.RequestStop, "Stop at 20 s.");
        Assert(recovery.Update(CopySim, 20000 + 9999) == CopyRecoveryAction.None, "Still waiting at ConfirmLimitMs - 1.");
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.StopRequested, "Still Stop requested.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 20000 + 9999) == CopyRecoveryReturn.Confirmed, "The return confirms.");
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Confirmed, "Confirmed.");
        Assert(recovery.Update(CopySim, 30000) == CopyRecoveryAction.Rebaseline, "Update asks for the rebaseline.");
        Assert(recovery.Update(CopySim, 30001) == CopyRecoveryAction.Rebaseline, "And asks again until it is applied.");
        recovery.RebaselineApplied(CopySim, 30002);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Idle, "The rebaseline returns it to Idle.");
        Assert(recovery.Rebaselines == 1 && recovery.ConfirmedTotal == 1, "One confirmation, one rebaseline.");
        Assert(recovery.Update(CopySim, 30003) == CopyRecoveryAction.None, "Nothing more is asked.");
    }

    [Test("CopyRecovery.StopRequestedTurnsStuckThenFaultedAndAFaultedReturnConfirms")]
    private static void CopyRecoveryStopRequestedTurnsStuckThenFaultedAndAFaultedReturnConfirms()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.Update(CopySim, 20000);
        recovery.Update(CopySim, 30000);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Stuck, "Stuck at ConfirmLimitMs.");
        recovery.Update(CopySim, 30000 + 59999);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Stuck, "Still Stuck at StuckLimitMs - 1.");
        recovery.Update(CopySim, 30000 + 60000);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Faulted, "Faulted at StuckLimitMs.");
        Assert(recovery.Update(CopySim, 500000) == CopyRecoveryAction.None, "Faulted is terminal: nothing is forced.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 600000) == CopyRecoveryReturn.Confirmed, "A Faulted record that returns confirms.");
        Assert(recovery.Update(CopySim, 600001) == CopyRecoveryAction.Rebaseline, "Then the rebaseline.");
    }

    [Test("CopyRecovery.AStuckReturnConfirms")]
    private static void CopyRecoveryAStuckReturnConfirms()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.Update(CopySim, 20000);
        recovery.Update(CopySim, 30000);
        Assert(recovery.RunnerReturned(CopySim, 11uL, 40000) == CopyRecoveryReturn.Confirmed, "A Stuck return confirms.");
    }

    [Test("CopyRecovery.ARecordConfirmsOnlyWhenItsLastRunReturns")]
    private static void CopyRecoveryARecordConfirmsOnlyWhenItsLastRunReturns()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.WalkStarted(CopySim, 12uL, 5000); // a second run joins: no clock moves
        Assert(recovery.Update(CopySim, 20000) == CopyRecoveryAction.RequestStop, "The hold counts from the walk's start.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 21000) == CopyRecoveryReturn.StillRunning, "One run is still out.");
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.StopRequested, "Not confirmed yet.");
        Assert(recovery.RunnerReturned(CopySim, 99uL, 21000) == CopyRecoveryReturn.Unknown, "A task it never saw is unknown.");
        Assert(recovery.RunnerReturned(CopySim, 12uL, 22000) == CopyRecoveryReturn.Confirmed, "The last run confirms.");
    }

    [Test("CopyRecovery.LimitsAreTheCallers")]
    private static void CopyRecoveryLimitsAreTheCallers()
    {
        CopyRecovery recovery = new CopyRecovery();
        CopyRecoveryLimits limits = new CopyRecoveryLimits();
        limits.HoldLimitMs = 500;
        limits.ConfirmLimitMs = 100;
        limits.StuckLimitMs = 200;
        recovery.Limits = limits;
        recovery.WalkStarted(CopySim, 11uL, 0);
        Assert(recovery.Update(CopySim, 500) == CopyRecoveryAction.RequestStop, "The caller's hold limit.");
        recovery.Update(CopySim, 600);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Stuck, "The caller's confirm limit.");
        recovery.Update(CopySim, 800);
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Faulted, "The caller's stuck limit.");
    }

    // ---- 2. The stop is requested once per walk --------------------------------------------------------------------

    [Test("CopyRecovery.TheStopIsRequestedOncePerWalk")]
    private static void CopyRecoveryTheStopIsRequestedOncePerWalk()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.ServerWalkEnded(CopySim, 100);
        int stops = 0;
        for (long now = 0; now < 200000; now += 50)
        {
            if (recovery.Update(CopySim, now) == CopyRecoveryAction.RequestStop)
            {
                stops++;
            }

            if (now == 50000)
            {
                recovery.WalkStarted(CopySim, 12uL, now); // a run joining the stopped walk is no new walk
            }
        }

        Assert(stops == 1, "One stop over 4000 updates, got " + stops + ".");
        recovery.RunnerReturned(CopySim, 11uL, 200000);
        recovery.RunnerReturned(CopySim, 12uL, 200000);
        recovery.RebaselineApplied(CopySim, 200001);
        recovery.WalkStarted(CopySim, 13uL, 300000);
        stops = 0;
        for (long now = 300000; now < 400000; now += 50)
        {
            if (recovery.Update(CopySim, now) == CopyRecoveryAction.RequestStop)
            {
                stops++;
            }
        }

        Assert(stops == 1, "The next walk gets its own one stop, got " + stops + ".");
    }

    // ---- 3. RepairLimit --------------------------------------------------------------------------------------------

    private static void CopyRecoveryStopAndRecover(CopyRecovery recovery, ulong task, long start)
    {
        recovery.WalkStarted(CopySim, task, start);
        Assert(recovery.Update(CopySim, start + 20000) == CopyRecoveryAction.RequestStop, "The stop.");
        Assert(recovery.RunnerReturned(CopySim, task, start + 20001) == CopyRecoveryReturn.Confirmed, "The confirmation.");
        Assert(recovery.Update(CopySim, start + 20002) == CopyRecoveryAction.Rebaseline, "The rebaseline is asked.");
        recovery.RebaselineApplied(CopySim, start + 20003);
    }

    [Test("CopyRecovery.TheFourthRebaselineInTheWindowFaults")]
    private static void CopyRecoveryTheFourthRebaselineInTheWindowFaults()
    {
        CopyRecovery recovery = new CopyRecovery();
        CopyRecoveryStopAndRecover(recovery, 1uL, 0);      // rebaseline at 20003
        CopyRecoveryStopAndRecover(recovery, 2uL, 21000);  // 41003
        CopyRecoveryStopAndRecover(recovery, 3uL, 42000);  // 62003
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Idle, "Three rebaselines in the window are allowed.");
        CopyRecoveryStopAndRecover(recovery, 4uL, 63000);  // 83003: the fourth inside 120 s of the first
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Faulted, "The fourth in the window faults.");
        Assert(recovery.Report(84000, null).Contains("9001@faulted:"), "The report names it: " + recovery.Report(84000, null));
    }

    [Test("CopyRecovery.ARebaselineOutsideTheWindowDoesNotFault")]
    private static void CopyRecoveryARebaselineOutsideTheWindowDoesNotFault()
    {
        CopyRecovery recovery = new CopyRecovery();
        CopyRecoveryStopAndRecover(recovery, 1uL, 0);      // 20003
        CopyRecoveryStopAndRecover(recovery, 2uL, 21000);  // 41003
        CopyRecoveryStopAndRecover(recovery, 3uL, 42000);  // 62003
        CopyRecoveryStopAndRecover(recovery, 4uL, 120000); // 140003: the first left the window at 140003
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Idle, "Only three are inside the window.");
        Assert(recovery.Rebaselines == 4, "Four rebaselines counted.");
    }

    // ---- 4. The collapse -------------------------------------------------------------------------------------------

    private static string CopyLine(int seq, string kind, string rest)
    {
        return seq.ToString(CultureInfo.InvariantCulture) + "|" + kind + "|" + rest;
    }

    // 951 held lines over 3 drivers, the shapes the replay parses: each driver's acquire, seeds and actor, then 104 rounds
    // of two parameters and a request, then a last parameter and an entered state.
    private static List<string> CopyBacklog951(Dictionary<uint, List<string>> expected)
    {
        List<string> lines = new List<string>();
        uint[] drivers = { 101u, 102u, 103u };
        int seq = 1000;
        for (int d = 0; d < drivers.Length; d++)
        {
            string id = drivers[d].ToString(CultureInfo.InvariantCulture);
            expected[drivers[d]] = new List<string>();
            string a = CopyLine(seq++, "A", id + "|5001|1797309683|0|1234567890|10000");
            string seeds = CopyLine(seq++, "AS", id + "|77|88");
            string actor = CopyLine(seq++, "S", id + "|0|5001");
            lines.Add(a);
            lines.Add(seeds);
            lines.Add(actor);
            expected[drivers[d]].Add(a);
            expected[drivers[d]].Add(seeds);
            expected[drivers[d]].Add(actor);
        }

        string[] lastK2 = new string[3];
        for (int round = 0; round < 104; round++)
        {
            for (int d = 0; d < drivers.Length; d++)
            {
                string id = drivers[d].ToString(CultureInfo.InvariantCulture);
                lines.Add(CopyLine(seq++, "P", id + "|4001|" + round));
                lastK2[d] = CopyLine(seq++, "P", id + "|4002|" + round);
                lines.Add(lastK2[d]);
                lines.Add(CopyLine(seq++, "R", id + "|0|" + (3000 + round) + "|0|5001"));
            }
        }

        for (int d = 0; d < drivers.Length; d++)
        {
            string id = drivers[d].ToString(CultureInfo.InvariantCulture);
            string k1 = CopyLine(seq++, "P", id + "|4001|final");
            string state = CopyLine(seq++, "E", id + "|0|3999");
            lines.Add(k1);
            lines.Add(state);
            expected[drivers[d]].Add(lastK2[d]);
            expected[drivers[d]].Add(k1);
            expected[drivers[d]].Add(state);
        }

        return lines;
    }

    [Test("CopyRecovery.A951LineBacklogComesDownToAcquireSetupAndLatestState")]
    private static void CopyRecoveryA951LineBacklogComesDownToAcquireSetupAndLatestState()
    {
        Dictionary<uint, List<string>> expected = new Dictionary<uint, List<string>>();
        List<string> backlog = CopyBacklog951(expected);
        Assert(backlog.Count == 951, "The backlog has 951 lines, got " + backlog.Count + ".");

        List<string> sink = new List<string>();
        int dropped;
        List<string> kept = CopyRecovery.Collapse(backlog, new SessionLineSink(sink.Add), out dropped);
        Assert(kept.Count == 18, "Six lines per driver are left, got " + kept.Count + ": " + string.Join(" ; ", kept));
        Assert(dropped == 933 && sink.Count == dropped && kept.Count + dropped == backlog.Count,
            "The dropped count matches the skip count: dropped " + dropped + ", sink " + sink.Count + ".");
        foreach (KeyValuePair<uint, List<string>> pair in expected)
        {
            List<string> mine = new List<string>();
            for (int i = 0; i < kept.Count; i++)
            {
                if (kept[i].Split('|')[2] == pair.Key.ToString(CultureInfo.InvariantCulture))
                {
                    mine.Add(kept[i]);
                }
            }

            Assert(string.Join(" ; ", mine) == string.Join(" ; ", pair.Value),
                "Driver " + pair.Key + " keeps its acquire, setup and latest state in order: " + string.Join(" ; ", mine));
        }

        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 1uL, 0);
        List<string> again = recovery.CollapseHeld(CopySim, backlog, null);
        Assert(again.Count == 18 && recovery.CollapsedTotal == 933, "The instance counts what it collapsed.");
        Assert(recovery.Counts().EndsWith("/collapsed:933"), "The count is in the report: " + recovery.Counts());
    }

    [Test("CopyRecovery.ADriverAcquiredAndReleasedInsideTheBacklogDisappears")]
    private static void CopyRecoveryADriverAcquiredAndReleasedInsideTheBacklogDisappears()
    {
        List<string> backlog = new List<string>();
        backlog.Add(CopyLine(10, "A", "201|5001|1|0|42|10000"));
        backlog.Add(CopyLine(11, "R", "300|0|7|0|5001")); // another driver, from before the backlog
        backlog.Add(CopyLine(12, "AS", "201|1|2"));
        backlog.Add(CopyLine(13, "S", "201|0|5001"));
        backlog.Add(CopyLine(14, "E", "201|0|5"));
        backlog.Add(CopyLine(15, "I", "201|0"));
        backlog.Add(CopyLine(16, "R", "201|0|6|0|5001"));
        backlog.Add(CopyLine(17, "X", "201"));
        backlog.Add(CopyLine(18, "A", "202|5001|1|0|43|10000"));
        backlog.Add(CopyLine(19, "E", "202|0|5"));
        backlog.Add(CopyLine(20, "A", "202|5001|1|0|44|10000")); // a re-acquire ends 202's first lifetime
        backlog.Add(CopyLine(21, "E", "202|0|9"));
        backlog.Add(CopyLine(0, "A", "203|5001|1|0|45|10000"));   // a resync (seq 0): never dropped whole
        backlog.Add(CopyLine(22, "X", "203"));

        int dropped;
        List<string> kept = CopyRecovery.Collapse(backlog, out dropped);
        string text = string.Join(" ; ", kept);
        for (int i = 0; i < kept.Count; i++)
        {
            Assert(kept[i].Split('|')[2] != "201", "Driver 201 is gone: " + text);
        }

        Assert(kept.Count == 5 && kept[0] == backlog[1] && kept[1] == backlog[10] && kept[2] == backlog[11]
            && kept[3] == backlog[12] && kept[4] == backlog[13], "The rest stays in order: " + text);
        Assert(dropped == 9, "Nine lines dropped, got " + dropped + ".");
    }

    [Test("CopyRecovery.SlotParentAndAttachLinesStayInOrderAndAreNeverMerged")]
    private static void CopyRecoverySlotParentAndAttachLinesStayInOrderAndAreNeverMerged()
    {
        List<string> backlog = new List<string>();
        backlog.Add(CopyLine(30, "T", "6001|5001|7|1|0"));
        backlog.Add(CopyLine(31, "E", "301|0|1"));
        backlog.Add(CopyLine(32, "U", "6001"));
        backlog.Add(CopyLine(33, "E", "301|0|2"));
        backlog.Add(CopyLine(34, "T", "6001|5001|7|1|0")); // the same attach again: kept, not merged
        backlog.Add(CopyLine(35, "Tx", "6002|5001|8|1|0|0|0|0|0|1|0|0"));
        backlog.Add(CopyLine(36, "B", "6003|5001|9|1|0|0|0|0|0|1|0|0"));
        backlog.Add(CopyLine(37, "H", "6001|4"));
        backlog.Add(CopyLine(38, "Z", "5001"));
        backlog.Add(CopyLine(39, "Po", "5001|2|0"));
        backlog.Add(CopyLine(40, "Z", "5001"));
        backlog.Add(CopyLine(41, "Qq", "unknown|kind"));
        backlog.Add(CopyLine(42, "Rt", "5001|1|2|3"));
        backlog.Add("not a line");
        backlog.Add(CopyLine(43, "E", "notadriver|0|1"));

        int dropped;
        List<string> kept = CopyRecovery.Collapse(backlog, out dropped);
        Assert(dropped == 1 && !kept.Contains(backlog[1]), "Only the superseded state line goes: dropped " + dropped + ".");
        List<string> want = new List<string>(backlog);
        want.RemoveAt(1);
        Assert(string.Join(" ; ", kept) == string.Join(" ; ", want), "Everything else, in order: " + string.Join(" ; ", kept));
        Assert(CopyRecovery.RoleOf("T") == "obligation" && CopyRecovery.RoleOf("Qq") == "ordered" && CopyRecovery.RoleOf("R") == "state",
            "The role table answers.");
    }

    [Test("CopyRecovery.StateIsLatestPerActorAndBridgedRequestsAndSettingsBeforeAKeptRequestStay")]
    private static void CopyRecoveryStateIsLatestPerActorAndBridgedRequestsAndSettingsBeforeAKeptRequestStay()
    {
        List<string> backlog = new List<string>();
        backlog.Add(CopyLine(50, "P", "401|1|10"));                     // in force at actor 1's latest
        backlog.Add(CopyLine(51, "R", "401|0|1|0|5001"));              // superseded by actor 0's later ones
        backlog.Add(CopyLine(52, "R", "401|1|2|0|5002"));              // actor 1's latest
        backlog.Add(CopyLine(53, "P", "401|1|11"));                     // in force at actor 0's latest
        backlog.Add(CopyLine(54, "R", "401|0|3|0|5001|0|0|402|0"));    // bridged: a hand-off, always kept
        backlog.Add(CopyLine(55, "P", "401|1|12"));
        backlog.Add(CopyLine(56, "R", "401|0|4|0|5001"));              // actor 0's latest
        backlog.Add(CopyLine(57, "P", "401|1|13"));                     // the final value

        int dropped;
        List<string> kept = CopyRecovery.Collapse(backlog, out dropped);
        List<string> want = new List<string>(backlog);
        want.RemoveAt(1);
        Assert(string.Join(" ; ", kept) == string.Join(" ; ", want), "Got " + string.Join(" ; ", kept));
        Assert(dropped == 1, "Only actor 0's first request goes, got " + dropped + ".");

        // The same without the earlier stretch boundaries: settings superseded inside one stretch go.
        List<string> plain = new List<string>();
        plain.Add(CopyLine(60, "P", "402|1|10"));
        plain.Add(CopyLine(61, "R", "402|0|1|0|5001"));
        plain.Add(CopyLine(62, "P", "402|1|11"));
        plain.Add(CopyLine(63, "Ps", "402|2|a"));
        plain.Add(CopyLine(64, "Ps", "402|2|b"));
        plain.Add(CopyLine(65, "E", "402|0|4"));
        kept = CopyRecovery.Collapse(plain, out dropped);
        Assert(dropped == 3 && kept.Count == 3 && kept[0] == plain[2] && kept[1] == plain[4] && kept[2] == plain[5],
            "The latest of each setting and the latest state: " + string.Join(" ; ", kept));
    }

    // Run 20261205-141505 (stairs-sit): the copy walked on while its Sim sat down, the sit machine's enter and its
    // sit-down request were collapsed away, and the request for the seated idle that was left failed: the actor was
    // in no state, and the copy stood beside the chair.
    [Test("CopyRecovery.AnActorsEntryIsKeptBeforeItsLatestRequest")]
    private static void CopyRecoveryAnActorsEntryIsKeptBeforeItsLatestRequest()
    {
        List<string> backlog = new List<string>();
        backlog.Add(CopyLine(70, "A", "403|sit|0|0"));
        backlog.Add(CopyLine(71, "E", "403|0|1"));                      // the actor enters the machine
        backlog.Add(CopyLine(72, "R", "403|0|2|0|5001"));              // sits down: superseded
        backlog.Add(CopyLine(73, "R", "403|0|3|0|5001"));              // the seated idle: the latest
        backlog.Add(CopyLine(74, "E", "403|1|1"));                      // another actor's entry is its latest: kept once

        int dropped;
        List<string> kept = CopyRecovery.Collapse(backlog, out dropped);
        List<string> want = new List<string>(backlog);
        want.RemoveAt(2);
        Assert(string.Join(" ; ", kept) == string.Join(" ; ", want), "The entry and the latest request stay: " + string.Join(" ; ", kept));
        Assert(dropped == 1, "Only the superseded request goes, got " + dropped + ".");

        // An earlier entry of the same actor is superseded by a later one.
        List<string> twice = new List<string>();
        twice.Add(CopyLine(80, "E", "404|0|1"));
        twice.Add(CopyLine(81, "R", "404|0|2|0|5001"));
        twice.Add(CopyLine(82, "E", "404|0|5"));
        twice.Add(CopyLine(83, "R", "404|0|6|0|5001"));
        kept = CopyRecovery.Collapse(twice, out dropped);
        Assert(dropped == 2 && kept.Count == 2 && kept[0] == twice[2] && kept[1] == twice[3],
            "The latest entry and the latest request: " + string.Join(" ; ", kept));
    }

    // ---- 5. The collapsed backlog gives the same final driver states ----------------------------------------------

    // The replay's driver bookkeeping (ServerHostMain's driver switch): A maps (a known driver is released first), X
    // releases, E and R set the state, and every line on a mapped driver is offered to the setup cache. Lines on an unmapped
    // driver are skipped, as the replay skips them.
    private static void CopyReplay(List<string> lines, Dictionary<uint, bool> mapped, ReplayStateCache states, ReplaySetupCache setup)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            string[] f = lines[i].Split('|');
            if (f.Length < 3 || CopyRecovery.RoleOf(f[1]) == "ordered" || CopyRecovery.RoleOf(f[1]) == "obligation"
                || CopyRecovery.RoleOf(f[1]) == "latest")
            {
                continue;
            }

            uint driver;
            if (!uint.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out driver))
            {
                continue;
            }

            if (f[1] == "A")
            {
                if (mapped.ContainsKey(driver))
                {
                    states.Forget(driver);
                    setup.Forget(driver);
                }

                mapped[driver] = true;
                continue;
            }

            if (!mapped.ContainsKey(driver))
            {
                continue;
            }

            if (f[1] == "X")
            {
                states.Forget(driver);
                setup.Forget(driver);
                mapped.Remove(driver);
            }
            else if (f[1] == "E" || f[1] == "R")
            {
                states.Set(driver, uint.Parse(f[3], CultureInfo.InvariantCulture), uint.Parse(f[4], CultureInfo.InvariantCulture));
            }

            setup.Keep(driver, f[1], f, lines[i]);
        }
    }

    private static string CopyFinal(List<string> lines, uint[] preMapped)
    {
        Dictionary<uint, bool> mapped = new Dictionary<uint, bool>();
        ReplayStateCache states = new ReplayStateCache();
        ReplaySetupCache setup = new ReplaySetupCache();
        for (int i = 0; i < preMapped.Length; i++)
        {
            mapped[preMapped[i]] = true;
            states.Set(preMapped[i], 0u, 100u + preMapped[i]);
            setup.Keep(preMapped[i], "P", new[] { "0", "P", preMapped[i].ToString(CultureInfo.InvariantCulture), "1", "7" }, "0|P|" + preMapped[i] + "|1|7");
        }

        CopyReplay(lines, mapped, states, setup);
        string text = string.Empty;
        for (uint driver = 1u; driver <= 8u; driver++)
        {
            uint actor;
            uint state;
            bool has = states.TryGet(driver, out actor, out state);
            text += driver + ":" + (mapped.ContainsKey(driver) ? "m" : "-") + ":" + (has ? actor + "/" + state : "none")
                + ":" + string.Join(",", setup.Lines(driver)) + "\n";
        }

        return text;
    }

    // A backlog shaped like the stream: a driver is acquired (seq > 0) only when it is not live, a resync acquire (seq 0)
    // only when it is; setup, requests, bridges, interrupts, releases and object lines between.
    private static List<string> CopyRandomBacklog(Random random, bool[] live, int length)
    {
        List<string> lines = new List<string>();
        int seq = 1;
        for (int n = 0; n < length; n++)
        {
            int pick = random.Next(100);
            if (pick < 8)
            {
                string[] others = { "Z|5001", "Po|5001|2|0", "T|6001|5001|7|1|0", "U|6001", "Qq|1|2", "Rt|5001|1|2" };
                lines.Add(seq++ + "|" + others[random.Next(others.Length)]);
                continue;
            }

            uint driver = (uint)(1 + random.Next(6));
            string d = driver.ToString(CultureInfo.InvariantCulture);
            if (!live[driver])
            {
                lines.Add(seq++ + "|A|" + d + "|5001|1|0|" + random.Next(1000) + "|10000");
                live[driver] = true;
                continue;
            }

            int what = random.Next(100);
            if (what < 20) lines.Add(seq++ + "|P|" + d + "|" + random.Next(3) + "|" + random.Next(50));
            else if (what < 26) lines.Add(seq++ + "|S|" + d + "|" + random.Next(2) + "|" + (5001 + random.Next(2)));
            else if (what < 30) lines.Add(seq++ + "|Ps|" + d + "|" + random.Next(2) + "|s" + random.Next(9));
            else if (what < 33) lines.Add(seq++ + "|Pn|" + d + "|n" + random.Next(2) + "|m|" + random.Next(9));
            else if (what < 35) lines.Add(seq++ + "|AS|" + d + "|" + random.Next(99) + "|" + random.Next(99));
            else if (what < 55) lines.Add(seq++ + "|R|" + d + "|" + random.Next(2) + "|" + random.Next(40) + "|0|5001");
            else if (what < 60) lines.Add(seq++ + "|R|" + d + "|" + random.Next(2) + "|" + random.Next(40) + "|0|5001|0|0|" + (1 + random.Next(6)) + "|0");
            else if (what < 75) lines.Add(seq++ + "|E|" + d + "|" + random.Next(2) + "|" + random.Next(40));
            else if (what < 78) lines.Add(seq++ + "|I|" + d + "|0");
            else if (what < 80) lines.Add(seq++ + "|Pa|" + d + "|0");
            else if (what < 82) lines.Add(seq++ + "|Co|" + d + "|0");
            else if (what < 84) lines.Add("0|A|" + d + "|5001|1|0|" + random.Next(1000) + "|10000");
            else if (what < 92)
            {
                lines.Add(seq++ + "|X|" + d);
                live[driver] = false;
            }
            else lines.Add(seq++ + "|P|" + d + "|" + random.Next(3) + "|" + random.Next(50));
        }

        return lines;
    }

    [Test("CopyRecovery.ACollapsedBacklogGivesTheSameFinalDriverStates")]
    private static void CopyRecoveryACollapsedBacklogGivesTheSameFinalDriverStates()
    {
        Dictionary<uint, List<string>> expected = new Dictionary<uint, List<string>>();
        List<string> big = CopyBacklog951(expected);
        int dropped;
        uint[] none = new uint[0];
        Assert(CopyFinal(big, none) == CopyFinal(CopyRecovery.Collapse(big, out dropped), none), "The 951-line backlog replays the same.");

        uint[] preMapped = { 1u, 2u, 3u };
        int totalDropped = 0;
        for (int s = 0; s < 400; s++)
        {
            Random random = new Random(s);
            bool[] live = new bool[8];
            live[1] = live[2] = live[3] = true;
            List<string> backlog = CopyRandomBacklog(random, live, 40 + random.Next(300));
            List<string> collapsed = CopyRecovery.Collapse(backlog, out dropped);
            totalDropped += dropped;
            string full = CopyFinal(backlog, preMapped);
            string small = CopyFinal(collapsed, preMapped);
            Assert(full == small, "Seed " + s + ": the collapse changed the final driver states.\nfull:\n" + full + "collapsed:\n" + small);

            int again;
            Assert(string.Join("\n", CopyRecovery.Collapse(collapsed, out again)) == string.Join("\n", collapsed) && again == 0,
                "Seed " + s + ": a second collapse changes nothing.");

            int cut = random.Next(backlog.Count);
            List<string> stepped = CopyRecovery.Collapse(backlog.GetRange(0, cut), out again);
            stepped.AddRange(backlog.GetRange(cut, backlog.Count - cut));
            stepped = CopyRecovery.Collapse(stepped, out again);
            Assert(string.Join("\n", stepped) == string.Join("\n", collapsed), "Seed " + s + ": collapsing in steps keeps the same lines.");
        }

        Assert(totalDropped > 1000, "The random backlogs did collapse (" + totalDropped + " lines).");
    }

    // ---- 7. A fault clears only after every run returned and the rebaseline was applied --------------------------

    [Test("CopyRecovery.AFaultClearsOnlyAfterEveryRunReturnedAndTheRebaselineApplied")]
    private static void CopyRecoveryAFaultClearsOnlyAfterEveryRunReturnedAndTheRebaselineApplied()
    {
        CopyRecovery recovery = new CopyRecovery();
        Assert(!recovery.FaultCleared(CopySim), "An owner it knows nothing of is never cleared.");
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.WalkStarted(CopySim, 12uL, 10);
        recovery.OwnerFaulted(CopySim, 100); // a slot obligation failed while the copy walked
        Assert(!recovery.FaultCleared(CopySim), "Runs are out.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 200) == CopyRecoveryReturn.StillRunning, "One run returns.");
        Assert(!recovery.FaultCleared(CopySim), "One run is still out.");
        Assert(recovery.RunnerReturned(CopySim, 12uL, 300) == CopyRecoveryReturn.Confirmed, "A faulted owner's last return is a confirmation.");
        Assert(!recovery.FaultCleared(CopySim), "Every run returned, but no rebaseline yet.");
        Assert(recovery.Update(CopySim, 301) == CopyRecoveryAction.Rebaseline, "The rebaseline is asked.");
        Assert(!recovery.FaultCleared(CopySim), "Asked is not applied.");
        recovery.RebaselineApplied(CopySim, 302);
        Assert(recovery.FaultCleared(CopySim), "Every run returned and the rebaseline applied: the fault may clear.");

        recovery.WalkStarted(CopySim, 13uL, 400);
        Assert(!recovery.FaultCleared(CopySim), "A new run is out again.");
        recovery.RunnerReturned(CopySim, 13uL, 500);
        Assert(!recovery.FaultCleared(CopySim), "An ordinary return applies no rebaseline, so proves nothing new.");
    }

    [Test("CopyRecovery.AFaultWithNoRunWaitsForRetiredRunsThenRebaselines")]
    private static void CopyRecoveryAFaultWithNoRunWaitsForRetiredRunsThenRebaselines()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        Assert(recovery.Retire(1) == 1 && recovery.RetiredRunsFrom(0) == 1 && recovery.Generation == 1, "A reset retires the live run.");
        recovery.OwnerFaulted(CopySim, 100); // RetireFence faulted the owner on the reset
        Assert(recovery.Update(CopySim, 200) == CopyRecoveryAction.None, "No rebaseline while a retired run of the owner is out.");
        Assert(!recovery.FaultCleared(CopySim), "Not cleared while it is out.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 300) == CopyRecoveryReturn.Retired, "The late return confirms the retired record and applies nothing.");
        Assert(recovery.RetiredRuns == 0 && recovery.RetiredConfirmed == 1, "The retired record is confirmed.");
        Assert(recovery.Update(CopySim, 301) == CopyRecoveryAction.Rebaseline, "Now the owner's rebaseline is asked.");
        recovery.RebaselineApplied(CopySim, 302);
        Assert(recovery.FaultCleared(CopySim), "And then the fault may clear.");
    }

    [Test("CopyRecovery.AResetRetiresAndALateReturnAppliesNothing")]
    private static void CopyRecoveryAResetRetiresAndALateReturnAppliesNothing()
    {
        PresentationSession session = new PresentationSession();
        CopyRecovery recovery = new CopyRecovery();
        session.Register(recovery);
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.WalkStarted(CopySim + 1, 21uL, 0);
        recovery.Update(CopySim, 20000);
        Assert(recovery.LiveRuns == 2, "Two live runs.");
        session.Begin("reset");
        Assert(recovery.LiveRuns == 0 && recovery.RetiredRuns == 2 && recovery.Generation == session.Generation, "Both are retired, not cleared.");
        Assert(recovery.StateOf(CopySim) == CopyRecoveryState.Idle, "The new session starts the copy Idle.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 30000) == CopyRecoveryReturn.Retired, "The late return applies nothing.");
        Assert(recovery.Update(CopySim, 30001) == CopyRecoveryAction.None, "No rebaseline for a retired walk.");
        recovery.WalkStarted(CopySim + 1, 22uL, 31000);
        Assert(recovery.RunnerReturned(CopySim + 1, 21uL, 32000) == CopyRecoveryReturn.Retired, "A retired run is told from a new one.");
        Assert(recovery.RunnerReturned(CopySim + 1, 22uL, 32000) == CopyRecoveryReturn.Idle, "The new run ends on its own.");
    }

    // Piece 5, test 17: the rebuild retires one copy's record and leaves every other Sim's alone.
    [Test("CopyRecovery.RetireOneRetiresOneCopyAndItsReturnAppliesNothing")]
    private static void CopyRecoveryRetireOneRetiresOneCopyAndItsReturnAppliesNothing()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.WalkStarted(CopySim, 12uL, 0);
        recovery.WalkStarted(CopySim + 1, 21uL, 0);
        recovery.Update(CopySim, 20000);
        recovery.Update(CopySim + 1, 20000);
        CopyRecoveryState other = recovery.StateOf(CopySim + 1);
        Assert(recovery.RetireOne(CopySim) == 2, "Both runs out are retired.");
        Assert(recovery.LiveRuns == 1 && recovery.RetiredRuns == 2 && recovery.RetiredRunsFor(CopySim) == 2, "Only the one copy's runs move.");
        Assert(recovery.StateOf(CopySim + 1) == other, "The other Sim's record is untouched.");
        Assert(recovery.RunnerReturned(CopySim, 11uL, 30000) == CopyRecoveryReturn.Retired, "A retired run's return applies nothing.");
        Assert(recovery.RetiredRunsFor(CopySim) == 1, "One run is still out.");
        Assert(recovery.RunnerReturned(CopySim, 12uL, 30001) == CopyRecoveryReturn.Retired, "The last retired return applies nothing.");
        Assert(recovery.RetiredRunsFor(CopySim) == 0 && recovery.Update(CopySim, 30002) == CopyRecoveryAction.None, "No rebaseline for the retired copy.");
        Assert(recovery.RunnerReturned(CopySim + 1, 21uL, 30003) != CopyRecoveryReturn.Retired, "The other Sim's run returns as its own.");

        CopyRecovery idle = new CopyRecovery();
        idle.WalkStarted(CopySim, 31uL, 0);
        Assert(idle.RunnerReturned(CopySim, 31uL, 100) == CopyRecoveryReturn.Idle, "An ordinary end leaves an Idle record.");
        Assert(idle.RetireOne(CopySim) == 0 && idle.RetiredRuns == 0 && idle.RetiredOne == 1, "Without runs the record ends.");
        Assert(idle.RetireOne(CopySim) == 0 && idle.RetiredOne == 1, "A second retire finds nothing.");
    }

    [Test("CopyRecovery.TheReportNamesEveryCopyAskedToStop")]
    private static void CopyRecoveryTheReportNamesEveryCopyAskedToStop()
    {
        CopyRecovery recovery = new CopyRecovery();
        recovery.WalkStarted(CopySim, 11uL, 0);
        recovery.WalkStarted(CopySim + 1, 21uL, 0);
        recovery.Update(CopySim, 20000);
        recovery.NoteHeld(CopySim, 42);
        string report = recovery.Report(25000, null);
        Assert(report == "recovery=running:1/stopRequested:1/stuck:0/faulted:0/confirmed:0/rebaselines:0/collapsed:0;faulted=9001@stopRequested:5000:11:42",
            "Got " + report);
        string withStair = recovery.Report(25000, delegate (ulong sim) { return "1"; });
        Assert(withStair.EndsWith("faulted=9001@stopRequested:5000:11:1:42"), "The stair-waiter flag goes before held: " + withStair);
        Assert(new CopyRecovery().Report(0, null) == "recovery=running:0/stopRequested:0/stuck:0/faulted:0/confirmed:0/rebaselines:0/collapsed:0;faulted=-",
            "An empty report.");
    }
}
