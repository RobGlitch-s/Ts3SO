using System;
using System.Collections.Generic;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static double HeadingDeg(float fx, float fz)
    {
        return Math.Atan2(fx, fz) * (180.0 / Math.PI);
    }

    private static double AngleDeltaDeg(double a, double b)
    {
        double d = (a - b + 180.0) % 360.0;
        if (d < 0.0)
        {
            d += 360.0;
        }
        return Math.Abs(d - 180.0);
    }

    [Test("PlayoutClock.DirectPlacementIsTheNextPoseOrigin")]
    private static void PlayoutClockDirectPlacementIsTheNextPoseOrigin()
    {
        var track = new PlayoutOrigin<(float x, float z)>();
        var driving = (x: 0.99978f, z: -0.02082f);
        var parked = (x: -0.99978f, z: 0.02082f);
        track.PlaceAt(driving, 100);
        track.ShownMs = 110;
        track.Progress = 0.5;

        // A direct SetForward has turned the parked car around; the next pose must start from that.
        track.PlaceAt(parked, 180);
        Assert(track.From == parked && track.FromMs == 180 && track.ShownMs == 180 && track.Progress == 0,
            "The next pose is interpolated from the direct placement, at its time.");

        track.ShownMs = 0;
        track.PlaceAt(driving, 200);
        Assert(track.ShownMs == 0, "A track that has shown nothing yet keeps no shown time.");

        string root = SolutionRoot();
        string host = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        string playout = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "TransformPlayout.cs"));
        Assert(host.Contains("TransformPlayout.AfterDirectPlacement(f,", StringComparison.Ordinal)
            && playout.Contains("track.PlaceAt(displayed,", StringComparison.Ordinal),
            "A direct placement that was replayed feeds the displayed transform back to the object's track.");
        string travel = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "VehicleTravel.cs"));
        Assert(!travel.Contains("end.ForwardX = previous.ForwardX", StringComparison.Ordinal),
            "A position-only route end takes no heading from an earlier pose.");
    }

    [Test("Wave7c.BoundaryStateRememberHandAndSweepDead")]
    private static void Wave7cBoundaryStateRememberHandAndSweepDead()
    {
        BoundaryStateStore store = new BoundaryStateStore(8);
        store.RememberKey("En|0|clock", "En|0|clock|12", false, id => true);
        store.RememberKey("Hd|10001", "Hd|10001|555|0|0|0", true, id => id == 10001uL);
        store.RememberKey("T|777|1", "T|777|1|0", false, id => id == 10001uL);
        store.RememberKey("Hd|20002", "Hd|20002|888|0|0|0", true, id => id == 10001uL);

        // Update Hd|10001 in place: count stays 4, order preserved, value updated.
        store.RememberKey("Hd|10001", "Hd|10001|0|0|0|0", true, id => id == 10001uL);
        Assert(store.Count == 4, $"In-place Hd update must not duplicate entry (count={store.Count}).");
        string hdLine;
        Assert(store.TryGetLine("Hd|10001", out hdLine) && hdLine == "Hd|10001|0|0|0|0",
            "In-place Hd update must retain latest empty-hand state.");

        List<string> ordered = store.OrderedLines();
        Assert(ordered[0] == "En|0|clock|12" && ordered[1] == "Hd|10001|0|0|0|0"
            && ordered[2] == "T|777|1|0" && ordered[3] == "Hd|20002|888|0|0|0",
            "In-place update must preserve entry order.");

        // Note Repeat entries for dead objects so SweepDead cleans mLastLine too.
        Assert(!store.Repeat("Hd|20002|0|0|0|0", true), "First Repeat records last line.");
        Assert(store.Repeat("Hd|20002|0|0|0|0", true), "Immediate repeat is detected before sweep.");

        // SweepDead removes dead 777 and 20002 while keeping global En|0|clock and live Hd|10001.
        int swept = store.SweepDead(id => id == 10001uL);
        Assert(swept == 2 && store.Count == 2, $"Expected 2 dead entries swept (777, 20002), got {swept}, remaining {store.Count}.");
        Assert(store.TryGetLine("Hd|10001", out _), "Live Sim hand state Hd|10001 survives SweepDead.");
        Assert(store.TryGetLine("En|0|clock", out _), "Global En|0|clock survives SweepDead.");
        Assert(!store.TryGetLine("Hd|20002", out _), "Dead Sim hand state Hd|20002 is swept cleanly.");
        Assert(!store.Repeat("Hd|20002|0|0|0|0", true), "SweepDead clears mLastLine for swept Hd|20002.");

        // Source-contract checks for ServerHostMain, TransformPlayout, and BoundaryState.
        string root = SolutionRoot();
        string serverHost = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        string boundary = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "BoundaryState.cs"));

        // PR 342: the full resend follows a join (the recorder's snapshot sets sStateResendWanted), not every third poll
        // (that burst went to every client every ~1.6 s once the probe tick got faster). Its 10 s wall-clock repeat went
        // too (docs/design/state-resend-join-only.md, StateResendJoinOnlyTests).
        Assert(!serverHost.Contains("sHandResendCounter", StringComparison.Ordinal)
            && serverHost.Contains("bool resendHands = sStateResendWanted || sLastFullResendMs == 0;", StringComparison.Ordinal),
            "The full state resend follows a join, not a poll counter or a clock.");
        Assert(serverHost.Contains("BoundaryState.Remember(key, line, true);", StringComparison.Ordinal),
            "PublishHands must remember latest Hd line in BoundaryState.");
        Assert(boundary.Contains("if (kind == \"Hd\")", StringComparison.Ordinal)
            && boundary.Contains("SacsRecorder.DescribeSnapshotObject(heldId, lines, announcedObjects);", StringComparison.Ordinal),
            "BoundaryState.Lines must announce non-zero held props for Hd snapshot lines.");
    }
}
