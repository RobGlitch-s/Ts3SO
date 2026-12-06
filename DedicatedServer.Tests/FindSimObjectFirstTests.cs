using System;
using System.IO;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    // stairs-sit 2026-12-05 (motion 015023): every prop line of a full state resend resolved its object through FindSim,
    // whose LotManager.Actors scan ran to a miss for each. An id a non-Sim object owns answers null before the scan; the
    // rebuild override and the Sim aliases still come first (they name a person, not this process's object).
    [Test("FindSim.ANonSimObjectAnswersBeforeTheActorsScan")]
    private static void FindSimANonSimObjectAnswersBeforeTheActorsScan()
    {
        string root = SolutionRoot();
        string text = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.SnapshotAndSession.cs"));
        int body = text.IndexOf("private static Sim FindSim(ulong objectId)", StringComparison.Ordinal);
        int end = text.IndexOf("return guid.ObjectFromId<Sim>();", body, StringComparison.Ordinal);
        Assert(body > 0 && end > body, "FindSim found");
        string find = text.Substring(body, end - body);
        int rebuilt = find.IndexOf("sRebuildOverride", StringComparison.Ordinal);
        int alias = find.IndexOf("sSimAliases", StringComparison.Ordinal);
        int owner = find.IndexOf("owner != null && !(owner is Sim)", StringComparison.Ordinal);
        int scan = find.IndexOf("foreach (Sim candidate in LotManager.Actors)", StringComparison.Ordinal);
        Assert(rebuilt > 0 && alias > rebuilt && owner > alias && scan > owner,
            "rebuild override, Sim aliases, then the non-Sim owner check, then the Actors scan");
    }
}
