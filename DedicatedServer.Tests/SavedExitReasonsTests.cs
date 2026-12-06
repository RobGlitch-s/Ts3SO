using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

// Suite 13 stairs-sit (motion 113442): client 1's copy of Jennifer carried ExitReason.Default from the world it loaded at
// its rejoin (the server's Sim had it from the phone's BrowseTheWebLoop), and the stair action's re-armed interrupt mask
// cancelled her walk at both staircases. A client drops its copies' saved exit reasons once per world.
// (docs/design/copy-walk-stair-ends.md, "The writer: the save")
internal static partial class Program
{
    [Test("SavedExitReasons.DueOncePerWorldInClientRoleOnly")]
    private static void SavedExitReasonsDueOncePerWorldInClientRoleOnly()
    {
        Assert(SavedExitReasons.Due(true, true, false), "a client in a new world drops its copies' saved reasons");
        Assert(!SavedExitReasons.Due(true, true, true), "once per world: reasons the session sets later are the game's own");
        Assert(!SavedExitReasons.Due(false, true, false), "the server keeps its Sims' reasons: its queues clear them");
        Assert(!SavedExitReasons.Due(true, false, false), "not before the world is in");
    }

    [Test("SavedExitReasons.ClientDropsThemAtTheWorldLoadThroughTheGamesOwnWriter")]
    private static void SavedExitReasonsClientDropsThemAtTheWorldLoadThroughTheGamesOwnWriter()
    {
        string root = SolutionRoot();
        string main = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        string session = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.SnapshotAndSession.cs"));

        int load = main.IndexOf("private static void OnWorldLoadFinished(object sender, EventArgs e)", StringComparison.Ordinal);
        int loadEnd = main.IndexOf("private static ListenerAction LoadingScreenDisposed(Event e)", load, StringComparison.Ordinal);
        Assert(load > 0 && loadEnd > load, "OnWorldLoadFinished found");
        Assert(main.Substring(load, loadEnd - load).Contains("sLoadedExitReasonsDropped = false;", StringComparison.Ordinal),
            "Every world load arms the drop again: the new world's Sims carry its save's reasons.");

        int policy = main.IndexOf("ApplyClientStoryProgressionPolicy();", StringComparison.Ordinal);
        Assert(policy > 0 && main.IndexOf("DropLoadedExitReasons();", policy, StringComparison.Ordinal) > policy,
            "The pump's policy step runs the drop, so it waits for both the client role and the world.");

        int drop = session.IndexOf("private static void DropLoadedExitReasons()", StringComparison.Ordinal);
        int dropEnd = session.IndexOf("private static void ApplyClientStoryProgressionPolicy()", drop, StringComparison.Ordinal);
        Assert(drop > 0 && dropEnd > drop, "DropLoadedExitReasons found");
        string body = session.Substring(drop, dropEnd - drop);
        Assert(body.Contains("SavedExitReasons.Due(sCurrentRole == \"client\"", StringComparison.Ordinal),
            "Client role only.");
        Assert(body.IndexOf("sLoadedExitReasonsDropped = true;", StringComparison.Ordinal)
            < body.IndexOf("GetObjects<Sim>()", StringComparison.Ordinal), "Once per world, marked before the sweep.");
        Assert(body.Contains("sim.ClearExitReasons();", StringComparison.Ordinal)
            && !body.Contains("ExitReasonsInterrupt", StringComparison.Ordinal),
            "The game's own writer (the exit-reason watch sees it); the route's interrupt mask is not touched.");
    }
}
