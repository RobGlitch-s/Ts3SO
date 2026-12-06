using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// UpdatePass: a pass over state the game changes once per simulator update (the position mirror) runs once per
/// update, however many replay batches the update applies (UpdatePass.cs in the mod).
/// </summary>
internal static partial class Program
{
    [Test("UpdatePass.RunsOnceInAnUpdateHoweverManyBatchesItApplies")]
    private static void UpdatePassRunsOnceInAnUpdateHoweverManyBatchesItApplies()
    {
        UpdatePass pass = new UpdatePass();

        // 30 frames a second: one batch an update, one pass each, as before.
        for (int update = 0; update < 5; update++)
        {
            pass.NextUpdate();
            Assert(pass.Due(90), "The update's only batch runs the pass.");
        }

        Assert(pass.Passes == 5 && pass.Skips == 0, "Five updates of one batch: five passes, none skipped.");

        // A long frame: the next update has 13 batches due. One pass, not 13.
        pass.NextUpdate();
        int ran = 0;
        for (int batch = 0; batch < 13; batch++)
        {
            ran += pass.Due(92) ? 1 : 0;
        }

        Assert(ran == 1, "Thirteen batches in one update run the pass once.");
        Assert(pass.Passes == 6 && pass.Skips == 12, "The other twelve batch ends are counted as skipped.");
        Assert(pass.Targets == 92, "The report keeps the newest count of copies.");

        // The update after it runs the pass again at its first batch.
        pass.NextUpdate();
        Assert(pass.Due(92) && !pass.Due(92), "The next update runs it again, once.");
    }

    [Test("UpdatePass.ABatchOutsideADrainIsItsOwnUpdateAndAnUpdateWithoutBatchesRunsNothing")]
    private static void UpdatePassABatchOutsideADrainIsItsOwnUpdateAndAnUpdateWithoutBatchesRunsNothing()
    {
        UpdatePass pass = new UpdatePass();

        // Before any update is named (the first batch after the mod loads): the pass runs.
        Assert(pass.Due(1), "The very first batch runs the pass.");

        // Batches over the bridge: the shell names an update for each, so each runs the pass, as before.
        for (int batch = 0; batch < 4; batch++)
        {
            pass.NextUpdate();
            Assert(pass.Due(3), "A bridge batch is its own update.");
        }

        // Updates with no batch due ask nothing and count nothing.
        long passes = pass.Passes;
        pass.NextUpdate();
        pass.NextUpdate();
        Assert(pass.Passes == passes && pass.Skips == 0, "An update without a batch runs no pass and skips none.");
        Assert(pass.Due(3), "The next batch runs it.");
    }
}
