using SimsOnline.Client;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// RingHoldMarks: the lines held before a lifecycle control go into the ring when the dispatch loop reaches the mark
/// queued ahead of that control, not over the bridge. Run 20261205-135414: each announced Sim sent the whole hold over
/// the bridge, and client 1's ring never took a line after its restart.
/// </summary>
internal static partial class Program
{
    [Test("RingHoldMarks.AMarkReleasesTheLinesHeldWhenItsControlArrived")]
    private static void RingHoldMarksReleaseWhatWasHeldAtTheControl()
    {
        RingHoldMarks marks = new();
        string first = marks.Mark(new string("{}".AsSpan()), 100);
        string second = marks.Mark(new string("{}".AsSpan()), 250); // 150 more lines were held by the second control

        Assert(marks.Reached("{}", 400) == -1, "A line that is no mark releases nothing (marks are known by reference).");
        Assert(marks.Reached(first, 400) == 100, "The first mark releases the lines held when its control arrived.");
        marks.Released(100);
        Assert(marks.Reached(first, 300) == -1, "A mark is reached once.");
        Assert(marks.Reached(second, 300) == 150, "The second mark releases what was held between the two controls.");
        marks.Released(150);
        Assert(marks.Count == 0, "No mark is left.");
    }

    [Test("RingHoldMarks.AMarkAfterTheHoldLeftReleasesNothing")]
    private static void RingHoldMarksAfterTheHoldLeft()
    {
        RingHoldMarks marks = new();
        string mark = marks.Mark(new string("{}".AsSpan()), 100);
        marks.Released(100); // the whole hold left another way (a full flush, or a reclaimed envelope)
        Assert(marks.Reached(mark, 40) == 0, "Lines held since then are not the mark's.");

        string skipped = marks.Mark(new string("{}".AsSpan()), 10);
        string next = marks.Mark(new string("{}".AsSpan()), 30);
        Assert(marks.Reached(next, 30) == 30 && marks.Count == 0, "A mark that was never dispatched goes with the next.");
        Assert(marks.Reached(skipped, 30) == -1, "And is not reached later.");

        string old = marks.Mark(new string("{}".AsSpan()), 5);
        marks.Reset();
        Assert(marks.Reached(old, 5) == -1, "A new session has no mark outstanding.");
    }

    [Test("RingHoldMarks.AMarkNeverReleasesMoreThanIsHeld")]
    private static void RingHoldMarksClampToTheHold()
    {
        RingHoldMarks marks = new();
        string mark = marks.Mark(new string("{}".AsSpan()), 100);
        Assert(marks.Reached(mark, 60) == 60, "No more than the hold has.");
    }
}
