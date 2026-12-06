// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types, NO System.IO.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // What lays a copy walk's route (RouteRecorder's laid path, at the RouteCtor seam). It can only put the server's path
    // down: a walking path, a door or stair, then the finish (replans off, the plan result Succeeded). It has no search.
    public interface ICopyRouteLayer
    {
        // A walking path through these points (x,y,z triplets, two points or more), after the paths laid so far.
        bool Walk(double[] points);

        // One of the server's door or stair paths, as the server's route had it, after the paths laid so far: its type
        // (PortalPathType or PortalTraversalPathType), the portal object (the server's id), its portal start position, and
        // its start and end. A door is laid as all of its paths, in order, so the copy's door leg holds what the engine's
        // door action walks (PortalRouteThroughAction.DoPortal walks the leg's paths; docs/design/copy-walk-door-handoff.md,
        // "What moves a Sim through a door").
        bool PortalPath(ulong portalObject, uint type, double[] portalStart, double[] start, double[] end);

        // Replans off and the plan result Succeeded, ending at the goal.
        bool Finish(double[] goal);

        // Why the last call returned false (no separator of the status).
        string Why { get; }
    }

    // Makes the copy's route and its layer. Called only when the server's path can be laid.
    public delegate ICopyRouteLayer CopyRouteMaker();

    // A copy walk's route from the server's path, with no search (docs/design/client-walks-without-search.md).
    //
    // The path is the Rs line's field 17 (the typed legs, RouteLegs) when it has one, else field 9 (the waypoints). The
    // copy's route starts at the copy: a straight walking leg to the path's start when the copy is off it. A walk with no
    // path makes no route at all: the walk track places the copy from the record, and the refusal is counted
    // (CopyAuthority's not-laid:<why>). Never a search, never a fallback to one.
    //
    // Unit tests: DedicatedServer.Tests/CopyRoutePathTests.cs.
    public static class CopyRoutePath
    {
        public const uint SimPathType = 3328183143u;            // PathType.SimPath
        public const uint PortalPathType = 1348865362u;         // PathType.PortalPath (doors and stairs)
        public const uint PortalTraversalPathType = 1144997326u; // PathType.PortalTraversalPath
        public const double JoinMetres = 0.05;   // the copy is on the path's first point: the route starts at the copy
        public const double SameMetres = 0.01;   // consecutive points this close are one point
        public const double LevelMetres = 0.5;   // a portal whose paths rise less than this stays on one level: a door

        public const string WhyNoPath = "no-path";     // neither field carries a path
        public const string WhyVehicle = "vehicle";    // a vehicle leg: the copy never drives (the attachment's leg)
        public const string WhyType = "type";          // a path type the copy cannot lay
        public const string WhyFar = "far";            // the copy is farther than the gap from the path's start
        public const string WhyOffGoal = "off-goal";   // the path ends away from the walk's goal
        public const string WhyHere = "here";          // the copy is at the goal: nothing to walk
        public const string WhyNoRoute = "no-route";   // the route could not be made
        public const string WhyRefused = "refused-";   // the engine refused a path; the layer's why follows

        private sealed class Piece
        {
            internal bool Portal;
            internal ulong Object;
            internal List<double> Points = new List<double>();   // a walk's points
            internal double[] Entry;                             // a portal's start on the server
            internal double[] End;                               // a portal's end on the server
            internal List<RouteLeg> Paths = new List<RouteLeg>(); // a portal's paths on the server, in order
        }

        // Lays the server's path for a copy at start walking to goal: true when laid (typed: from field 17). make is called
        // only when there is a path to lay. why is null when laid, else one of the Why* words (a refusal adds the layer's).
        // gapMetres bounds the copy's distance to a typed path's start (field 9 does not carry the server's start: its
        // points are the route's segment ends).
        public static bool Build(double[] start, double[] goal, string waypointField, string legsField, double goalTolerance,
            double gapMetres, CopyRouteMaker make, out string why, out bool typed)
        {
            typed = false;
            List<Piece> pieces;
            double[] last;
            string legsWhy;
            RouteLeg[] legs = RouteLegs.Parse(legsField, out legsWhy);
            if (legs != null)
            {
                typed = true;
                why = FromLegs(legs, out pieces, out last);
            }
            else
            {
                why = FromWaypoints(waypointField, out pieces, out last);
            }

            if (why != null)
            {
                return false;
            }

            if (Distance(last, goal) > goalTolerance)
            {
                why = WhyOffGoal;
                return false;
            }

            why = JoinStart(start, pieces, typed, gapMetres);
            if (why != null)
            {
                return false;
            }

            ICopyRouteLayer layer = make == null ? null : make();
            if (layer == null)
            {
                why = WhyNoRoute;
                return false;
            }

            double[] exit = null;
            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                bool laid = true;
                if (piece.Portal)
                {
                    for (int p = 0; p < piece.Paths.Count && laid; p++)
                    {
                        RouteLeg path = piece.Paths[p];
                        laid = layer.PortalPath(piece.Object, path.Type, new double[] { path.PortalX, path.PortalY, path.PortalZ },
                            new double[] { path.StartX, path.StartY, path.StartZ }, new double[] { path.EndX, path.EndY, path.EndZ });
                    }

                    exit = piece.End; // the server's door end: the next walking path starts there
                }
                else
                {
                    List<double> points = new List<double>(piece.Points);
                    if (exit != null)
                    {
                        // The walk after a door starts where the engine's door path ended.
                        points[0] = exit[0];
                        points[1] = exit[1];
                        points[2] = exit[2];
                        points = Deduped(points);
                    }

                    exit = null;
                    laid = points.Count < 6 || layer.Walk(points.ToArray());
                }

                if (!laid)
                {
                    why = WhyRefused + Word(layer.Why);
                    return false;
                }
            }

            if (!layer.Finish(goal))
            {
                why = WhyRefused + Word(layer.Why);
                return false;
            }

            return true;
        }

        // Field 17: each walking path its points, each run of portal paths on one object one portal. A vehicle marker after a
        // walk ends the walk there: the paths before it are the walk to the car, whose goal is the car; the car leg is the
        // attachment's. A route that starts with one is the car's (vehicle).
        private static string FromLegs(RouteLeg[] legs, out List<Piece> pieces, out double[] last)
        {
            pieces = new List<Piece>();
            last = null;
            for (int i = 0; i < legs.Length; i++)
            {
                RouteLeg leg = legs[i];
                if (leg.Marker)
                {
                    if (pieces.Count == 0)
                    {
                        return WhyVehicle;
                    }

                    break;
                }

                double[] legStart = new double[] { leg.StartX, leg.StartY, leg.StartZ };
                double[] legEnd = new double[] { leg.EndX, leg.EndY, leg.EndZ };
                if (leg.Type == SimPathType)
                {
                    Piece walk = new Piece();
                    walk.Points.AddRange(legStart);
                    if (leg.Points != null)
                    {
                        walk.Points.AddRange(leg.Points);
                    }

                    walk.Points = Deduped(walk.Points);
                    pieces.Add(walk);
                }
                else if (leg.Type == PortalPathType || leg.Type == PortalTraversalPathType)
                {
                    Piece previous = pieces.Count > 0 ? pieces[pieces.Count - 1] : null;
                    if (previous != null && previous.Portal && previous.Object == leg.Object)
                    {
                        previous.End = legEnd; // the same door's next path: laid after the first
                        previous.Paths.Add(leg);
                    }
                    else
                    {
                        Piece portal = new Piece();
                        portal.Portal = true;
                        portal.Object = leg.Object;
                        portal.Entry = legStart;
                        portal.End = legEnd;
                        portal.Paths.Add(leg);
                        pieces.Add(portal);
                    }
                }
                else
                {
                    return WhyType;
                }

                last = legEnd;
            }

            pieces = DoorsAsWalks(pieces);
            return pieces.Count == 0 ? WhyNoPath : null;
        }

        // A door (a portal whose server paths stay on one level) is laid as walking points along the server's door paths,
        // joined to the walks either side, so the copy walks through it in one walking leg that the walk track places and
        // faces from the record, its window open. The copy's own door legs were the last place its native follower moved
        // and turned it: suite 13 (run 20261206-105604) burnt-floor, dj-booth and carry-paper turned 60 to 180 degrees and
        // reversed at door-leg boundaries while the server's Sim walked straight on
        // (docs/design/copy-walk-door-handoff.md, "Door legs from the record"). A stair keeps its portal paths: its climb is
        // the climb lines', and the copy's stair leg runs natively (WalkTrack.NativePortalLeg).
        private static List<Piece> DoorsAsWalks(List<Piece> pieces)
        {
            List<Piece> result = new List<Piece>(pieces.Count);
            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                if (piece.Portal && OneLevel(piece))
                {
                    Piece walk = new Piece();
                    for (int p = 0; p < piece.Paths.Count; p++)
                    {
                        RouteLeg path = piece.Paths[p];
                        walk.Points.Add(path.StartX);
                        walk.Points.Add(path.StartY);
                        walk.Points.Add(path.StartZ);
                        walk.Points.Add(path.EndX);
                        walk.Points.Add(path.EndY);
                        walk.Points.Add(path.EndZ);
                    }

                    piece = walk;
                }

                Piece previous = result.Count > 0 ? result[result.Count - 1] : null;
                if (!piece.Portal && previous != null && !previous.Portal)
                {
                    previous.Points.AddRange(piece.Points);
                    previous.Points = Deduped(previous.Points);
                }
                else
                {
                    if (!piece.Portal)
                    {
                        piece.Points = Deduped(piece.Points);
                    }

                    result.Add(piece);
                }
            }

            return result;
        }

        // Every path of the portal starts and ends within LevelMetres of the portal's entry height.
        private static bool OneLevel(Piece portal)
        {
            double y = portal.Entry[1];
            for (int p = 0; p < portal.Paths.Count; p++)
            {
                RouteLeg path = portal.Paths[p];
                if (Math.Abs(path.StartY - y) >= LevelMetres || Math.Abs(path.EndY - y) >= LevelMetres)
                {
                    return false;
                }
            }

            return true;
        }

        // How many paths the server's route had at this Rs (field 17), up to a vehicle marker: the server walks one leg
        // per path, so this is its legs left with the current one. -1 when the field carries none.
        public static int PathsLeft(string legsField)
        {
            string why;
            RouteLeg[] legs = RouteLegs.Parse(legsField, out why);
            if (legs == null)
            {
                return -1;
            }

            int count = 0;
            for (int i = 0; i < legs.Length && !legs[i].Marker; i++)
            {
                count++;
            }

            return count;
        }

        // Field 9: one walking path through the waypoints.
        private static string FromWaypoints(string field, out List<Piece> pieces, out double[] last)
        {
            pieces = new List<Piece>();
            last = null;
            double[] points = ParsePoints(field);
            if (points == null || points.Length < 3)
            {
                return WhyNoPath;
            }

            Piece walk = new Piece();
            walk.Points.AddRange(points);
            walk.Points = Deduped(walk.Points);
            pieces.Add(walk);
            last = new double[] { points[points.Length - 3], points[points.Length - 2], points[points.Length - 1] };
            return null;
        }

        // The route starts at the copy: on a walk's first point, that point is the copy's; off it, a straight leg to it
        // (only within the gap on a typed path, whose start is the server's). Nothing to walk: here.
        private static string JoinStart(double[] start, List<Piece> pieces, bool typed, double gapMetres)
        {
            Piece first = pieces[0];
            double[] firstPoint = first.Portal ? first.Entry : new double[] { first.Points[0], first.Points[1], first.Points[2] };
            double gap = Distance(start, firstPoint);
            if (typed && gap > gapMetres)
            {
                return WhyFar;
            }

            if (first.Portal)
            {
                if (gap >= JoinMetres)
                {
                    Piece walk = new Piece();
                    walk.Points.AddRange(start);
                    walk.Points.AddRange(firstPoint);
                    pieces.Insert(0, walk);
                }
            }
            else if (gap < JoinMetres)
            {
                first.Points[0] = start[0];
                first.Points[1] = start[1];
                first.Points[2] = start[2];
                first.Points = Deduped(first.Points);
            }
            else
            {
                first.Points.InsertRange(0, start);
            }

            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].Portal || pieces[i].Points.Count >= 6)
                {
                    return null;
                }
            }

            return WhyHere;
        }

        // The points with consecutive repeats (closer than SameMetres) dropped.
        private static List<double> Deduped(List<double> points)
        {
            List<double> kept = new List<double>(points.Count);
            for (int i = 0; i + 2 < points.Count; i += 3)
            {
                int n = kept.Count;
                if (n >= 3 && Distance3(kept[n - 3], kept[n - 2], kept[n - 1], points[i], points[i + 1], points[i + 2]) < SameMetres)
                {
                    continue;
                }

                kept.Add(points[i]);
                kept.Add(points[i + 1]);
                kept.Add(points[i + 2]);
            }

            return kept;
        }

        // Field 9 ("x:y:z,x:y:z,...") as x,y,z triplets; null when absent ("-") or any number is bad.
        public static double[] ParsePoints(string field)
        {
            if (field == null || field.Length == 0 || field == RouteLegs.None)
            {
                return null;
            }

            string[] points = field.Split(',');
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
                    if (!double.TryParse(axes[a], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                    {
                        return null;
                    }

                    values[i * 3 + a] = value;
                }
            }

            return values;
        }

        // A refusal as one status word: letters, digits and '-' only, at most 40 characters; "?" when empty.
        internal static string Word(string text)
        {
            if (text == null || text.Length == 0)
            {
                return "?";
            }

            char[] chars = new char[Math.Min(text.Length, 40)];
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = text[i];
                chars[i] = char.IsLetterOrDigit(ch) || ch == '-' ? ch : '-';
            }

            return new string(chars);
        }

        private static double Distance(double[] a, double[] b)
        {
            return Distance3(a[0], a[1], a[2], b[0], b[1], b[2]);
        }

        private static double Distance3(double ax, double ay, double az, double bx, double by, double bz)
        {
            double dx = ax - bx;
            double dy = ay - by;
            double dz = az - bz;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}
