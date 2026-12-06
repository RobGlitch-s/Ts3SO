using System;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>Pure elevation resolution tests for GoHere destinations (terrain vs foundation/upper floor/platform/bridge).</summary>
internal static partial class Program
{
    [Test("GoHereElevation.PreservesDeckFoundationAndUpperStoryAndPlatform")]
    private static void GoHereElevationPreservesDeckFoundationAndUpperStoryAndPlatform()
    {
        // Deck foundation at terrainY + 0.68m when GetLevelHeight reports foundation top.
        GoHereSurfaceProbe foundationLevel = new GoHereSurfaceProbe
        {
            DestinationY = 61.18f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            Level = 1,
            HasLevelHeight = true,
            LevelHeight = 61.18f,
            IsDeckFoundation = true,
            HasSolidFloor = true,
            IsOnPlatform = false
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(foundationLevel),
            "Deck foundation matching level height must be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(foundationLevel) - 61.18f) < 1e-5f,
            "Deck foundation destination Y must stay 61.18m instead of snapping to 60.5m.");

        // Deck foundation at terrainY + 0.68m even when GetLevelHeight returns terrain height (0-level probe).
        GoHereSurfaceProbe foundationFlagOnly = new GoHereSurfaceProbe
        {
            DestinationY = 61.18f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            Level = 0,
            HasLevelHeight = true,
            LevelHeight = 60.5f,
            IsDeckFoundation = true,
            HasSolidFloor = true,
            IsOnPlatform = false
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(foundationFlagOnly),
            "Deck foundation within deck height bounds must be preserved even if level height reports terrainY.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(foundationFlagOnly) - 61.18f) < 1e-5f,
            "Deck foundation Y must remain 61.18m.");

        // Upper story at terrainY + 3.0m.
        GoHereSurfaceProbe upperStory = new GoHereSurfaceProbe
        {
            DestinationY = 63.5f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            Level = 1,
            HasLevelHeight = true,
            LevelHeight = 63.5f,
            IsDeckFoundation = false,
            HasSolidFloor = true,
            IsOnPlatform = false
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(upperStory),
            "Upper story destination matching level height must be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(upperStory) - 63.5f) < 1e-5f,
            "Upper story destination Y must stay 63.5m.");

        // Basement level (-1) at terrainY - 3.0m.
        GoHereSurfaceProbe basement = new GoHereSurfaceProbe
        {
            DestinationY = 57.5f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            Level = -1,
            HasLevelHeight = true,
            LevelHeight = 57.5f,
            IsDeckFoundation = false,
            HasSolidFloor = true,
            IsOnPlatform = false
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(basement),
            "Basement destination matching level -1 height must be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(basement) - 57.5f) < 1e-5f,
            "Basement destination Y must stay 57.5m.");

        // Platform (e.g., raised platform on a deck foundation).
        GoHereSurfaceProbe platform = new GoHereSurfaceProbe
        {
            DestinationY = 61.37f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            Level = 1,
            HasLevelHeight = true,
            LevelHeight = 61.18f,
            IsDeckFoundation = true,
            HasSolidFloor = true,
            IsOnPlatform = true
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(platform),
            "Platform destination must be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(platform) - 61.37f) < 1e-5f,
            "Platform destination Y must remain 61.37m.");

        // Bridge surface elevated above riverbed terrain.
        GoHereSurfaceProbe bridge = new GoHereSurfaceProbe
        {
            DestinationY = 64.0f,
            TerrainY = 58.0f,
            BridgeTerrainY = 64.0f,
            HasLotLocation = false,
            IsOnPlatform = false
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(bridge),
            "Bridge destination matching bridge terrain height must be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(bridge) - 64.0f) < 1e-5f,
            "Bridge destination Y must stay 64.0m.");
    }

