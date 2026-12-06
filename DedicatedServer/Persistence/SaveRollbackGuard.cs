using System.Globalization;
using System.Security.Cryptography;
using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Persistence;

/// <summary>
/// Injectable fault stages for deterministic testing of Window-1 (staging) and Window-2
/// (post-move) atomic commit failures in <see cref="SaveRollbackGuard"/>.
/// </summary>
public enum CommitFaultStage
{
    None = 0,
    Window1BeforeSwap = 1,
    Window2AfterMovingExistingToOld = 2,
}

/// <summary>Result of strict SHA-256 + manifest + DBPF validation of a <c>.lastgood</c> folder.</summary>
public sealed record StrictVerificationResult(
    bool IsValid,
    string? Problem,
    IReadOnlyList<LastGoodSave.ManifestEntry> Entries);

/// <summary>Result of boot-time save integrity check and fail-closed rollback recovery.</summary>
public sealed record BootRecoveryResult(
    bool CanBoot,
    bool Restored,
    bool RecoveredWindow2Backup,
    string Detail);

/// <summary>
/// / controller-side Guard A: atomic <c>&lt;Name&gt;.sims3.lastgood</c> rotation
/// with strict SHA-256 manifest verification, Window-2 (<c>.lastgood.old</c>) crash recovery,
/// and fail-closed boot restore that refuses corrupt/partial backups instead of silently
/// falling back to a stock town.
/// </summary>
public static class SaveRollbackGuard
{
    public const string OldSuffix = ".old";
    public const string IncomingSuffix = ".incoming";
    public const string RestoringSuffix = ".restoring";

    /// <summary>
    /// Strictly verifies a <c>.lastgood</c> directory: valid manifest with zero malformed or
    /// duplicate lines, safe file names, exact lengths and SHA-256 hashes for every file, no
    /// untracked files or subdirectories, and structural wholeness via <see cref="LastGoodSave.Problem"/>.
    /// </summary>
    public static StrictVerificationResult VerifyStrict(string lastGoodFolder)
    {
        if (!Directory.Exists(lastGoodFolder))
        {
            return new StrictVerificationResult(false, "last-good folder missing", Array.Empty<LastGoodSave.ManifestEntry>());
        }

        if (Directory.GetDirectories(lastGoodFolder).Length > 0)
        {
            return new StrictVerificationResult(false, "unexpected subdirectory in last-good folder", Array.Empty<LastGoodSave.ManifestEntry>());
        }

        string manifestPath = Path.Combine(lastGoodFolder, LastGoodSave.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return new StrictVerificationResult(false, "no manifest", Array.Empty<LastGoodSave.ManifestEntry>());
        }

        if (!TryParseManifestStrict(File.ReadAllText(manifestPath), out List<LastGoodSave.ManifestEntry> entries, out string? parseError))
        {
            return new StrictVerificationResult(false, parseError, Array.Empty<LastGoodSave.ManifestEntry>());
        }

        List<WorldSaveFile> files = new(entries.Count);
        foreach (LastGoodSave.ManifestEntry entry in entries)
        {
            string filePath = Path.Combine(lastGoodFolder, entry.Name);
            if (!File.Exists(filePath))
            {
                return new StrictVerificationResult(false, $"{entry.Name} missing", Array.Empty<LastGoodSave.ManifestEntry>());
            }

            byte[] data = File.ReadAllBytes(filePath);
            if (data.Length != entry.Length || !string.Equals(Sha256(data), entry.Sha256, StringComparison.Ordinal))
            {
                return new StrictVerificationResult(false, $"{entry.Name} does not match its manifest", Array.Empty<LastGoodSave.ManifestEntry>());
            }

            files.Add(new WorldSaveFile(entry.Name, data));
        }

        int actualDataFiles = Directory.GetFiles(lastGoodFolder).Length - 1;
        if (actualDataFiles != entries.Count)
        {
            return new StrictVerificationResult(
                false,
                $"{actualDataFiles - entries.Count} file(s) not in the manifest",
                Array.Empty<LastGoodSave.ManifestEntry>());
        }

        string? structuralProblem = LastGoodSave.Problem(files);
        if (structuralProblem != null)
        {
            return new StrictVerificationResult(false, $"last-good save is not whole ({structuralProblem})", Array.Empty<LastGoodSave.ManifestEntry>());
        }

        return new StrictVerificationResult(true, null, entries);
    }

