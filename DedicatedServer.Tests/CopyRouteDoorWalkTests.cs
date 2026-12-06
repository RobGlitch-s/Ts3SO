using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

// A door is laid as part of a walking leg (CopyRoutePath.DoorsAsWalks, 2026-12-06): suite 13 burnt-floor, dj-booth and
// carry-paper turned 60 to 180 degrees at the copy's own door-leg boundaries. A stair keeps its portal paths.
internal static partial class Program
{
    [Test("CopyRoutePath.ADoorIsWalkedAsPartOfTheWalk")]
    private static void CopyRoutePathADoorIsWalkedAsPartOfTheWalk()
    {
        string legs = CopyRoutePath.SimPathType + "/0/0.00:0.00:0.00/0.00:0.00:0.00,1.00:0.00:0.00"
            + ";" + CopyRoutePath.PortalPathType + "/abc/1.00:0.00:0.00/1.00:0.00:0.00,2.00:0.00:0.00"
            + ";" + CopyRoutePath.PortalTraversalPathType + "/abc/2.00:0.00:0.00/2.00:0.00:0.00,3.00:0.00:0.00"
            + ";" + CopyRoutePath.SimPathType + "/0/3.00:0.00:0.00/3.00:0.00:0.00,5.00:0.00:0.00";
        var r = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 5.0, 0.0, 0.0 }, "-", legs);
        Assert(r.Laid && string.Join(" | ", r.Calls) == "walk 0:0:0,1:0:0,2:0:0,3:0:0,5:0:0 | finish 5:0:0",
            "one walking leg along the server's door paths: " + string.Join(" | ", r.Calls));

        // A walk that ends through a door, and one that starts on it.
        r = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 3.0, 0.0, 0.0 }, "-",
            CopyRoutePath.SimPathType + "/0/0.00:0.00:0.00/0.00:0.00:0.00,1.00:0.00:0.00"
            + ";" + CopyRoutePath.PortalPathType + "/abc/1.00:0.00:0.00/1.00:0.00:0.00,3.00:0.00:0.00");
        Assert(r.Laid && string.Join(" | ", r.Calls) == "walk 0:0:0,1:0:0,3:0:0 | finish 3:0:0", string.Join(" | ", r.Calls));
        r = CrpBuild(new[] { 0.5, 0.0, 0.0 }, new[] { 3.0, 0.0, 0.0 }, "-",
            CopyRoutePath.PortalPathType + "/abc/1.00:0.00:0.00/1.00:0.00:0.00,2.00:0.00:0.00"
            + ";" + CopyRoutePath.SimPathType + "/0/2.00:0.00:0.00/2.00:0.00:0.00,3.00:0.00:0.00");
        Assert(r.Laid && string.Join(" | ", r.Calls) == "walk 0.5:0:0,1:0:0,2:0:0,3:0:0 | finish 3:0:0", string.Join(" | ", r.Calls));
    }

    [Test("CopyRoutePath.AStairKeepsItsPortalPaths")]
    private static void CopyRoutePathAStairKeepsItsPortalPaths()
    {
        string stair = CopyRoutePath.PortalPathType + "/5a/1.00:0.00:0.00/1.00:0.00:0.00,1.00:2.80:3.00"
            + ";" + CopyRoutePath.SimPathType + "/0/1.00:2.80:3.00/1.00:2.80:3.00,1.00:2.80:4.00";
        var r = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 1.0, 2.8, 4.0 }, "-", stair);
        Assert(r.Laid && string.Join(" | ", r.Calls) == "walk 0:0:0,1:0:0 | portal 5a at 1:0:0 from 1:0:0 to 1:2.8:3 | walk 1:2.8:3,1:2.8:4 | finish 1:2.8:4",
            string.Join(" | ", r.Calls));
    }

    [Test("CopyRoutePath.PathsLeftCountsTheServersLegs")]
    private static void CopyRoutePathPathsLeftCountsTheServersLegs()
    {
        string walk = CopyRoutePath.SimPathType + "/0/0.00:0.00:0.00/0.00:0.00:0.00,4.00:0.00:0.00";
        string door = CopyRoutePath.PortalPathType + "/abc/1.00:0.00:0.00/1.00:0.00:0.00,2.00:0.00:0.00";
        Assert(CopyRoutePath.PathsLeft(walk + ";" + door + ";" + walk) == 3, "three paths: three legs");
        Assert(CopyRoutePath.PathsLeft(walk) == 1, "the last leg");
        Assert(CopyRoutePath.PathsLeft(walk + ";" + 4027457938u + "/77/-/-;" + walk) == 1, "up to the car");
        Assert(CopyRoutePath.PathsLeft("-") == -1 && CopyRoutePath.PathsLeft(null!) == -1, "no field: not known");
        // With the server's count, its leg-0 end before the door is a point of the walk; its last leg's end ends it.
        Assert(!SimsOnline.Presentation.WalkTrack.RecordedEndEndsWalk(5u, 3), "AtDestination with two legs to come");
        Assert(SimsOnline.Presentation.WalkTrack.RecordedEndEndsWalk(5u, 1), "AtDestination on the server's last leg");
    }
}
