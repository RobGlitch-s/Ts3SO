using System;
using System.IO;

namespace SimsOnline.DedicatedServer.Tests;

// Suite 9 (20261206-054136, no fork): the server pushed GoHome on Gunther, player 3's claimed Sim, at High priority and
// he stood 459 m from his start. The fork's H1 makes a claimed household selectable; without it the go-home gate swap
// (MakeSimGoHomeInCarOrBoat) holds them, and it now goes in with the insert-gate swap, not only under kMethodSwap.
internal static partial class Program
{
    [Test("MethodSwap.NoForkGoHomeGateGoesInWithTheInsertGate")]
    private static void MethodSwapNoForkGoHomeGateGoesInWithTheInsertGate()
    {
        string swap = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "MethodSwap.cs"));
        int gate = swap.IndexOf("if (Initializer.InsertGateSwapWanted)", StringComparison.Ordinal);
        int noFork = swap.IndexOf("if (!ForkPresent())", gate, StringComparison.Ordinal);
        int install = swap.IndexOf("sGoHomeStatus = InstallGoHome();", noFork, StringComparison.Ordinal);
        int ran = swap.IndexOf("InstallRan = true;", gate, StringComparison.Ordinal);
        Assert(gate > 0 && noFork > gate && install > noFork && ran > install,
            "Without the fork, under the insert-gate switch, before Install settles");

        int spike = swap.IndexOf("if (!Wanted())", ran, StringComparison.Ordinal);
        int once = swap.IndexOf("if (sGoHomeStatus == \"off\")", spike, StringComparison.Ordinal);
        Assert(spike > 0 && once > spike && swap.IndexOf("sGoHomeStatus = InstallGoHome();", once, StringComparison.Ordinal) > once,
            "The kMethodSwap path never swaps it a second time");

        int present = swap.IndexOf("private static bool ForkPresent()", StringComparison.Ordinal);
        Assert(present > 0 && swap.IndexOf("asm.GetType(\"SimsOnline.Hooks.AuthorityHook\", false) != null", present, StringComparison.Ordinal) > present,
            "The fork is told by its AuthorityHook, as the other no-fork swaps do");
    }
}
