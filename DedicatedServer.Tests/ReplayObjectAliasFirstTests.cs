namespace SimsOnline.DedicatedServer.Tests;

// Suite 14 (run 20261206-123506): every 10 s full state resend gave all three clients a 200-600 ms frame at the same moment,
// with drain.lines.H and drain.lines.Pl equal (30-70 ms each) and gc 0. Each prop line resolves its object (and Pl its
// parent) through ReplayObject, which asked FindSim first; an aliased prop's server id names nothing on the client, so
// FindSim scanned every Sim in town for a miss before the alias was read.
internal static partial class Program
{
    [Test("ServerHostMain.ReplayObjectReadsTheObjectAliasBeforeTheSimScan")]
    private static void ServerHostMainReplayObjectReadsTheObjectAliasBeforeTheSimScan()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int at = main.IndexOf("private static ObjectGuid ReplayObject(ulong serverObjectId)", StringComparison.Ordinal);
        Assert(at > 0, "ReplayObject found");
        int end = main.IndexOf("ObjectFromId<GameObject>();", at, StringComparison.Ordinal);
        string body = main.Substring(at, end - at);
        int alias = body.IndexOf("sObjectAliases.TryGetValue(serverObjectId, out aliased)", StringComparison.Ordinal);
        int sim = body.IndexOf("FindSim(serverObjectId)", StringComparison.Ordinal);
        Assert(alias > 0 && sim > alias, "the alias is read before FindSim's scan of every Sim");

        // Sims never alias here: the client's object copies (and matched items) do, and a match refuses a Sim's id.
        Assert(main.Contains("|| FindSim(serverId) != null || new ObjectGuid(serverId).ObjectFromId<GameObject>() != null", StringComparison.Ordinal),
            "MatchItemForModules refuses an id a Sim owns");
    }
}
