using System;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Client playing another household must not run loaded-save interactions (BedSleep)
/// or engine/situation pushes (RouteAway) on active or non-active household puppet Sims.
/// </summary>
internal static partial class Program
{
    [Test("HouseholdIsolation.LoadedSaveBedSleepPurgedAcrossHouseholds")]
    private static void HouseholdIsolationLoadedSaveBedSleepPurgedAcrossHouseholds()
    {
        const ulong martinezHousehold = 101uL;
        const ulong langerakHousehold = 102uL;
        const string bedSleep = "Sims3.Gameplay.Objects.Beds.BedSleep+Definition";

        Assert(ClientHouseholdIsolationGate.IsLoadedSaveSleepInteraction(bedSleep),
            "BedSleep+Definition must be recognized as a loaded-save sleep interaction.");

        // Path (a): client 2 joins on Iliana (Langerak); loaded-save BedSleep on both Iliana (non-active
        // household in save) and Jennifer (Martinez) must be purged when presenter mode activates, and
        // blocked at insert even if flagged UserDirected on a puppet.
        Assert(ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(
                true, true, false, false, true,
                ClientHouseholdIsolationGate.FlagUserDirected,
                langerakHousehold, martinezHousehold, bedSleep),
            "Loaded-save BedSleep on a non-active household puppet Sim must be purged.");

        Assert(ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(
                true, true, true, false, true,
                ClientHouseholdIsolationGate.FlagUserDirected,
                langerakHousehold, martinezHousehold, bedSleep),
            "Loaded-save BedSleep on a non-active household Sim must be purged even if marked owned.");

        Assert(!ClientHouseholdIsolationGate.AllowClientInsert(
                true, true, false, false, false,
                ClientHouseholdIsolationGate.FlagUserDirected,
                langerakHousehold, martinezHousehold, bedSleep),
            "Puppet client must block local BedSleep insertion.");

        // Server-applied interactions and server-role execution must never be purged or blocked.
        Assert(!ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(
                true, true, false, true, true,
                ClientHouseholdIsolationGate.FlagUserDirected,
                langerakHousehold, martinezHousehold, "Sims3.Gameplay.InteractionsShared.Sit+Definition"),
            "Server-applied Sit must never be purged.");

        Assert(ClientHouseholdIsolationGate.AllowClientInsert(
                false, false, false, false, false,
                ClientHouseholdIsolationGate.FlagAutonomous,
                langerakHousehold, martinezHousehold, bedSleep),
            "Server role keeps stock BedSleep insert behavior.");
    }

    [Test("HouseholdIsolation.RouteAwaySituationAndContinuationBypassClosed")]
    private static void HouseholdIsolationRouteAwaySituationAndContinuationBypassClosed()
    {
        const ulong martinezHousehold = 101uL;
        const ulong langerakHousehold = 102uL;
        const string routeAway = "Sims3.Gameplay.Core.Terrain+RouteAway+Definition";

        Assert(ClientHouseholdIsolationGate.IsSituationOrIdleRouteAway(routeAway),
            "Terrain+RouteAway+Definition must be classified as RouteAway bypass.");

        // Path (b): situation/idle RouteAway pushed onto Jennifer (Martinez) while client 2 plays Iliana
        // (Langerak) — including PushAsContinuation inheriting a server group id.
        Assert(!ClientHouseholdIsolationGate.AllowClientInsert(
                true, true, false, false, true,
                ClientHouseholdIsolationGate.FlagContinuation | ClientHouseholdIsolationGate.FlagAutonomous,
                martinezHousehold, langerakHousehold, routeAway),
            "Autonomous continuation RouteAway must not ride a server group on a puppet.");

        Assert(!ClientHouseholdIsolationGate.AllowClientInsert(
                true, true, true, false, true,
                ClientHouseholdIsolationGate.FlagSituation | ClientHouseholdIsolationGate.FlagContinuation,
                langerakHousehold, martinezHousehold, routeAway),
            "Situation RouteAway push must be blocked on client role even for owned/native Sim.");

        Assert(ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(
                true, true, false, false, false,
                ClientHouseholdIsolationGate.FlagSituation,
                martinezHousehold, langerakHousehold, routeAway),
            "Pre-gate RouteAway in a non-active household Sim queue must be purged on presenter client.");

        // Cosmetic idle stays allowed on puppets; non-autonomous server-applied GoHere stays preserved.
        Assert(ClientHouseholdIsolationGate.AllowClientInsert(
                true, true, false, false, false,
                ClientHouseholdIsolationGate.FlagNone,
                martinezHousehold, langerakHousehold, "Sims3.Gameplay.Actors.Sim+CustomIdle+Definition"),
            "Cosmetic CustomIdle remains allowed on puppets.");

        Assert(!ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(
                true, true, false, false, false,
                ClientHouseholdIsolationGate.FlagNone,
                martinezHousehold, langerakHousehold, "Sims3.Gameplay.Actors.Sim+CustomIdle+Definition"),
            "Cosmetic CustomIdle must not be purged.");
    }

    [Test("HouseholdIsolation.PresentationAuthorityWiresIsolationSweep")]
    private static void HouseholdIsolationPresentationAuthorityWiresIsolationSweep()
    {
        string authority = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Authority.cs"));

        Assert(authority.Contains("EnsureClientIsolation(", StringComparison.Ordinal)
            && authority.Contains("SweepClientBypassInteractions(", StringComparison.Ordinal)
            && authority.Contains("ClientHouseholdIsolationGate.ShouldPurgeQueueInteraction(", StringComparison.Ordinal)
            && authority.Contains("queue.OnReset();", StringComparison.Ordinal)
            && authority.Contains("WorldServiceSuppression.EnsureClientServicesSuppressed(", StringComparison.Ordinal),
            "Presentation/Authority.cs must enforce both household isolation sweep and world-service suppression.");
    }
}
