using System;
using System.Collections.Generic;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Client copies must not run local world services (NewspaperDelivery first) or create
/// client-only service objects; includes offline world-object diff helper tests matching object_diff.py.
/// </summary>
internal static partial class Program
{
    [Test("WorldServiceSuppression.SuppressesNewspaperAndServicesOnClientOnly")]
    private static void WorldServiceSuppressionSuppressesNewspaperAndServicesOnClientOnly()
    {
        string[] services =
        {
            "Sims3.Gameplay.Services.NewspaperDelivery",
            "Sims3.Gameplay.Services.MailCarrier",
            "Sims3.Gameplay.Services.Maid",
            "Sims3.Gameplay.Services.Repairman",
            "Sims3.Gameplay.Services.Burglar",
            "Sims3.Gameplay.Services.Firefighter",
            "Sims3.Gameplay.Services.GrimReaper",
            "Sims3.Gameplay.Services.Police",
            "NewspaperDelivery",
        };

        foreach (string svc in services)
        {
            Assert(ClientWorldServicePolicy.ShouldSuppressWorldService(true, true, svc),
                $"Client presenter session must suppress world service {svc}.");
            Assert(!ClientWorldServicePolicy.ShouldSuppressWorldService(false, false, svc),
                $"Server session must keep world service {svc} enabled.");
            Assert(!ClientWorldServicePolicy.ShouldSuppressWorldService(true, false, svc),
                "World service gate stays off before presenter/client role activates.");
        }

        Assert(!ClientWorldServicePolicy.IsSuppressibleWorldService("Sims3.Gameplay.Services.Services"),
            "The Services host container class itself is not a Service subclass.");
        Assert(!ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(true, false, true, "Newspaper"),
            "Client world-service Newspaper spawn must be rejected.");
        Assert(!ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(true, false, false, "Newspaper"),
            "Unsynced client-local Newspaper spawn outside server apply must be rejected.");
        Assert(ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(true, true, true, "Newspaper"),
            "Server-applied Newspaper stream spawn must be allowed on client.");
        Assert(ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(false, false, true, "Newspaper"),
            "Server role runs its own NewspaperDelivery normally.");
    }

    [Test("WorldServiceSuppression.OfflineWorldObjectDiffDetectsClientNewspaper")]
    private static void WorldServiceSuppressionOfflineWorldObjectDiffDetectsClientNewspaper()
    {
        const string serverProbe =
            "ok=true;sims=2;objects=2;ids=0\n"
            + "obj=Newspaper|100|100|10.0,5.0|1|0|-\n"
            + "obj=ChairDining|200|200|3.0,4.0|0|0|-";

        const string clientWithDuplicatePaper =
            "ok=true;sims=2;objects=3;ids=1\n"
            + "obj=Newspaper|100|9001|10.0,5.0|1|0|-\n"
            + "obj=Newspaper|300|300|10.5,5.0|1|0|-\n"
            + "obj=ChairDining|200|200|3.0,4.0|0|0|-\n"
            + "id=100|Newspaper|9001|0|1";

        const string cleanClient =
            "ok=true;sims=2;objects=2;ids=1\n"
            + "obj=Newspaper|100|9001|10.0,5.0|1|0|-\n"
            + "obj=ChairDining|200|200|3.0,4.0|0|0|-\n"
            + "id=100|Newspaper|9001|0|1";

        const string hiddenClientPaper =
            "ok=true;sims=2;objects=1;ids=1\n"
            + "obj=Newspaper|100|9001|10.0,5.0|1|1|-\n"
            + "id=100|Newspaper|9001|1|1";

        Assert(ClientWorldObjectDiff.ParseProbeOutput(serverProbe, out List<WorldObjectRecord> srvObjs, out _),
            "Server probe output should parse.");
        Assert(ClientWorldObjectDiff.ParseProbeOutput(clientWithDuplicatePaper, out List<WorldObjectRecord> badObjs, out List<ClientIdMapping> badMaps),
            "Duplicate-paper client probe output should parse.");

        WorldObjectDiffResult dupDiff = ClientWorldObjectDiff.Compare(srvObjs, badObjs, badMaps, "Newspaper");
        Assert(!dupDiff.IsClean && dupDiff.ClientOnly.Count == 1 && dupDiff.ClientOnly[0].WireId == 300uL,
            "Client-only Newspaper 300 must be flagged.");
        Assert(dupDiff.FormatSummary().Contains("client only: Newspaper 300 at 10.5,5.0 runtime", StringComparison.Ordinal),
            "Summary must report client-only runtime Newspaper.");

        Assert(ClientWorldObjectDiff.ParseProbeOutput(cleanClient, out List<WorldObjectRecord> goodObjs, out List<ClientIdMapping> goodMaps),
            "Clean client probe output should parse.");
        WorldObjectDiffResult cleanDiff = ClientWorldObjectDiff.Compare(srvObjs, goodObjs, goodMaps, "Newspaper");
        Assert(cleanDiff.IsClean, "Mirrored server Newspaper with no client-local paper must pass diff.");

        Assert(ClientWorldObjectDiff.ParseProbeOutput(hiddenClientPaper, out List<WorldObjectRecord> hiddenObjs, out List<ClientIdMapping> hiddenMaps),
            "Hidden client probe output should parse.");
        WorldObjectDiffResult hiddenDiff = ClientWorldObjectDiff.Compare(srvObjs, hiddenObjs, hiddenMaps, "Newspaper");
        Assert(!hiddenDiff.IsClean && hiddenDiff.HiddenOnClient.Count == 1,
            "Hidden client Newspaper copy must be flagged.");
    }

