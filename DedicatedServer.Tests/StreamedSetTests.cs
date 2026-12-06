using System;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// StreamedSet (internal documentation, piece 5, part 1: streamed-set entry): bound, awaiting, absent and lost
/// server ids, the settle, Rebound, expiry, the cap, the reset and the report. Spec tests 1 to 4.
/// </summary>
internal static partial class Program
{
    private const ulong SsDriver = 15047653309237013968uL; // a taxi's id + 16 (series p4b)
    private const ulong SsSim = 18031288061648153200uL;

    [Test("StreamedSet.UnboundIsAwaitingThenAbsentAndBoundThenUnboundIsLost")]
    private static void StreamedSetUnboundIsAwaitingThenAbsentAndBoundThenUnboundIsLost()
    {
        StreamedSet set = new StreamedSet();
        Assert(set.Classify(SsDriver, 0L) == StreamedClass.Awaiting, "an id never seen is awaiting: the handler runs");
        Assert(set.Note(SsDriver, "Pz", false, 0, 1000L) == StreamedClass.Awaiting, "unbound: awaiting");
        Assert(set.Classify(SsDriver, 3499L) == StreamedClass.Awaiting, "less than the 2.5 s settle: awaiting");
        Assert(set.Classify(SsDriver, 3500L) == StreamedClass.Absent, "past the settle, never bound: absent");
        Assert(set.Note(SsDriver, "Po", false, 0, 3600L) == StreamedClass.Absent && set.AbsentLines("Po") == 1L, "counted by kind");
        Assert(StreamedSet.Why(StreamedClass.Absent) == ApplyWhy.Absent && StreamedSet.Why(StreamedClass.Awaiting) == null, "absent's why");

        Assert(set.Note(SsSim, "Pz", true, 3, 0L) == StreamedClass.Bound, "bound");
        Assert(set.Note(SsSim, "Pz", false, 0, 1000L) == StreamedClass.Awaiting, "unbound now: awaiting first");
        Assert(set.Classify(SsSim, 3500L) == StreamedClass.Lost, "bound earlier in this session: lost");
        Assert(set.LastBinding(SsSim) == 3 && set.LastBinding(SsDriver) == -1, "a lost id keeps its last binding generation");
        Assert(StreamedSet.Why(StreamedClass.Lost) == ApplyWhy.Lost, "lost's why");
        Assert(set.Note(SsSim, "Ou", false, 0, 3600L) == StreamedClass.Lost && set.LostLines("Ou") == 1L, "lost lines counted");
        Assert(set.Report(3600L).Contains("/worst:" + SsSim + ":lost:3:3600:b3+" + SsDriver + ":absent:2:2600", StringComparison.Ordinal),
            set.Report(3600L));
    }

    [Test("StreamedSet.ReboundMakesAbsentAwaitingAndAliasChurnNeverMakesABoundSimAbsent")]
    private static void StreamedSetReboundMakesAbsentAwaitingAndAliasChurnNeverMakesABoundSimAbsent()
    {
        StreamedSet set = new StreamedSet();
        ApplyLedger ledger = new ApplyLedger();
        long stamp = 0L;
        for (long t = 0L; t <= 4000L; t += 100L)
        {
            StreamedClass seen = set.Classify(SsDriver, t);
            string why = StreamedSet.Why(seen) ?? ApplyWhy.Unbound;
            set.Note(SsDriver, "Pz", false, 0, t);
            ledger.Settle("Pz", SsDriver, ++stamp, ApplyResult.Rejected(why), t);
        }

        Assert(set.Classify(SsDriver, 4000L) == StreamedClass.Absent, "absent");
        Assert(!ledger.Watermark("Pz", SsDriver).HasGap, "its lines are retired");
        Assert(set.Rebound(SsDriver, 4100L) && set.Classify(SsDriver, 4100L) == StreamedClass.Awaiting, "a Rebound: awaiting again");
        Assert(set.Note(SsDriver, "Pz", true, 1, 4200L) == StreamedClass.Bound, "a late SPAWN_SIM binds it");
        ledger.Settle("Pz", SsDriver, ++stamp, ApplyResult.Applied(), 4200L);
        ApplyWatermark w = ledger.Watermark("Pz", SsDriver);
        Assert(w.Applied == stamp && !w.HasGap, "and its next line applies");
        Assert(!set.Rebound(12345uL, 0L), "a Rebound of an id not in the table is nothing");

        // 2 s of alias chunk churn (learning 2026-11-17): removed and set again, lines unbound in between.
        StreamedSet churn = new StreamedSet();
        churn.Note(SsSim, "Pz", true, 1, 0L);
        churn.Rebound(SsSim, 100L);
        for (long t = 100L; t <= 2100L; t += 100L)
        {
            StreamedClass c = churn.Note(SsSim, "Pz", false, 0, t);
            Assert(c != StreamedClass.Absent && c != StreamedClass.Lost, "churn is never absent or lost at " + t);
        }

        churn.Rebound(SsSim, 2200L);
        Assert(churn.Note(SsSim, "Pz", true, 2, 2200L) == StreamedClass.Bound, "bound again");
        Assert(churn.AbsentLines("Pz") == 0L && churn.LostLines("Pz") == 0L, "no line was answered absent or lost");
    }

