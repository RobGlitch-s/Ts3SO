// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types, NO System.IO.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // One path of a server walk as the Rs line's field 17 carries it (internal documentation, piece 6, part 1).
    // Type is the engine's path type number and Object the path's object id (a door's, a stair's, a vehicle's; 0 for
    // plain walking). The caller maps the engine's route into these; this file never sees an engine type.
    //
    // For Encode: path 0 gives Start, End and Points, the route's segment end points in order (x,y,z triplets, the
    // route's segments cover only its current path); a later path gives Start and End only. For Parse: Start is the first
    // point on the wire, Points every point after it and End the last. Marker: a vehicle leg sent with no points
    // ("type/object/-/-"); the copy never drives it.
    public sealed class RouteLeg
    {
        public uint Type;
        public ulong Object;
        public bool Marker;
        public double PortalX;
        public double PortalY;
        public double PortalZ;
        public double StartX;
        public double StartY;
        public double StartZ;
        public double EndX;
        public double EndY;
        public double EndZ;
        public double[] Points;
    }

    // The codec of Rs field 17, the typed paths: "type/object/portalX:Y:Z/x:y:z,x:y:z,..." per path, paths joined by
    // ';', or "-" with a reason. Shared by the server's encoder (ServerHostMain.RoutePathsForStream) and the follower
    // trace's parse (ServerHostMain.TraceWalk), so both are tested together (RouteLegsTests.cs). Pure and static.
    public static class RouteLegs
    {
        public const string None = "-";
        public const int MaxPoints = 96;      // the point cap, as RouteMaxTypedPoints was
        public const int MaxChars = 3200;     // the field's text cap, inside the carrier's line limit with the Rs fields
        public const double EndTolerance = 0.05; // path 0's segments must reach its own end point this close

        public const string WhyNone = "legs:none";       // no path at all
        public const string WhyMany = "legs:many";       // over MaxPoints points
        public const string WhyLong = "legs:long";       // over MaxChars characters
        public const string WhyUnmatched = "unmatched";  // path 0's segments never reach its end point
        public const string WhyParse = "parse";          // a path without four parts, or a bad type or object
        public const string WhyPoints = "points";        // a bad point list, or fewer than two points on a path

        // The field for legs, or None with why set (why is null when the field was made). Path 0 is its start and its
        // segment ends up to the first within EndTolerance of its end point (else unmatched); a later path is its start
        // and end point; a marker is "type/object/-/-". A field with more than MaxPoints points is legs:many.
        public static string Encode(IList<RouteLeg> legs, out string why)
        {
            if (legs == null || legs.Count == 0)
            {
                why = WhyNone;
                return None;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder text = new StringBuilder();
            int points = 0;
            for (int p = 0; p < legs.Count; p++)
            {
                RouteLeg leg = legs[p];
                if (leg == null)
                {
                    why = WhyParse;
                    return None;
                }

                if (p > 0)
                {
                    text.Append(';');
                }

                text.Append(leg.Type.ToString(c)).Append('/').Append(leg.Object.ToString("x", c)).Append('/');
                if (leg.Marker)
                {
                    text.Append("-/-");
                    continue;
                }

                Point(text, leg.PortalX, leg.PortalY, leg.PortalZ, c);
                text.Append('/');
                Point(text, leg.StartX, leg.StartY, leg.StartZ, c);
                points++;
                if (p == 0)
                {
                    bool reached = false;
                    double[] segments = leg.Points;
                    int count = segments == null ? 0 : segments.Length / 3;
                    for (int i = 0; i < count && !reached; i++)
                    {
                        double x = segments[i * 3];
                        double y = segments[i * 3 + 1];
                        double z = segments[i * 3 + 2];
                        text.Append(',');
                        Point(text, x, y, z, c);
                        points++;
                        reached = Distance3(x, y, z, leg.EndX, leg.EndY, leg.EndZ) < EndTolerance;
                    }

                    if (!reached)
                    {
                        why = WhyUnmatched;
                        return None;
                    }
                }
                else
                {
                    text.Append(',');
                    Point(text, leg.EndX, leg.EndY, leg.EndZ, c);
                    points++;
                }

                if (points > MaxPoints)
                {
                    why = WhyMany;
                    return None;
                }
            }

            if (text.Length > MaxChars)
            {
                why = WhyLong;
                return None;
            }

            why = null;
            return text.ToString();
        }

        // The legs in field, or null with why set (why is null when parsed). "-" and empty give null with WhyNone. A
        // marker ("type/object/-/-") has Marker set and no points; any other leg has its portal start and two points or
        // more.
        public static RouteLeg[] Parse(string field, out string why)
        {
            if (field == null || field.Length == 0 || field == None)
            {
                why = WhyNone;
                return null;
            }

            if (field.Length > MaxChars)
            {
                why = WhyLong;
                return null;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            string[] paths = field.Split(';');
            RouteLeg[] legs = new RouteLeg[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                string[] part = paths[i].Split('/');
                uint type;
                ulong objectId;
                if (part.Length != 4 || !uint.TryParse(part[0], NumberStyles.None, c, out type)
                    || !ulong.TryParse(part[1], NumberStyles.AllowHexSpecifier, c, out objectId))
                {
                    why = WhyParse;
                    return null;
                }

                RouteLeg leg = new RouteLeg();
                leg.Type = type;
                leg.Object = objectId;
                legs[i] = leg;
                if (part[2] == None && part[3] == None)
                {
                    leg.Marker = true;
                    continue;
                }

                double[] portal = ParsePoints(part[2]);
                double[] all = ParsePoints(part[3]);
                if (portal == null || portal.Length != 3 || all == null || all.Length < 6)
                {
                    why = WhyPoints;
                    return null;
                }

                leg.PortalX = portal[0];
                leg.PortalY = portal[1];
                leg.PortalZ = portal[2];
                leg.StartX = all[0];
                leg.StartY = all[1];
                leg.StartZ = all[2];
                leg.EndX = all[all.Length - 3];
                leg.EndY = all[all.Length - 2];
                leg.EndZ = all[all.Length - 1];
                leg.Points = new double[all.Length - 3];
                Array.Copy(all, 3, leg.Points, 0, leg.Points.Length);
            }

            why = null;
            return legs;
        }

        // The points the leg puts on the wire (its start and every point after it); 0 for a marker or null.
        public static int PointCount(RouteLeg leg)
        {
            if (leg == null || leg.Marker)
            {
                return 0;
            }

            return 1 + (leg.Points == null ? 0 : leg.Points.Length / 3);
        }

        // "x:y:z,x:y:z,..." as x,y,z triplets; null when any number is bad.
        private static double[] ParsePoints(string text)
        {
            if (text == null || text.Length == 0 || text == None)
            {
                return null;
            }

            string[] points = text.Split(',');
            double[] values = new double[points.Length * 3];
            for (int i = 0; i < points.Length; i++)
            {
                string[] axes = points[i].Split(':');
                if (axes.Length != 3)
                {
                    return null;
                }

                for (int a = 0; a < 3; a++)
                {
                    double value;
                    if (!double.TryParse(axes[a], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out value))
                    {
                        return null;
                    }

                    values[i * 3 + a] = value;
                }
            }

            return values;
        }

        private static void Point(StringBuilder text, double x, double y, double z, CultureInfo c)
        {
            text.Append(x.ToString("F2", c)).Append(':').Append(y.ToString("F2", c)).Append(':').Append(z.ToString("F2", c));
        }

        private static double Distance3(double x1, double y1, double z1, double x2, double y2, double z2)
        {
            double dx = x1 - x2;
            double dy = y1 - y2;
            double dz = z1 - z2;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}
