using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// Suite 13 two-nap-refused (motion 121523): on a 0.43 m walk the copy's own route reached its end while the record was
// still 0.22 m short, and its native arrival put the copy 0.25 m ahead of where the walk track had it. On the last leg
// the copy's route ends with the engine's success kill when its path left is shorter than the record's, and the walk
// window places the rest. (docs/design/copy-walk-door-handoff.md, "The last leg")
internal static partial class Program
{
    [Test("WalkTrack.LastLegHandsOffWhenTheCopysRouteHasLessPathLeftThanTheRecord")]
    private static void WalkTrackLastLegHandsOffWhenTheCopysRouteHasLessPathLeftThanTheRecord()
    {
        Assert(WalkTrack.LastLegHandsOff(true, 1, 0.03f, 0.22f), "121523: the follower is ahead of the record");
        Assert(!WalkTrack.LastLegHandsOff(true, 1, 0.40f, 0.22f), "the follower behind the record: its arrival is where the record already was");
        Assert(!WalkTrack.LastLegHandsOff(true, 1, 0.22f, 0.22f), "level: nothing is ahead");
        Assert(!WalkTrack.LastLegHandsOff(false, 1, 0.03f, 0.22f), "a door or another leg still to come: the door hand-off owns it (423)");
        Assert(!WalkTrack.LastLegHandsOff(true, 2, 0.03f, 0.22f), "the server has another leg: not the walk's last");
        Assert(!WalkTrack.LastLegHandsOff(true, -1, 0.03f, 0.22f), "the server's legs not known");
        Assert(!WalkTrack.LastLegHandsOff(true, 1, float.NaN, 0.22f) && !WalkTrack.LastLegHandsOff(true, 1, 0.03f, float.NaN),
            "a length that cannot be read decides nothing");
        Assert(!WalkTrack.LastLegHandsOff(true, 1, 6.83f, 6.85f),
            "212601 stairs-sit: never hand off 6.83 m from the route end");
        Assert(WalkTrack.LastLegHandsOff(true, 1, 0.45f, 0.90f),
            "hands off inside StandMetres when the follower would still finish early");
    }

    [Test("WalkTrackBuffer.PathAfterIsTheRecordsPathFromTheDelayedPointToTheNewest")]
    private static void WalkTrackBufferPathAfterIsTheRecordsPathFromTheDelayedPointToTheNewest()
    {
        var buffer = new WalkTrackBuffer();
        Assert(buffer.PathAfter(0L) == 0f, "nothing buffered");
        buffer.Add(0L, 0f, 0f);
        buffer.Add(500L, 0.5f, 0f);
        buffer.Add(1000L, 0.5f, 0.5f);
        Assert(Math.Abs(buffer.PathAfter(0L) - 1.0f) < 1e-4f, "from the first point: both segments");
        Assert(Math.Abs(buffer.PathAfter(250L) - 0.75f) < 1e-4f, "mid-segment: the rest of it and the next");
        Assert(buffer.PathAfter(1000L) == 0f && buffer.PathAfter(1500L) == 0f, "at or after the newest point: none sent");
    }

    [Test("Walks.LastLegHandOffRunsAfterEachTrackerUpdateAndOncePerWalk")]
    private static void WalksLastLegHandOffRunsAfterEachTrackerUpdateAndOncePerWalk()
    {
        string walks = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        int calls = 0;
        for (int at = walks.IndexOf("HandOffLastLeg(id, entry, sim, buffer, shownAt);", StringComparison.Ordinal); at > 0;
            at = walks.IndexOf("HandOffLastLeg(id, entry, sim, buffer, shownAt);", at + 1, StringComparison.Ordinal))
        {
            int end = walks.LastIndexOf("TrackRecordedEnd(id, entry, sim, now, shownAt", at, StringComparison.Ordinal);
            int drain = walks.IndexOf("TrackDrain(id, entry, buffer, shownAt", at, StringComparison.Ordinal);
            Assert(end > 0 && at - end < 300 && drain > at && drain - at < 120, "after the recorded end's check, before the drain");
            calls++;
        }

        Assert(calls == 2, "the hold and the move both check the last leg");

        int body = walks.IndexOf("private static void HandOffLastLeg(", StringComparison.Ordinal);
        int bodyEnd = walks.IndexOf("private static int CopyLegsLeft(", body, StringComparison.Ordinal);
        Assert(body > 0 && bodyEnd > body, "HandOffLastLeg found");
        string handOff = walks.Substring(body, bodyEnd - body);
        Assert(handOff.Contains("WalkTrack.LastLegHandsOff(lastWalkingLeg, entry.ServerPathsLeft, copyLeft, recordLeft)", StringComparison.Ordinal)
            && handOff.Contains("route.GetDistanceRemaining()", StringComparison.Ordinal)
            && handOff.Contains("buffer.PathAfter(shownAt)", StringComparison.Ordinal),
            "two path lengths: the copy's route and the record's at shownAt");
        Assert(handOff.Contains("sim.RoutingComponent.KillRoute(true);", StringComparison.Ordinal)
            && handOff.IndexOf("entry.TrackLastLegHandedOff = true;", StringComparison.Ordinal)
                < handOff.IndexOf("sim.RoutingComponent.KillRoute(true);", StringComparison.Ordinal)
            && !handOff.Contains("SetPosition", StringComparison.Ordinal),
            "the engine's success kill, once, and no place written here");

        int reset = walks.IndexOf("entry.TrackLastLegHandedOff = false;", StringComparison.Ordinal);
        Assert(reset > 0 && walks.LastIndexOf("entry.TrackEndApplied = false;", reset, StringComparison.Ordinal) > reset - 120,
            "reset with the walk's tracker state");
    }
}
