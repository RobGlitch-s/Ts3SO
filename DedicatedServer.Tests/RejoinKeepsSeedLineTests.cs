using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// copy-flip-resend, suite 20261206-011727: two social_idle drivers (543659857, 547970534) read unseeded on every client
/// (remaps 2, seeded on the earlier mapping). The warm rejoin's history, sent while the seed copy was off, re-acquired
/// them; the client released the old mapping and its setup cache with the AS line; the server's copy-on resend did not
/// reach them again, and the resync's later remap replayed a setup with no seeds. A repeated acquire of the same server
/// driver now keeps its seed line.
/// </summary>
internal static partial class Program
{
    private const string RejoinFirstAcquire = "348545|A|547970534|7787005362824188496|47570707|0|6834743021799986593|-2";
    private const string RejoinHistoryAcquire = "0|A|547970534|7787005362824188496|47570707|0|6834743021799986593|-2";
    private const string RejoinSeedLine = "348546|AS|547970534|2866863329|2866862989";

    [Test("RejoinKeepsSeedLine.TheSameDriverIsRecognised")]
    private static void RejoinKeepsSeedLineTheSameDriverIsRecognised()
    {
        Assert(ReplaySetupCache.SameDriver(RejoinFirstAcquire, RejoinHistoryAcquire), "same driver, host and machine: the same server driver");
        Assert(!ReplaySetupCache.SameDriver(RejoinFirstAcquire, RejoinHistoryAcquire.Replace("6834743021799986593", "1")), "another machine on the handle");
        Assert(!ReplaySetupCache.SameDriver(RejoinFirstAcquire, RejoinHistoryAcquire.Replace("|7787005362824188496|", "|1|")), "another host");
        Assert(!ReplaySetupCache.SameDriver(null, RejoinHistoryAcquire), "no earlier acquire");
        Assert(!ReplaySetupCache.SameDriver(RejoinSeedLine, RejoinHistoryAcquire), "not an acquire line");
    }

    [Test("RejoinKeepsSeedLine.ARemapAfterTheRejoinReplaysTheSeeds")]
    private static void RejoinKeepsSeedLineARemapAfterTheRejoinReplaysTheSeeds()
    {
        var setup = new ReplaySetupCache();
        var states = new ReplayStateCache();
        const uint server = 547970534u;
        setup.Keep(server, "AS", RejoinSeedLine.Split('|'), RejoinSeedLine);
        string param = "348547|P|547970534|499670524|2752733175";
        setup.Keep(server, "P", param.Split('|'), param);
        Assert(setup.Seeds(server) == RejoinSeedLine, "the cached seed line");

        // The rejoin's history acquires it again (the copy off: no AS): what the A handler does for a known driver.
        string kept = ReplaySetupCache.SameDriver(RejoinFirstAcquire, RejoinHistoryAcquire) ? setup.Seeds(server) : null;
        setup.Forget(server); // ReleaseReplayDriver
        if (kept != null)
        {
            setup.Keep(server, "AS", kept.Split('|'), kept);
        }

        states.Set(server, 84696423u, 2368844905u);
        List<string> remap = ReplayDriverRecovery.Lines(server, RejoinHistoryAcquire, setup, states, null);
        Assert(remap.Count > 1 && remap[1] == RejoinSeedLine, "the resync's remap puts the seeds right after the acquire");
    }

    [Test("RejoinKeepsSeedLine.TheAcquireHandlerKeepsThem")]
    private static void RejoinKeepsSeedLineTheAcquireHandlerKeepsThem()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int at = main.IndexOf("string keptSeeds = ReplaySetupCache.SameDriver(previousAcquire, line) ? sReplaySetup.Seeds(serverDriver) : null;", StringComparison.Ordinal);
        Assert(at > 0, "the acquire handler reads the seed line before it releases a known driver");
        string after = main.Substring(at, 500);
        Assert(after.IndexOf("ReleaseReplayDriver(proxy, serverDriver, driver);", StringComparison.Ordinal)
            < after.IndexOf("sReplaySetup.Keep(serverDriver, \"AS\"", StringComparison.Ordinal),
            "and keeps it again after the release");
    }
}
