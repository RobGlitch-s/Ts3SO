using System;
using System.Collections.Generic;
using System.Globalization;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// The server's Sim turning in place (a route that does not move it): the server samples its root like a walk's (Rm,
/// RouteRecorder.OpenTurn and RouteMotionLines) until the route itself ends, and a copy that is not routing faces the
/// record at the walk's delay (WalkTrack.StandingFacing). Suite 20261205-222342: the Rn line it replaced reached the copy
/// only through the rest mirror (social-chat, 60 deg in 27 ms when the walk began) or not at all (9 turns, no facing).
/// </summary>
internal static partial class Program
{
    private const ulong TurnSim = 4242uL;

    // The server's Sim at (3.5, 0.25, -7.25) turning from heading 70 deg to -42 deg over 13 updates (about 430 ms, as in
    // two-look-at), then standing.
    private static List<float[]> TurnInPlaceUpdates()
    {
        List<float[]> updates = new List<float[]>();
        double from = 70.0;
        double to = -42.0;
        for (int i = 0; i <= 13; i++)
        {
            double heading = (from + (to - from) * i / 13.0) * Math.PI / 180.0;
            updates.Add(new float[] { 3.5f, 0.25f, -7.25f, (float)Math.Sin(heading), (float)Math.Cos(heading) });
        }

        for (int i = 0; i < 5; i++)
        {
            updates.Add(updates[updates.Count - 1]); // the turn is over: the Sim stands
        }

        return updates;
    }

    [Test("TurnInPlace.ATurnOnlyRouteProducesRmWithAFixedPlace")]
    private static void TurnInPlaceATurnOnlyRouteProducesRmWithAFixedPlace()
    {
        Assert(RouteGuardPolicy.TurnsInPlace(0.05f, 0.3f) && !RouteGuardPolicy.TurnsInPlace(0.31f, 0.3f),
            "A route whose goal is under the minimum distance turns in place; a longer one is a walk.");

        // It stays open while the route is active and its Sim follows it, however long that takes (no timer).
        bool drop;
        Assert(RouteGuardPolicy.EvaluateOpenRoute(false, false, true, true, false, true, false, true, 600000L, 3000L, out drop) == null && !drop,
            "Open while the route runs, even 10 minutes in.");
        Assert(RouteGuardPolicy.EvaluateOpenRoute(false, false, true, true, false, true, false, false, 0L, 3000L, out drop) == "arrived",
            "Ends when the Sim's FollowRouteAction is done (the route's own finish).");
        Assert(RouteGuardPolicy.EvaluateOpenRoute(false, false, true, true, false, false, false, true, 0L, 3000L, out drop) == "inactive",
            "Ends when the route goes inactive.");
        Assert(RouteGuardPolicy.EvaluateOpenRoute(false, true, true, true, false, false, false, false, 0L, 3000L, out drop) == "inactive" && !drop,
            "Ends when the route is disposed.");

        RouteMotionLines lines = new RouteMotionLines();
        List<string> sent = new List<string>();
        List<float[]> updates = TurnInPlaceUpdates();
        for (int i = 0; i < updates.Count; i++)
        {
            float[] u = updates[i];
            string line = lines.Line(TurnSim, u[0], u[1], u[2], u[3], u[4]);
            if (line != null) sent.Add(line);
        }

        Assert(sent.Count == 14, "One Rm for each update the facing changed, none while the Sim stands: " + sent.Count);
        CultureInfo c = CultureInfo.InvariantCulture;
        string place = null;
        float lastFx = float.NaN;
        float lastFz = float.NaN;
        for (int i = 0; i < sent.Count; i++)
        {
            string[] f = sent[i].Split('|');
            Assert(f.Length == 7 && f[0] == "Rm" && f[1] == TurnSim.ToString(c), "An Rm line for the Sim: " + sent[i]);
            string here = f[2] + "|" + f[3] + "|" + f[4];
            Assert(place == null || here == place, "The place is fixed through the turn: " + here + " after " + place);
            place = here;
            float fx = float.Parse(f[5], c);
            float fz = float.Parse(f[6], c);
            Assert(i == 0 || fx != lastFx || fz != lastFz, "Each line carries a new facing.");
            lastFx = fx;
            lastFz = fz;
        }

        Assert(place == 3.5f.ToString("R", c) + "|" + 0.25f.ToString("R", c) + "|" + (-7.25f).ToString("R", c), "At the Sim's place: " + place);
        Assert(Math.Abs(WalkTrack.TurnDegrees(lastFx, lastFz, (float)Math.Sin(-42.0 * Math.PI / 180.0), (float)Math.Cos(-42.0 * Math.PI / 180.0))) < 0.01f,
            "The last line carries the turn's last facing.");

        List<ulong> open = new List<ulong>();
        lines.KeepOnly(open);
        Assert(lines.Count == 0 && lines.Line(TurnSim, 3.5f, 0.25f, -7.25f, lastFx, lastFz) != null,
            "Once the route is closed its Sim is forgotten: the next route's first root goes out in full.");
    }

