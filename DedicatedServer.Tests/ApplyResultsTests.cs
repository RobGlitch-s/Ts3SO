using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// ApplyResults (internal documentation, piece 3: truthful apply results): the result type, the drain's separate
/// counters, and the per-entity received and applied watermarks (never backwards, applied never past received).
/// </summary>
internal static partial class Program
{
    private const ulong ApplySim = 77uL;

    [Test("ApplyResults.ResultCarriesOutcomeAndWhy")]
    private static void ApplyResultsResultCarriesOutcomeAndWhy()
    {
        Assert(ApplyResult.Applied().Outcome == ApplyOutcome.Applied && ApplyResult.Applied().IsApplied, "Applied is applied.");
        ApplyResult deferred = ApplyResult.Deferred(ApplyWhy.ClientWalk);
        Assert(deferred.Outcome == ApplyOutcome.Deferred && deferred.Why == ApplyWhy.ClientWalk && !deferred.IsApplied, "Deferred names its dependency.");
        Assert(ApplyResult.Rejected(ApplyWhy.Unbound).Why == ApplyWhy.Unbound, "Rejected names its reason.");
        Assert(ApplyResult.Faulted("NullReferenceException").Outcome == ApplyOutcome.Faulted, "Faulted.");
    }

    [Test("ApplyResults.DefaultResultIsFaultedNeverApplied")]
    private static void ApplyResultsDefaultResultIsFaultedNeverApplied()
    {
        ApplyResult unset = default(ApplyResult);
        Assert(unset.Outcome == ApplyOutcome.Faulted && !unset.IsApplied, "A handler that answers nothing is Faulted.");
        Assert(unset.Why == ApplyWhy.NoResult, "With the reason no-result.");
    }

