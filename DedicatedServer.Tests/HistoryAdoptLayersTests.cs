using System.IO;

namespace SimsOnline.DedicatedServer.Tests;

// History selection adopts every layer that owns a machine (2026-12-06): suite 13 history-liveness failed on three town
// Sims whose standing machine predated the recorder and was never adopted ("standing:recorded=0").
internal static partial class Program
{
    [Test("HistoryAdopt.EveryOwningLayerIsAdopted")]
    private static void HistoryAdoptEveryOwningLayerIsAdopted()
    {
        string host = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int start = host.IndexOf("private static void AdoptTargetDrivers(", System.StringComparison.Ordinal);
        int end = host.IndexOf("private static void NameAllMachines(", start, System.StringComparison.Ordinal);
        Assert(start > 0 && end > start, "AdoptTargetDrivers is found");
        string adopt = host.Substring(start, end - start);
        Assert(adopt.Contains("AdoptClient(posture.CurrentStateMachine)"), "the posture chain");
        Assert(adopt.Contains("AdoptClient(interaction.mCurrentStateMachine)"), "each interaction");
        Assert(adopt.Contains("AdoptClient(sim.Standing.CurrentStateMachine)"), "the standing layer");
        Assert(adopt.Contains("AdoptClient(sim.CarryStateMachine)"), "the carry layer");
    }
}
