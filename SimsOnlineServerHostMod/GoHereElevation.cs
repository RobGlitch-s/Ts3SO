// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests (Linked\GoHereElevation.cs).
// NO var, NO LINQ, NO lambdas, NO auto-properties, NO engine types.
using System;

namespace SimsOnlineServerHost
{
    internal struct GoHereSurfaceProbe
    {
        public float DestinationY;
        public float TerrainY;
        public float BridgeTerrainY;
        public bool HasLotLocation;
        public int Level;
        public bool HasLevelHeight;
        public float LevelHeight;
        public bool IsDeckFoundation;
        public bool HasSolidFloor;
        public bool IsOnPlatform;
    }

    internal static class GoHereElevation
    {
        internal const float SurfaceTolerance = 0.5f;
        internal const float MaxDeckFoundationHeight = 2.5f;

        internal static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        internal static bool ShouldPreserveSurfaceElevation(GoHereSurfaceProbe probe)
        {
            if (!IsFinite(probe.DestinationY))
            {
                return false;
            }

            if (IsFinite(probe.TerrainY) && Math.Abs(probe.DestinationY - probe.TerrainY) <= SurfaceTolerance)
            {
                return true;
            }

            if (IsFinite(probe.BridgeTerrainY) && Math.Abs(probe.DestinationY - probe.BridgeTerrainY) <= SurfaceTolerance)
            {
                return true;
            }

            if (probe.IsOnPlatform)
            {
                return true;
            }

            if (probe.HasLotLocation)
            {
                if (probe.HasLevelHeight && IsFinite(probe.LevelHeight)
                    && Math.Abs(probe.DestinationY - probe.LevelHeight) <= SurfaceTolerance)
                {
                    return true;
                }

                if (probe.IsDeckFoundation || (!probe.HasLevelHeight && probe.HasSolidFloor))
                {
                    float referenceGroundY = IsFinite(probe.TerrainY)
                        ? probe.TerrainY
                        : (IsFinite(probe.BridgeTerrainY) ? probe.BridgeTerrainY : float.NaN);
                    if (IsFinite(referenceGroundY)
                        && probe.DestinationY >= referenceGroundY - SurfaceTolerance
                        && probe.DestinationY <= referenceGroundY + MaxDeckFoundationHeight)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal static float ResolveDestinationY(GoHereSurfaceProbe probe)
        {
            float fallbackGroundY = IsFinite(probe.BridgeTerrainY)
                ? probe.BridgeTerrainY
                : (IsFinite(probe.TerrainY) ? probe.TerrainY : float.NaN);

            if (!IsFinite(probe.DestinationY))
            {
                return IsFinite(fallbackGroundY) ? fallbackGroundY : 0f;
            }

            if (ShouldPreserveSurfaceElevation(probe))
            {
                return probe.DestinationY;
            }

            return IsFinite(fallbackGroundY) ? fallbackGroundY : probe.DestinationY;
        }
    }
}
