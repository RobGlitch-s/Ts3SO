using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// A recorded route end (Re) at a leg's end is a point of the walk (WalkTrack.RecordedEndEndsWalk, 2026-12-06): suite 12
// carry-paper and dj-booth, the copy stopped at the leg before each door while the server walked on through it.
internal static partial class Program
{
    [Test("WalkTrack.AnAtDestinationBeforeAnotherLegDoesNotEndTheWalk")]
    private static void WalkTrackAnAtDestinationBeforeAnotherLegDoesNotEndTheWalk()
    {
        // dj-booth, client 1: the copy's route was walk piece, door, walk piece (3 legs) when leg 0's AtDestination came.
        Assert(!WalkTrack.RecordedEndEndsWalk(5u, 3), "a door and a walk still to come: a point of the walk");
        Assert(!WalkTrack.RecordedEndEndsWalk(5u, 2), "one leg still to come: a point of the walk");
    }

    [Test("WalkTrack.TheLastLegsEndAndAFailureStillEndTheWalk")]
    private static void WalkTrackTheLastLegsEndAndAFailureStillEndTheWalk()
    {
        Assert(WalkTrack.RecordedEndEndsWalk(5u, 1), "AtDestination on the last leg ends the walk");
        Assert(WalkTrack.RecordedEndEndsWalk(5u, 0), "no leg left (the route already finished): ends it");
        Assert(WalkTrack.RecordedEndEndsWalk(5u, -1), "legs unknown: ends it, as before");
        Assert(WalkTrack.RecordedEndEndsWalk(6u, 3), "Failed ends the walk on any leg");
    }

    [Test("WalkTrack.WalkingLegAndStopReadings")]
    private static void WalkTrackWalkingLegAndStopReadings()
    {
        // Suite 12 sleep-bed client 2: 6.59 m in 6.8 s is 0.97 m/s.
        Assert(System.Math.Abs(WalkTrack.Pace(6.59f, 6.8) - 0.969) < 0.01, "pace is metres over seconds");
        Assert(WalkTrack.Pace(1f, 0.0) == 0.0 && WalkTrack.Pace(float.NaN, 1.0) == 0.0, "no time or no number reads 0");
        string walks = System.IO.File.ReadAllText(System.IO.Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        Assert(walks.Contains("DoorWatch(id, entry, sim, here, now);" + System.Environment.NewLine + "                WalkLegWatch(id, entry, sim, here, now);")
            || walks.Contains("DoorWatch(id, entry, sim, here, now);\n                WalkLegWatch(id, entry, sim, here, now);")
            || walks.Contains("DoorWatch(id, entry, sim, here, now);\r\n                WalkLegWatch(id, entry, sim, here, now);"),
            "the walking leg is read where the door leg is");
        int give = walks.IndexOf("private static void GiveUpClientRoute(", System.StringComparison.Ordinal);
        int note = walks.IndexOf("NoteStopUnanswered(id, entry);", give, System.StringComparison.Ordinal);
        int ret = walks.IndexOf("return;", give, System.StringComparison.Ordinal);
        Assert(give > 0 && note > give && note < ret, "a walk that waits for its native return says what the stop left, once");
    }

    [Test("WalkTrack.TheCopysWalkingLegHandsOffAtTheServersDoor")]
    private static void WalkTrackTheCopysWalkingLegHandsOffAtTheServersDoor()
    {
        // Suite 12 sleep-bed client 2: the copy's follower reached its door 3.4 s after the server's Sim.
        Assert(WalkTrack.CopyLegHandsOff(true, true), "a walking leg before a door hands off at the server's leg end");
        Assert(!WalkTrack.CopyLegHandsOff(false, true), "a copy already on the door leaves it to the traversal");
        Assert(!WalkTrack.CopyLegHandsOff(true, false), "no door next: the copy's walking leg goes on");
        string walks = System.IO.File.ReadAllText(System.IO.Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        int branch = walks.IndexOf("a point of the walk, not its end", System.StringComparison.Ordinal);
        int handOff = walks.IndexOf("HandOffCopyLeg(id, sim);", System.StringComparison.Ordinal);
        Assert(branch > 0 && handOff > branch && handOff - branch < 200, "the leg-end branch hands the copy's leg off");
        int body = walks.IndexOf("private static void HandOffCopyLeg(", System.StringComparison.Ordinal);
        int rule = walks.IndexOf("WalkTrack.CopyLegHandsOff(", body, System.StringComparison.Ordinal);
        int kill = walks.IndexOf("sim.RoutingComponent.KillRoute(true);", body, System.StringComparison.Ordinal);
        Assert(body > 0 && rule > body && kill > rule, "the engine's success kill runs only under the rule");
    }
}
