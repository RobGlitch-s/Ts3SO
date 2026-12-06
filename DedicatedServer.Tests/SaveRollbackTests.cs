using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Persistence;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("SaveRollback.CommitWritesSha256ManifestAndVerifiesStrictly")]
    private static void SaveRollbackCommitWritesSha256ManifestAndVerifiesStrictly()
    {
        string saves = NewSavesDirectory();
        try
        {
            DateTimeOffset now = new(2026, 12, 3, 1, 0, 0, TimeSpan.Zero);
            string folder = WriteSaveFolder(Path.Combine(saves, "Sunset.sims3"), FakeSaveFiles(fill: 7));
            string kept = SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now);

            Assert(kept == folder + LastGoodSave.Suffix, "Backup folder must sit next to canonical save.");
            StrictVerificationResult v1 = SaveRollbackGuard.VerifyStrict(kept);
            Assert(v1.IsValid && v1.Entries.Count == 4, "Committed .lastgood must pass strict verification.");
            Assert(!Directory.Exists(kept + SaveRollbackGuard.IncomingSuffix) && !Directory.Exists(kept + SaveRollbackGuard.OldSuffix),
                "No staging or .old folder should remain after clean commit.");

            WriteSaveFolder(folder, FakeSaveFiles(fill: 9));
            SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now.AddMinutes(1));
            StrictVerificationResult v2 = SaveRollbackGuard.VerifyStrict(kept);
            Assert(v2.IsValid && File.ReadAllBytes(Path.Combine(kept, "Meta.data"))[0x60] == 9,
                "Second commit must atomically replace .lastgood.");
        }
        finally
        {
            Directory.Delete(saves, recursive: true);
        }
    }

    [Test("SaveRollback.PartialAndCorruptHashFailClosed")]
    private static void SaveRollbackPartialAndCorruptHashFailClosed()
    {
        string saves = NewSavesDirectory();
        try
        {
            DateTimeOffset now = new(2026, 12, 3, 1, 5, 0, TimeSpan.Zero);
            string folder = WriteSaveFolder(Path.Combine(saves, "Sunset.sims3"), FakeSaveFiles(fill: 5));
            string kept = SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now);

            // 1. Partial save (truncated .nhd) must be refused BEFORE modifying .lastgood.
            byte[] goodNhd = File.ReadAllBytes(Path.Combine(folder, "Sunset Valley_0x0859db3c.nhd"));
            File.WriteAllBytes(Path.Combine(folder, "Sunset Valley_0x0859db3c.nhd"), goodNhd[..^256]);
            bool threwPartial = false;
            try
            {
                SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now.AddMinutes(1));
            }
            catch (InvalidDataException)
            {
                threwPartial = true;
            }
            Assert(threwPartial, "Partial save must be rejected by CommitLastGood.");
            Assert(SaveRollbackGuard.VerifyStrict(kept).IsValid, "Existing .lastgood must stay intact when partial commit is rejected.");

            // 2. Tamper file inside .lastgood -> hash mismatch fails VerifyStrict AND Boot fails closed.
            byte[] meta = File.ReadAllBytes(Path.Combine(kept, "Meta.data"));
            meta[0x60] ^= 0xFF;
            File.WriteAllBytes(Path.Combine(kept, "Meta.data"), meta);
            StrictVerificationResult hashFail = SaveRollbackGuard.VerifyStrict(kept);
            Assert(!hashFail.IsValid && hashFail.Problem!.Contains("does not match its manifest", StringComparison.Ordinal),
                "Hash mismatch must fail strict verification: " + hashFail.Problem);

            BootRecoveryResult refused = SaveRollbackGuard.EnsureBootableOrFailClosed(folder, now.AddMinutes(2));
            Assert(!refused.CanBoot && !refused.Restored && refused.Detail.StartsWith("REFUSED:", StringComparison.Ordinal),
                "Damaged save + corrupt .lastgood must fail closed rather than falling back to stock world: " + refused.Detail);

            // 3. Re-commit valid gen-1, then corrupt manifest line -> strict verification must reject (not skip line!).
            WriteSaveFolder(folder, FakeSaveFiles(fill: 5));
            SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now.AddMinutes(3));
            string manifestPath = Path.Combine(kept, LastGoodSave.ManifestFileName);
            File.AppendAllText(manifestPath, "corrupt_unparseable_line\n");
            StrictVerificationResult malformedManifest = SaveRollbackGuard.VerifyStrict(kept);
            Assert(!malformedManifest.IsValid && malformedManifest.Problem == "malformed manifest line",
                "Malformed manifest line must fail strict verification: " + malformedManifest.Problem);

            // 4. Path-traversal entry in manifest must fail strict verification.
            File.WriteAllText(manifestPath, $"{new string('a', 64)} 10 ../escape.nhd\n");
            StrictVerificationResult traversalManifest = SaveRollbackGuard.VerifyStrict(kept);
            Assert(!traversalManifest.IsValid && traversalManifest.Problem!.Contains("unsafe manifest file name", StringComparison.Ordinal),
                "Path traversal in manifest must be rejected: " + traversalManifest.Problem);

            // 5. Extra untracked file in .lastgood must fail strict verification.
            WriteSaveFolder(folder, FakeSaveFiles(fill: 5));
            SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now.AddMinutes(4));
            File.WriteAllBytes(Path.Combine(kept, "extra.bin"), [1, 2, 3]);
            StrictVerificationResult extraFile = SaveRollbackGuard.VerifyStrict(kept);
            Assert(!extraFile.IsValid && extraFile.Problem!.Contains("not in the manifest", StringComparison.Ordinal),
                "Extra untracked file must be rejected: " + extraFile.Problem);
        }
        finally
        {
            Directory.Delete(saves, recursive: true);
        }
    }

    [Test("SaveRollback.Window1AndWindow2FailedCommitRecoveryToLastGood")]
    private static void SaveRollbackWindow1AndWindow2FailedCommitRecoveryToLastGood()
    {
        string saves = NewSavesDirectory();
        try
        {
            DateTimeOffset now = new(2026, 12, 3, 1, 10, 0, TimeSpan.Zero);
            string folder = WriteSaveFolder(Path.Combine(saves, "Sunset.sims3"), FakeSaveFiles(fill: 4));
            string kept = SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Sunset.sims3"), now);

            // Window-1 fault during Generation 2 staging: Generation 1 .lastgood stays intact.
            WriteSaveFolder(folder, FakeSaveFiles(fill: 8));
            bool w1Threw = false;
            try
            {
                SaveRollbackGuard.CommitLastGood(
                    folder,
                    WorldSave.ReadFolder(folder, "Sunset.sims3"),
                    now.AddMinutes(1),
                    fault: CommitFaultStage.Window1BeforeSwap);
            }
            catch (IOException)
            {
                w1Threw = true;
            }
            Assert(w1Threw, "Window-1 fault must throw.");
            Assert(SaveRollbackGuard.VerifyStrict(kept).IsValid && File.ReadAllBytes(Path.Combine(kept, "Meta.data"))[0x60] == 4,
                "Window-1 fault must leave Generation 1 .lastgood intact.");
            Assert(!Directory.Exists(kept + SaveRollbackGuard.IncomingSuffix), "Window-1 fault must clean up .incoming.");

            // Window-2 fault with in-process rollback: Generation 1 .lastgood is restored from .old immediately.
            bool w2InProcessThrew = false;
            try
            {
                SaveRollbackGuard.CommitLastGood(
                    folder,
                    WorldSave.ReadFolder(folder, "Sunset.sims3"),
                    now.AddMinutes(2),
                    fault: CommitFaultStage.Window2AfterMovingExistingToOld,
                    rollbackWindow2FaultInProcess: true);
            }
            catch (IOException)
            {
                w2InProcessThrew = true;
            }
            Assert(w2InProcessThrew, "Window-2 fault must throw.");
            Assert(SaveRollbackGuard.VerifyStrict(kept).IsValid && File.ReadAllBytes(Path.Combine(kept, "Meta.data"))[0x60] == 4,
                "In-process Window-2 rollback must preserve Generation 1 .lastgood.");

            // Window-2 crash simulation (no in-process rollback): .lastgood is absent, .lastgood.old holds Gen 1,
            // AND main .sims3 is damaged mid-save.
            bool w2CrashThrew = false;
            try
            {
                SaveRollbackGuard.CommitLastGood(
                    folder,
                    WorldSave.ReadFolder(folder, "Sunset.sims3"),
                    now.AddMinutes(3),
                    fault: CommitFaultStage.Window2AfterMovingExistingToOld,
                    rollbackWindow2FaultInProcess: false);
            }
            catch (IOException)
            {
                w2CrashThrew = true;
            }
            Assert(w2CrashThrew, "Window-2 crash simulation must throw.");
            Assert(!Directory.Exists(kept) && Directory.Exists(kept + SaveRollbackGuard.OldSuffix),
                "Crash in Window 2 leaves .lastgood missing and .lastgood.old present.");

            // Corrupt the main .sims3 folder too (worst-case crash mid-commit: truncated DBPF .nhd).
            File.WriteAllBytes(Path.Combine(folder, "Sunset Valley_0x0859db3c.nhd"), FakeDbpf(12, 4096)[..2000]);
            BootRecoveryResult recovered = SaveRollbackGuard.EnsureBootableOrFailClosed(folder, now.AddMinutes(4));
            Assert(recovered.CanBoot && recovered.Restored && recovered.RecoveredWindow2Backup,
                "Boot recovery must promote .lastgood.old and restore .sims3: " + recovered.Detail);
            Assert(SaveRollbackGuard.VerifyStrict(kept).IsValid && File.ReadAllBytes(Path.Combine(kept, "Meta.data"))[0x60] == 4,
                ".lastgood must be recovered to Generation 1.");
            Assert(File.ReadAllBytes(Path.Combine(folder, "Meta.data"))[0x60] == 4
                && LastGoodSave.Problem(WorldSave.ReadFolder(folder, "Sunset.sims3").Files) == null,
                "Restored .sims3 must match Generation 1 byte-exact.");

            // Corrupt .lastgood.old when .lastgood is missing -> must fail closed and NOT promote corrupt .old.
            Directory.Move(kept, kept + SaveRollbackGuard.OldSuffix);
            File.WriteAllBytes(Path.Combine(kept + SaveRollbackGuard.OldSuffix, "Meta.data"), [99, 98, 97]);
            File.Delete(Path.Combine(folder, "Sunset Valley_0x0859db3c.nhd"));
            BootRecoveryResult corruptOld = SaveRollbackGuard.EnsureBootableOrFailClosed(folder, now.AddMinutes(5));
            Assert(!corruptOld.CanBoot && !corruptOld.Restored && !corruptOld.RecoveredWindow2Backup && !Directory.Exists(kept),
                "Corrupt .lastgood.old must never be promoted or restored: " + corruptOld.Detail);
        }
        finally
        {
            Directory.Delete(saves, recursive: true);
        }
    }
}