    [Test("TurnInPlace.TheCopyFollowsTheRecordNoFasterThanTheRecord")]
    private static void TurnInPlaceTheCopyFollowsTheRecordNoFasterThanTheRecord()
    {
        // The record as the client buffers it: the server's updates 33 ms apart, from t0.
        const long t0 = 100000L;
        const float delay = WalkTrack.DefaultDelayMs;
        List<float[]> updates = TurnInPlaceUpdates();
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        RouteMotionLines lines = new RouteMotionLines();
        float recordMaxStep = 0f;
        float[] previous = null;
        long last = t0;
        CultureInfo c = CultureInfo.InvariantCulture;
        for (int i = 0; i < updates.Count; i++)
        {
            float[] u = updates[i];
            string line = lines.Line(TurnSim, u[0], u[1], u[2], u[3], u[4]);
            if (line == null) continue;
            string[] f = line.Split('|');
            last = t0 + i * 33L;
            buffer.Add(last, float.Parse(f[2], c), float.Parse(f[4], c), float.Parse(f[5], c), float.Parse(f[6], c));
            if (previous != null)
            {
                recordMaxStep = Math.Max(recordMaxStep, WalkTrack.TurnDegrees(previous[3], previous[4], u[3], u[4]));
            }

            previous = u;
        }

        // The copy stands where the server's Sim is (2 cm off: the mirror's rest), facing the way the Sim faced before its
        // turn (heading 70). Each client update (16 ms) it takes what StandingFacing gives it.
        float copyX = 3.52f;
        float copyZ = -7.25f;
        float copyFx = (float)Math.Sin(70.0 * Math.PI / 180.0);
        float copyFz = (float)Math.Cos(70.0 * Math.PI / 180.0);
        float copyMaxStep = 0f;
        int faced = 0;
        long end = last + (long)delay + WalkTrack.StaleMs + 500L;
        for (long now = t0; now <= end; now += 16L)
        {
            float fx;
            float fz;
            if (WalkTrack.StandingFacing(buffer, now, delay, copyX, copyZ, copyFx, copyFz, out fx, out fz))
            {
                copyMaxStep = Math.Max(copyMaxStep, WalkTrack.TurnDegrees(copyFx, copyFz, fx, fz));
                copyFx = fx;
                copyFz = fz;
                faced++;
            }
        }

        float endFx = (float)Math.Sin(-42.0 * Math.PI / 180.0);
        float endFz = (float)Math.Cos(-42.0 * Math.PI / 180.0);
        Assert(faced > 0 && WalkTrack.TurnDegrees(copyFx, copyFz, endFx, endFz) < 0.01f,
            "The copy ends facing the way the server's Sim does (heading -42), faced " + faced + " times.");
        Assert(recordMaxStep > 0f && copyMaxStep <= recordMaxStep + 0.01f,
            "No step of the copy's facing is larger than the record's own per-update change: " + copyMaxStep.ToString("F2", c)
            + " deg against " + recordMaxStep.ToString("F2", c) + " deg.");

        // Before the delay has passed the first turn point, nothing turns the copy (the server's timing, delayed).
        float ax;
        float az;
        WalkTrackBuffer fresh = new WalkTrackBuffer();
        fresh.Add(t0, 3.5f, -7.25f, (float)Math.Sin(60.0 * Math.PI / 180.0), (float)Math.Cos(60.0 * Math.PI / 180.0));
        Assert(!WalkTrack.StandingFacing(fresh, t0 + (long)delay - 1L, delay, copyX, copyZ, (float)Math.Sin(70.0 * Math.PI / 180.0),
            (float)Math.Cos(70.0 * Math.PI / 180.0), out ax, out az), "Not before the walk's delay.");
        Assert(WalkTrack.StandingFacing(fresh, t0 + (long)delay, delay, copyX, copyZ, (float)Math.Sin(70.0 * Math.PI / 180.0),
            (float)Math.Cos(70.0 * Math.PI / 180.0), out ax, out az), "At the delay, the record's facing.");
    }

    [Test("TurnInPlace.AStandingCopyIgnoresAnOldOrDistantRecord")]
    private static void TurnInPlaceAStandingCopyIgnoresAnOldOrDistantRecord()
    {
        const long t0 = 500000L;
        const float delay = WalkTrack.DefaultDelayMs;
        float fx;
        float fz;
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        buffer.Add(t0, 1f, 1f, 0f, 1f);
        long at = t0 + (long)delay;
        Assert(!WalkTrack.StandingFacing(buffer, at, delay, 1.6f, 1f, 1f, 0f, out fx, out fz),
            "The record is 0.6 m from the copy: a place elsewhere, not this copy's turn.");
        Assert(!WalkTrack.StandingFacing(buffer, at + WalkTrack.StaleMs + 1L, delay, 1f, 1f, 1f, 0f, out fx, out fz),
            "A point older than StaleMs at the delayed time is a past walk's facing: left alone.");
        Assert(!WalkTrack.StandingFacing(buffer, at, delay, 1f, 1f, 0f, 1f, out fx, out fz),
            "A copy that already faces the record is not set again.");
        Assert(WalkTrack.StandingFacing(buffer, at, delay, 1f, 1f, 1f, 0f, out fx, out fz) && fx == 0f && fz == 1f,
            "A recent record at the copy's place, facing another way: the record's facing.");

        WalkTrackBuffer positions = new WalkTrackBuffer();
        positions.Add(t0, 1f, 1f); // a Pz point carries no facing
        Assert(!WalkTrack.StandingFacing(positions, at, delay, 1f, 1f, 1f, 0f, out fx, out fz), "No recorded facing: nothing set.");
    }
}
