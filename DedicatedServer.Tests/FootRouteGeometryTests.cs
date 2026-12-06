using SimsOnlineServerHost;
using P = SimsOnlineServerHost.FootRouteGeometry.Point;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("FootRouteGeometry.EncodesTheArcAndPreservesTheCorner")]
    private static void FootRouteGeometryEncodesTheArcAndPreservesTheCorner()
    {
        // A straight plan to (60, 50) would cut across the corner and arrive early.
        P Corner(float distance) => distance <= 60 ? new P(distance, 10, 0) : new P(60, 10, distance - 60);
        string field = FootRouteGeometry.Sample(110, Corner(0), Corner(110), Corner, out string outcome);
        Assert(outcome == "accepted" && field != null, "A complete sampled path must be accepted.");
        string[] waypoints = field.Split(',');
        Assert(waypoints.Length == 55 && waypoints[0] == "2.00:10.00:0.00"
            && waypoints[29] == "60.00:10.00:0.00" && waypoints[54] == "60.00:10.00:50.00",
            "The ordinary Rs waypoint field follows measured arc length from the first step to the actual destination.");
    }

    [Test("FootRouteGeometry.SamplePathToEndReachesTheDoor")]
    private static void FootRouteGeometrySamplePathToEndReachesTheDoor()
    {
        // Suite 10 shower: the walk to the bathroom door, 6.2 m, whose segment ends stopped short of the path's end.
        P Line(float distance) => new(1127.40f + distance, 45.90f, 988.90f);
        string field = FootRouteGeometry.SamplePathToEnd(6.2f, Line(0), Line(6.2f), Line, out string outcome);
        Assert(outcome == "accepted" && field != null, "A complete first path must be accepted.");
        string[] points = field.Split(',');
        Assert(points[^1] == "1133.60:45.90:988.90" && points[^2] == "1133.60:45.90:988.90",
            "The field ends on the path's own end point, which the door's insert starts from.");
        Assert(FootRouteGeometry.SamplePathToEnd(6.2f, Line(0), Line(9f), Line, out outcome) == null && outcome == "end mismatch",
            "A sample that ends off the path's end is refused, and the route goes out as before.");
    }

    [Test("FootRouteGeometry.RejectsWrongStartEndAndIncompleteGeometry")]
    private static void FootRouteGeometryRejectsWrongStartEndAndIncompleteGeometry()
    {
        P Line(float distance) => new(distance, 10, 0);
        Assert(FootRouteGeometry.Sample(10, Line(4), Line(10), Line, out string why) == null && why == "start mismatch", "The queried route starts elsewhere.");
        Assert(FootRouteGeometry.Sample(10, Line(0), Line(14), Line, out why) == null && why == "end mismatch", "The queried route ends short of the goal.");
        Assert(FootRouteGeometry.Sample(30, Line(0), Line(10), d => Line(d / 3), out why) == null && why == "short geometry",
            "A chord covers both endpoints but fails to account for the curved route's length.");
        Assert(FootRouteGeometry.Sample(10, Line(0), Line(10), d => d < 6 ? Line(0) : Line(d), out why) == null && why == "discontinuous",
            "Repeated positions followed by a jump are not continuous geometry.");
        Assert(FootRouteGeometry.Sample(10, Line(0), Line(10), d => d == 6 ? Line(float.NaN) : Line(d), out why) == null,
            "Invalid intermediate point rejects the entire replacement.");
        Assert(FootRouteGeometry.Sample(200, Line(0), Line(200), _ => throw new Exception("native read"), out why) == null,
            "A path over the waypoint budget must not start sampling.");
    }
}
