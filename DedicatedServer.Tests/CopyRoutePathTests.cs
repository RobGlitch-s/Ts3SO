using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyRoutePath: a copy walk's route laid from the server's path at the RouteCtor seam, with no search
/// (docs/design/client-walks-without-search.md). The layer it lays through has no search call at all; a walk with no
/// path makes no route.
/// </summary>
internal static partial class Program
{
    private sealed class CrpLayer : ICopyRouteLayer
    {
        internal readonly List<string> Calls = new List<string>();
        internal bool RefuseWalks;

        public string Why { get; private set; } = "-";

        public bool Walk(double[] points)
        {
            if (RefuseWalks)
            {
                Why = "walk";
                return false;
            }

            Calls.Add("walk " + CrpPoints(points));
            return true;
        }

        public bool PortalPath(ulong portalObject, uint type, double[] portalStart, double[] start, double[] end)
        {
            string kind = type == CopyRoutePath.PortalPathType ? "portal" : type == CopyRoutePath.PortalTraversalPathType ? "traversal" : "type" + type;
            Calls.Add(kind + " " + portalObject.ToString("x", CultureInfo.InvariantCulture) + " at " + CrpPoints(portalStart)
                + " from " + CrpPoints(start) + " to " + CrpPoints(end));
            return true;
        }

        public bool Finish(double[] goal)
        {
            Calls.Add("finish " + CrpPoints(goal));
            return true;
        }
    }

    private static string CrpPoints(double[] points)
    {
        List<string> text = new List<string>();
        for (int i = 0; i + 2 < points.Length; i += 3)
        {
            text.Add(points[i].ToString("0.##", CultureInfo.InvariantCulture) + ":" + points[i + 1].ToString("0.##", CultureInfo.InvariantCulture)
                + ":" + points[i + 2].ToString("0.##", CultureInfo.InvariantCulture));
        }

        return string.Join(",", text);
    }

    // Build with a counting maker: (laid, why, typed, routes made, the layer's calls).
    private static (bool Laid, string? Why, bool Typed, int Made, List<string> Calls) CrpBuild(double[] start, double[] goal,
        string? waypoints, string? legs, CrpLayer? layer = null)
    {
        CrpLayer used = layer ?? new CrpLayer();
        int made = 0;
        string why;
        bool typed;
        bool laid = CopyRoutePath.Build(start, goal, waypoints!, legs!, 0.5, 3.0,
            delegate { made++; return used; }, out why, out typed);
        return (laid, why, typed, made, used.Calls);
    }

