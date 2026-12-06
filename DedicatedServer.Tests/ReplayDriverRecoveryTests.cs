using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("ReplayDriverRecovery.RestoresSetupAndStateBeforeNextCall")]
    private static void ReplayDriverRecoveryRestoresSetupAndStateBeforeNextCall()
    {
        ReplaySetupCache setup = new();
        setup.Keep(7, "S", "1|S|7|9|11".Split('|'), "1|S|7|9|11");
        setup.Keep(7, "AS", "2|AS|7|4|5".Split('|'), "2|AS|7|4|5");
        ReplayStateCache states = new();
        states.Set(7, 9, 2083806798);
        List<string> result = ReplayDriverRecovery.Lines(7, "0|A|7|11|22|33|44|-2", setup, states, "3|R|7|9|2689084685|2112|11");
        Assert(result.SequenceEqual(new[] { "0|A|7|11|22|33|44|-2", "2|AS|7|4|5", "1|S|7|9|11",
            "0|E|7|9|2083806798", "3|R|7|9|2689084685|2112|11" }),
            "A replaced native lifetime needs seeds, actors and its accepted state before the next request, not acquire alone.");
        Assert(states.TryGet(7, out _, out uint state) && state == 2083806798,
            "Preparing recovery must preserve the server lifetime's state cache.");
    }

    [Test("ReplayDriverRecovery.DoesNotInventUnknownState")]
    private static void ReplayDriverRecoveryDoesNotInventUnknownState()
    {
        ReplayStateCache states = new();
        states.Set(8, 9, 99);
        List<string> result = ReplayDriverRecovery.Lines(7, "A", new(), states, "next");
        Assert(result.SequenceEqual(new[] { "A", "next" }), "Another driver's state must never initialize this lifetime.");
    }

    [Test("ReplayDriverRecovery.PreflightsBeforeNativeCallsAndKeepsBatchOrder")]
    private static void ReplayDriverRecoveryPreflightsBeforeNativeCallsAndKeepsBatchOrder()
    {
        string source = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int check = source.IndexOf("if (kind != \"X\" && !proxy.IsEventQueueValid(driver)", StringComparison.Ordinal);
        int call = source.IndexOf("result = proxy.RequestState(false, driver", StringComparison.Ordinal);
        Assert(check >= 0 && call > check, "The shared driver seam must detect an expired handle before RequestState counts a failure.");
        Assert(source.Contains("work.InsertRange(next, recovery);", StringComparison.Ordinal),
            "A replacement must precede later records already in the batch.");
        Assert(source.Contains("reresolved.ContainsKey(serverDriver)", StringComparison.Ordinal),
            "A repeatedly invalid replacement cannot create an unbounded recovery loop.");
    }
}
