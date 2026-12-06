using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// RouteReleaseGate: a copy's held lines are released only once the engine's route body on it has ended.
/// </summary>
internal static partial class Program
{
    [Test("RouteReleaseGate.AReturnedRouteReleasesAtOnce")]
    private static void RouteReleaseGateAReturnedRouteReleasesAtOnce()
    {
        RouteReleaseGate gate = new RouteReleaseGate();
        Assert(gate.Ask(CopySim, false), "The runner returned and the engine is not routing: release now, as before.");
        Assert(gate.Count == 0 && !gate.Waiting(CopySim), "Nothing waits.");
    }

    [Test("RouteReleaseGate.AWalkGivenUpWaitsForItsRouteBody")]
    private static void RouteReleaseGateAWalkGivenUpWaitsForItsRouteBody()
    {
        RouteReleaseGate gate = new RouteReleaseGate();
        Assert(!gate.Ask(CopySim, true), "The module gave the walk up but the route body is alive: no clip may start on it.");
        Assert(gate.Waiting(CopySim), "The copy still holds its lines, so later lines keep joining them.");
        Assert(!gate.Ask(CopySim, true) && gate.Count == 1, "Asked again: still waiting, one entry.");
        Assert(!gate.Due(CopySim, true), "Not while the engine routes, however often the sweep asks.");
        Assert(gate.Due(CopySim, false), "The route body ended: release now.");
        Assert(!gate.Due(CopySim, false) && !gate.Waiting(CopySim), "Exactly once.");
        Assert(gate.Describe() == "waiting:0+deferred:1+releasedLater:1", gate.Describe());
    }

    [Test("RouteReleaseGate.ALaterOrdinaryReleaseClearsTheWait")]
    private static void RouteReleaseGateALaterOrdinaryReleaseClearsTheWait()
    {
        RouteReleaseGate gate = new RouteReleaseGate();
        Assert(!gate.Ask(CopySim, true), "Waiting.");
        Assert(gate.Ask(CopySim, false), "A release asked after the route ended goes through.");
        Assert(!gate.Waiting(CopySim) && !gate.Due(CopySim, false), "And the sweep has nothing left to release.");
    }
}
