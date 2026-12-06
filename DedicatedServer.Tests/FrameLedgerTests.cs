using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// FrameLedger (piece 7, part 0): each simulator update's frame split into the mod's own work by class and the rest,
/// a histogram of frames, the worst frames and a running cost per line kind (FrameLedger.cs in the mod).
/// </summary>
internal static partial class Program
{
    [Test("FrameLedger.ALongFrameSaysWhetherItHeldACollection")]
    private static void FrameLedgerALongFrameSaysWhetherItHeldACollection()
    {
        FrameLedger ledger = new FrameLedger();
        ledger.Begin(1000.0, 0, 7L);
        ledger.Spend(FrameLedger.Stage("walks:mirror"), 180.0);
        string note = ledger.Begin(1250.0, 9, 8L);
        Assert(note != null && note.EndsWith(", ticks 9, gc 1", System.StringComparison.Ordinal), "one collection in the frame: " + note);
        ledger.Spend(FrameLedger.DrainLines, 200.0);
        note = ledger.Begin(1500.0, 9, 8L);
        Assert(note != null && note.EndsWith(", ticks 9, gc 0", System.StringComparison.Ordinal), "none: " + note);
        ledger.Spend(FrameLedger.DrainLines, 200.0);
        note = ledger.Begin(1750.0, 9, -1L);
        Assert(note != null && note.EndsWith(", ticks 9", System.StringComparison.Ordinal), "unread: no gc field: " + note);
        ledger.Spend(FrameLedger.DrainLines, 200.0);
        note = ledger.Begin(2000.0, 9);
        Assert(note != null && note.EndsWith(", ticks 9", System.StringComparison.Ordinal), "the old Begin reads none: " + note);
        System.Text.RegularExpressions.Regex parser = new System.Text.RegularExpressions.Regex(
            @"frame (\d+(?:\.\d+)?) ms: own (\d+(?:\.\d+)?) \(([^)]*)\), rest (\d+(?:\.\d+)?), ticks (\d+)");
        Assert(parser.IsMatch("frame 250 ms: own 180 (drain.batch-end.walks.mirror 180), rest 70, ticks 9, gc 1"),
            "scripts/gap_attrib.py's FRAME_NOTE still reads the note");
    }

    private static bool FrameReportIsOneField(string report)
    {
        return report.IndexOf(';') < 0 && report.IndexOf('|') < 0 && report.IndexOf(',') < 0 && report.IndexOf('=') < 0
            && report.IndexOf(' ') < 0;
    }

    // Test 1.
    [Test("FrameLedger.ClassesNestAndSumAndTheRestNeverGoesBelowZero")]
    private static void FrameLedgerClassesNestAndSumAndTheRestNeverGoesBelowZero()
    {
        FrameLedger ledger = new FrameLedger();
        Assert(ledger.Begin(1000.0, 0) == null, "The first Begin closes no frame.");
        ledger.Spend(FrameLedger.DrainLines, 5.0);
        ledger.Spend(FrameLedger.Stage("walks:expire"), 1.5);
        ledger.Spend(FrameLedger.Stage("walks:expire"), 0.5);
        ledger.Spend(FrameLedger.Playout, 2.0);
        ledger.End(1009.0);
        Assert(ledger.LastUpdateMs == 9.0, "End closes the update's own span.");
        ledger.Begin(1040.0, 1);
        Assert(ledger.Frames == 1, "One frame closed.");
        FrameLedger.Frame frame = ledger.Worst[0];
        Assert(frame.Ms == 40.0 && frame.OwnMs == 9.0 && frame.RestMs == 31.0 && frame.Ticks == 1,
            "Frame 40 ms, own 9 (5 + 2 + 2), rest 31, one tick.");
        Assert(frame.Classes["drain.batch-end.walks.expire"] == 2.0, "A stage is its own class, its spans summed.");
        Assert(frame.TopClass == FrameLedger.DrainLines, "The top class is the largest.");

        // Own work past the frame (a span measured across the Begin): the rest stays at 0.
        ledger.Spend(FrameLedger.ReconcileRepair, 60.0);
        ledger.Begin(1090.0, 2);
        Assert(ledger.Worst[0].Ms == 50.0 && ledger.Worst[0].OwnMs == 60.0 && ledger.Worst[0].RestMs == 0.0 && ledger.Worst[0].Ticks == 2,
            "The rest never goes below 0; the ticks are the frame's own.");
        Assert(ledger.OwnMs(FrameLedger.DrainLines) == 5.0 && ledger.OwnMs(FrameLedger.ReconcileRepair) == 60.0,
            "Per-class totals over the frames.");
        ledger.Spend(FrameLedger.DrainLines, 7.0);
        ledger.Begin(1120.0, 1);
        Assert(ledger.OwnMs(FrameLedger.DrainLines) == 12.0 && ledger.OwnMaxMs(FrameLedger.DrainLines) == 7.0,
            "The total sums and the max is the most in one frame.");
        ledger.Spend(FrameLedger.Watch, -3.0);
        ledger.Spend(FrameLedger.Watch, double.NaN);
        ledger.Begin(1150.0, 1);
        Assert(ledger.OwnMs(FrameLedger.Watch) == 0.0, "A negative or NaN span counts nothing.");
    }

