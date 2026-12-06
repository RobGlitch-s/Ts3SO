#if OMO_FORK_HOOKS
using SimsOnline.Hooks;
#endif

namespace SimsOnline.DedicatedServer.Tests;

// Suite 8, client 3 (2026-12-06): the game's daily stuck check (LotManager.RunStuckCheckHelper) searched routes for a
// wild horse copy for 7.1 s on a client's simulator thread. On a client the stuck check, and the reset it ends in, is
// the server's for every Sim: the fork asks AuthorityHook.SkipStuckCheck at the top of RunStuckCheck.
internal static partial class Program
{
#if OMO_FORK_HOOKS
    [Test("AuthorityHook.StuckCheckIsTheServersOnAnEnforcingClient")]
    private static void AuthorityHookStuckCheckIsTheServersOnAnEnforcingClient()
    {
        AuthorityHook.SetOwnedSims(new ulong[] { 17 });
        try
        {
            AuthorityHook.SetMode(AuthorityHook.ModeOff);
            Assert(!AuthorityHook.SkipStuckCheck(42), "Off (the server, a solo game): the game's own stuck check runs.");
            AuthorityHook.SetMode(AuthorityHook.ModeObserve);
            long skipped = AuthorityHook.StuckCheckSkipped;
            Assert(!AuthorityHook.SkipStuckCheck(42) && AuthorityHook.StuckCheckSkipped == skipped + 1,
                "Observe: it runs and is counted as one Enforce would skip.");
            AuthorityHook.SetMode(AuthorityHook.ModeEnforce);
            Assert(AuthorityHook.SkipStuckCheck(42) && AuthorityHook.LastStuckCheckSkipped == 42,
                "Enforce: a copy the server owns is the server's to check.");
            Assert(AuthorityHook.SkipStuckCheck(17), "Enforce: the client's own Sim too (no owned exemption, as for autonomy).");
            AuthorityHook.GateStuckCheck = false;
            Assert(!AuthorityHook.SkipStuckCheck(42), "With the gate switched off the game's own check runs.");
        }
        finally
        {
            AuthorityHook.GateStuckCheck = true;
            AuthorityHook.SetOwnedSims(new ulong[0]);
            AuthorityHook.SetMode(AuthorityHook.ModeOff);
        }
    }
#endif

    [Test("AuthorityHook.TheStuckCheckGateSliceAsksTheHookFirst")]
    private static void AuthorityHookTheStuckCheckGateSliceAsksTheHookFirst()
    {
        string root = SolutionRoot();
        string overlayPath = Path.Combine(root, "scratch", "g02_overlay.py");
        if (!File.Exists(overlayPath))
            throw Skipped("fork overlay script excluded in public mirror");
        string overlay = File.ReadAllText(overlayPath);
        int slice = overlay.IndexOf("\"stuck-check-gate\",", StringComparison.Ordinal);
        Assert(slice > 0 && overlay.IndexOf("(\"Sims3.Gameplay.Core/LotManager.cs\", [(STUCK_CHECK, STUCK_CHECK_PATCH)])", slice, StringComparison.Ordinal) > slice,
            "The overlay has the stuck-check slice on LotManager.");
        int patch = overlay.IndexOf("STUCK_CHECK_PATCH = (", StringComparison.Ordinal);
        Assert(patch > 0 && overlay.IndexOf("AuthorityHook.SkipStuckCheck(sim.ObjectId.Value)", patch, StringComparison.Ordinal) > patch
            && overlay.IndexOf(") + STUCK_CHECK", patch, StringComparison.Ordinal) > patch,
            "The gate is asked before the check reads the Sim's lot and position.");
        string noFork = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "NoForkAuthorityHook.cs"));
        Assert(noFork.Contains("public static bool SkipStuckCheck(ulong simObjectId)", StringComparison.Ordinal)
            && noFork.Contains("\";stuckCheckSkipped=\" + StuckCheckSkipped", StringComparison.Ordinal),
            "The no-fork copy carries the gate and its counters (scripts/nofork_hook_sync.py).");
    }

    // A no-fork client (the friend kits) runs the stock stuck check: MethodSwap puts the same gate in front of it.
    [Test("MethodSwap.NoForkStuckCheckAsksTheSameGate")]
    private static void MethodSwapNoForkStuckCheckAsksTheSameGate()
    {
        string root = SolutionRoot();
        string swap = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "MethodSwap.cs"));
        int install = swap.IndexOf("sInsertStatus = InstallInsertGate();", StringComparison.Ordinal);
        Assert(install > 0 && swap.IndexOf("sStuckStatus = InstallStuckCheck();", install, StringComparison.Ordinal) - install < 120,
            "Installed with the insert-gate swap, under its switch.");
        int body = swap.IndexOf("private static string InstallStuckCheck()", StringComparison.Ordinal);
        int end = swap.IndexOf("private static string InstallLoopIdle()", body, StringComparison.Ordinal);
        Assert(body > 0 && end > body, "InstallStuckCheck found");
        string installer = swap.Substring(body, end - body);
        Assert(installer.Contains("asm.GetType(\"SimsOnline.Hooks.AuthorityHook\", false) != null", StringComparison.Ordinal)
            && installer.Contains("return \"skipped:fork\";", StringComparison.Ordinal),
            "Not installed beside the fork, whose own gate is inside the method.");
        Assert(installer.Contains("GetNestedType(\"RunStuckCheckHelper\"", StringComparison.Ordinal)
            && installer.Contains("GetMethod(\"RunStuckCheck\", hidden, null, parameters, null)", StringComparison.Ordinal)
            && installer.Contains("RuntimeMethodWord(target) != 0", StringComparison.Ordinal),
            "The stuck check itself, swapped only while no caller has resolved it.");
        int shape = swap.IndexOf("public sealed class StuckCheckShape", StringComparison.Ordinal);
        int gate = swap.IndexOf("NoForkAuthorityHook.SkipStuckCheck(sim.ObjectId.Value)", shape, StringComparison.Ordinal);
        int original = swap.IndexOf("Stub(sim);", shape, StringComparison.Ordinal);
        Assert(shape > 0 && gate > shape && original > gate, "The hook asks the fork's gate first, then runs the game's check.");
        Assert(swap.Contains("+ \",stuckSwap=\" + sStuckStatus", StringComparison.Ordinal), "The swap's status is reported.");
    }
}