    [Test("StreamedSet.ExpiryCapAndResetClear")]
    private static void StreamedSetExpiryCapAndResetClear()
    {
        StreamedSet set = new StreamedSet();
        set.Note(1uL, "Pz", false, 0, 0L);
        set.Note(2uL, "Pz", false, 0, 30000L);
        Assert(set.Classify(1uL, 60001L) == StreamedClass.Awaiting, "60 s after its last line it is out: awaiting again");
        set.Note(3uL, "Pz", false, 0, 61000L); // the sweep drops id 1
        Assert(set.Count == 2 && set.Report(61000L).Contains("/expired:1/", StringComparison.Ordinal), set.Report(61000L));
        Assert(set.Note(1uL, "Pz", false, 0, 61000L) == StreamedClass.Awaiting, "an expired id starts its settle again");

        StreamedSet capped = new StreamedSet();
        capped.Limits.Cap = 3;
        capped.Note(10uL, "Pz", false, 0, 100L);
        capped.Note(11uL, "Pz", false, 0, 200L);
        capped.Note(12uL, "Pz", false, 0, 300L);
        capped.Note(10uL, "Pz", false, 0, 400L); // 11 is now the stalest
        capped.Note(13uL, "Pz", false, 0, 500L);
        Assert(capped.Count == 3 && capped.Report(500L).Contains("/capped:1/", StringComparison.Ordinal), capped.Report(500L));
        Assert(capped.LastBinding(11uL) == -1 && capped.Classify(11uL, 5000L) == StreamedClass.Awaiting, "the stalest was dropped");
        Assert(capped.Classify(10uL, 5000L) == StreamedClass.Absent, "the others stay");
        Assert(new StreamedLimits().Cap == 512 && new StreamedLimits().ExpiryMs == 60000L && new StreamedLimits().BindSettleMs == 2500L,
            "the spec's defaults");

        PresentationSession session = new PresentationSession();
        StreamedSet owned = new StreamedSet();
        session.Register(owned);
        owned.Note(1uL, "Pz", true, 1, 0L);
        owned.Note(2uL, "Pz", false, 0, 0L);
        Assert(session.Begin("test") == 2 && owned.Count == 0, "a reset clears the table");
        Assert(owned.Report(600L).Contains("/resetDropped:2/", StringComparison.Ordinal), owned.Report(600L));
        Assert(owned.LastBinding(1uL) == -1 && owned.Note(1uL, "Pz", false, 0, 700L) == StreamedClass.Awaiting,
            "a bound id of the old session is not lost in the new one");
    }

    [Test("StreamedSet.ReportNestsAsOneField")]
    private static void StreamedSetReportNestsAsOneField()
    {
        StreamedSet set = new StreamedSet();
        Assert(set.Report(0L) == "ids:0/bound:0/awaiting:0/absent:0/lost:0/absentBy:-/lostBy:-/expired:0/capped:0/rebounds:0/resetDropped:0/worst:-",
            set.Report(0L));
        set.Note(SsDriver, "Pz", false, 0, 0L);
        set.Note(SsDriver, "Lk;x=y", false, 0, 3000L);
        set.Note(SsSim, "Pz", true, 1, 3000L);
        string report = set.Report(3000L);
        Assert(report.IndexOfAny(new[] { ';', '|', ',', '=' }) < 0, "no separators: " + report);
        string[] keys = { "ids", "bound", "awaiting", "absent", "lost", "absentBy", "lostBy", "expired", "capped", "rebounds", "resetDropped", "worst" };
        string[] parts = report.Split('/');
        Assert(parts.Length == keys.Length, "one token per key: " + report);
        for (int i = 0; i < keys.Length; i++)
        {
            Assert(parts[i].StartsWith(keys[i] + ":", StringComparison.Ordinal), "token " + i + " is " + keys[i] + ": " + parts[i]);
        }

        Assert(report.StartsWith("ids:2/bound:1/awaiting:0/absent:1/lost:0/absentBy:Lk_x_y:1/", StringComparison.Ordinal), report);
    }
}
