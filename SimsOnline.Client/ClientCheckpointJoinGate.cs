using System.Diagnostics;
using System.Text.Json;

namespace SimsOnline.Client;

/// <summary>One local, opt-in hold after the downloaded save has loaded and before gameplay connects.</summary>
internal static class ClientCheckpointJoinGate
{
    internal static async Task WaitAsync(string directory, string checkpoint, Guid requestWorldId, int gamePid,
        int timeoutSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (requestWorldId == Guid.Empty || gamePid <= 0)
            throw new InvalidOperationException("The checkpoint hold requires a completed download and a native game PID.");
        if (timeoutSeconds is < 1 or > 600)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        if (!Path.IsPathFullyQualified(directory) || Path.Exists(directory)
            || !Directory.Exists(Path.GetDirectoryName(directory)))
            throw new IOException("The checkpoint hold requires an unused absolute directory path with an existing parent.");

        using Process nativeGame = Process.GetProcessById(gamePid);
        // Acquire a handle before publishing the receipt, so PID reuse cannot change which game we observe.
        _ = nativeGame.SafeHandle;
        string holdId = Guid.NewGuid().ToString("N");
        string staging = directory + ".pending-" + holdId;
        Directory.CreateDirectory(staging);
        var heldAtUtc = DateTimeOffset.UtcNow;
        TimeSpan timeout = TimeSpan.FromSeconds(timeoutSeconds);
        Stopwatch elapsed = Stopwatch.StartNew();
        try
        {
            string held = JsonSerializer.Serialize(new
            {
                token = holdId, playerId = 2, pid = Environment.ProcessId, gamePid, checkpoint, requestWorldId, heldAtUtc, timeoutSeconds,
            });
            File.WriteAllText(Path.Combine(staging, "held.json"), held);
            // Publish a complete receipt and claim this run directory in one rename.
            Directory.Move(staging, directory);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                File.Delete(Path.Combine(staging, "held.json"));
                Directory.Delete(staging);
            }
        }

        string release = Path.Combine(directory, "release-" + holdId);
        string outcome = "failed";
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    outcome = "timed-out";
                    throw new TimeoutException($"Player 2 checkpoint gate timed out before gameplay Join: {directory}");
                }
                if (nativeGame.HasExited)
                {
                    outcome = "game-exited";
                    throw new InvalidOperationException($"Player 2 game {gamePid} exited during its checkpoint hold.");
                }
                if (new FileInfo(release) is { Exists: true, Length: 0 })
                {
                    outcome = "released";
                    return;
                }
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100),
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            // A failed outcome write must not replace the timeout, exit or cancellation already on its way out.
            try
            {
                string pendingOutcome = Path.Combine(directory, "outcome.pending-" + holdId);
                File.WriteAllText(pendingOutcome, JsonSerializer.Serialize(new { token = holdId, outcome, finishedAtUtc = DateTimeOffset.UtcNow }));
                File.Move(pendingOutcome, Path.Combine(directory, "outcome.json"));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"checkpoint gate outcome '{outcome}' was not written: {ex.Message}");
            }
        }
    }
}
