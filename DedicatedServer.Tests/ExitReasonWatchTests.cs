namespace SimsOnline.DedicatedServer.Tests;

// The exit-reason watch (2026-12-06, docs/design/copy-walk-stair-ends.md): a copy carried ExitReason.Default after the
// car's get-out and the stair action cancelled its walk. Sim's three exit-reason writers are swapped for observing
// hooks that note a watched Sim's changes with their callers, then run the game's own method.
internal static partial class Program
{
    [Test("MethodSwap.ExitReasonWatchObservesAllThreeWritersAndChangesNothing")]
    private static void MethodSwapExitReasonWatchObservesAllThreeWritersAndChangesNothing()
    {
        string root = SolutionRoot();
        string swap = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "MethodSwap.cs"));
        string initializer = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Initializer.cs"));
        string builder = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Sims3PackageBuilder.cs"));
        Assert(initializer.Contains("protected static bool kExitReasonWatch = false;", StringComparison.Ordinal)
            && builder.Contains("SIMSONLINE_EXIT_WATCH", StringComparison.Ordinal)
            && builder.Contains("<kExitReasonWatch value=\\\"True\\\" />", StringComparison.Ordinal),
            "The watch's switch is a package tunable, on unless SIMSONLINE_EXIT_WATCH=0.");

        int install = swap.IndexOf("private static string InstallExitReasonWatch()", StringComparison.Ordinal);
        int end = swap.IndexOf("private static string InstallLoopIdle()", install, StringComparison.Ordinal);
        Assert(install > 0 && end > install, "InstallExitReasonWatch found");
        string installer = swap.Substring(install, end - install);
        foreach (string writer in new[] { "\"AddExitReason\"", "\"RemoveExitReason\"", "\"ClearExitReasons\"" })
        {
            Assert(installer.Contains("typeof(Sim).GetMethod(" + writer, StringComparison.Ordinal), "the watch swaps " + writer);
        }

        Assert(installer.IndexOf("RuntimeMethodWord(targets[i]) != 0", StringComparison.Ordinal)
            < installer.IndexOf("Swap(stubs[i], targets[i]);", StringComparison.Ordinal),
            "All three are checked before any is swapped: all or none.");

        int shape = swap.IndexOf("public sealed class ExitReasonShape", StringComparison.Ordinal);
        Assert(shape > 0, "ExitReasonShape found");
        foreach (string[] pair in new[]
        {
            new[] { "public void AddHook(ExitReason reason)", "AddStub(reason);" },
            new[] { "public void RemoveHook(ExitReason reason)", "RemoveStub(reason);" },
            new[] { "public void ClearHook()", "ClearStub();" },
        })
        {
            int hook = swap.IndexOf(pair[0], shape, StringComparison.Ordinal);
            int watching = swap.IndexOf("MotionWatch.Watching(sim.ObjectId.Value)", hook, StringComparison.Ordinal);
            int original = swap.IndexOf(pair[1], hook, StringComparison.Ordinal);
            int next = swap.IndexOf("public void ", hook + 1, StringComparison.Ordinal);
            Assert(hook > 0 && watching > hook && original > watching && (next < 0 || original < next),
                pair[0] + ": notes only for a watched Sim, then always runs the game's method");
        }

        Assert(swap.Contains("\" by \" + MotionWatch.Callers(6)", StringComparison.Ordinal), "Each note names its callers.");
        Assert(swap.Contains("+ \",exitWatch=\" + sExitWatchStatus", StringComparison.Ordinal), "The status reports the watch.");
    }
}
