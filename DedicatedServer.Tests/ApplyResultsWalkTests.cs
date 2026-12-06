using System;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// ApplyResults lanes B and C (internal documentation, piece 3): the results of the walk kinds (Rt, Rs, Rte,
/// Rx) by path, the position mirror's later report closing a deferred gap, and a shell without AppliedLater.
/// </summary>
internal static partial class Program
{
    private static void AssertAnswer(ApplyAnswer answer, AnswerOutcome outcome, string why, string what)
    {
        Assert(answer.Outcome == outcome && answer.Why == why, what + ": " + answer.Outcome + ":" + answer.Why);
    }

    [Test("ApplyResults.RouteStartPathsAnswer")]
    private static void ApplyResultsRouteStartPathsAnswer()
    {
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.Started), AnswerOutcome.Applied, "-", "A registered walk task");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.NextLeg), AnswerOutcome.Applied, "-", "The next leg of the running walk");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.Receipt), AnswerOutcome.Applied, "-", "A stored boundary receipt");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.AfterCurrent), AnswerOutcome.Deferred, ApplyWhy.ClientWalk, "After the current walk");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.Fenced), AnswerOutcome.Deferred, ApplyWhy.Attachment, "Fenced");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.AttachmentOwnsRoot), AnswerOutcome.Deferred, ApplyWhy.Attachment, "An attachment owns the root");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.FenceRefused), AnswerOutcome.Rejected, ApplyWhy.Attachment, "The hold refused");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.StartRefused), AnswerOutcome.Rejected, ApplyWhy.Attachment, "No run began");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.StartFaulted), AnswerOutcome.Faulted, ApplyWhy.RouteTask, "The task did not register");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.ReceiptRefused), AnswerOutcome.Rejected, ApplyWhy.Receipt, "A refused receipt");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.Unbound), AnswerOutcome.Rejected, ApplyWhy.Unbound, "Unbound");
        AssertAnswer(WalkAnswers.RouteStart(RouteStartPath.NotASim), AnswerOutcome.Rejected, ApplyWhy.NotASim, "Not a Sim");
    }

    [Test("ApplyResults.RouteEndPathsAnswer")]
    private static void ApplyResultsRouteEndPathsAnswer()
    {
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.Placed), AnswerOutcome.Applied, "-", "Placed at the server's end");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.StillWalking), AnswerOutcome.Deferred, ApplyWhy.ClientWalk, "The copy still walks");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.Fenced), AnswerOutcome.Deferred, ApplyWhy.Attachment, "Fenced");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.AttachmentOwnsRoot), AnswerOutcome.Deferred, ApplyWhy.Attachment, "An attachment owns the root");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.FenceRefused), AnswerOutcome.Rejected, ApplyWhy.Attachment, "The hold refused");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.NoWalk), AnswerOutcome.Rejected, ApplyWhy.NoWalk, "No walk to end");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.PlaceFailed), AnswerOutcome.Faulted, ApplyWhy.RouteTask, "The snap threw");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.Malformed), AnswerOutcome.Rejected, ApplyWhy.Malformed, "Malformed");
        AssertAnswer(WalkAnswers.RouteEnd(RouteEndPath.Unbound), AnswerOutcome.Rejected, ApplyWhy.Unbound, "Unbound");
    }

    [Test("ApplyResults.EveryWalkPathAnswersAndCleansToItself")]
    private static void ApplyResultsEveryWalkPathAnswersAndCleansToItself()
    {
        foreach (RouteStartPath path in Enum.GetValues(typeof(RouteStartPath)))
        {
            CheckPathAnswer(WalkAnswers.RouteStart(path), "Rt " + path);
        }

        foreach (RouteEndPath path in Enum.GetValues(typeof(RouteEndPath)))
        {
            CheckPathAnswer(WalkAnswers.RouteEnd(path), "Rte " + path);
        }
    }

    private static void CheckPathAnswer(ApplyAnswer answer, string what)
    {
        Assert(answer.Why != ApplyWhy.NoResult, what + " answers.");
        Assert(ReferenceEquals(ApplyLedger.Clean(answer.Why), answer.Why), what + "'s why is a constant the drain does not copy: " + answer.Why);
        Assert(ShellApply.ToResult(answer).Outcome == (ApplyOutcome)(int)answer.Outcome, what + " converts.");
    }

    [Test("ApplyResults.WalkKindsCountWithoutWatermarks")]
    private static void ApplyResultsWalkKindsCountWithoutWatermarks()
    {
        ApplyLedger ledger = new ApplyLedger();
        ledger.Settle("Rt", ApplySim, 10, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
        ledger.Settle("Rs", ApplySim, 11, ApplyResult.Applied(), 0);
        ledger.Settle("Rte", ApplySim, 12, ApplyResult.Deferred(ApplyWhy.Attachment), 0);
        ledger.Settle("Rx", ApplySim, 13, ApplyResult.Rejected(ApplyWhy.NoWalk), 0);
        Assert(ledger.Count(ApplyOutcome.Deferred) == 2 && ledger.Count(ApplyOutcome.Applied) == 1 && ledger.Count(ApplyOutcome.Rejected) == 1, "Counted by outcome.");
        Assert(ledger.CountBy(ApplyOutcome.Deferred, ApplyWhy.Attachment) == 1 && ledger.CountBy(ApplyOutcome.Rejected, ApplyWhy.NoWalk) == 1, "And by why.");
        Assert(!ledger.Watermark("Rt", ApplySim).Known && !ledger.Watermark("Rte", ApplySim).Known, "Walk lines are obligations: no watermark.");
        long maxAge;
        string worst;
        Assert(ledger.OpenGaps(1000, 0, out maxAge, out worst) == 0, "So no gap.");
        ledger.AppliedLater("Rt", ApplySim, 10);
        Assert(ledger.Clamped == 0, "A later report on an untracked channel is ignored, not clamped.");
        Assert(ApplyLedger.Tracks("Pz") && !ApplyLedger.Tracks("Rn") && !ApplyLedger.Tracks("Rx"), "Pz is the latest-wins channel (Rn is gone: a turn in place is Rm).");
    }

    [Test("ApplyResults.OwedStampKeepsTheNewestTargetOnce")]
    private static void ApplyResultsOwedStampKeepsTheNewestTargetOnce()
    {
        OwedStamp owed = new OwedStamp();
        long stamp;
        owed.Note(0); // the late-join history
        Assert(!owed.Owed && !owed.Take(out stamp), "A history line owes nothing.");
        owed.Note(5);
        owed.Note(7);
        Assert(owed.Owed && owed.Stamp == 7, "The newest target's stamp.");
        Assert(owed.Take(out stamp) && stamp == 7, "Taken once.");
        Assert(!owed.Take(out stamp), "Not twice.");
    }

    [Test("ApplyResults.MirrorReportClosesADeferredGap")]
    private static void ApplyResultsMirrorReportClosesADeferredGap()
    {
        LaterApplied.Clear();
        try
        {
            ApplyLedger ledger = new ApplyLedger();
            LaterApplied.Bind(new AppliedLaterSink(ledger.AppliedLater));
            ledger.Settle("Pz", ApplySim, 60, ApplyResult.Deferred(ApplyWhy.MirrorSettle), 1000);
            OwedStamp position = new OwedStamp();
            position.Note(60);
            Assert(ledger.Watermark("Pz", ApplySim).HasGap, "The line deferred: a gap.");
            Assert(LaterApplied.Report("Pz", ApplySim, ref position), "The mirror placed the copy at rest.");
            ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
            Assert(!w.HasGap && w.Applied == 60 && w.LastOutcome == ApplyOutcome.Applied, "The Pz gap closes without a next Pz.");
            Assert(!LaterApplied.Report("Pz", ApplySim, ref position), "Reported once.");
            Assert(LaterApplied.Sent == 1 && ledger.Clamped == 0, "One report, no clamp.");
        }
        finally
        {
            LaterApplied.Clear();
        }
    }

    [Test("ApplyResults.MirrorReportNeverMovesWatermarksBack")]
    private static void ApplyResultsMirrorReportNeverMovesWatermarksBack()
    {
        LaterApplied.Clear();
        try
        {
            ApplyLedger ledger = new ApplyLedger();
            LaterApplied.Bind(new AppliedLaterSink(ledger.AppliedLater));
            ledger.Settle("Pz", ApplySim, 70, ApplyResult.Applied(), 0);
            ledger.Settle("Pz", ApplySim, 72, ApplyResult.Deferred(ApplyWhy.ClientWalk), 0);
            OwedStamp held = new OwedStamp();
            held.Note(65); // a held line released after the walk: older than both
            LaterApplied.Report("Pz", ApplySim, ref held);
            ApplyWatermark w = ledger.Watermark("Pz", ApplySim);
            Assert(w.Applied == 70 && w.Received == 72 && w.HasGap, "An older report moves applied nowhere: " + w.Applied);
            OwedStamp ahead = new OwedStamp();
            ahead.Note(99); // never received: clamped to received
            LaterApplied.Report("Pz", ApplySim, ref ahead);
            w = ledger.Watermark("Pz", ApplySim);
            Assert(w.Applied == 72 && w.Received == 72 && !w.HasGap && ledger.Clamped == 1, "Applied never passes received.");
            ledger.Settle("Pz", ApplySim, 71, ApplyResult.Applied(), 0);
            Assert(ledger.Watermark("Pz", ApplySim).Applied == 72 && ledger.Late == 1, "A late apply moves nothing back.");
        }
        finally
        {
            LaterApplied.Clear();
        }
    }

    [Test("ApplyResults.OlderShellWithoutAppliedLaterStillWorks")]
    private static void ApplyResultsOlderShellWithoutAppliedLaterStillWorks()
    {
        LaterApplied.Clear();
        try
        {
            // A shell before lane B: Module's guard left no sink. Reports are dropped, nothing throws.
            OwedStamp owed = new OwedStamp();
            owed.Note(40);
            Assert(!LaterApplied.Bound && !LaterApplied.Report("Pz", ApplySim, ref owed), "No sink: no report.");
            Assert(LaterApplied.Dropped == 1 && !owed.Owed, "Dropped once, not retried.");

            // A sink whose shell member turns out missing at the first call: unbound from then on.
            LaterApplied.Bind(new AppliedLaterSink(MissingAppliedLater));
            owed.Note(41);
            Assert(!LaterApplied.Report("Pz", ApplySim, ref owed), "The missing member is caught.");
            Assert(!LaterApplied.Bound && LaterApplied.Unavailable == 1, "And the sink is dropped.");
            owed.Note(42);
            Assert(!LaterApplied.Report("Pz", ApplySim, ref owed) && LaterApplied.Dropped == 2, "Later reports are no-ops.");
            string report = LaterApplied.Report();
            Assert(report == "off/sent:0/dropped:2/unavailable:1", report);

            // The handlers' answers still reach an old shell's bool path: Applied is true, the rest false.
            Assert(LegacyApply.Claim(WalkAnswers.RouteStart(RouteStartPath.Started)) && !LegacyApply.Claim(WalkAnswers.RouteStart(RouteStartPath.AfterCurrent)), "Rt on the bool path.");
            Assert(LegacyApply.Claim(WalkAnswers.RouteEnd(RouteEndPath.Placed)) && !LegacyApply.Claim(WalkAnswers.RouteEnd(RouteEndPath.StillWalking)), "Rte on the bool path.");
        }
        finally
        {
            LaterApplied.Clear();
        }
    }

    private static void MissingAppliedLater(string channel, ulong serverId, long stamp)
    {
        throw new MissingMethodException("PresentationApi", "AppliedLater");
    }
}
