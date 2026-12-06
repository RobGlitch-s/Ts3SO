using System.Diagnostics;
using System.Reflection;
using System.Text;
using SimsOnline.DedicatedServer.Authority;
using SimsOnline.DedicatedServer.HostBridge;
using SimsOnline.DedicatedServer.Persistence;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("DesktopLauncher.DetectsNonDefaultDesktopsAndHonorsOverrides")]
    private static void DesktopLauncherDetectsNonDefaultDesktopsAndHonorsOverrides()
    {
        Assert(DesktopProcessLauncher.ShouldForceDefaultDesktop("exebox-QIOSG6H3XW3ED5ONJOIESGC3KJ"),
            "Non-Default virtual desktop (exebox-*) must trigger WinSta0\\Default override.");
        Assert(!DesktopProcessLauncher.ShouldForceDefaultDesktop("Default"),
            "Default desktop must not require override.");
        Assert(!DesktopProcessLauncher.ShouldForceDefaultDesktop("default"),
            "Desktop name check must be case-insensitive.");
        Assert(!DesktopProcessLauncher.ShouldForceDefaultDesktop(null)
            && !DesktopProcessLauncher.ShouldForceDefaultDesktop("   "),
            "Null/blank desktop name must not force an override.");

        Assert(DesktopProcessLauncher.ResolveDesktopOverride("exebox-ABC", null) == @"WinSta0\Default",
            "Non-Default thread desktop should resolve to WinSta0\\Default.");
        Assert(DesktopProcessLauncher.ResolveDesktopOverride("Default", null) == null,
            "Default desktop with no override should inherit normally.");
        Assert(DesktopProcessLauncher.ResolveDesktopOverride("exebox-ABC", "inherit") == null,
            "'inherit' override must disable desktop redirection.");
        Assert(DesktopProcessLauncher.ResolveDesktopOverride("exebox-ABC", "0") == null,
            "'0' override must disable desktop redirection.");
        Assert(DesktopProcessLauncher.ResolveDesktopOverride("Default", "Default") == @"WinSta0\Default",
            "Explicit short desktop name must normalize under the window station.");
        Assert(DesktopProcessLauncher.ResolveDesktopOverride("Default", @"WinSta0\Custom") == @"WinSta0\Custom",
            "Explicit qualified desktop name must pass through unchanged.");
    }

    [Test("DesktopLauncher.QuotesWindowsCommandLineArgumentsAndEnvBlock")]
    private static void DesktopLauncherQuotesWindowsCommandLineArgumentsAndEnvBlock()
    {
        ProcessStartInfo info = new()
        {
            FileName = @"S:\Games\The Sims 3\Game\Bin\TS3W.exe",
        };
        info.ArgumentList.Add("-no-intro");
        info.ArgumentList.Add(@"path with spaces\");
        info.ArgumentList.Add("say \"hi\"");

        string cmdline = DesktopProcessLauncher.BuildCommandLine(info);
        Assert(cmdline == "\"S:\\Games\\The Sims 3\\Game\\Bin\\TS3W.exe\" -no-intro \"path with spaces\\\\\" \"say \\\"hi\\\"\"",
            "Unexpected CreateProcessW command line: " + cmdline);

        char[] envBlock = DesktopProcessLauncher.BuildUnicodeEnvironmentBlock(new Dictionary<string, string?>
        {
            ["B_VAR"] = "two",
            ["a_var"] = "one",
            ["EMPTY"] = null,
        });
        string joined = new string(envBlock);
        Assert(joined == "a_var=one\0B_VAR=two\0\0", "Environment block must be sorted and double-NUL terminated.");
    }

    [Test("DesktopLauncher.QueriesCurrentDesktopAndWiresHostLaunchSeam")]
    private static void DesktopLauncherQueriesCurrentDesktopAndWiresHostLaunchSeam()
    {
        if (OperatingSystem.IsWindows())
        {
            string? desktop = DesktopProcessLauncher.GetCurrentDesktopName();
            string? winsta = DesktopProcessLauncher.GetCurrentWindowStationName();
            Assert(!string.IsNullOrWhiteSpace(desktop), "Windows thread desktop name should be readable.");
            Assert(!string.IsNullOrWhiteSpace(winsta), "Windows process window station should be readable.");
        }

        // Verify HeadlessSims3Host routes Windows process launch through StartProcess seam without launching TS3W.exe.
        HeadlessSims3Host host = new(SessionConfig.FromArgs(["--ts3", @"C:\Fake\TS3W.exe"]));
        ProcessStartInfo? captured = null;
        host.StartProcess = startInfo =>
        {
            captured = startInfo;
            throw new InvalidOperationException("sentinel-captured");
        };

        MethodInfo launchMethod = typeof(HeadlessSims3Host).GetMethod(
            "LaunchHostProcess",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (OperatingSystem.IsWindows())
        {
            bool caughtSentinel = false;
            try
            {
                launchMethod.Invoke(host, [CancellationToken.None]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException?.Message == "sentinel-captured")
            {
                caughtSentinel = true;
            }

            Assert(caughtSentinel, "Windows LaunchHostProcess must invoke StartProcess seam.");
            Assert(captured != null && captured.FileName == @"C:\Fake\TS3W.exe" && !captured.UseShellExecute,
                "Captured StartInfo must target configured TS3W.exe with UseShellExecute=false.");
        }
    }

    [Test("HostRollback.CheckBootSaveRecoversWindow2AndFailsClosed")]
    private static void HostRollbackCheckBootSaveRecoversWindow2AndFailsClosed()
    {
        string saves = NewSavesDirectory();
        string? prevEnv = Environment.GetEnvironmentVariable("SIMSONLINE_SERVER_SAVES_DIR");
        try
        {
            Environment.SetEnvironmentVariable("SIMSONLINE_SERVER_SAVES_DIR", saves);
            DateTimeOffset now = new(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);

            string folder = WriteSaveFolder(Path.Combine(saves, "Option4BookChain.sims3"), FakeSaveFiles(fill: 6));
            string kept = SaveRollbackGuard.CommitLastGood(folder, WorldSave.ReadFolder(folder, "Option4BookChain.sims3"), now);

            // Simulate ReadOnly attributes on both .sims3 and .lastgood.old + corrupt .sims3 + Window-2 crash.
            string old = kept + SaveRollbackGuard.OldSuffix;
            Directory.Move(kept, old);
            SetReadOnlyRecursive(old);
            File.WriteAllBytes(Path.Combine(folder, "Sunset Valley_0x0859db3c.nhd"), FakeDbpf(12, 4096)[..1024]);
            SetReadOnlyRecursive(folder);

            MethodInfo checkBootSave = typeof(HeadlessSims3Host).GetMethod(
                "CheckBootSave",
                BindingFlags.Static | BindingFlags.NonPublic)!;

            checkBootSave.Invoke(null, ["Option4BookChain.sims3"]);
            Assert(Directory.Exists(kept) && !Directory.Exists(old),
                "CheckBootSave must recover Window-2 .lastgood.old even when main save and .lastgood had ReadOnly attributes.");
            Assert(SaveRollbackGuard.VerifyStrict(kept).IsValid, "Recovered .lastgood must pass strict verification.");
            Assert(LastGoodSave.Problem(WorldSave.ReadFolder(folder, "Option4BookChain.sims3").Files) == null,
                "Restored main save must be structurally whole.");

            // Corrupt both main save and .lastgood -> CheckBootSave must fail closed (InvalidDataException).
            File.Delete(Path.Combine(folder, "Sunset Valley_0x0859db3c.nhd"));
            File.WriteAllBytes(Path.Combine(kept, "Meta.data"), [1, 2, 3]);
            bool failedClosed = false;
            try
            {
                checkBootSave.Invoke(null, ["Option4BookChain.sims3"]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException ide
                && ide.Message.StartsWith("REFUSED:", StringComparison.Ordinal))
            {
                failedClosed = true;
            }

            Assert(failedClosed, "CheckBootSave must fail closed when save and .lastgood are both corrupt.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIMSONLINE_SERVER_SAVES_DIR", prevEnv);
            LastGoodSave.DeleteIfPresent(saves);
        }
    }

    [Test("HostRollback.CheckpointCommitsStrictVerifiedLastGood")]
    private static void HostRollbackCheckpointCommitsStrictVerifiedLastGood()
    {
        using Error16Fixture fixture = new("Option4BookChain-checkpoint.sims3");
        WorldSave? world = fixture.Checkpoint();
        Assert(world != null && world.FolderName == "Option4BookChain-checkpoint.sims3",
            "Checkpoint must return canonical .sims3 save.");
        string kept = Path.Combine(fixture.Root, "Option4BookChain-checkpoint.sims3.lastgood");
        StrictVerificationResult verification = SaveRollbackGuard.VerifyStrict(kept);
        Assert(verification.IsValid && verification.Entries.Count == 4,
            "HeadlessSims3Host checkpoint must commit via SaveRollbackGuard with strict SHA-256 manifest.");
    }

    [Test("CheckpointError16.PreSavePrepClearsReadOnlyAndIsolatesCheckpointTarget")]
    private static void CheckpointError16PreSavePrepClearsReadOnlyAndIsolatesCheckpointTarget()
    {
        string saves = NewSavesDirectory();
        try
        {
            // Reproduce exact Wave 2 #80 on-disk hazard: ReadOnly .sims3 + ReadOnly empty .backup + leftover .bad.
            string target = WriteSaveFolder(Path.Combine(saves, "Option4BookChain-checkpoint.sims3"), FakeSaveFiles(fill: 3));
            string backup = target + ".backup";
            string bad = WriteSaveFolder(target + ".bad", FakeSaveFiles(fill: 4));
            Directory.CreateDirectory(backup);
            SetReadOnlyRecursive(target);
            SetReadOnlyRecursive(backup);
            SetReadOnlyRecursive(bad);

            using (HeadlessSims3Host.PreparedSaveTargets prepared =
                HeadlessSims3Host.PrepareSaveTargets("Option4BookChain-checkpoint.sims3", isolateSeparateCheckpoint: true, [saves]))
            {
                Assert(!Directory.Exists(bad), "Leftover .bad folder must be deleted before SAVE_GAME.");
                Assert(!Directory.Exists(backup), "Leftover ReadOnly .backup folder must be deleted before SAVE_GAME.");
                Assert(!Directory.Exists(target), "Existing separate checkpoint folder should be moved aside before SAVE_GAME.");
                Assert(Directory.Exists(target + ".pre-save-aside"), "Prior checkpoint must be preserved at .pre-save-aside until save completes.");
            }

            // Disposing without OnSuccess simulates failure -> prior checkpoint is restored!
            Assert(Directory.Exists(target) && File.ReadAllBytes(Path.Combine(target, "Meta.data"))[0x60] == 3,
                "Failed save must restore prior checkpoint from .pre-save-aside.");
            Assert(!Directory.Exists(target + ".pre-save-aside"), ".pre-save-aside must be cleaned up after rollback.");
            Assert((File.GetAttributes(target) & FileAttributes.ReadOnly) == 0,
                "Restored checkpoint must not retain ReadOnly directory attribute.");
        }
        finally
        {
            LastGoodSave.DeleteIfPresent(saves);
        }
    }

    [Test("CheckpointError16.RecoversWhenFirstSaveReturnsError16AndSecondSucceeds")]
    private static void CheckpointError16RecoversWhenFirstSaveReturnsError16AndSecondSucceeds()
    {
        using Error16Fixture fixture = new("Option4BookChain-checkpoint.sims3");
        // Pre-populate a ReadOnly existing checkpoint + ReadOnly .backup to mirror Wave 2 #80.
        string target = WriteSaveFolder(Path.Combine(fixture.Root, "Option4BookChain-checkpoint.sims3"), FakeSaveFiles(fill: 2));
        string backup = target + ".backup";
        Directory.CreateDirectory(backup);
        SetReadOnlyRecursive(target);
        SetReadOnlyRecursive(backup);

        fixture.Behavior = Error16Behavior.FailFirstThenSucceed;
        fixture.Fill = 8;

        WorldSave? world = fixture.Checkpoint();
        Assert(world != null && world.Files.Single(f => f.Name == "Meta.data").Data.SequenceEqual(FakeDbpf(1, 64, 8)),
            "Checkpoint must succeed after error-16 cleanup and retry.");
        Assert(fixture.SaveAttempts == 2, $"Expected 2 SAVE_GAME attempts, got {fixture.SaveAttempts}.");
        Assert(!Directory.Exists(target + ".bad") && !Directory.Exists(target + ".pre-save-aside"),
            "No .bad or .pre-save-aside remnants may remain after retry succeeds.");
        Assert(SaveRollbackGuard.VerifyStrict(target + ".lastgood").IsValid,
            "Recovered save must be committed to SaveRollbackGuard.");
    }

    [Test("CheckpointError16.PromotesVerifiedWholeBadSaveWhenRetryStillHitsError16")]
    private static void CheckpointError16PromotesVerifiedWholeBadSaveWhenRetryStillHitsError16()
    {
        using Error16Fixture fixture = new("Option4BookChain-checkpoint.sims3");
        fixture.Behavior = Error16Behavior.AlwaysFailWithWholeBad;
        fixture.Fill = 11;

        WorldSave? world = fixture.Checkpoint();
        Assert(world != null && world.Files.Single(f => f.Name == "Meta.data").Data.SequenceEqual(FakeDbpf(1, 64, 11)),
            "Verified DBPF-whole .bad save must be promoted when repeated error 16 occurs.");
        Assert(fixture.SaveAttempts == 2, $"Expected 2 SAVE_GAME attempts before .bad promotion, got {fixture.SaveAttempts}.");
        Assert(!Directory.Exists(Path.Combine(fixture.Root, "Option4BookChain-checkpoint.sims3.bad")),
            "Promoted .bad folder should move to canonical .sims3 target.");
        Assert(SaveRollbackGuard.VerifyStrict(Path.Combine(fixture.Root, "Option4BookChain-checkpoint.sims3.lastgood")).IsValid,
            "Promoted save must be committed to SaveRollbackGuard.");
    }

    [Test("CheckpointError16.FailsClosedAndRestoresAsideWhenRetryFailsWithCorruptBad")]
    private static void CheckpointError16FailsClosedAndRestoresAsideWhenRetryFailsWithCorruptBad()
    {
        using Error16Fixture fixture = new("Option4BookChain-checkpoint.sims3");
        string target = WriteSaveFolder(Path.Combine(fixture.Root, "Option4BookChain-checkpoint.sims3"), FakeSaveFiles(fill: 5));
        fixture.Behavior = Error16Behavior.AlwaysFailWithCorruptBad;

        bool threw = false;
        try
        {
            fixture.Checkpoint();
        }
        catch (InvalidOperationException ex) when (HeadlessSims3Host.IsSaveError16(ex.Message))
        {
            threw = true;
        }

        Assert(threw, "Repeated error 16 with corrupt .bad must fail closed.");
        Assert(Directory.Exists(target) && File.ReadAllBytes(Path.Combine(target, "Meta.data"))[0x60] == 5,
            "Original checkpoint save must be restored from .pre-save-aside when recovery fails.");
    }

    private static void SetReadOnlyRecursive(string dir)
    {
        foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        }

        foreach (string sub in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(sub, File.GetAttributes(sub) | FileAttributes.ReadOnly);
        }

        File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.ReadOnly);
    }

    private enum Error16Behavior
    {
        Succeed,
        FailFirstThenSucceed,
        AlwaysFailWithWholeBad,
        AlwaysFailWithCorruptBad,
    }

    private sealed class Error16Fixture : IDisposable
    {
        private readonly string? _prevRoot = Environment.GetEnvironmentVariable("SIMSONLINE_SERVER_SAVES_DIR");
        private readonly string? _prevReuse = Environment.GetEnvironmentVariable("SIMSONLINE_JOIN_REUSE");
        private readonly string? _prevSlot = Environment.GetEnvironmentVariable("SIMSONLINE_CHECKPOINT_SAVE");
        private readonly PinnedHostBridge _bridge;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

        public string Root { get; } = NewSavesDirectory();
        public HeadlessSims3Host Host { get; }
        public CancellationToken Token => _timeout.Token;
        public byte Fill { get; set; } = 7;
        public Error16Behavior Behavior { get; set; } = Error16Behavior.Succeed;
        public int SaveAttempts { get; private set; }

        public Error16Fixture(string checkpointSlot)
        {
            Environment.SetEnvironmentVariable("SIMSONLINE_SERVER_SAVES_DIR", Root);
            Environment.SetEnvironmentVariable("SIMSONLINE_JOIN_REUSE", "1");
            Environment.SetEnvironmentVariable("SIMSONLINE_CHECKPOINT_SAVE", null);
            WriteSaveFolder(Path.Combine(Root, "Option4BookChain.sims3"), FakeSaveFiles(fill: 3));
            Host = new HeadlessSims3Host(SessionConfig.FromArgs(["--save", "Option4BookChain.sims3", "--checkpoint-save", checkpointSlot]));
            typeof(HeadlessSims3Host).GetField("_started", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Host, true);
            _bridge = new PinnedHostBridge(Host.Bridge);
            Host.Bridge.FrameRecord += Reply;
        }

        private void Reply(string frame)
        {
            if (!frame.StartsWith("ctl->host", StringComparison.Ordinal))
            {
                return;
            }

            string[] command = frame[(frame.IndexOf(" slot=", StringComparison.Ordinal) + 1)..].Split(' ', 2)[1].Split('|');
            Guid correlation = Guid.Parse(command[1]);
            bool accepted = true;
            string? reason = null;
            string? report = null;

            if (command[0] == "SAVE_GAME")
            {
                SaveAttempts++;
                string name = Encoding.UTF8.GetString(Convert.FromHexString(command[2]));
                string targetDir = Path.Combine(Root, name);

                bool failThisAttempt = Behavior switch
                {
                    Error16Behavior.FailFirstThenSucceed => SaveAttempts == 1,
                    Error16Behavior.AlwaysFailWithWholeBad => true,
                    Error16Behavior.AlwaysFailWithCorruptBad => true,
                    _ => false,
                };

                if (failThisAttempt)
                {
                    accepted = false;
                    reason = $"LoadSaveManager.SaveGame error code 16: {name}";
                    List<WorldSaveFile> badFiles = FakeSaveFiles(Fill);
                    if (Behavior == Error16Behavior.AlwaysFailWithCorruptBad)
                    {
                        badFiles[2] = badFiles[2] with { Data = badFiles[2].Data[..^200] };
                    }
                    WriteSaveFolder(targetDir + ".bad", badFiles);
                }
                else
                {
                    WriteSaveFolder(targetDir, FakeSaveFiles(Fill));
                }
            }
            else
            {
                Assert(command[0] == "SACS_RECORDER", "Unexpected bridge command: " + command[0]);
                report = command[2] == "fingerprint-scope" ? "fingerprint-scope=ok" : "fingerprint=empty";
            }

            Array.Clear(_bridge.Region, BridgeSharedRegionLayout.SlotByteOffset(0), BridgeSharedRegionLayout.SlotSize);
            var pending = (System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource<BridgeResponse>>)
                HostBridgeField("_pending").GetValue(Host.Bridge)!;
            Assert(pending.TryRemove(correlation, out var completion), "Outgoing command must be pending.");
            completion.SetResult(new BridgeResponse(correlation, accepted, reason, null, report));
        }

        public WorldSave? Checkpoint()
        {
            WorldSave? world = Host.CheckpointWorldAsync(Token).GetAwaiter().GetResult();
            DrainLastGood();
            return world;
        }

        private void DrainLastGood()
        {
            var gate = (SemaphoreSlim)typeof(HeadlessSims3Host).GetField("_lastGoodGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Host)!;
            gate.Wait(Token);
            gate.Release();
        }

        public void Dispose()
        {
            DrainLastGood();
            Host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _bridge.Dispose();
            _timeout.Dispose();
            Environment.SetEnvironmentVariable("SIMSONLINE_SERVER_SAVES_DIR", _prevRoot);
            Environment.SetEnvironmentVariable("SIMSONLINE_JOIN_REUSE", _prevReuse);
            Environment.SetEnvironmentVariable("SIMSONLINE_CHECKPOINT_SAVE", _prevSlot);
            LastGoodSave.DeleteIfPresent(Root);
        }
    }
}
