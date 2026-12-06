using System;
using System.IO;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Suite 7 shower (run 20261206-021809, motion 024755): rung 2's reconcile resync rebuilt the shower's driver and entered
/// its Loop on a copy still in its Enter clip, with the Loop request in flight. The clip restarted, the exit ended 3.3 s
/// after the server's, and the late clip slid Pablo under the standing idle (three client-only slides on client 1,
/// "entered again" on client 3). Both resync paths now leave a driver the engine says is mid-request.
/// </summary>
internal static partial class Program
{
    [Test("ResyncInFlight.BothResyncPathsLeaveADriverMidRequest")]
    private static void ResyncInFlightBothResyncPathsLeaveADriverMidRequest()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        foreach (string method in new[] { "internal static bool ReconcileRunShell(ulong localSim, ulong serverId)",
                     "private static bool QueueResyncTxn(ulong localSim, ulong serverId)" })
        {
            int start = main.IndexOf(method, StringComparison.Ordinal);
            Assert(start > 0, method + " found");
            int lines = main.IndexOf("ReplayDriverRecovery.Lines(pair.Key, acquire, sReplaySetup, sReplayStates, null);", start, StringComparison.Ordinal);
            int skip = main.IndexOf("if (DriverMidRequest(pair.Key))", start, StringComparison.Ordinal);
            Assert(skip > start && lines > skip, method + ": the in-flight check comes before the rebuild's lines");
        }

        int rule = main.IndexOf("private static bool DriverMidRequest(uint serverDriver)", StringComparison.Ordinal);
        Assert(rule > 0, "one rule");
        string body = main.Substring(rule, 500);
        Assert(body.Contains("SimLinkShadow.NativeVersion < 16", StringComparison.Ordinal)
            && body.Contains("SacsRecorder.IsDriverQueueValid(local)", StringComparison.Ordinal)
            && body.Contains("return SimLinkShadow.HasNoPendingWork(local) == 0;", StringComparison.Ordinal),
            "the engine's own answer on the copy's driver: valid and with work pending; no timing, no state names");
        Assert(main.Contains("\"/resyncInFlight:\"", StringComparison.Ordinal), "counted in the reconcile report");
    }

    // Suite 8 stairs-sit (motion 043021, both clients): two resyncs 2.9 s apart each rebuilt Jennifer's walk driver,
    // unchanged on the server, and restarted its state ("entered again"). Rung 2 rebuilds only a driver whose native
    // handle expired; a live one has every line the stream sent, and no reconcile field compares a driver's state.
    [Test("ResyncInFlight.BothResyncPathsRebuildOnlyAnExpiredDriver")]
    private static void ResyncInFlightBothResyncPathsRebuildOnlyAnExpiredDriver()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        foreach (string method in new[] { "internal static bool ReconcileRunShell(ulong localSim, ulong serverId)",
                     "private static bool QueueResyncTxn(ulong localSim, ulong serverId)" })
        {
            int start = main.IndexOf(method, StringComparison.Ordinal);
            int lines = main.IndexOf("ReplayDriverRecovery.Lines(pair.Key, acquire, sReplaySetup, sReplayStates, null);", start, StringComparison.Ordinal);
            int live = main.IndexOf("if (DriverHandleLive(pair.Key))", start, StringComparison.Ordinal);
            Assert(start > 0 && live > start && lines > live, method + ": a live driver is left before the rebuild's lines");
        }

        int rule = main.IndexOf("private static bool DriverHandleLive(uint serverDriver)", StringComparison.Ordinal);
        Assert(rule > 0, "one rule");
        string body = main.Substring(rule, 300);
        Assert(body.Contains("sReplayDrivers.TryGetValue(serverDriver, out local) && local != 0u && SacsRecorder.IsDriverQueueValid(local)",
            StringComparison.Ordinal), "live: mapped to a local handle the engine still holds; no timing, no state names");
        Assert(main.Contains("\"/resyncLive:\"", StringComparison.Ordinal), "counted in the reconcile report");
    }
}