    /// <summary>
    /// Recovers a Window-2 failed-commit remnant: if <paramref name="lastGoodFolder"/> is absent
    /// and <c>&lt;lastGoodFolder&gt;.old</c> exists and passes strict verification, atomically
    /// moves <c>.old</c> back into place. Corrupt <c>.old</c> folders are never promoted.
    /// </summary>
    public static bool RecoverWindow2BackupIfNeeded(string lastGoodFolder)
    {
        string target = Path.TrimEndingDirectorySeparator(lastGoodFolder);
        string old = target + OldSuffix;
        if (Directory.Exists(target) || !Directory.Exists(old))
        {
            return false;
        }

        StrictVerificationResult check = VerifyStrict(old);
        if (!check.IsValid)
        {
            return false;
        }

        LastGoodSave.ClearReadOnlyAttributes(old);
        Directory.Move(old, target);
        return true;
    }

    /// <summary>
    /// Atomically rotates <paramref name="save"/> into <c>&lt;Name&gt;.sims3.lastgood</c> with a
    /// verified SHA-256 manifest. Recovers any pending Window-2 <c>.old</c> backup first, rejects
    /// partial/corrupt saves before modifying the existing backup, and supports injectable faults.
    /// </summary>
    public static string CommitLastGood(
        string saveFolder,
        WorldSave save,
        DateTimeOffset now,
        CommitFaultStage fault = CommitFaultStage.None,
        bool rollbackWindow2FaultInProcess = true)
    {
        string target = LastGoodSave.FolderFor(saveFolder);
        RecoverWindow2BackupIfNeeded(target);

        string? problem = LastGoodSave.Problem(save.Files);
        if (problem != null)
        {
            throw new InvalidDataException($"not kept: the save is not whole ({problem})");
        }

        string staging = target + IncomingSuffix;
        DeleteIfPresent(staging);
        Directory.CreateDirectory(staging);

        bool cleanupStaging = true;
        try
        {
            List<LastGoodSave.ManifestEntry> entries = new();
            foreach (WorldSaveFile file in save.Files)
            {
                if (file.Name == LastGoodSave.ManifestFileName)
                {
                    continue;
                }

                if (!IsSafeFileName(file.Name))
                {
                    throw new InvalidDataException($"unsafe save file name: {file.Name}");
                }

                string path = Path.Combine(staging, file.Name);
                using (FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
                {
                    stream.Write(file.Data);
                    stream.Flush(flushToDisk: true);
                }

                string expected = Sha256(file.Data);
                string written = Sha256(File.ReadAllBytes(path));
                if (!string.Equals(written, expected, StringComparison.Ordinal))
                {
                    throw new IOException($"{file.Name} read back as {written}, written as {expected}");
                }

                entries.Add(new LastGoodSave.ManifestEntry(file.Name, file.Data.Length, expected));
            }

            string saveFolderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(saveFolder));
            File.WriteAllText(
                Path.Combine(staging, LastGoodSave.ManifestFileName),
                LastGoodSave.FormatManifest(saveFolderName, now, entries));

            StrictVerificationResult stagedCheck = VerifyStrict(staging);
            if (!stagedCheck.IsValid)
            {
                throw new InvalidDataException($"staged last-good verification failed: {stagedCheck.Problem}");
            }

            if (fault == CommitFaultStage.Window1BeforeSwap)
            {
                throw new IOException("Injected Window-1 failure before swap.");
            }

            string old = target + OldSuffix;
            DeleteIfPresent(old);
            bool movedExisting = false;
            if (Directory.Exists(target))
            {
                LastGoodSave.ClearReadOnlyAttributes(target);
                Directory.Move(target, old);
                movedExisting = true;
            }

            try
            {
                if (fault == CommitFaultStage.Window2AfterMovingExistingToOld)
                {
                    throw new IOException("Injected Window-2 failure after moving existing .lastgood to .old.");
                }

                Directory.Move(staging, target);
                cleanupStaging = false;
                DeleteIfPresent(old);
                return target;
            }
            catch
            {
                if (movedExisting && rollbackWindow2FaultInProcess && !Directory.Exists(target) && Directory.Exists(old))
                {
                    Directory.Move(old, target);
                }

                throw;
            }
        }
        finally
        {
            if (cleanupStaging)
            {
                DeleteIfPresent(staging);
            }
        }
    }

