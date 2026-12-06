using System;
using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// RouteLegs, the Rs field 17 codec (internal documentation, piece 6, part 1): the server's encoding and the
/// copy's parse together. Spec tests 1 to 3.
/// </summary>
internal static partial class Program
{
    // Path type numbers as the server puts them on the wire (the engine's PathType values).
    private const uint RlWalk = 3328183143u;
    private const uint RlVehicle = 4027457938u;
    private const uint RlPortal = 1348865362u;
    private const uint RlTraversal = 1144997326u;

    private static RouteLeg RlPath(uint type, ulong obj, double sx, double sz, double ex, double ez, params double[] segmentsXz)
    {
        RouteLeg leg = new RouteLeg();
        leg.Type = type;
        leg.Object = obj;
        leg.PortalX = sx;
        leg.PortalY = 0.25;
        leg.PortalZ = sz;
        leg.StartX = sx;
        leg.StartY = 0.25;
        leg.StartZ = sz;
        leg.EndX = ex;
        leg.EndY = 0.25;
        leg.EndZ = ez;
        if (segmentsXz.Length > 0)
        {
            leg.Points = new double[segmentsXz.Length / 2 * 3];
            for (int i = 0; i < segmentsXz.Length / 2; i++)
            {
                leg.Points[i * 3] = segmentsXz[i * 2];
                leg.Points[i * 3 + 1] = 0.25;
                leg.Points[i * 3 + 2] = segmentsXz[i * 2 + 1];
            }
        }

        return leg;
    }

    private static RouteLeg RlMarker(uint type, ulong obj)
    {
        RouteLeg leg = new RouteLeg();
        leg.Type = type;
        leg.Object = obj;
        leg.Marker = true;
        return leg;
    }

    private static string RlRoundTrip(string name, List<RouteLeg> legs)
    {
        string field = RouteLegs.Encode(legs, out string? why);
        Assert(why == null && field != RouteLegs.None, name + ": encoded, not " + why);
        Assert(field.IndexOf('|') < 0, name + ": a field never holds '|': " + field);
        RouteLeg[] parsed = RouteLegs.Parse(field, out string? parseWhy);
        Assert(parseWhy == null && parsed != null && parsed.Length == legs.Count, name + ": parsed " + parseWhy);
        for (int i = 0; i < legs.Count; i++)
        {
            RouteLeg a = legs[i];
            RouteLeg b = parsed![i];
            Assert(a.Type == b.Type && a.Object == b.Object && a.Marker == b.Marker, name + ": leg " + i + " keeps its type and object");
            if (a.Marker)
            {
                Assert(b.Points == null && RouteLegs.PointCount(b) == 0, name + ": a marker has no points");
                continue;
            }

            Assert(Math.Abs(a.StartX - b.StartX) < 0.005 && Math.Abs(a.EndZ - b.EndZ) < 0.005
                && Math.Abs(a.PortalX - b.PortalX) < 0.005, name + ": leg " + i + " start, end and portal start");
        }

        string again = RouteLegs.Encode(parsed!, out string? whyAgain);
        Assert(whyAgain == null && again == field, name + ": the parse encodes to the same field: " + again);
        return field;
    }

    [Test("RouteLegs.RoundTripsEachMix")]
    private static void RouteLegsRoundTripsEachMix()
    {
        List<RouteLeg> walk = new List<RouteLeg> { RlPath(RlWalk, 0uL, 1.0, 2.0, 5.0, 2.0, 3.0, 2.0, 5.0, 2.0) };
        string field = RlRoundTrip("walking", walk);
        Assert(field == RlWalk + "/0/1.00:0.25:2.00/1.00:0.25:2.00,3.00:0.25:2.00,5.00:0.25:2.00", field);

        List<RouteLeg> door = new List<RouteLeg>
        {
            RlPath(RlWalk, 0uL, 1.0, 2.0, 4.0, 2.0, 4.0, 2.0),
            RlPath(RlPortal, 0xabcdef12uL, 4.0, 2.0, 5.0, 2.0),
            RlPath(RlWalk, 0uL, 5.0, 2.0, 8.0, 3.0),
        };
        field = RlRoundTrip("a door", door);
        Assert(field.Split(';').Length == 3 && field.Contains("/abcdef12/", StringComparison.Ordinal), field);

        List<RouteLeg> stair = new List<RouteLeg>
        {
            RlPath(RlWalk, 0uL, 1.0, 2.0, 3.0, 2.0, 3.0, 2.0),
            RlPath(RlPortal, 0x57a1e5uL, 3.0, 2.0, 3.0, 6.0),
        };
        RlRoundTrip("a stair", stair);

        List<RouteLeg> vehicle = new List<RouteLeg>
        {
            RlPath(RlWalk, 0uL, 1.0, 2.0, 2.0, 2.0, 2.0, 2.0),
            RlMarker(RlVehicle, 0xca7uL),
            RlPath(RlWalk, 0uL, 40.0, 41.0, 42.0, 41.0),
        };
        field = RlRoundTrip("a vehicle marker", vehicle);
        Assert(field.Contains(";" + RlVehicle + "/ca7/-/-;", StringComparison.Ordinal), "a vehicle is a marker with no points: " + field);

        List<RouteLeg> every = new List<RouteLeg>
        {
            RlPath(RlWalk, 0uL, 0.0, 0.0, 1.0, 0.0, 0.5, 0.0, 1.0, 0.0),
            RlPath(RlPortal, 0x10uL, 1.0, 0.0, 2.0, 0.0),
            RlPath(RlTraversal, 0x11uL, 2.0, 0.0, 3.0, 0.0),
            RlPath(RlPortal, 0x12uL, 3.0, 0.0, 3.0, 4.0),
            RlMarker(RlVehicle, 0x13uL),
            RlPath(RlWalk, 0uL, -12.5, -3.25, -14.0, -3.25),
        };
        RlRoundTrip("every type in a row", every);

        Assert(RouteLegs.Parse("-", out string? noneWhy) == null && noneWhy == RouteLegs.WhyNone, "- parses to none");
        Assert(RouteLegs.Parse("1/2/3", out string? badWhy) == null && badWhy == RouteLegs.WhyParse, "three parts: parse");
        Assert(RouteLegs.Parse("1/zz/0:0:0/0:0:0,1:0:0", out badWhy) == null && badWhy == RouteLegs.WhyParse, "a bad object: parse");
        Assert(RouteLegs.Parse("1/2/0:0:0/0:0:0", out badWhy) == null && badWhy == RouteLegs.WhyPoints, "one point: points");
        Assert(RouteLegs.Encode(new List<RouteLeg>(), out string? emptyWhy) == RouteLegs.None && emptyWhy == RouteLegs.WhyNone, "no legs");
    }

