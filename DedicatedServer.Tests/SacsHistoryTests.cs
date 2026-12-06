using SimsOnlineServerHost;
using SimsOnline.DedicatedServer.Mirroring;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("SacsHistory.SeatedPhoneExcludesCompletedPhoneWhileKeepingSeat")]
    private static void SacsHistorySeatedPhoneExcludesCompletedPhoneWhileKeepingSeat()
    {
        // Seated phone while active: both seat posture driver (5) and phone driver (7) survive.
        PresentationHistory active = new()
        {
            "0|A|5|100|1|0|500|0",
            "0|E|5|9|10",
            "0|A|7|100|1|0|700|0",
            "0|R|7|9|20|64|100"
        };
        active.Cover(5, 50, active);
        active.Cover(7, 50, active);
        Assert(active.CoveredDrivers.Contains(5u) && active.CoveredDrivers.Contains(7u),
            "Active seated phone keeps both the seat posture and active phone driver.");

        // Seated phone after phone completes (delayed release): excluding completed phone (7) leaves seat (5) intact.
        active.ExcludeDriver(7u);
        Assert(active.CoveredDrivers.Contains(5u) && !active.CoveredDrivers.Contains(7u),
            "Excluding completed phone preserves the seated posture.");
        Assert(active.SequenceEqual(new[] { "0|A|5|100|1|0|500|0", "0|E|5|9|10" }),
            "Only the seated posture lines remain.");

        // Snapshot history that already contains a terminal X for driver 7 is never covered as active.
        PresentationHistory released = new() { "0|A|7|100|1|0|700|0", "0|E|7|9|20", "0|X|7" };
        released.Cover(7, 60, released);
        Assert(!released.HasCoverage, "A driver released within its snapshot cannot be marked active.");
    }

    [Test("SacsHistory.CompletedPhoneWithActiveCarryingLayerSurvivesWithoutTimeout")]
    private static void SacsHistoryCompletedPhoneWithActiveCarryingLayerSurvivesWithoutTimeout()
    {
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        int fnStart = sacs.IndexOf("private static bool FinishedForHistory(uint handle)", StringComparison.Ordinal);
        int checkStart = sacs.IndexOf("private static void CheckSimOwnership(", StringComparison.Ordinal);
        Assert(fnStart >= 0 && checkStart >= 0, "SacsRecorder separates ownership checks from FinishedForHistory.");

        string ownershipBody = sacs.Substring(checkStart, fnStart - checkStart);
        Assert(ownershipBody.Contains("sim.CarryStateMachine", StringComparison.Ordinal)
            && ownershipBody.Contains("sim.Standing.CurrentStateMachine", StringComparison.Ordinal)
            && ownershipBody.Contains("posture.CurrentStateMachine", StringComparison.Ordinal)
            && ownershipBody.Contains("ownedLayer = true;", StringComparison.Ordinal),
            "Carrying, standing idle, and posture/social layers are recognized as ownedLayer.");

        string finishedBody = sacs.Substring(fnStart, Math.Min(1800, sacs.Length - fnStart));
        Assert(finishedBody.Contains("DriverLiveness.Finished(", StringComparison.Ordinal),
            "FinishedForHistory asks the one liveness rule.");
        Assert(!DriverLiveness.Finished(true, 1, false, true) && !DriverLiveness.Finished(true, 1, true, true),
            "Active carrying, idle, and social layers survive even when HasNoPendingWork == 1.");
        Assert(!finishedBody.Contains("DateTime", StringComparison.Ordinal)
            && !finishedBody.Contains("Stopwatch", StringComparison.Ordinal)
            && !finishedBody.Contains("Ticks", StringComparison.Ordinal),
            "Exclusion uses machine state and ownership, never arbitrary expiry timeout hacks.");
    }

    [Test("SacsHistory.DelayedReleaseExcludesCompletedShowerAndPhoneImmediately")]
    private static void SacsHistoryDelayedReleaseExcludesCompletedShowerAndPhoneImmediately()
    {
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        Assert(sacs.Contains("public bool Exited;", StringComparison.Ordinal)
            && sacs.Contains("public bool HasActiveState;", StringComparison.Ordinal),
            "Driver tracks completed machine state separately from sDrivers lifetime.");

        // Leak C: completion is the engine's (an invalid queue, or nothing pending and not owned), whatever the state's
        // name; a delayed-release shower or phone machine is excluded before ReleaseDriver.
        Assert(DriverLiveness.Finished(false, -1, true, true), "an invalid queue is finished");
        Assert(DriverLiveness.Finished(true, 1, false, false), "nothing pending, not owned, no layer: finished");
        Assert(!DriverLiveness.Finished(true, 0, false, false), "work pending: not finished");
        Assert(!DriverLiveness.Finished(true, -1, false, false), "no native answer: only the queue decides");
        Assert(!DriverLiveness.Finished(true, 1, true, false), "still in a posture chain: not finished");

        // Continue / non-exit transitions reactivate pooled drivers cleanly.
        int contStart = sacs.IndexOf("public void Continue(uint driverHandle, uint actorHash)", StringComparison.Ordinal);
        string contBody = sacs.Substring(contStart, 350);
        Assert(contBody.Contains("driver.Exited = false;", StringComparison.Ordinal),
            "Continue clears completed exit state if a pooled driver resumes.");
    }
}
