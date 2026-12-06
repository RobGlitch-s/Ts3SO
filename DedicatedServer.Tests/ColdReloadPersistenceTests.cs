using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Persistence;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("ColdReloadPersistence.ValidMultiPlayerRoundtripAcrossRestart")]
    private static void ColdReloadPersistenceValidMultiPlayerRoundtripAcrossRestart()
    {
        string saves = NewSavesDirectory();
        try
        {
            DateTimeOffset t0 = new(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
            string saveFolder = WriteSaveFolder(Path.Combine(saves, "Campaign.sims3"), FakeSaveFiles(fill: 3));

            const ulong lotA = 1000uL;
            const ulong lotB = 2000uL;
            const ulong simA = 101uL;
            const ulong simB = 201uL;

            InMemoryAuthoritativeHost host1 = new();
            SimulationSnapshot baseline = new(
                10L,
                "Sunset Valley",
                "Campaign.sims3",
                GameSpeed.Normal,
                new List<SimSnapshot>
                {
                    new(simA, "Alice", 0uL, new Vector3Dto(1f, 0f, 1f), null, null, null, lotA),
                    new(simB, "Bob", 0uL, new Vector3Dto(2f, 0f, 2f), null, null, null, lotB),
                },
                Array.Empty<ObjectSnapshot>());
            host1.SetActiveSnapshot(baseline);

            AuthoritativeSession session1 = new(host1);
            session1.ConfigureInterestScopedMirroring(false);
            session1.StartAsync("Campaign.sims3", CancellationToken.None).GetAwaiter().GetResult();

            session1.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
            session1.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "bob"), CancellationToken.None).GetAwaiter().GetResult();
            session1.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, simA), CancellationToken.None).GetAwaiter().GetResult();
            session1.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 2, simB), CancellationToken.None).GetAwaiter().GetResult();
            session1.RefreshLotLocalAuthorityModes(t0);

            LotExportBundle exportA = new(1, lotA, 150L, new[] { new LotSimExport(simA, new Vector3Dto(11f, 0f, 12f), "ReadBook") });
            LotExportBundle exportB = new(2, lotB, 160L, new[] { new LotSimExport(simB, new Vector3Dto(21f, 0f, 22f), "Cook") });
            Assert(session1.HandleCommandAsync(new ClientCommand.SubmitLotExport(Guid.NewGuid(), 1, exportA), CancellationToken.None).GetAwaiter().GetResult().IsAccepted,
                "Player 1 export must be accepted.");
            Assert(session1.HandleCommandAsync(new ClientCommand.SubmitLotExport(Guid.NewGuid(), 2, exportB), CancellationToken.None).GetAwaiter().GetResult().IsAccepted,
                "Player 2 export must be accepted.");

            CommandResult saveResult = session1.HandleCommandAsync(
                new ClientCommand.SaveGame(Guid.NewGuid(), 1, "Campaign.sims3"),
                CancellationToken.None).GetAwaiter().GetResult();
            Assert(saveResult.IsAccepted && host1.SaveCalls.SequenceEqual(new[] { "Campaign.sims3" }),
                "Canonical SaveGame checkpoint must succeed after multi-player reconcile.");

            // Persist Gen-2 bytes to disk & rotate .lastgood atomically.
            WriteSaveFolder(saveFolder, FakeSaveFiles(fill: 9));
            string kept = SaveRollbackGuard.CommitLastGood(saveFolder, WorldSave.ReadFolder(saveFolder, "Campaign.sims3"), t0);
            Assert(SaveRollbackGuard.VerifyStrict(kept).IsValid, "Committed .lastgood must pass strict verification.");
            SimulationSnapshot persistedSnapshot = host1.ActiveSnapshot;
            session1.StopAsync(CancellationToken.None).GetAwaiter().GetResult();

            // Cold reload into brand-new session after verifying bootable save on disk.
            BootRecoveryResult boot = SaveRollbackGuard.EnsureBootableOrFailClosed(saveFolder, t0.AddMinutes(1));
            Assert(boot.CanBoot && !boot.Restored, "Whole persisted save must boot cleanly.");
            Assert(File.ReadAllBytes(Path.Combine(saveFolder, "Meta.data"))[0x60] == 9,
                "Cold-reloaded save must preserve latest checkpoint bytes.");

            InMemoryAuthoritativeHost host2 = new();
            host2.SetActiveSnapshot(persistedSnapshot);
            AuthoritativeSession session2 = new(host2);
            session2.StartAsync("Campaign.sims3", CancellationToken.None).GetAwaiter().GetResult();

            CommandResult rejoin1 = session2.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
            Assert(rejoin1.IsAccepted, "Player 1 must rejoin cleanly after cold reload.");
            SimSnapshot reloadedA = host2.ActiveSnapshot.Sims.Single(s => s.ObjectId == simA);
            SimSnapshot reloadedB = host2.ActiveSnapshot.Sims.Single(s => s.ObjectId == simB);
            Assert(reloadedA.Position.X == 11f && reloadedA.Position.Z == 12f
                && reloadedB.Position.X == 21f && reloadedB.Position.Z == 22f,
                "Cold-reloaded session must preserve both players' reconciled positions.");
            Assert(session2.Claims.Count == 0, "Cold reload starts with fresh claim ownership.");
        }
        finally
        {
            Directory.Delete(saves, recursive: true);
        }
    }

    [Test("ColdReloadPersistence.FailedCheckpointRollsBackToLastGoodOnBoot")]
    private static void ColdReloadPersistenceFailedCheckpointRollsBackToLastGoodOnBoot()
    {
        string saves = NewSavesDirectory();
        try
        {
            DateTimeOffset t0 = new(2026, 12, 3, 2, 10, 0, TimeSpan.Zero);
            string saveFolder = WriteSaveFolder(Path.Combine(saves, "Campaign.sims3"), FakeSaveFiles(fill: 6));
            SaveRollbackGuard.CommitLastGood(saveFolder, WorldSave.ReadFolder(saveFolder, "Campaign.sims3"), t0);

            // Simulate a failed second save leaving a partial .nhd AND a Window-2 .lastgood.old remnant.
            WriteSaveFolder(saveFolder, FakeSaveFiles(fill: 11));
            try
            {
                SaveRollbackGuard.CommitLastGood(
                    saveFolder,
                    WorldSave.ReadFolder(saveFolder, "Campaign.sims3"),
                    t0.AddMinutes(1),
                    fault: CommitFaultStage.Window2AfterMovingExistingToOld,
                    rollbackWindow2FaultInProcess: false);
            }
            catch (IOException)
            {
            }

            byte[] partial = File.ReadAllBytes(Path.Combine(saveFolder, "Sunset Valley_0x0859db3c.nhd"))[..256];
            File.WriteAllBytes(Path.Combine(saveFolder, "Sunset Valley_0x0859db3c.nhd"), partial);

            BootRecoveryResult boot = SaveRollbackGuard.EnsureBootableOrFailClosed(saveFolder, t0.AddMinutes(2));
            Assert(boot.CanBoot && boot.RecoveredWindow2Backup && boot.Restored,
                "Cold reload after Window-2 failed commit must recover .lastgood.old and restore Gen-1 save.");
            Assert(File.ReadAllBytes(Path.Combine(saveFolder, "Meta.data"))[0x60] == 6,
                "Restored world must carry Generation 1 bytes rather than partial Gen-2 or stock Sunset Valley.");
        }
        finally
        {
            Directory.Delete(saves, recursive: true);
        }
    }

    [Test("ColdReloadPersistence.MultiPlayerFieldAuthorityBounds")]
    private static void ColdReloadPersistenceMultiPlayerFieldAuthorityBounds()
    {
        const ulong lotA = 1000uL;
        const ulong lotB = 2000uL;
        const ulong simA = 101uL;
        const ulong simB = 201uL;
        const ulong townie = 301uL;

        InMemoryAuthoritativeHost host = new();
        SimulationSnapshot baseline = new(
            1L,
            "Sunset Valley",
            "Bounds.sims3",
            GameSpeed.Normal,
            new List<SimSnapshot>
            {
                new(simA, "Alice", 0uL, new Vector3Dto(1f, 0f, 1f), null, null, null, lotA),
                new(simB, "Bob", 0uL, new Vector3Dto(20f, 0f, 20f), null, null, null, lotB),
                new(townie, "Townie", 0uL, new Vector3Dto(9f, 0f, 9f), null, null, null, lotA),
            },
            Array.Empty<ObjectSnapshot>());
        host.SetActiveSnapshot(baseline);

        AuthoritativeSession session = new(host);
        session.ConfigureInterestScopedMirroring(false);
        session.StartAsync("Bounds.sims3", CancellationToken.None).GetAwaiter().GetResult();

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "alice"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "bob"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, simA), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 2, simB), CancellationToken.None).GetAwaiter().GetResult();
        session.UpdateInterestLotIndex(baseline);
        session.RefreshLotLocalAuthorityModes(DateTimeOffset.UtcNow);

        // 1. Player 1 attempts to mutate own Sim A + foreign player 2's Sim B + unclaimed townie on lotA.
        LotExportBundle dirtyBundle = new(
            1,
            lotA,
            200L,
            new List<LotSimExport>
            {
                new(simA, new Vector3Dto(5f, 0f, 5f), "ReadBook"),
                new(simB, new Vector3Dto(99f, 0f, 99f), "Hack"),
                new(townie, new Vector3Dto(88f, 0f, 88f), "Hack"),
            });
        CommandResult mixedResult = session.HandleCommandAsync(
            new ClientCommand.SubmitLotExport(Guid.NewGuid(), 1, dirtyBundle),
            CancellationToken.None).GetAwaiter().GetResult();
        Assert(mixedResult.IsAccepted, "Mixed export must apply owned lot-resident Sim while stripping foreign/townie.");
        Assert(host.MergeLotStateCalls.Count == 1
            && host.MergeLotStateCalls[0].Sims.Count == 1
            && host.MergeLotStateCalls[0].Sims[0].ObjectId == simA,
            "Only owned lot-resident Sim A may reach MERGE_LOT_STATE.");
        Assert(host.ActiveSnapshot.Sims.Single(s => s.ObjectId == simB).Position.X == 20f
            && host.ActiveSnapshot.Sims.Single(s => s.ObjectId == townie).Position.X == 9f,
            "Foreign player Sim B and townie must remain untouched.");

        // 2. Purely foreign/townie bundle from Player 1 must be rejected outright.
        LotExportBundle purelyForeign = new(
            1,
            lotA,
            210L,
            new List<LotSimExport>
            {
                new(simB, new Vector3Dto(77f, 0f, 77f), "Hack"),
                new(townie, new Vector3Dto(66f, 0f, 66f), "Hack"),
            });
        CommandResult foreignRejected = session.HandleCommandAsync(
            new ClientCommand.SubmitLotExport(Guid.NewGuid(), 1, purelyForeign),
            CancellationToken.None).GetAwaiter().GetResult();
        Assert(!foreignRejected.IsAccepted, "Export with zero owned lot-resident Sims must be rejected.");

        // 3. ServerWins on Objects (server mutated more recently than client's lastReconciledTick) preserves server position.
        session.RecordServerLotFieldMutation(1, lotA, LotReconcileFieldKind.Objects, 500L);
        LotExportBundle staleClientExport = new(
            1,
            lotA,
            ClientTick: 150L, // <= lastReconciledTick (200L)
            new List<LotSimExport> { new(simA, new Vector3Dto(1f, 0f, 1f), "Stale") });
        CommandResult staleMerged = session.HandleCommandAsync(
            new ClientCommand.SubmitLotExport(Guid.NewGuid(), 1, staleClientExport, ClientLastReconciledVersion: 0L),
            CancellationToken.None).GetAwaiter().GetResult();
        Assert(staleMerged.IsAccepted, "ServerWins export completes cleanly while dropping stale client overwrite.");
        Assert(host.MergeLotStateCalls.Last().Sims.Count == 0
            && host.ActiveSnapshot.Sims.Single(s => s.ObjectId == simA).Position.X == 5f,
            "ServerWins verdict must drop Sim A from MERGE_LOT_STATE so server-canonical position survives.");
    }
}
