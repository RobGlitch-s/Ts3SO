using System;
using System.IO;
using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("WalkTrackBuffer.AdvanceShownPacesAtOneXAfterFrameStallAndNeverOverpassesNewest")]
    private static void WalkTrackBufferAdvanceShownPacesAtOneXAfterFrameStall()
    {
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        // Server walks at 2.5 m/s across 3000 ms (simulates sleep-bed 212445 steady walk + post-stall tick burst).
        for (long t = 0L; t <= 3000L; t += 100L)
        {
            buffer.Add(10000L + t, (t / 1000f) * 2.5f, 0f, 1f, 0f);
        }

        // Initial seed at now=10600, delay=500 -> shown=10100.
        long shown0 = buffer.AdvanceShown(10600L, 500f, 33.3, 1.35, false);
        Assert(shown0 == 10100L, $"initial shown must seed at now-delay (got {shown0})");

        // Now simulate a 553 ms frame stall: wall clock jumps from 10600 to 11153, and dt was clamped to 100 ms.
        // Moving samples must advance at 1.0x (<= dt + 1 ms ceiling in PlayoutClock.Shown), NOT sprint +553 ms in one step!
        long shown1 = buffer.AdvanceShown(11153L, 500f, 100.0, 1.35, false);
        Assert(shown1 == 10201L, $"post-stall shown must advance 100 ms at 1.0x (got {shown1})");

        // Subsequent 33.3 ms tick advances 1.0x without jumping ahead.
        long shown2 = buffer.AdvanceShown(11186L, 500f, 33.3, 1.35, false);
        Assert(shown2 == 10235L, $"next frame advances at 1.0x (got {shown2})");

        // While serverEnded=false, shown must clamp to NewestMs (13000) rather than extrapolating past buffered data.
        long shownClamped = buffer.AdvanceShown(20000L, 500f, 100.0, 1.35, false);
        Assert(shownClamped <= 13000L, $"active walk must not extrapolate past newest sample ({shownClamped})");
    }

    [Test("WalkTrackBuffer.AdvanceShownCatchesUpOverStationarySpanThenResumesOneX")]
    private static void WalkTrackBufferAdvanceShownCatchesUpOverStationarySpan()
    {
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        // Moving segment [1000..1500], stationary pause [1500..3000], then smooth moving again [3000..4000].
        buffer.Add(1000L, 0f, 0f, 1f, 0f);
        buffer.Add(1500L, 1f, 0f, 1f, 0f);
        buffer.Add(2000L, 1f, 0f, 1f, 0f);
        buffer.Add(2500L, 1f, 0f, 1f, 0f);
        buffer.Add(3000L, 1f, 0f, 1f, 0f);
        buffer.Add(3250L, 1.5f, 0f, 1f, 0f);
        buffer.Add(3500L, 2.0f, 0f, 1f, 0f);
        buffer.Add(3750L, 2.5f, 0f, 1f, 0f);
        buffer.Add(4000L, 3.0f, 0f, 1f, 0f);

        long s0 = buffer.AdvanceShown(2000L, 500f, 33.3, 1.35, false);
        Assert(s0 == 1500L, $"seed lands at pause start (got {s0})");

        // Behind real time (now=3500, target=3000) during a stationary hold [1500..3000]: catch-up rate 1.35x applies cleanly.
        long s1 = buffer.AdvanceShown(3500L, 500f, 100.0, 1.35, false);
        Assert(s1 == 1636L, $"stationary span advances at catch-up rate (got {s1})");

        // Once shown enters the resumed moving segment [3000..4000] (staying inside CatchUpMostMs), it returns to 1.0x.
        long nowWalk = 3600L;
        long prev = s1;
        for (int i = 0; i < 15 && prev < 3050L; i++)
        {
            nowWalk += 100L;
            prev = buffer.AdvanceShown(nowWalk, 500f, 100.0, 1.35, false);
        }

        Assert(prev >= 3000L && prev < 3500L, $"entered resumed moving span cleanly (at {prev})");
        long next = buffer.AdvanceShown(nowWalk + 100L, 500f, 100.0, 1.35, false);
        Assert(next - prev >= 100L && next - prev <= 101L, $"resumed moving span runs at 1.0x, not catch-up rate (delta {next - prev})");
    }

    [Test("WalkTrack.StepLimitForDtPreventsRunGiveUpUnderSlowFrames")]
    private static void WalkTrackStepLimitForDtPreventsRunGiveUpUnderSlowFrames()
    {
        Assert(Math.Abs(WalkTrack.StepLimitForDt(0.18f, 33.3) - 0.18f) < 1e-4f,
            "at normal 30fps frame times StepLimitForDt stays at nominal maxStep (0.18 m)");

        // stairs-sit Run speed is ~5.04 m/s; at 100 ms slow frames a step needs ~0.504 m.
        float slowLimit = WalkTrack.StepLimitForDt(0.18f, 100.0);
        Assert(slowLimit >= 0.504f && slowLimit <= 0.555f,
            $"100 ms slow frame allows Run (~5.04 m/s) without exceeding 6 m/s teleport cap (got {slowLimit})");

        WalkTrackBuffer buffer = new WalkTrackBuffer();
        buffer.Add(1000L, 0f, 0f, 1f, 0f);
        buffer.Add(1100L, 0.504f, 0f, 1f, 0f);

        WalkTrackStep step = WalkTrack.DecideAt(true, false, false, buffer, 1100L, 0f, 0f,
            true, 0f, 0f, 0.18f, 2.0f, 100.0);
        Assert(step.Action == WalkTrackAction.Move,
            $"5.04 m/s Run over 100 ms slow frame moves cleanly instead of GiveUp (got {step.Action})");
    }

    [Test("SacsRecorder.ReplayingBypassAndFieldReflectionPreserved")]
    private static void SacsRecorderReplayingBypassAndFieldReflectionPreserved()
    {
        string sacsPath = Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs");
        string sacs = File.ReadAllText(sacsPath);

        Assert(sacs.Contains("internal static bool Replaying;", StringComparison.Ordinal),
            "Attachments.cs reflects SacsRecorder.Replaying as a static field");

        // All four SetParam overloads must short-circuit to mInner.SetParam without self-recording when Replaying && !RingEnabled.
        int directChecks = 0;
        for (int idx = sacs.IndexOf("if (Replaying && !RingEnabled)", StringComparison.Ordinal);
            idx >= 0;
            idx = sacs.IndexOf("if (Replaying && !RingEnabled)", idx + 1, StringComparison.Ordinal))
        {
            directChecks++;
        }

        Assert(directChecks >= 4, $"all four SetParam overloads must bypass self-recording on replay (found {directChecks})");
    }

    [Test("Walks.StopRouteMirrorDirtySetAndEndFacingContracts")]
    private static void WalksStopRouteMirrorDirtySetAndEndFacingContracts()
    {
        string walksPath = Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs");
        string walks = File.ReadAllText(walksPath);

        Assert(walks.Contains("sim.RoutingComponent.KillRoute(false);", StringComparison.Ordinal),
            "StopClientRoute uses KillRoute(false) on kStop_Hard instead of Route.Stop(kStop_Hard)");

        int settleStart = walks.IndexOf("internal static void SettleMirror()", StringComparison.Ordinal);
        int settleEnd = walks.IndexOf("private static void ReportSettled(", settleStart, StringComparison.Ordinal);
        Assert(settleStart > 0 && settleEnd > settleStart, "SettleMirror bounds found");
        string settleBody = walks.Substring(settleStart, settleEnd - settleStart);

        Assert(settleBody.Contains("foreach (KeyValuePair<ulong, MirrorTarget> pair in sMirrorWork)", StringComparison.Ordinal),
            "SettleMirror iterates dirty+sweep work list rather than scanning every copy every frame");
        Assert(!settleBody.Contains("EscapeStrandedForSim", StringComparison.Ordinal),
            "SettleMirror skips redundant EscapeStrandedForSim after RootPlacementAllowed");

        int firstIsRouting = settleBody.IndexOf("sim.IsRouting", StringComparison.Ordinal);
        Assert(firstIsRouting > 0 && settleBody.IndexOf("sim.IsRouting", firstIsRouting + 1, StringComparison.Ordinal) < 0,
            "SettleMirror reads sim.IsRouting at most once per visited copy");

        int releaseStart = walks.IndexOf("private static RouteEndPath ReleaseRouteHold(", StringComparison.Ordinal);
        int releaseEnd = walks.IndexOf("private static bool IsRouteHeldCore(", releaseStart, StringComparison.Ordinal);
        Assert(releaseStart > 0 && releaseEnd > releaseStart, "ReleaseRouteHold bounds found");
        string releaseBody = walks.Substring(releaseStart, releaseEnd - releaseStart);
        Assert(releaseBody.Contains("entry.HasServerEndForward", StringComparison.Ordinal)
            && releaseBody.Contains("ApplyFacing(sim, entry.ServerEndForward);", StringComparison.Ordinal),
            "ReleaseRouteHold applies server end facing before ReleaseHeldLines replays interaction clips");
    }
}