    // Test 2.
    [Test("FrameLedger.HistogramEdgesWorstFramesAndKindCosts")]
    private static void FrameLedgerHistogramEdgesWorstFramesAndKindCosts()
    {
        FrameLedger ledger = new FrameLedger();
        double[] frames = { 49.0, 50.0, 99.0, 100.0, 249.0, 250.0, 499.0, 500.0 };
        double now = 0.0;
        ledger.Begin(now, 0);
        for (int i = 0; i < frames.Length; i++)
        {
            now += frames[i];
            ledger.Begin(now, 1);
        }

        Assert(ledger.Bucket(0) == 1 && ledger.Bucket(1) == 2 && ledger.Bucket(2) == 2 && ledger.Bucket(3) == 2 && ledger.Bucket(4) == 1,
            "Under 50, 50 to 100, 100 to 250, 250 to 500, 500 and over: each edge opens the next bucket.");

        // The 16 worst, longest first.
        FrameLedger worst = new FrameLedger();
        now = 0.0;
        worst.Begin(now, 0);
        for (int i = 0; i < 20; i++)
        {
            double ms = 10.0 + ((i * 7) % 20) * 10.0; // 20 distinct lengths, out of order
            now += ms;
            worst.Begin(now, 1);
        }

        Assert(worst.Worst.Count == FrameLedger.WorstKept, "Sixteen kept.");
        Assert(worst.Worst[0].Ms == 200.0 && worst.Worst[15].Ms == 50.0, "Longest first; the four shortest fell out.");
        for (int i = 1; i < worst.Worst.Count; i++)
        {
            Assert(worst.Worst[i - 1].Ms >= worst.Worst[i].Ms, "In order.");
        }

        // The running cost per kind, from spans shared by line count.
        FrameLedger kinds = new FrameLedger();
        Assert(kinds.KindCostUs("Z") == 2000.0 && kinds.KindCostUs("An") == 2000.0 && kinds.KindCostUs("Wd") == 100.0,
            "Unmeasured kinds cost their 11-16 seed.");
        kinds.Begin(0.0, 0);
        kinds.SpendLines(FrameLedger.DrainLines, 6.0, new[] { "0|Z|1", "0|Z|2", "0|Wd|1|x" });
        Assert(kinds.KindCostUs("Z") == 2000.0 && kinds.KindCostUs("Wd") == 2000.0, "6 ms over three lines: 2 ms a line.");
        kinds.SpendLines(FrameLedger.DrainLines, 3.0, new[] { "0|Wd|1|x", "0|Wd|2|x", "0|Wd|3|x" });
        Assert(kinds.KindCostUs("Wd") == 1250.0, "A running mean: (2000 + 3 x 1000) / 4.");
        kinds.Begin(200.0, 6);
        Assert(kinds.OwnMs(FrameLedger.DrainLines) == 9.0, "SpendLines also spends its class.");
    }

    // Test 3.
    [Test("FrameLedger.TheReportNestsAsOneFieldAndALongFrameGivesANote")]
    private static void FrameLedgerTheReportNestsAsOneFieldAndALongFrameGivesANote()
    {
        FrameLedger ledger = new FrameLedger();
        Assert(ledger.Report() == "n:0/hist:0.0.0.0.0/own:/ownMax:/worst:/kindUs:", "An empty ledger: " + ledger.Report());
        ledger.Begin(0.0, 0);
        ledger.SpendLines(FrameLedger.DrainLines, 180.0, new[] { "0|Z|1", "0|Z|2" });
        ledger.Spend(FrameLedger.ReconcileRepair, 90.0);
        ledger.Spend("odd name:with=bad,chars;|/+", 20.0);
        string note = ledger.Begin(333.0, 10);
        Assert(note == "frame 333 ms: own 290 (drain.lines.Z 180, reconcile.repair 90, odd.name.with.bad.chars.... 20), rest 43, ticks 10",
            "The motion watch note names the frame, its own work by class and line kind, the rest and the ticks: " + note);
        Assert(ledger.Begin(400.0, 2) == null, "A frame under 150 ms gives no note.");
        string report = ledger.Report();
        Assert(FrameReportIsOneField(report), "No ';' '|' ',' '=' or blank in the report: " + report);
        Assert(report.StartsWith("n:2/hist:0.1.0.1.0/own:"), "Frames and histogram first: " + report);
        Assert(report.Contains("/own:drain.lines:180.0+odd.name.with.bad.chars....:20.0+reconcile.repair:90.0/"),
            "Per-class totals, sorted by name, cleaned: " + report);
        Assert(report.Contains("/worst:333:290:43:10:drain.lines+67:0:67:2:-/"), "The worst frames, longest first: " + report);
        Assert(report.EndsWith("/kindUs:Z:90000"), "The kinds' running cost: " + report);
        string[] fields = report.Split('/');
        Assert(fields.Length == 6, "Six sub-fields: n, hist, own, ownMax, worst, kindUs.");
    }

    // Test 4.
    [Test("FrameLedger.AStageNameIsBuiltOnceAndReadTheSame")]
    private static void FrameLedgerAStageNameIsBuiltOnceAndReadTheSame()
    {
        string first = FrameLedger.Stage("walks:mirror");
        string again = FrameLedger.Stage("walks:mirror");
        Assert(first == "drain.batch-end.walks.mirror", "The class as before: " + first);
        Assert(object.ReferenceEquals(first, again), "The second switch to a stage builds no new string.");
        Assert(FrameLedger.Stage("") == FrameLedger.BatchEnd && FrameLedger.Stage(null) == FrameLedger.BatchEnd,
            "No stage: the batch end itself.");
        for (int i = 0; i < 100; i++)
        {
            string name = "probe:stage" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert(FrameLedger.Stage(name) == "drain.batch-end.probe.stage" + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Past the names kept a stage is still named, built as before: " + name);
        }
    }
}