    [Test("WorldServiceSuppression.ModIntegrationUsesSingleChokePointWithoutDespawningStreamedNpcs")]
    private static void WorldServiceSuppressionModIntegrationUsesSingleChokePointWithoutDespawningStreamedNpcs()
    {
        string modFile = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "WorldServiceSuppression.cs"));

        Assert(modFile.Contains("ClientWorldServicePolicy.ShouldSuppressWorldService(", StringComparison.Ordinal)
            && modFile.Contains("Services.AllServices", StringComparison.Ordinal)
            && modFile.Contains("AlarmManager.Global.OnDispose(service);", StringComparison.Ordinal)
            && modFile.Contains("Services.Remove(service);", StringComparison.Ordinal),
            "WorldServiceSuppression.cs must suppress Services.AllServices via AlarmManager.Global.OnDispose + Services.Remove.");

        Assert(modFile.Contains("if (AlarmManager.Global != null)", StringComparison.Ordinal),
            "WorldServiceSuppression.cs must guard AlarmManager.Global before OnDispose so Services.Remove still runs during teardown.");

        Assert(!modFile.Contains("EndService", StringComparison.Ordinal)
            && !modFile.Contains("Service.Destroy", StringComparison.Ordinal),
            "WorldServiceSuppression.cs must not call EndService or Service.Destroy (would tear down streamed server NPCs).");
    }

    [Test("WorldServiceSuppression.ParkAndQualifiedServiceNamesMatchPolicy")]
    private static void WorldServiceSuppressionParkAndQualifiedServiceNamesMatchPolicy()
    {
        string[] parkAndQualifiedServices =
        {
            "Sims3.Gameplay.Services.FakeMetaAutonomy",
            "Sims3.Gameplay.Services.BartenderService",
            "Sims3.Gameplay.Services.DJ",
            "Sims3.Gameplay.Services.PerformanceArtist",
            "Sims3.Gameplay.Services.Magician",
            "Sims3.Gameplay.Services.Singer",
            "Sims3.Gameplay.Services.NewspaperDelivery, Sims3GameplaySystems",
            "Sims3.Gameplay.Roles.BartenderService",
            "OuterContainer+NewspaperDelivery",
        };

        foreach (string svc in parkAndQualifiedServices)
        {
            Assert(ClientWorldServicePolicy.ShouldSuppressWorldService(true, true, svc),
                $"Client presenter session must suppress park/qualified world service {svc}.");
            Assert(!ClientWorldServicePolicy.ShouldSuppressWorldService(false, false, svc),
                $"Server session must keep park/qualified world service {svc} enabled.");
        }

        Assert(!ClientWorldServicePolicy.IsSuppressibleWorldService(null!),
            "Null service type name must not be flagged.");
        Assert(!ClientWorldServicePolicy.IsSuppressibleWorldService(string.Empty),
            "Empty service type name must not be flagged.");
        Assert(!ClientWorldServicePolicy.IsSuppressibleWorldService("Services"),
            "Leaf Services container name must not be suppressed.");
        Assert(!ClientWorldServicePolicy.IsSuppressibleWorldService("Service"),
            "Base Service type name must not be suppressed.");
        Assert(!ClientWorldServicePolicy.IsSuppressibleWorldService("Sims3.Gameplay.Services.Service, Sims3GameplaySystems"),
            "Assembly-qualified base Service type must not be suppressed.");

        Assert(!ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(true, false, false, "Sims3.Gameplay.Objects.Miscellaneous.Newspaper, Sims3GameplayObjects"),
            "Assembly-qualified Newspaper spawn must be blocked on client outside server apply.");
        Assert(ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(true, false, false, "ChairDining"),
            "Ordinary non-service furniture outside world-service context remains allowed.");
        Assert(!ClientWorldServicePolicy.ShouldAllowLocalObjectSpawn(true, false, true, "ChairDining"),
            "Any local object spawn originating from a world service must be blocked on client.");
    }
}
