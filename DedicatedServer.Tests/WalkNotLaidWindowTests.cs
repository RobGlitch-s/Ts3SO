using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// Suites 12 and 13 fridge-snack, every client: the server's walk to the fridge was not laid on the copy (off-goal), nothing
// moved the standing copy, and the reconciler placed it 1-2 m and turned it 60-67 deg after the fact. A not-laid walk
// opens the walk window, so the record places and faces the copy. (docs/design/copy-walk-not-laid.md)
internal static partial class Program
{
    [Test("WalkTrack.NotLaidWalkOpensTheWindowExceptAVehicleLeg")]
    private static void WalkTrackNotLaidWalkOpensTheWindowExceptAVehicleLeg()
    {
        foreach (string why in new[] { "off-goal", "far", "type", "no-path", "no-route", "here", "refused-portal", null })
        {
            Assert(WalkTrack.NotLaidWindowOpens(why), "the record places a copy whose walk was not laid: " + (why ?? "null"));
        }

        Assert(!WalkTrack.NotLaidWindowOpens("vehicle"), "a vehicle leg: the copy rides and the attachment places it");
    }

    [Test("Walks.NotLaidBranchOpensTheWalkWindowBeforeLeaving")]
    private static void WalksNotLaidBranchOpensTheWalkWindowBeforeLeaving()
    {
        string walks = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        int note = walks.IndexOf("(no route, the walk track places the copy)", StringComparison.Ordinal);
        Assert(note > 0, "the not-laid note found");
        int open = walks.IndexOf("if (WalkTrack.NotLaidWindowOpens(why))", note, StringComparison.Ordinal);
        int leave = walks.IndexOf("continue;", note, StringComparison.Ordinal);
        Assert(open > note && open < leave && walks.IndexOf("OpenWindow(id, entry);", open, StringComparison.Ordinal) < leave,
            "The not-laid walk opens the window before the runner leaves it.");

        int step = walks.IndexOf("private static void TrackStep(ulong id, long now", StringComparison.Ordinal);
        Assert(step > 0 && walks.IndexOf("(!entry.Running && !entry.TrackWindow)", step, StringComparison.Ordinal) > step
            && walks.IndexOf("else if (entry.TrackWindow && (!routing || !entry.Running))", step, StringComparison.Ordinal) > step,
            "TrackStep runs the window for a copy that neither runs a walk nor routes.");
    }

    [Test("Walks.ReconcileReadsAnOpenWalkWindowAsTheCopysWalk")]
    private static void WalksReconcileReadsAnOpenWalkWindowAsTheCopysWalk()
    {
        // Suite 20261206-123506 fridge-snack and two-lots-late-join: after "walk not laid ... off-goal" the reconcile read the
        // copy as standing while the window placed it, and placed (0.36 m) and resynced (0.30-0.43 m) it mid-walk.
        string walks = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        int read = walks.IndexOf("int code = Reconcile.Observe(id, pending.ServerId", StringComparison.Ordinal);
        int walk = walks.LastIndexOf("bool clientWalk = sClientRoutes.TryGetValue(id, out entry) && (entry.Running || entry.TrackWindow);", read,
            StringComparison.Ordinal);
        Assert(read > 0 && walk > 0 && read - walk < 1200, "the copy view's client walk includes the open walk window");
    }
}
