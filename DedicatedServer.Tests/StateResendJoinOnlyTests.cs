using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

// Suite 14 (run 20261206-123506): the server's full state resend went every 10 s of wall time on top of a join's own
// resend, a rewrite of every key on every client (a 200-600 ms frame on all three at once). The resend is now a join's
// (and the first poll's); the server's own scans keep their clock; a prop line that came before its object waits on the
// client (HeldPropLines) instead of for the next resend. docs/design/state-resend-join-only.md.
internal static partial class Program
{
    private static string[] PropLine(string seq, string kind, string obj, params string[] rest)
    {
        List<string> f = new List<string> { seq, kind, obj };
        f.AddRange(rest);
        return f.ToArray();
    }

    [Test("HeldPropLines.HoldsStateLinesNotEventsOrBonePlacements")]
    private static void HeldPropLinesHoldsStateLinesNotEventsOrBonePlacements()
    {
        Assert(HeldPropLines.Holds("H", PropLine("1", "H", "10", "1")), "an H line is held");
        Assert(!HeldPropLines.Holds("H", PropLine("1", "H", "10")), "a short H line is not");
        Assert(HeldPropLines.Holds("Pl", PropLine("1", "Pl", "10", "20", "slot", "0")), "a slot placement is held");
        Assert(!HeldPropLines.Holds("Pl", PropLine("1", "Pl", "10", "20", "slot", "1")), "a bone placement waits on its B line, not here");
        Assert(!HeldPropLines.Holds("T", PropLine("1", "T", "10", "1", "2", "3")), "T is an event");
        Assert(!HeldPropLines.Holds("B", PropLine("1", "B", "10", "1", "2", "3")), "B is an event");
    }

    [Test("HeldPropLines.KeepsTheNewestPerKeyAndSupersedes")]
    private static void HeldPropLinesKeepsTheNewestPerKeyAndSupersedes()
    {
        HeldPropLines held = new HeldPropLines();
        held.Hold("H", PropLine("1", "H", "10", "1"));
        held.Hold("Pl", PropLine("2", "Pl", "10", "20", "s", "0"));
        held.Hold("H", PropLine("3", "H", "11", "0"));
        held.Hold("H", PropLine("4", "H", "10", "0"));
        Assert(held.Count == 3, "one line per kind and object: " + held.Count);
        List<string[]> lines = held.Lines();
        Assert(lines[0][1] == "Pl" && lines[1][2] == "11" && lines[2][0] == "4", "oldest first, the newer H for 10 moved last and replaced the older");

        held.Supersede("H", "10");
        Assert(held.Count == 2, "an applied line supersedes what waited for its key");
        held.Supersede("H", "99");
        Assert(held.Count == 2, "superseding a key that waits for nothing is a no-op");
        held.Clear();
        Assert(held.Count == 0, "clear");
    }

    [Test("HeldPropLines.IsBoundedOldestOut")]
    private static void HeldPropLinesIsBoundedOldestOut()
    {
        HeldPropLines held = new HeldPropLines();
        for (int i = 0; i < HeldPropLines.Capacity + 5; i++)
        {
            held.Hold("H", PropLine(i.ToString(), "H", (1000 + i).ToString(), "1"));
        }

        Assert(held.Count == HeldPropLines.Capacity, "bounded: " + held.Count);
        Assert(held.Lines()[0][2] == "1005", "the oldest five went");
    }

    [Test("ServerHostMain.TheFullStateResendIsAJoinsAndTheScansKeepTheirClock")]
    private static void ServerHostMainTheFullStateResendIsAJoinsAndTheScansKeepTheirClock()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(main.Contains("bool resendHands = sStateResendWanted || sLastFullResendMs == 0;", StringComparison.Ordinal),
            "the full resend is a join's request or the first poll, no wall-clock repeat");
        Assert(!main.Contains("nowMs - sLastFullResendMs", StringComparison.Ordinal),
            "no 10 s full resend");
        Assert(main.Contains("bool scanDue = resendHands || unchecked(nowMs - sLastScanMs) >= ScanMs;", StringComparison.Ordinal),
            "the server's scans keep their own clock");
        Assert(main.Contains("PublishInventories(targets, resendHands, scanDue);", StringComparison.Ordinal)
            && main.Contains("PublishUses(targets, resendHands, scanDue);", StringComparison.Ordinal)
            && main.Contains("RetestRefusals(scanDue);", StringComparison.Ordinal),
            "FindInventories, FindUses and the refusal retest run on the scan clock");
        Assert(!main.Contains("InventoryResendPerPass", StringComparison.Ordinal) && !main.Contains("UseResendPerPass", StringComparison.Ordinal),
            "a join's resend sends every watched inventory and use, not a slice per 10 s pass");
    }

    [Test("ServerHostMain.TheClientHoldsAPropLineUntilItsObjectResolves")]
    private static void ServerHostMainTheClientHoldsAPropLineUntilItsObjectResolves()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int settle = main.IndexOf("            SettlePlacements();\r\n            ApplyHeldPropLines();", StringComparison.Ordinal);
        if (settle < 0)
        {
            settle = main.IndexOf("            SettlePlacements();\n            ApplyHeldPropLines();", StringComparison.Ordinal);
        }

        Assert(settle > 0, "the batch end applies held lines after the placements settle");
        Assert(main.Contains("NotePropLine(kind, f, done);", StringComparison.Ordinal), "the replay notes each H and Pl line's outcome");

        int at = main.IndexOf("private static bool PropResolvable(string serverObjectId)", StringComparison.Ordinal);
        Assert(at > 0, "PropResolvable found");
        int end = main.IndexOf("private static void ApplyHeldPropLines()", at, StringComparison.Ordinal);
        string body = main.Substring(at, end - at);
        Assert(body.Contains("sObjectAliases.ContainsKey(id)", StringComparison.Ordinal) && !body.Contains("FindSim(", StringComparison.Ordinal),
            "resolving a held line reads the alias and object tables, never the scan of every Sim");

        // Guard ReplayProp("H") against redundant World.ObjectSetHiddenFlags native calls, remember H/Pl into
        // BoundaryState for joiners instead of RingLine resend storms, and track non-idle posture clips cleanly.
        Assert(main.Contains("World.ObjectGetHiddenFlags(obj) != flags", StringComparison.Ordinal),
            "ReplayProp H skips redundant World.ObjectSetHiddenFlags calls");
        Assert(main.Contains("BoundaryState.Remember(\"H|\"", StringComparison.Ordinal)
            && main.Contains("BoundaryState.Remember(\"Pl|\"", StringComparison.Ordinal),
            "H and Pl changes are remembered in BoundaryState for targeted joiner snapshots");
        Assert(!main.Contains("last != flags || resendHands", StringComparison.Ordinal)
            && !main.Contains("resend || !sPropPlacements", StringComparison.Ordinal),
            "H and Pl do not rebroadcast unchanged state onto RingLine on snapshot");
        Assert(main.Contains("machine != SacsRecorder.IdleMachine", StringComparison.Ordinal)
            && main.Contains("machine != SacsRecorder.FacialIdleMachine", StringComparison.Ordinal)
            && main.Contains("StreamPostureClipUtc", StringComparison.Ordinal),
            "NoteStreamAnimated tracks non-idle interaction posture clips separately from idle");
    }
}