    [Test("GoHereElevation.SnapsUngroundedAndRespectsTerrainTolerance")]
    private static void GoHereElevationSnapsUngroundedAndRespectsTerrainTolerance()
    {
        // Ungrounded off-lot synthetic y=0 over 60.5m terrain must snap to 60.5m.
        GoHereSurfaceProbe offLotSynthetic = new GoHereSurfaceProbe
        {
            DestinationY = 0f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = false,
            IsOnPlatform = false
        };
        Assert(!GoHereElevation.ShouldPreserveSurfaceElevation(offLotSynthetic),
            "Off-lot synthetic y=0 over 60.5m terrain must not be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(offLotSynthetic) - 60.5f) < 1e-5f,
            "Off-lot synthetic y=0 must snap to 60.5m terrain height.");

        // Ungrounded synthetic y=0 on a lot that has a deck foundation at 60.5m terrain must still snap, not keep 0f.
        GoHereSurfaceProbe onLotSynthetic = new GoHereSurfaceProbe
        {
            DestinationY = 0f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            Level = 0,
            HasLevelHeight = true,
            LevelHeight = 60.5f,
            IsDeckFoundation = true,
            HasSolidFloor = true,
            IsOnPlatform = false
        };
        Assert(!GoHereElevation.ShouldPreserveSurfaceElevation(onLotSynthetic),
            "Synthetic y=0 over 60.5m lot with foundation must not falsely preserve 0m.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(onLotSynthetic) - 60.5f) < 1e-5f,
            "Synthetic y=0 on elevated lot must snap to 60.5m.");

        // Ungrounded synthetic y=0 over a bridge snaps to bridge surface height.
        GoHereSurfaceProbe syntheticOverBridge = new GoHereSurfaceProbe
        {
            DestinationY = 0f,
            TerrainY = 58.0f,
            BridgeTerrainY = 64.0f,
            HasLotLocation = false,
            IsOnPlatform = false
        };
        Assert(!GoHereElevation.ShouldPreserveSurfaceElevation(syntheticOverBridge),
            "Synthetic y=0 over bridge must not be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(syntheticOverBridge) - 64.0f) < 1e-5f,
            "Synthetic y=0 over bridge must snap to bridge height 64.0m.");

        // Clicked terrain within 0.5m tolerance preserves exact destination Y.
        GoHereSurfaceProbe withinTolerance = new GoHereSurfaceProbe
        {
            DestinationY = 60.95f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = false,
            IsOnPlatform = false
        };
        Assert(GoHereElevation.ShouldPreserveSurfaceElevation(withinTolerance),
            "Clicked terrain within 0.5m tolerance must be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(withinTolerance) - 60.95f) < 1e-5f,
            "Clicked terrain within tolerance must remain byte-identical.");

        // Bogus elevated coordinate off-lot (outside 0.5m, no platform/lot) snaps to terrain.
        GoHereSurfaceProbe offLotBogus = new GoHereSurfaceProbe
        {
            DestinationY = 70.0f,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = false,
            IsOnPlatform = false
        };
        Assert(!GoHereElevation.ShouldPreserveSurfaceElevation(offLotBogus),
            "Floating off-lot destination must not be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(offLotBogus) - 60.5f) < 1e-5f,
            "Floating off-lot destination must snap to terrain.");
    }

    [Test("GoHereElevation.HandlesInvalidAndNonFiniteInputsSafely")]
    private static void GoHereElevationHandlesInvalidAndNonFiniteInputsSafely()
    {
        // NaN destination Y repairs to finite terrain Y.
        GoHereSurfaceProbe nanDest = new GoHereSurfaceProbe
        {
            DestinationY = float.NaN,
            TerrainY = 60.5f,
            BridgeTerrainY = 60.5f,
            HasLotLocation = true,
            IsOnPlatform = true
        };
        Assert(!GoHereElevation.ShouldPreserveSurfaceElevation(nanDest),
            "NaN destination Y must never be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(nanDest) - 60.5f) < 1e-5f,
            "NaN destination Y must fall back to finite terrain Y.");

        // Infinity destination Y repairs to finite bridge/terrain Y.
        GoHereSurfaceProbe infDest = new GoHereSurfaceProbe
        {
            DestinationY = float.PositiveInfinity,
            TerrainY = float.NaN,
            BridgeTerrainY = 42.0f,
            HasLotLocation = false
        };
        Assert(!GoHereElevation.ShouldPreserveSurfaceElevation(infDest),
            "Infinity destination Y must never be preserved.");
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(infDest) - 42.0f) < 1e-5f,
            "Infinity destination Y must fall back to finite bridge terrain Y.");

        // Non-finite terrain Y must not overwrite a finite destination Y.
        GoHereSurfaceProbe nanTerrain = new GoHereSurfaceProbe
        {
            DestinationY = 61.18f,
            TerrainY = float.NaN,
            BridgeTerrainY = float.NegativeInfinity,
            HasLotLocation = false
        };
        Assert(Math.Abs(GoHereElevation.ResolveDestinationY(nanTerrain) - 61.18f) < 1e-5f,
            "Non-finite terrain Y must never overwrite finite destination Y.");

        // Both non-finite returns 0f rather than propagating NaN/Infinity.
        GoHereSurfaceProbe bothInvalid = new GoHereSurfaceProbe
        {
            DestinationY = float.NaN,
            TerrainY = float.NaN,
            BridgeTerrainY = float.NaN,
            HasLotLocation = false
        };
        Assert(GoHereElevation.ResolveDestinationY(bothInvalid) == 0f,
            "All non-finite probe must resolve safely to 0f.");
    }
}
