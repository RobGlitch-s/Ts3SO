using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("JoinSettlePlan.PendingJoinNeedsPlaybackAndBothCopiesStill")]
    private static void JoinSettlePlanPendingJoinNeedsPlaybackAndBothCopiesStill()
    {
        TimeSpan settle = TimeSpan.FromSeconds(1.5);
        TimeSpan hold = TimeSpan.FromSeconds(3);
        TimeSpan shortSettle = settle - TimeSpan.FromTicks(1);
        TimeSpan shortHold = hold - TimeSpan.FromTicks(1);
        Assert(JoinSettlePlan.ShouldSettle(true, true, false, false, settle, settle, hold, settle, hold),
            "An in-place join is consumed at the exact stillness and animation boundaries.");
        Assert(!JoinSettlePlan.ShouldSettle(true, false, false, false, settle, settle, hold, settle, hold),
            "Wall time alone cannot consume history before simulator playback.");
        Assert(!JoinSettlePlan.ShouldSettle(true, true, false, false, shortSettle, settle, hold, settle, hold),
            "The copy still moving holds the join open even when already in place.");
        Assert(!JoinSettlePlan.ShouldSettle(true, true, false, false, settle, shortSettle, hold, settle, hold),
            "The server still moving holds the join open.");
        Assert(!JoinSettlePlan.ShouldSettle(true, true, false, false, settle, settle, shortHold, settle, hold),
            "A recent streamed animation holds the join open.");
    }

    [Test("JoinSettlePlan.ServerRestIsMeasuredOnTheStreamsTime")]
    private static void JoinSettlePlanServerRestIsMeasuredOnTheStreamsTime()
    {
        // two-chairs 2026-12-05: the last place received was from mid sit-down; the client then heard nothing newer
        // for 5 s because it was behind, while the stream itself had moved on only 300 ms.
        Assert(JoinSettlePlan.ServerStillMs(5000, 100300, 100000) == 300, "A client behind the stream: the stream's 300 ms, not its own 5 s.");
        Assert(JoinSettlePlan.ServerStillMs(5000, 101500, 100000) == 1500, "The stream moved on 1.5 s with no change: at rest for 1.5 s.");
        Assert(JoinSettlePlan.ServerStillMs(400, 105000, 100000) == 400, "A burst of old lines read at once: never longer than the wall time.");
        Assert(JoinSettlePlan.ServerStillMs(5000, 0, 100000) == 5000 && JoinSettlePlan.ServerStillMs(5000, 100300, 0) == 5000,
            "No stream time on either side: the wall time, as before.");
        Assert(JoinSettlePlan.ServerStillMs(5000, 90000, 100000) == 5000, "The stream's clock started again: the wall time.");
        TimeSpan settle = TimeSpan.FromSeconds(1.5);
        TimeSpan hold = TimeSpan.FromSeconds(3);
        TimeSpan behind = TimeSpan.FromMilliseconds(JoinSettlePlan.ServerStillMs(5000, 100300, 100000));
        Assert(!JoinSettlePlan.ShouldSettle(true, true, false, true, settle, behind, hold, settle, hold),
            "A place from the middle of a clip is not settled onto while the stream has not shown the Sim at rest.");
    }

    [Test("JoinSettlePlan.NonSeatDriftSettlesAfterConsumedJoin")]
    private static void JoinSettlePlanNonSeatDriftSettlesAfterConsumedJoin()
    {
        TimeSpan settle = TimeSpan.FromSeconds(1.5);
        TimeSpan hold = TimeSpan.FromSeconds(3);
        // The initial settle can finish before a long entry clip's root motion does.
        Assert(JoinSettlePlan.ShouldSettle(true, true, true, true, settle, settle, hold, settle, hold),
            "The first correction can settle an on-object join.");
        Assert(!JoinSettlePlan.ShouldSettle(false, true, true, true, TimeSpan.Zero, settle, hold, settle, hold),
            "Further root motion must finish before the correction repeats.");
        Assert(JoinSettlePlan.ShouldSettle(false, true, true, true, settle, settle, hold, settle, hold),
            "Position or facing drift on an object (a seat included) still settles after the join was consumed.");
        Assert(!JoinSettlePlan.ShouldSettle(false, false, true, true, settle, settle, hold, settle, hold),
            "Repeat correction also requires the simulator playback gate.");
        Assert(!JoinSettlePlan.ShouldSettle(false, true, true, true, settle, TimeSpan.Zero, hold, settle, hold),
            "Repeat correction cannot race the server's movement.");
        Assert(!JoinSettlePlan.ShouldSettle(false, true, true, true, settle, settle, TimeSpan.Zero, settle, hold),
            "Repeat correction cannot cut a newly streamed exit clip short.");
    }

    [Test("JoinSettlePlan.NoRepeatForStandingOrAlignedObject")]
    private static void JoinSettlePlanNoRepeatForStandingOrAlignedObject()
    {
        TimeSpan settle = TimeSpan.FromSeconds(1.5);
        TimeSpan hold = TimeSpan.FromSeconds(3);
        Assert(!JoinSettlePlan.ShouldSettle(false, true, false, true, settle, settle, hold, settle, hold),
            "Standing copies keep the ordinary mirror.");
        Assert(!JoinSettlePlan.ShouldSettle(false, true, true, false, settle, settle, hold, settle, hold),
            "An aligned non-seat object needs no repeat correction.");
    }
}