    [Test("RouteLegs.TheNinetySixPointCap")]
    private static void RouteLegsTheNinetySixPointCap()
    {
        // Path 0: its start and 95 segment ends, the last on its end point: exactly 96 points.
        double[] segments = new double[95 * 2];
        for (int i = 0; i < 95; i++)
        {
            segments[i * 2] = 1000.0 + i + 1;
            segments[i * 2 + 1] = -1000.0;
        }

        List<RouteLeg> legs = new List<RouteLeg> { RlPath(RlWalk, 0uL, 1000.0, -1000.0, 1095.0, -1000.0, segments) };
        string field = RouteLegs.Encode(legs, out string? why);
        Assert(why == null && field.Split(',').Length == 96, "exactly 96 points pass: " + why);
        Assert(field.IndexOf('|') < 0 && field.Length <= RouteLegs.MaxChars, "no '|' and inside the text cap");
        Assert(RouteLegs.Parse(field, out _)![0].Points!.Length == 95 * 3, "the parse keeps every point");

        legs.Add(RlPath(RlPortal, 0x10uL, 1095.0, -1000.0, 1096.0, -1000.0)); // two more points: 98
        Assert(RouteLegs.Encode(legs, out why) == RouteLegs.None && why == RouteLegs.WhyMany, "over the cap: legs:many, not " + why);

        legs.RemoveAt(1);
        legs.Add(RlMarker(RlVehicle, 0x13uL));
        Assert(RouteLegs.Encode(legs, out why) != RouteLegs.None && why == null, "a marker adds no point");
    }

    [Test("RouteLegs.RoundingAndAnUnmatchedPathZero")]
    private static void RouteLegsRoundingAndAnUnmatchedPathZero()
    {
        RouteLeg leg = RlPath(RlWalk, 0uL, 1.004, 2.996, 7.123456, 8.987654, 4.4449, 5.5551, 7.123456, 8.987654);
        string field = RouteLegs.Encode(new List<RouteLeg> { leg }, out string? why);
        Assert(why == null, "encoded");
        RouteLeg back = RouteLegs.Parse(field, out _)![0];
        Assert(Math.Abs(back.StartX - 1.004) <= 0.005 && Math.Abs(back.StartZ - 2.996) <= 0.005, "the start within 0.005 m");
        Assert(Math.Abs(back.Points![0] - 4.4449) <= 0.005 && Math.Abs(back.Points[2] - 5.5551) <= 0.005, "a segment within 0.005 m");
        Assert(Math.Abs(back.EndX - 7.123456) <= 0.005 && Math.Abs(back.EndZ - 8.987654) <= 0.005, "the end within 0.005 m");

        // Path 0's segments must reach its own end point (within 0.05 m) or the walk is unmatched, as today.
        RouteLeg shortLeg = RlPath(RlWalk, 0uL, 0.0, 0.0, 5.0, 0.0, 2.0, 0.0, 4.9, 0.0);
        Assert(RouteLegs.Encode(new List<RouteLeg> { shortLeg }, out why) == RouteLegs.None && why == RouteLegs.WhyUnmatched,
            "0.1 m short of its end: unmatched, not " + why);
        RouteLeg noSegments = RlPath(RlWalk, 0uL, 0.0, 0.0, 5.0, 0.0);
        Assert(RouteLegs.Encode(new List<RouteLeg> { noSegments }, out why) == RouteLegs.None && why == RouteLegs.WhyUnmatched,
            "no segments: unmatched");
        RouteLeg near = RlPath(RlWalk, 0uL, 0.0, 0.0, 5.0, 0.0, 2.0, 0.0, 4.96, 0.0, 9.0, 0.0);
        field = RouteLegs.Encode(new List<RouteLeg> { near }, out why);
        Assert(why == null && field.Split(',').Length == 3, "segments stop at the first within 0.05 m of the end: " + field);
    }
}
