// C# 2. Read-only sampling of one plain foot path, source-linked into the controller tests.
using System;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    internal static class FootRouteGeometry
    {
        internal const int MaxPoints = 64;
        private const float SampleSpacing = 2f;
        private const float EndpointTolerance = 0.49f; // leave headroom for field 9's two decimal places

        internal struct Point
        {
            internal readonly float X, Y, Z;
            internal Point(float x, float y, float z) { X = x; Y = y; Z = z; }
            internal bool Valid { get { return !VehicleTravel.IsOutOfWorldPosition(X, Y, Z); } }
            internal double Distance(Point other)
            {
                double x = X - other.X, y = Y - other.Y, z = Z - other.Z;
                return Math.Sqrt(x * x + y * y + z * z);
            }
        }

        internal delegate Point ReadPoint(float distance);

        // Field 9 starts at the first waypoint after the actor. Do not add an inferred destination
        // or stretch a short native path to the Rs goal. A rejected sample leaves the old field intact.
        internal static string Sample(float length, Point start, Point goal, ReadPoint read, out string outcome)
        {
            outcome = "outside budget";
            if (!(length >= SampleSpacing && length <= MaxPoints * SampleSpacing) || !start.Valid || !goal.Valid)
                return null;

            Point previous = read(0f);
            outcome = "start mismatch";
            if (!previous.Valid || previous.Distance(start) > EndpointTolerance)
                return null;

            int count = (int)Math.Ceiling(length / SampleSpacing);
            double travelled = 0;
            outcome = "discontinuous";
            StringBuilder field = new StringBuilder();
            CultureInfo c = CultureInfo.InvariantCulture;
            for (int i = 1; i <= count; i++)
            {
                Point next = read(i == count ? length : length * i / count);
                if (!next.Valid) return null;
                double step = previous.Distance(next);
                if (step > SampleSpacing + EndpointTolerance) return null;
                travelled += step;
                if (i > 1) field.Append(',');
                field.Append(next.X.ToString("F2", c)).Append(':').Append(next.Y.ToString("F2", c)).Append(':').Append(next.Z.ToString("F2", c));
                previous = next;
            }
            outcome = "end mismatch";
            if (previous.Distance(goal) > EndpointTolerance) return null;
            outcome = "short geometry";
            if (travelled < length * 0.95f) return null;
            outcome = "accepted";
            return field.ToString();
        }

        // A typed route's first walking path (field 17, path 0) whose segment ends stop short of the path's own end point:
        // the path sampled by distance as Sample does, then the end point itself, so the field reaches the door's start.
        // Shower, suite 10 (run 20261206-055605): the walk to the bathroom door (4 paths) went out as "-" and no client laid it.
        internal static string SamplePathToEnd(float length, Point start, Point end, ReadPoint read, out string outcome)
        {
            string field = Sample(length, start, end, read, out outcome);
            if (field == null)
                return null;
            CultureInfo c = CultureInfo.InvariantCulture;
            return field + "," + end.X.ToString("F2", c) + ":" + end.Y.ToString("F2", c) + ":" + end.Z.ToString("F2", c);
        }
    }
}