    /// <summary>
    /// Boot-time guard: recovers any Window-2 <c>.lastgood.old</c> remnant first, then checks
    /// <paramref name="saveFolder"/>. If the save is missing or corrupt, restores from a strictly
    /// verified <c>.lastgood</c> copy (preserving the broken folder aside); if no valid backup
    /// exists, fails closed (<c>CanBoot == false</c>) rather than silently booting a stock world.
    /// </summary>
    public static BootRecoveryResult EnsureBootableOrFailClosed(string saveFolder, DateTimeOffset now)
    {
        string canonical = Path.TrimEndingDirectorySeparator(saveFolder);
        string lastGood = LastGoodSave.FolderFor(canonical);
        bool recoveredWindow2 = RecoverWindow2BackupIfNeeded(lastGood);

        List<WorldSaveFile>? saveFiles = Directory.Exists(canonical) ? ReadTopLevelFiles(canonical) : null;
        string? saveProblem = saveFiles == null ? "missing" : LastGoodSave.Problem(saveFiles);
        StrictVerificationResult copyCheck = VerifyStrict(lastGood);

        if (saveProblem == null)
        {
            string copyNote = copyCheck.IsValid
                ? "last-good backup verified"
                : $"last-good backup invalid ({copyCheck.Problem})";
            return new BootRecoveryResult(
                CanBoot: true,
                Restored: false,
                RecoveredWindow2Backup: recoveredWindow2,
                Detail: $"save is whole; {copyNote}");
        }

        if (!copyCheck.IsValid)
        {
            return new BootRecoveryResult(
                CanBoot: false,
                Restored: false,
                RecoveredWindow2Backup: recoveredWindow2,
                Detail: $"REFUSED: save is not whole ({saveProblem}) and no valid last-good copy exists ({copyCheck.Problem}); refusing to overwrite with stock world.");
        }

        string? aside = null;
        if (saveFiles != null)
        {
            aside = UniqueBrokenFolderPath(canonical, now);
            LastGoodSave.ClearReadOnlyAttributes(canonical);
            Directory.Move(canonical, aside);
        }

        string restoring = canonical + RestoringSuffix;
        DeleteIfPresent(restoring);
        Directory.CreateDirectory(restoring);
        try
        {
            foreach (LastGoodSave.ManifestEntry entry in copyCheck.Entries)
            {
                string src = Path.Combine(lastGood, entry.Name);
                string dst = Path.Combine(restoring, entry.Name);
                byte[] bytes = File.ReadAllBytes(src);
                using (FileStream stream = new(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                if (!string.Equals(Sha256(File.ReadAllBytes(dst)), entry.Sha256, StringComparison.Ordinal))
                {
                    throw new IOException($"Restored file {entry.Name} failed readback SHA-256 verification.");
                }
            }

            Directory.Move(restoring, canonical);
            return new BootRecoveryResult(
                CanBoot: true,
                Restored: true,
                RecoveredWindow2Backup: recoveredWindow2,
                Detail: $"NOT WHOLE ({saveProblem}): restored verified {Path.GetFileName(lastGood)}"
                    + (aside != null ? $", broken save moved aside to {Path.GetFileName(aside)}" : string.Empty));
        }
        catch
        {
            DeleteIfPresent(restoring);
            if (aside != null && !Directory.Exists(canonical) && Directory.Exists(aside))
            {
                Directory.Move(aside, canonical);
            }
            throw;
        }
    }

    private static bool TryParseManifestStrict(
        string text,
        out List<LastGoodSave.ManifestEntry> entries,
        out string? error)
    {
        entries = new List<LastGoodSave.ManifestEntry>();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            string[] parts = line.Split(' ', 3);
            if (parts.Length != 3)
            {
                error = "malformed manifest line";
                return false;
            }

            string sha256 = parts[0];
            if (!IsLowerHexSha256(sha256))
            {
                error = "invalid manifest sha256 digest";
                return false;
            }

            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long length))
            {
                error = "invalid manifest file length";
                return false;
            }

            string name = parts[2];
            if (!IsSafeFileName(name))
            {
                error = $"unsafe manifest file name '{name}'";
                return false;
            }

            if (!seen.Add(name))
            {
                error = $"duplicate manifest entry '{name}'";
                return false;
            }

            entries.Add(new LastGoodSave.ManifestEntry(name, length, sha256));
        }

        if (entries.Count == 0)
        {
            error = "empty manifest";
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsSafeFileName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && name != "."
        && name != ".."
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains('/', StringComparison.Ordinal)
        && !name.Contains('\\', StringComparison.Ordinal)
        && Path.GetFileName(name) == name
        && name != LastGoodSave.ManifestFileName;

    private static bool IsLowerHexSha256(string text)
    {
        if (text.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static string UniqueBrokenFolderPath(string canonical, DateTimeOffset now)
    {
        string baseAside = $"{canonical}.broken-{now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        if (!Directory.Exists(baseAside))
        {
            return baseAside;
        }

        for (int i = 1; ; i++)
        {
            string candidate = $"{baseAside}-{i}";
            if (!Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static List<WorldSaveFile> ReadTopLevelFiles(string folder) =>
        Directory.GetFiles(folder).Select(p => new WorldSaveFile(Path.GetFileName(p), File.ReadAllBytes(p))).ToList();

    private static void DeleteIfPresent(string folder) => LastGoodSave.DeleteIfPresent(folder);

    private static string Sha256(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
