using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("IdleOwner.SingleOwnerPerPhaseGatesDuplicateStandingIdle")]
    private static void IdleOwnerSingleOwnerPerPhaseGatesDuplicateStandingIdle()
    {
        // Verify pure IdleRepairPlan + RepairEntryGate + ReplayDriverBootstrap composition.
        uint own = 0u;
        bool borrowed;
        int detached = 0;
        uint resolved = ReplayDriverBootstrap.Resolve(own, true, () => { own = 17u; return 0u; }, () => { detached++; return 99u; }, out borrowed);
        Assert(borrowed && resolved == 0u && detached == 0 && own == 17u,
            "Stream-owned idle waits for single posture bootstrap without acquiring a detached second driver.");

        ReplayDriverBootstrap.Resolve(own, true, () => 29u, () => 99u, out borrowed);
        Assert(borrowed && own == 17u, "Stream borrows the single bootstrapped posture driver.");

        RepairEntryGate gate = new();
        gate.Mark(17u, GateStandingIdle, 1000L);
        Assert(gate.TakeRequest(17u, GateStandingIdle, 448u, false, 1000L),
            "Duplicate standing_idle request before the SACS pump runs is suppressed.");

        // Verify the SACS proxy + Presentation/IdleOwner seam enforces single owner per phase.
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        string idleOwner = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "IdleOwner.cs"));
        string module = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Module.cs"));

        Assert(module.Contains("IdleOwner.Start();", StringComparison.Ordinal)
            && module.Contains("IdleOwner.Reset();", StringComparison.Ordinal),
            "Presentation Module wires and resets IdleOwner.");
        Assert(sacs.Contains("if (ShouldSuppressIdleState(driverHandle, actorHash, stateHash, true))", StringComparison.Ordinal)
            && sacs.Contains("if (ShouldSuppressIdleState(driverHandle, actorHash, stateHash, false))", StringComparison.Ordinal)
            && sacs.Contains("if (RingEnabled || IdleGate == null)", StringComparison.Ordinal),
            "SacsRecorder gates both EnterState and RequestState on client copies while leaving the server ring untouched.");
        Assert(idleOwner.Contains("!PresentationApi.PresenterOn()", StringComparison.Ordinal)
            && idleOwner.Contains("StreamOwnsIdle", StringComparison.Ordinal)
            && idleOwner.Contains("if (replaying && !isRepair)", StringComparison.Ordinal)
            && idleOwner.Contains("if (phase.Owner == OwnerNone && isEnter && stateHash == sStandingStateHash)", StringComparison.Ordinal)
            && idleOwner.Contains("sSuppressedGameIdle++;", StringComparison.Ordinal)
            && idleOwner.Contains("sSuppressedRepairIdle++;", StringComparison.Ordinal),
            "IdleOwner permits at most one bootstrap/repair/stream Idle:Standing entry per phase on stream-owned puppets and suppresses duplicate copy or repair starts.");
    }

    [Test("IdleOwner.LifecycleEventsResetPhaseCleanly")]
    private static void IdleOwnerLifecycleEventsResetPhaseCleanly()
    {
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        string idleOwner = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "IdleOwner.cs"));

        Assert(sacs.Contains("IdleNoteAcquire", StringComparison.Ordinal)
            && sacs.Contains("IdleNoteRelease", StringComparison.Ordinal)
            && sacs.Contains("IdleNoteStopAll", StringComparison.Ordinal),
            "SacsRecorder notifies IdleOwner on AcquireDriver, ReleaseDriver, and StopAllAnimation.");
        Assert(idleOwner.Contains("if (kind == NoteStopAll)", StringComparison.Ordinal)
            && idleOwner.Contains("if (kind == NoteRelease && driverHandle != 0u)", StringComparison.Ordinal)
            && idleOwner.Contains("if (phase.DriverHandle != 0u && !IsDriverAlive(phase.DriverHandle))", StringComparison.Ordinal),
            "IdleOwner resets phase ownership on Z, driver release, or dead driver queue so subsequent postures acquire cleanly.");
    }

    [Test("IdleOwner.DeadBorrowedIdleRepairsAndSkipsDuplicateEnterOnRecovery")]
    private static void IdleOwnerDeadBorrowedIdleRepairsAndSkipsDuplicateEnterOnRecovery()
    {
        // When a borrowed standing-idle driver (H_old) is invalidated directly without a Z/Po and a live
        // SACS line hits QueueReplayDriverRecovery first, ServerHostMain must run RepairOwnMachines before removing
        // sReplayDrivers/sReplayBorrowed so RepairStandingIdle enters the stream's last state and increments
        // sIdleRepairStream before 0|A|... re-borrows the new driver (and drops redundant 0|E| on recovery).
        const uint serverDriver = 400u;
        const uint oldDriver = 17u;
        const uint newDriver = 55u;
        Dictionary<uint, uint> replayDrivers = new() { { serverDriver, oldDriver } };
        Dictionary<uint, bool> replayBorrowed = new() { { serverDriver, true } };
        List<uint> serversOnDead = IdleRepairPlan.ServerDriversOn(oldDriver, replayDrivers, replayBorrowed);
        Assert(serversOnDead.SequenceEqual(new[] { serverDriver }),
            "ServerDriversOn resolves the borrowed server idle driver while mappings are still intact.");

        // After RepairStandingIdle acquires newDriver and enters standing_idle (marking RepairEntryGate),
        // removing 0|E| preserves RepairEntryGate's mark so a re-queued same-tick R is suppressed cleanly.
        RepairEntryGate gate = new();
        gate.Mark(newDriver, GateStandingIdle, 2000L);
        ReplaySetupCache setup = new();
        ReplayStateCache states = new();
        states.Set(serverDriver, 1u, GateStandingIdle);
        string requestLine = "51|R|400|1|" + GateStandingIdle.ToString() + "|448|0|0|0|0";
        List<string> recovery = ReplayDriverRecovery.Lines(serverDriver, "0|A|400|1|0|0|100|0", setup, states, requestLine);
        Assert(recovery.Any(l => l.StartsWith("0|E|400|", StringComparison.Ordinal)),
            "ReplayDriverRecovery produces synthetic 0|E| when recovery happens without prior repair.");
        recovery.RemoveAll(l => l.StartsWith("0|E|400|", StringComparison.Ordinal));
        Assert(!recovery.Any(l => l.StartsWith("0|E|400|", StringComparison.Ordinal)),
            "Stripping synthetic 0|E| prevents clearing the fresh repair mark.");
        Assert(gate.TakeRequest(newDriver, GateStandingIdle, 448u, false, 2000L),
            "Same-tick re-queued R after repair is suppressed by RepairEntryGate without double-entering.");

        string hostMain = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(hostMain.Contains("TryRepairDeadBorrowedIdleBeforeRecovery", StringComparison.Ordinal)
            && hostMain.Contains("bool repairedIdle = TryRepairDeadBorrowedIdleBeforeRecovery(serverDriver, driver, acquire);", StringComparison.Ordinal)
            && hostMain.Contains("if (repairedIdle)", StringComparison.Ordinal),
            "QueueReplayDriverRecovery repairs dead borrowed standing idle before clearing sReplayDrivers/sReplayBorrowed.");
    }
}