    [Test("ApplyResults.DrainCountsOutcomesSeparately")]
    private static void ApplyResultsDrainCountsOutcomesSeparately()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 10, ApplyResult.Applied(), 0);
        ledger.Settle("Pz", ApplySim, 11, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
        ledger.Settle("Pz", ApplySim, 12, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
        ledger.Settle("Pz", ApplySim, 13, ApplyResult.Deferred(ApplyWhy.MirrorSettle), 0);
        ledger.Settle("Pz", 5uL, 14, ApplyResult.Rejected(ApplyWhy.Unbound), 0);
        ledger.Settle("Pz", ApplySim, 15, ApplyResult.Faulted("FormatException"), 0);
        Assert(ledger.Count(ApplyOutcome.Applied) == 1, "One applied.");
        Assert(ledger.Count(ApplyOutcome.Deferred) == 3, "Three deferred, none counted as applied.");
        Assert(ledger.Count(ApplyOutcome.Rejected) == 1 && ledger.Count(ApplyOutcome.Faulted) == 1, "Rejected and faulted apart.");
        Assert(ledger.CountBy(ApplyOutcome.Deferred, ApplyWhy.ClientWalk) == 2, "Deferred by dependency.");
        Assert(ledger.CountBy(ApplyOutcome.Deferred, ApplyWhy.MirrorSettle) == 1, "Deferred by the mirror.");
        Assert(ledger.CountBy(ApplyOutcome.Rejected, ApplyWhy.Unbound) == 1, "Rejected by reason.");
        Assert(ledger.CountBy(ApplyOutcome.Faulted, "FormatException") == 1, "Faulted by reason.");
    }

    [Test("ApplyResults.LegacyBoolClaimsCountApart")]
    private static void ApplyResultsLegacyBoolClaimsCountApart()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Legacy(true);
        ledger.Legacy(true);
        ledger.Legacy(false);
        Assert(ledger.LegacyClaims == 2 && ledger.LegacyRefusals == 1, "A bool handler's true is a claim, counted apart.");
        Assert(ledger.Count(ApplyOutcome.Applied) == 0, "Claims are never counted as verified applies.");
    }

    [Test("ApplyResults.ReceivedNeverMovesBackwards")]
    private static void ApplyResultsReceivedNeverMovesBackwards()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Received("Pz", ApplySim, 20, 0);
        ledger.Received("Pz", ApplySim, 15, 1); // a held line released after a walk
        Assert(ledger.Watermark("Pz", ApplySim).Received == 20, "Received stays at the newest stamp.");
        Assert(ledger.Late == 1, "The older stamp is counted as late.");
    }

    [Test("ApplyResults.AppliedNeverMovesBackwards")]
    private static void ApplyResultsAppliedNeverMovesBackwards()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 30, ApplyResult.Applied(), 0);
        ledger.Settle("Pz", ApplySim, 25, ApplyResult.Applied(), 1);
        ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
        Assert(w.Applied == 30 && w.Received == 30, "An older apply moves nothing back.");
        Assert(!w.HasGap, "No gap.");
    }

    [Test("ApplyResults.AppliedNeverPassesReceived")]
    private static void ApplyResultsAppliedNeverPassesReceived()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 40, ApplyResult.Deferred(ApplyWhy.MirrorSettle), 0);
        ledger.AppliedLater("Pz", ApplySim, 99);
        ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
        Assert(w.Applied == 40 && w.Received == 40, "Applied is clamped to received.");
        Assert(ledger.Clamped == 1, "And the clamp is counted.");
        ledger.AppliedLater("Pz", 12345uL, 5);
        Assert(ledger.Clamped == 2 && !ledger.Watermark("Pz", 12345uL).Known, "An entity never received gains no applied mark.");
    }

    [Test("ApplyResults.DeferredOpensAGapAndALaterApplyClosesIt")]
    private static void ApplyResultsDeferredOpensAGapAndALaterApplyClosesIt()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 50, ApplyResult.Applied(), 1000);
        ledger.Settle("Pz", ApplySim, 51, ApplyResult.Deferred(ApplyWhy.ClientWalk), 2000);
        ledger.Settle("Pz", ApplySim, 52, ApplyResult.Deferred(ApplyWhy.ClientWalk), 2500);
        ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
        Assert(w.HasGap && w.Received == 52 && w.Applied == 50, "Deferred lines leave applied behind received.");
        Assert(w.GapSinceMs == 2000, "The gap opened when received first passed applied.");
        Assert(w.LastOutcome == ApplyOutcome.Deferred && w.LastWhy == ApplyWhy.ClientWalk, "The newest line's outcome is kept.");
        long maxAge;
        string worst;
        Assert(ledger.OpenGaps(4000, 0, out maxAge, out worst) == 1 && maxAge == 2000, "One open gap, 2 s old.");
        Assert(worst == "Pz#77@Deferred:client-walk", "The gap names the entity and its dependency: " + worst);
        Assert(ledger.OpenGaps(4000, 2001, out maxAge, out worst) == 0, "Younger than the minimum age: not counted.");
        ledger.Settle("Pz", ApplySim, 53, ApplyResult.Applied(), 5000); // latest-wins: supersedes 51 and 52
        w = ledger.Watermark("Pz", ApplySim);
        Assert(!w.HasGap && w.Applied == 53 && w.GapSinceMs == -1, "The gap closes.");
        Assert(ledger.OpenGaps(6000, 0, out maxAge, out worst) == 0, "No open gap.");
    }

    [Test("ApplyResults.AppliedLaterClosesADeferredGap")]
    private static void ApplyResultsAppliedLaterClosesADeferredGap()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 60, ApplyResult.Deferred(ApplyWhy.MirrorSettle), 0);
        ledger.AppliedLater("Pz", ApplySim, 60);
        ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
        Assert(!w.HasGap && w.LastOutcome == ApplyOutcome.Applied, "The mirror's settle lands the deferred line.");
        Assert(ledger.Clamped == 0, "No clamp.");
    }

    [Test("ApplyResults.UnstampedLinesCountButMoveNoWatermark")]
    private static void ApplyResultsUnstampedLinesCountButMoveNoWatermark()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 0, ApplyResult.Deferred(ApplyWhy.Posture), 0); // late-join history, seq 0
        Assert(ledger.Count(ApplyOutcome.Deferred) == 1, "Counted.");
        Assert(!ledger.Watermark("Pz", ApplySim).Known, "No watermark.");
    }

    [Test("ApplyResults.ChannelsAndEntitiesAreSeparate")]
    private static void ApplyResultsChannelsAndEntitiesAreSeparate()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Rt", ApplySim, 70, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
        ledger.Settle("Pz", ApplySim, 71, ApplyResult.Applied(), 0);
        ledger.Settle("Pz", 78uL, 72, ApplyResult.Deferred(ApplyWhy.Attachment), 0);
        Assert(!ledger.Watermark("Rt", ApplySim).Known, "A walk line keeps no watermark beside the positions.");
        Assert(!ledger.Watermark("Pz", ApplySim).HasGap, "Sim 77's positions are applied.");
        Assert(ledger.Watermark("Pz", 78uL).HasGap, "Sim 78's gap is its own.");
    }

    [Test("ApplyResults.ResetDropsWatermarksKeepsCounters")]
    private static void ApplyResultsResetDropsWatermarksKeepsCounters()
    {
        PresentationSession session = new PresentationSession();
        ApplyLedger ledger = new ApplyLedger();
        session.Register(ledger);
        ledger.Settle("Pz", ApplySim, 80, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
        ledger.Settle("Pz", 78uL, 81, ApplyResult.Applied(), 0);
        Assert(session.Begin("test") == 2, "The reset drops both entities' watermarks.");
        Assert(!ledger.Watermark("Pz", ApplySim).Known, "A rebound id starts fresh.");
        Assert(ledger.Count(ApplyOutcome.Deferred) == 1 && ledger.Count(ApplyOutcome.Applied) == 1, "Counters are telemetry and stay.");
        ledger.Settle("Pz", ApplySim, 5, ApplyResult.Applied(), 0);
        Assert(ledger.Watermark("Pz", ApplySim).Applied == 5 && ledger.Late == 0, "The new session's stamps are not late.");
    }

    [Test("ApplyResults.ReportNestsAsOneField")]
    private static void ApplyResultsReportNestsAsOneField()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 90, ApplyResult.Applied(), 0);
        ledger.Settle("Pz", ApplySim, 91, ApplyResult.Deferred(ApplyWhy.ClientWalk), 100);
        ledger.Settle("Pz", ApplySim, 92, ApplyResult.Faulted("Bad; one|two,three=x"), 100);
        ledger.Legacy(true);
        string report = ledger.Report(1100);
        Assert(report.IndexOf(';') < 0 && report.IndexOf('|') < 0 && report.IndexOf(',') < 0 && report.IndexOf('=') < 0, "No separators: " + report);
        Assert(report.StartsWith("applied:1/deferred:1/rejected:0/faulted:1/legacy:1+0", System.StringComparison.Ordinal), report);
        Assert(report.Contains("deferredBy:client-walk:1") && report.Contains("faultedBy:Bad__one_two_three_x:1"), report);
        Assert(report.Contains("/gaps:1/tracked:1/gapMaxMs:1000/gapWorst:Pz#77@Faulted:Bad__one_two_three_x"), report);
    }

    [Test("ApplyResults.CleanKeepsConstantsAndCleanReasonsWithoutCopying")]
    private static void ApplyResultsCleanKeepsConstantsAndCleanReasonsWithoutCopying()
    {
        Assert(ReferenceEquals(ApplyLedger.Clean(ApplyWhy.ClientWalk), ApplyWhy.ClientWalk), "An ApplyWhy constant comes back as is.");
        Assert(ReferenceEquals(ApplyLedger.Clean(ApplyWhy.MirrorSettle), ApplyWhy.MirrorSettle), "Including the hyphenated ones.");
        string plain = new string("NullReferenceException".ToCharArray());
        Assert(ReferenceEquals(ApplyLedger.Clean(plain), plain), "A reason with no separator is not copied.");
        Assert(ApplyLedger.Clean("Bad; one|two,three=x") == "Bad__one_two_three_x", "Separators become underscores.");
        Assert(ApplyLedger.Clean("ok/a+b:c") == "ok_a_b_c", "From the first separator on.");
        Assert(ApplyLedger.Clean(null) == "-" && ApplyLedger.Clean(string.Empty) == "-", "No reason reads as -.");
    }

    [Test("ApplyResults.SettleCleansOnceForCountAndWatermark")]
    private static void ApplyResultsSettleCleansOnceForCountAndWatermark()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 20, ApplyResult.Rejected("a b"), 0);
        Assert(ledger.CountBy(ApplyOutcome.Rejected, "a_b") == 1, "Counted under the cleaned reason.");
        Assert(ledger.Watermark("Pz", ApplySim).LastWhy == "a_b", "The watermark keeps the same cleaned reason.");
        ledger.Settle("Pz", ApplySim, 21, ApplyResult.Applied(), 0);
        Assert(ledger.Watermark("Pz", ApplySim).LastWhy == "-", "An applied line's why is -.");
    }

    // ---- Piece 5: Rejected lines retire their gap (spec tests 5 and 6) -------------------------------------------------

    [Test("ApplyResults.RejectedRetiresTheGapDeferredAndFaultedKeepItOpen")]
    private static void ApplyResultsRejectedRetiresTheGapDeferredAndFaultedKeepItOpen()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Pz", ApplySim, 10, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
        Assert(ledger.Watermark("Pz", ApplySim).HasGap, "Deferred opens a gap");
        ledger.Settle("Pz", ApplySim, 11, ApplyResult.Rejected(ApplyWhy.Absent), 100);
        ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
        Assert(!w.HasGap && w.Retired == 11 && w.Applied == 0 && w.GapSinceMs == -1, "a Rejected line retires the gap");
        ledger.Settle("Pz", ApplySim, 12, ApplyResult.Deferred(ApplyWhy.Parented), 200);
        Assert(ledger.Watermark("Pz", ApplySim).HasGap && ledger.Watermark("Pz", ApplySim).GapSinceMs == 200, "a newer Deferred line opens it again");
        ledger.Settle("Pz", ApplySim, 13, ApplyResult.Faulted("X"), 300);
        Assert(ledger.Watermark("Pz", ApplySim).HasGap, "Faulted keeps it open");
        ledger.Settle("Pz", ApplySim, 9, ApplyResult.Rejected(ApplyWhy.Absent), 400); // late
        w = ledger.Watermark("Pz", ApplySim);
        Assert(w.Retired == 11 && w.Received == 13 && w.HasGap, "Retired and Received never move backwards");
        ledger.Settle("Pz", ApplySim, 14, ApplyResult.Applied(), 500);
        w = ledger.Watermark("Pz", ApplySim);
        Assert(w.Applied == 14 && !w.HasGap && w.Retired == 11, "a retired entity that later applies moves Applied");
        Assert(ledger.RetiredBy(ApplyWhy.Absent) == 2L, "retired lines are counted by reason");

        // A newer line received after a retired one is pending, never named by the retired reason.
        ApplyLedger pending = new ApplyLedger();
        pending.Settle("Pz", ApplySim, 20, ApplyResult.Rejected(ApplyWhy.Unbound), 0);
        pending.Received("Pz", ApplySim, 21, 50);
        long maxAge;
        string worst;
        Assert(pending.OpenGaps(100, 0, out maxAge, out worst) == 1 && worst == "Pz#77@Deferred:pending", worst);

        ApplyLedger parent = new ApplyLedger();
        parent.Settle("Pz", ApplySim, 30, ApplyResult.AppliedBy(ApplyWhy.Parent), 0);
        Assert(parent.Count(ApplyOutcome.Applied) == 1 && parent.AppliedBy(ApplyWhy.Parent) == 1L, "appliedBy:parent");
        Assert(parent.Watermark("Pz", ApplySim).LastWhy == "-" && !parent.Watermark("Pz", ApplySim).HasGap, "an applied line");
        Assert(parent.Report(0).Contains("/appliedBy:parent:1/retired:-", System.StringComparison.Ordinal), parent.Report(0));
    }

    [Test("ApplyResults.AnAbsentTaxiDriverLeavesNoOpenGap")]
    private static void ApplyResultsAnAbsentTaxiDriverLeavesNoOpenGap()
    {
        const ulong driver = 15047653309237013968uL;
        ApplyLedger ledger = new ApplyLedger();
        long now = 1000L;
        for (int i = 1; i <= 55; i++)
        {
            ledger.Settle(i % 2 == 0 ? "Po" : "Pz", driver, i, ApplyResult.Rejected(ApplyWhy.Absent), now);
            now += 180L;
        }

        ledger.Settle("Pz", ApplySim, 5, ApplyResult.Deferred(ApplyWhy.ClientWalk), now);
        long maxAge;
        string worst;
        Assert(ledger.OpenGaps(now + 1000L, 0, out maxAge, out worst) == 1, "only the walking copy's gap is open");
        Assert(worst == "Pz#77@Deferred:client-walk", "gapWorst is not Rejected: " + worst);
        Assert(ledger.CountBy(ApplyOutcome.Rejected, ApplyWhy.Absent) == 55L, "rejectedBy:absent:55");
        string report = ledger.Report(now + 1000L);
        Assert(report.Contains("rejectedBy:absent:55/", System.StringComparison.Ordinal) && report.Contains("/gaps:1/", System.StringComparison.Ordinal), report);
        Assert(report.Contains("/retired:absent:28", System.StringComparison.Ordinal), "the tracked Pz lines are retired: " + report);
    }

    [Test("ApplyResults.ModuleAnswerMapsToLegacyBoolAndShellResult")]
    private static void ApplyResultsModuleAnswerMapsToLegacyBoolAndShellResult()
    {
        Assert(LegacyApply.Claim(ApplyAnswer.Applied()), "Applied is true on an old shell.");
        Assert(!LegacyApply.Claim(ApplyAnswer.Deferred(ApplyWhy.MirrorSettle)), "Deferred is false.");
        Assert(!LegacyApply.Claim(ApplyAnswer.Rejected(ApplyWhy.Unbound)), "Rejected is false.");
        Assert(!LegacyApply.Claim(ApplyAnswer.Faulted("X")), "Faulted is false.");
        Assert(!LegacyApply.Claim(default(ApplyAnswer)), "No answer is false.");

        Assert(ShellApply.ToResult(ApplyAnswer.Applied()).Outcome == ApplyOutcome.Applied, "Applied converts.");
        ApplyResult deferred = ShellApply.ToResult(ApplyAnswer.Deferred(ApplyWhy.ClientWalk));
        Assert(deferred.Outcome == ApplyOutcome.Deferred && deferred.Why == ApplyWhy.ClientWalk, "Deferred keeps its dependency.");
        Assert(ShellApply.ToResult(ApplyAnswer.Rejected(ApplyWhy.NotASim)).Why == ApplyWhy.NotASim, "Rejected keeps its reason.");
        ApplyResult unset = ShellApply.ToResult(default(ApplyAnswer));
        Assert(unset.Outcome == ApplyOutcome.Faulted && unset.Why == ApplyWhy.NoResult, "No answer is Faulted:no-result.");
        Assert((int)AnswerOutcome.Applied == (int)ApplyOutcome.Applied && (int)AnswerOutcome.Deferred == (int)ApplyOutcome.Deferred
            && (int)AnswerOutcome.Rejected == (int)ApplyOutcome.Rejected && (int)AnswerOutcome.Faulted == (int)ApplyOutcome.Faulted, "Same values.");
    }
}
