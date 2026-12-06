using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// The motion watch names a copy holding on the end of a record that stopped growing (WalkTrack.PastRecord, 2026-12-06):
// suite 13 conv-client-leave, the copy held 1.5 s mid-walk with the server's Rm still arriving, then slid 0.9 m.
internal static partial class Program
{
    [Test("WalkTrack.PastRecordIsTheShownTimeWellPastTheNewestPoint")]
    private static void WalkTrackPastRecordIsTheShownTimeWellPastTheNewestPoint()
    {
        // Shown time = now - delay. Delay 200 ms.
        Assert(!WalkTrack.PastRecord(10000L, 200f, 9800L), "the newest point is the time shown: on the record");
        Assert(!WalkTrack.PastRecord(10000L, 200f, 9700L), "100 ms past (a few 33 ms points late): not yet a gap");
        Assert(WalkTrack.PastRecord(10000L, 200f, 9650L), "150 ms past: the record stopped growing");
        Assert(WalkTrack.PastRecord(11400L, 200f, 9700L), "110038: 1.5 s past the point the copy stood on");
        Assert(!WalkTrack.PastRecord(10000L, 200f, 0L), "no point at all: nothing to be past");
    }
}