    [Test("CopyRoutePath.ServerWaypointsAreLaidWithNoSearch")]
    private static void CopyRoutePathServerWaypointsAreLaidWithNoSearch()
    {
        var r = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 2.0, 0.0, 1.0 }, "1.00:0.00:0.00,2.00:0.00:1.00", "-");
        Assert(r.Laid && r.Why == null && !r.Typed && r.Made == 1, "laid from field 9: " + r.Why);
        Assert(string.Join(" | ", r.Calls) == "walk 0:0:0,1:0:0,2:0:1 | finish 2:0:1", string.Join(" | ", r.Calls));

        // The layer is all the route gets: no member of it can search.
        foreach (System.Reflection.MethodInfo method in typeof(ICopyRouteLayer).GetMethods())
        {
            Assert(method.Name.IndexOf("Plan", StringComparison.Ordinal) < 0, "the layer has no plan call: " + method.Name);
        }

        // On the path's first point already: the route starts at the copy, with no extra leg.
        r = CrpBuild(new[] { 1.02, 0.0, 0.0 }, new[] { 2.0, 0.0, 1.0 }, "1.00:0.00:0.00,2.00:0.00:1.00", null);
        Assert(string.Join(" | ", r.Calls) == "walk 1.02:0:0,2:0:1 | finish 2:0:1", string.Join(" | ", r.Calls));
    }

    [Test("CopyRoutePath.NoServerPathMakesNoRoute")]
    private static void CopyRoutePathNoServerPathMakesNoRoute()
    {
        double[] start = { 0.0, 0.0, 0.0 };
        double[] goal = { 4.0, 0.0, 0.0 };
        foreach ((string? waypoints, string? legs) in new (string?, string?)[] { ("-", "-"), (null, null), ("", "-"), ("bad", "-") })
        {
            var r = CrpBuild(start, goal, waypoints, legs);
            Assert(!r.Laid && r.Why == CopyRoutePath.WhyNoPath && r.Made == 0 && r.Calls.Count == 0,
                "no path, no route: " + (waypoints ?? "null") + " -> " + r.Why + " made " + r.Made);
        }

        var off = CrpBuild(start, goal, "1.00:0.00:0.00,3.00:0.00:0.00", "-");
        Assert(!off.Laid && off.Why == CopyRoutePath.WhyOffGoal && off.Made == 0, "a path off the goal: no route, " + off.Why);

        var here = CrpBuild(goal, goal, "4.00:0.00:0.00", "-");
        Assert(!here.Laid && here.Why == CopyRoutePath.WhyHere && here.Made == 0, "at the goal: nothing to walk, " + here.Why);
    }

    [Test("CopyRoutePath.DoorsAndStairsGoThroughTheLaidPath")]
    private static void CopyRoutePathDoorsAndStairsGoThroughTheLaidPath()
    {
        // A walk, a door's portal and traversal paths (one object), then a walk: field 17 as the server sends it.
        string legs = CopyRoutePath.SimPathType + "/0/0.00:0.00:0.00/0.00:0.00:0.00,1.00:0.00:0.00"
            + ";" + CopyRoutePath.PortalPathType + "/abc/1.00:0.00:0.00/1.00:0.00:0.00,2.00:0.00:0.00"
            + ";" + CopyRoutePath.PortalTraversalPathType + "/abc/2.00:0.00:0.00/2.00:0.00:0.00,3.00:0.00:0.00"
            + ";" + CopyRoutePath.SimPathType + "/0/3.00:0.00:0.00/3.00:0.00:0.00,5.00:0.00:0.00";
        var r = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 5.0, 0.0, 0.0 }, "-", legs);
        Assert(r.Laid && r.Typed && r.Made == 1, "laid from field 17: " + r.Why);
        // A door on one level is part of the walk (CopyRoutePath.DoorsAsWalks, 2026-12-06): its paths' points, one leg.
        Assert(string.Join(" | ", r.Calls) == "walk 0:0:0,1:0:0,2:0:0,3:0:0,5:0:0 | finish 5:0:0",
            "the door's paths as walking points, one walking leg: " + string.Join(" | ", r.Calls));

        // A walk that starts on the stair: a straight leg from the copy to the portal's start, within the gap.
        string stair = CopyRoutePath.PortalPathType + "/5a/1.00:0.00:0.00/1.00:0.00:0.00,1.00:2.80:3.00"
            + ";" + CopyRoutePath.SimPathType + "/0/1.00:2.80:3.00/1.00:2.80:3.00,1.00:2.80:4.00";
        r = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 1.0, 2.8, 4.0 }, "-", stair);
        Assert(r.Laid && string.Join(" | ", r.Calls) == "walk 0:0:0,1:0:0 | portal 5a at 1:0:0 from 1:0:0 to 1:2.8:3 | walk 1:2.8:3,1:2.8:4 | finish 1:2.8:4",
            string.Join(" | ", r.Calls));
    }

    [Test("CopyRoutePath.RefusalsAreNamedAndNeverSearch")]
    private static void CopyRoutePathRefusalsAreNamedAndNeverSearch()
    {
        string walk = CopyRoutePath.SimPathType + "/0/0.00:0.00:0.00/0.00:0.00:0.00,4.00:0.00:0.00";
        var far = CrpBuild(new[] { 5.0, 0.0, 0.0 }, new[] { 4.0, 0.0, 0.0 }, "-", CopyRoutePath.SimPathType
            + "/0/0.00:0.00:0.00/0.00:0.00:0.00,-1.00:0.00:4.00");
        Assert(!far.Laid && far.Why == CopyRoutePath.WhyOffGoal && far.Made == 0, far.Why ?? "null");
        far = CrpBuild(new[] { 0.0, 0.0, 9.0 }, new[] { 4.0, 0.0, 0.0 }, "-", walk);
        Assert(!far.Laid && far.Why == CopyRoutePath.WhyFar && far.Made == 0, "a copy far from the path's start: no route, " + far.Why);

        // A trip by car (suite 8 stairs-sit): the walk to the car is laid and ends at the car, its goal; the car leg after
        // it is never driven. A route that starts in the car is the car's.
        var toCar = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 4.0, 0.0, 0.0 }, "-", walk + ";" + 4027457938u + "/77/-/-;" + walk);
        Assert(toCar.Laid && toCar.Why == null && string.Join(" | ", toCar.Calls) == "walk 0:0:0,4:0:0 | finish 4:0:0",
            "the walk to the car is laid up to the car: " + string.Join(" | ", toCar.Calls));
        var car = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 4.0, 0.0, 0.0 }, "-", 4027457938u + "/77/-/-;" + walk);
        Assert(!car.Laid && car.Why == CopyRoutePath.WhyVehicle && car.Made == 0, "a vehicle leg is never driven: " + car.Why);

        var refused = CrpBuild(new[] { 0.0, 0.0, 0.0 }, new[] { 4.0, 0.0, 0.0 }, "-", walk, new CrpLayer { RefuseWalks = true });
        Assert(!refused.Laid && refused.Why == "refused-walk" && refused.Made == 1, "the engine's refusal is named: " + refused.Why);
    }

    // The guard: the walk runner makes no search, and a laid route answers every plan entry with its laid plan.
    [Test("CopyRoutePath.WalksHasNoSearchAndLaidRoutesRefuseOne")]
    private static void CopyRoutePathWalksHasNoSearchAndLaidRoutesRefuseOne()
    {
        string root = SolutionRoot();
        string walks = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        string code = Regex.Replace(walks, @"//[^\n]*", "");
        Match search = Regex.Match(code, @"\.(PlanTo\w*|Plan|PlanFromPoint|Replan|ReplanFromPoint)\s*\(");
        Assert(!search.Success, "Walks searches: " + (search.Success ? search.Value : ""));
        Assert(code.Contains("Authority.Lay("), "Walks lays the copy's route");

        string recorder = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "RouteRecorder.cs"));
        foreach (string entry in new[] { "Plan()", "PlanFromPoint(Vector3 startPosition)", "Replan()", "ReplanFromPoint(Vector3 fromPt)" })
        {
            int at = recorder.IndexOf("public override RoutePlanResult " + entry, StringComparison.Ordinal);
            int guard = recorder.IndexOf("LaidGuard(out rust)", at, StringComparison.Ordinal);
            int native = recorder.IndexOf("base.", at, StringComparison.Ordinal);
            Assert(at > 0 && guard > at && guard < native, "the laid guard comes before the native search in " + entry);
        }
    }

    // Suite 8 stairs-sit: the server sent "-" in both path fields for the walk to the car (one route: walk, car, walk), so
    // the copy stood while the server's Sim walked 16.7 m, then snapped into the car. The server's typed field now cuts the
    // route at its first vehicle path and sends the walk before it.
    [Test("CopyRoutePath.TheServerSendsTheWalkToTheCar")]
    private static void CopyRoutePathTheServerSendsTheWalkToTheCar()
    {
        string host = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int body = host.IndexOf("private static string RoutePathsDoors(Route route)", StringComparison.Ordinal);
        int end = host.IndexOf("private static void AppendPoint(", body, StringComparison.Ordinal);
        Assert(body > 0 && end > body, "RoutePathsDoors found");
        string doors = host.Substring(body, end - body);
        int cut = doors.IndexOf("type == PathType.VehiclePath && p > 0", StringComparison.Ordinal);
        Assert(cut > 0 && doors.IndexOf("paths = p;", cut, StringComparison.Ordinal) > cut
            && doors.IndexOf("if (!door && !toCar)", cut, StringComparison.Ordinal) > cut,
            "a vehicle path after a walk cuts the route there and the walk is sent, door or not");
        Assert(doors.IndexOf("sTypedOtherTypes++;", cut, StringComparison.Ordinal) > cut,
            "a route that starts in the car, or another path type, still sends nothing");
    }
}
