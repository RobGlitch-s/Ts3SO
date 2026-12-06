using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("SimsOnlineClient.CheckpointGateOnlyReleasesCurrentHold")]
    private static void CheckpointGateRelease() => ExerciseCheckpointHold("released").GetAwaiter().GetResult();

    [Test("SimsOnlineClient.CheckpointGateTimesOutWithStaleAndMalformedReleases")]
    private static void CheckpointGateTimeout() => ExerciseCheckpointHold("timed-out").GetAwaiter().GetResult();

    [Test("SimsOnlineClient.CheckpointGateCancellationIsTerminal")]
    private static void CheckpointGateCancel() => ExerciseCheckpointHold("cancelled").GetAwaiter().GetResult();

    [Test("SimsOnlineClient.CheckpointGateRejectsReleaseAfterNativeGameExit")]
    private static void CheckpointGateGameExit() => ExerciseCheckpointHold("game-exited").GetAwaiter().GetResult();

    private static async Task ExerciseCheckpointHold(string expected)
    {
        string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        Type gate = Assembly.LoadFrom(Path.Combine(ClientSubprocessDirectory(repo), "SimsOnline.Client.dll"))
            .GetType("SimsOnline.Client.ClientCheckpointJoinGate", throwOnError: true)!;
        MethodInfo wait = gate.GetMethod("WaitAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("checkpoint-join-");
        string directory = Path.Combine(scratch.FullName, "attempt");
        Guid requestId = Guid.NewGuid();
        int seconds = expected == "timed-out" ? 1 : 8;
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(12));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        // A shell reading an open pipe stays alive until the test closes stdin, including on headless CI.
        using Process? game = expected != "game-exited" ? null : Process.Start(new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? SleeperProcessPath() : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/d /q" : "-s",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        });
        int gamePid = game?.Id ?? Environment.ProcessId;
        Task Wait() => (Task)wait.Invoke(null, [directory, "Proof.sims3", requestId, gamePid, seconds, stop.Token])!;

        Task held = Wait();
        try
        {
            string receiptPath = Path.Combine(directory, "held.json");
            while (!File.Exists(receiptPath)) await Task.Delay(20, deadline.Token);
            using JsonDocument receipt = JsonDocument.Parse(File.ReadAllText(receiptPath));
            JsonElement fields = receipt.RootElement;
            string holdId = fields.GetProperty("token").GetString()!;
            Assert(Guid.TryParseExact(holdId, "N", out _)
                && fields.GetProperty("checkpoint").GetString() == "Proof.sims3"
                && fields.GetProperty("requestWorldId").GetGuid() == requestId
                && fields.GetProperty("playerId").GetInt32() == 2
                && fields.GetProperty("pid").GetInt32() == Environment.ProcessId
                && fields.GetProperty("gamePid").GetInt32() == gamePid
                && fields.GetProperty("timeoutSeconds").GetInt32() == seconds
                && fields.GetProperty("heldAtUtc").GetDateTimeOffset().Offset == TimeSpan.Zero,
                "The receipt must identify this controller, game and downloaded checkpoint.");
            if (expected == "released")
            {
                try { await Wait(); throw new InvalidOperationException("Concurrent reuse of an active directory succeeded."); }
                catch (IOException) { }
                File.WriteAllBytes(Path.Combine(directory, "release-" + holdId), []);
                await held.WaitAsync(deadline.Token);
            }
            else if (expected == "timed-out")
            {
                File.WriteAllBytes(Path.Combine(directory, "release-" + Guid.NewGuid().ToString("N")), []);
                File.WriteAllText(Path.Combine(directory, "release-" + holdId), "partial");
                try { await held.WaitAsync(deadline.Token); throw new InvalidOperationException("A stale or malformed release unblocked the hold."); }
                catch (TimeoutException) { }
            }
            else if (expected == "game-exited")
            {
                game!.StandardInput.Close();
                await game.WaitForExitAsync(deadline.Token);
                File.WriteAllBytes(Path.Combine(directory, "release-" + holdId), []);
                bool rejected = false;
                try { await held.WaitAsync(deadline.Token); }
                catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "The current token cannot release a hold after its native game exits.");
            }
            else
            {
                stop.Cancel();
                try { await held.WaitAsync(deadline.Token); throw new InvalidOperationException("Cancellation allowed the hold to complete normally."); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && !deadline.IsCancellationRequested) { }
            }
            using JsonDocument outcome = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "outcome.json")));
            Assert(outcome.RootElement.GetProperty("outcome").GetString() == expected
                && outcome.RootElement.GetProperty("token").GetString() == holdId, "Terminal receipt must name the held attempt and its outcome.");
        }
        finally
        {
            stop.Cancel();
            if (game != null) KillProcessSafely(game);
            try { await held.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* The test above verifies the terminal exception. */ }
            scratch.Delete(recursive: true);
        }
    }

    [Test("SimsOnlineClient.CheckpointGateInvalidOptionsNeverConnectGameplay")]
    private static void CheckpointGateInvalidOptions() => CheckpointGateInvalidOptionsAsync().GetAwaiter().GetResult();

    private static async Task CheckpointGateInvalidOptionsAsync()
    {
        string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("checkpoint-options-");
        string gate = Path.Combine(scratch.FullName, "attempt");
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        string cold = $"--player 2 --enable-mirror --client-world-from-server --client-ts3 missing-game --client-save Proof.sims3 --client-saves-dir \"{scratch.FullName}\" --client-bridgectl-listen 127.0.0.1:0";
        string flag = $"--client2-checkpoint-gate-dir \"{gate}\"";
        try
        {
            foreach (string options in new[]
            {
                "--client2-checkpoint-gate-dir", "--client2-checkpoint-gate-timeout-s 1",
                $"{cold} {flag} --player 1", $"{cold} {flag} --client-attach-pid 2147483647",
                $"{cold} {flag} --client2-checkpoint-gate-timeout-s 601", $"--player 2 {flag}",
            })
            {
                ProcessStartInfo psi = NewClientProcessStartInfo(repo, $"--endpoint {listener.LocalEndpoint} {options}");
                using Process process = Process.Start(psi)!;
                try
                {
                    Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    string detail = (await stderr) + (await stdout);
                    Assert(process.ExitCode == 1 && detail.Contains("gate", StringComparison.OrdinalIgnoreCase),
                        $"Invalid gate option must fail early: {options}: {detail}");
                    Assert(!listener.Pending() && !Directory.Exists(gate), "Rejected options must neither connect nor publish a hold.");
                }
                finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            }
        }
        finally { scratch.Delete(recursive: true); }
    }
}
