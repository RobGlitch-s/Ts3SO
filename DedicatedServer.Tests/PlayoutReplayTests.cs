using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Piece 7, test 9 (internal documentation "Tests"): the transform playout against recorded car legs, under
/// today's rule (playout.stall-resume 0) and part 2's (1). Each fixture under DedicatedServer.Tests/Fixtures/playout is
/// one car leg (scripts/playout_fixture.py: our own recorded numbers only). The server's samples of the rider are the
/// poses, stamped with the server's sample times; the client's samples are the update cadence; a starved stretch is
/// poses that never arrive.
///
/// The replay is TransformPlayout's stamped path (Take, then Update, once per client update) with every decision taken
/// by PlayoutClock: Decide on each pose, KeepDry on an empty track, Dt and Shown on each update. What the fixture cannot
/// carry is modelled, and only this:
/// - a pose stamped s arrives at s + offset (offset = the client path lag minus the hold) and counts as shown at that
///   time, as LineClock.Effective makes it; it is taken in the first client update at or after its arrival (a frozen
///   frame reads nothing);
/// - the line delay's on-arrival path: a restart places the newest waiting pose and queues the new one first;
/// - the hold is 200 ms and the catch-up rate 2 (the frozen settings); idle 400 ms; resume 1.5 s.
///
/// Each run writes the shown places to Fixtures/playout/replay/&lt;ride&gt;.&lt;today|part2&gt;.txt (only when they
/// change), which scripts/playout_scorer_check_test.py scores with motion_watch's own rules.
/// </summary>
internal static partial class Program
{
    private static readonly string[] PlayoutRides =
    {
        "rig-360", "rig-360-c2", "rig-336", "rig-325", "meas-3", "rig-312", "rig-315", "rig-362",
    };

    private const double PlayoutHoldMs = 200.0;
    private const double PlayoutIdleMs = 400.0;
    private const double PlayoutResumeMs = 1500.0;
    private const double PlayoutRate = 2.0;

    private sealed record PlayoutUpdate(long T, long Tick, double X, double Y, double Z, double Fx, double Fz, bool Walking,
        string State);

    private sealed record PlayoutPose(long Stamp, double X, double Y, double Z, double Fx, double Fz);

    private sealed class PlayoutFixture
    {
        internal readonly Dictionary<string, string> Header = new Dictionary<string, string>(StringComparer.Ordinal);
        internal readonly List<PlayoutUpdate> Updates = new List<PlayoutUpdate>();
        internal readonly List<PlayoutPose> Poses = new List<PlayoutPose>();
        internal readonly List<(long From, long To)> Missing = new List<(long, long)>();
        internal long Base;
        internal long Lag;
        internal long Offset;
    }

    // One update of the replay: where the object was shown, how the shown time moved, and the decisions it took.
    private sealed record PlayoutShown(long T, double X, double Y, double Z, double Fx, double Fz, int How, long BehindMs,
        int[] Decisions, double StepM, double DtMs);

    private sealed class PlayoutRun
    {
        internal readonly List<PlayoutShown> Shown = new List<PlayoutShown>();
        internal readonly Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.Ordinal);

        internal void Count(string name)
        {
            Counts[name] = Counts.GetValueOrDefault(name) + 1;
        }

        internal int Of(string name) => Counts.GetValueOrDefault(name);

        // The idle restart: Take's (the pose came after idle-ms) or Update's (the dry track was dropped, so the next
        // pose starts over as a first one), as TransformPlayout counts neither apart.
        internal int Idle => Of("restart-idle") + Of("dropped-dry");

        internal string Tally() => string.Join(", ", Counts.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + " " + kv.Value));
    }

    private static string PlayoutDir()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SimsOnline.sln")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            throw new InvalidOperationException("SimsOnline.sln not found above the test assembly.");
        }

        return Path.Combine(dir.FullName, "DedicatedServer.Tests", "Fixtures", "playout");
    }

    private static long PlayoutLong(string text) => long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static double PlayoutDouble(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    // The rules scripts/playout_fixture.py's parse reads by; times become absolute (the fixture's base added), so no
    // shown time is ever 0 (PlayoutClock.Shown's "not started").
    private static PlayoutFixture PlayoutParse(string ride)
    {
        PlayoutFixture fx = new PlayoutFixture();
        string? end = null;
        List<string[]> rows = new List<string[]>();
        foreach (string raw in File.ReadAllLines(Path.Combine(PlayoutDir(), ride + ".txt")))
        {
            string line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            Assert(end is null, ride + ": a record after end");
            string[] p = line.Split(' ');
            switch (p[0])
            {
                case "ride":
                case "motion":
                case "sim":
                case "lag":
                case "hold":
                case "offset":
                case "base":
                case "clock":
                    Assert(p.Length == 2, ride + ": bad header " + line);
                    fx.Header[p[0]] = p[1];
                    break;
                case "car":
                    Assert(p.Length == 3, ride + ": bad car " + line);
                    fx.Header["car"] = p[1] + " " + p[2];
                    break;
                case "u":
                    Assert(p.Length == 10, ride + ": bad update " + line);
                    rows.Add(p);
                    break;
                case "p":
                    Assert(p.Length == 10, ride + ": bad pose " + line);
                    rows.Add(p);
                    break;
                case "m":
                    Assert(p.Length == 3, ride + ": bad missing " + line);
                    rows.Add(p);
                    break;
                case "end":
                    end = line;
                    break;
                default:
                    Assert(false, ride + ": unreadable record " + line);
                    break;
            }
        }

        Assert(end is not null, ride + ": no end record");
        fx.Base = PlayoutLong(fx.Header["base"]);
        fx.Lag = PlayoutLong(fx.Header["lag"]);
        fx.Offset = PlayoutLong(fx.Header["offset"]);
        Assert(PlayoutDouble(fx.Header["hold"]) == PlayoutHoldMs, ride + ": the fixture's hold is not the replay's");
        foreach (string[] p in rows)
        {
            long t = PlayoutLong(p[1]) + fx.Base;
            if (p[0] == "u")
            {
                fx.Updates.Add(new PlayoutUpdate(t, PlayoutLong(p[2]), PlayoutDouble(p[3]), PlayoutDouble(p[4]), PlayoutDouble(p[5]),
                    PlayoutDouble(p[6]), PlayoutDouble(p[7]), p[8] == "1", p[9]));
            }
            else if (p[0] == "p")
            {
                fx.Poses.Add(new PlayoutPose(t, PlayoutDouble(p[3]), PlayoutDouble(p[4]), PlayoutDouble(p[5]), PlayoutDouble(p[6]),
                    PlayoutDouble(p[7])));
            }
            else
            {
                fx.Missing.Add((t, PlayoutLong(p[2]) + fx.Base));
            }
        }

        string counts = "end u:" + fx.Updates.Count.ToString(CultureInfo.InvariantCulture) + " p:" + fx.Poses.Count.ToString(CultureInfo.InvariantCulture)
            + " m:" + fx.Missing.Count.ToString(CultureInfo.InvariantCulture);
        Assert(end == counts, ride + ": " + end + " differs from the records (" + counts + ")");
        return fx;
    }

    private sealed class PlayoutTrack
    {
        internal readonly List<(PlayoutPose Pose, long At)> Queue = new List<(PlayoutPose, long)>();
        internal PlayoutPose From = null!;
        internal long FromMs;
        internal long ShownMs;
        internal bool Playing;
        internal long LastArrivalMs;
    }

    private static readonly string[] PlayoutDecisionNames =
    {
        "queue", "restart-first", "restart-frame-stall", "restart-backlog", "restart-idle", "stall-caught", "resumed",
    };

    // TransformPlayout's stamped path, one client update at a time, with PlayoutClock's decisions.
    private static PlayoutRun PlayoutReplay(PlayoutFixture fx, bool stallResume)
    {
        PlayoutRun run = new PlayoutRun();
        PlayoutTrack? track = null;
        int next = 0; // the next pose to arrive
        long lastUpdate = fx.Updates[0].T;
        double x = fx.Updates[0].X, y = fx.Updates[0].Y, z = fx.Updates[0].Z, fxv = fx.Updates[0].Fx, fzv = fx.Updates[0].Fz;

        void Place(PlayoutPose p)
        {
            x = p.X;
            y = p.Y;
            z = p.Z;
            fxv = p.Fx;
            fzv = p.Fz;
        }

        foreach (PlayoutUpdate u in fx.Updates)
        {
            long now = u.T;
            double px = x, pz = z;
            List<int> decisions = new List<int>();
            // The ring drain: every pose that arrived by now, in order (Take).
            while (next < fx.Poses.Count && fx.Poses[next].Stamp + fx.Offset <= now)
            {
                PlayoutPose pose = fx.Poses[next++];
                if (fx.Missing.Any(m => pose.Stamp > m.From && pose.Stamp <= m.To))
                {
                    run.Count("never-arrived");
                    continue;
                }

                long at = pose.Stamp + fx.Offset;
                int decision = PlayoutClock.Decide(track is not null, track?.Queue.Count ?? 0, now, lastUpdate,
                    track?.LastArrivalMs ?? 0L, PlayoutIdleMs, true, stallResume, PlayoutResumeMs);
                decisions.Add(decision);
                run.Count(PlayoutDecisionNames[decision]);
                if (PlayoutClock.Restarts(decision))
                {
                    if (track is not null && track.Queue.Count > 0)
                    {
                        Place(track.Queue[^1].Pose); // Finish: the newest waiting pose at once
                    }

                    track ??= new PlayoutTrack();
                    track.Queue.Clear();
                    track.From = pose;
                    track.FromMs = at;
                    track.ShownMs = 0L;
                    track.Playing = false;
                }

                track!.Queue.Add((pose, at));
                track.LastArrivalMs = now;
            }

            // The playout's update.
            double dt = PlayoutClock.Dt(now, lastUpdate);
            lastUpdate = now;
            int how = -1;
            long behind = 0;
            if (track is not null)
            {
                if (track.Queue.Count == 0)
                {
                    if (!PlayoutClock.KeepDry(now, track.LastArrivalMs, PlayoutIdleMs, true, stallResume, PlayoutResumeMs))
                    {
                        track = null;
                        run.Count("dropped-dry");
                    }
                }
                else if (track.Queue.Count >= PlayoutClock.MaxQueue)
                {
                    run.Count("catchup");
                    Place(track.Queue[^1].Pose);
                    track.From = track.Queue[^1].Pose;
                    track.FromMs = track.Queue[^1].At;
                    track.Queue.Clear();
                }
                else if (track.Playing || now - track.Queue[0].At >= PlayoutHoldMs)
                {
                    track.Playing = true;
                    long shown = PlayoutClock.Shown(track.ShownMs, track.FromMs, now, PlayoutHoldMs, dt, PlayoutRate, out how);
                    behind = now - (long)PlayoutHoldMs - shown;
                    if (how == PlayoutClock.LimitJump)
                    {
                        run.Count("limit-jump");
                    }

                    track.ShownMs = shown;
                    while (track.Queue.Count > 0 && shown >= track.Queue[0].At)
                    {
                        track.From = track.Queue[0].Pose;
                        track.FromMs = track.Queue[0].At;
                        track.Queue.RemoveAt(0);
                    }

                    if (track.Queue.Count == 0)
                    {
                        track.ShownMs = track.FromMs;
                        Place(track.From);
                    }
                    else
                    {
                        PlayoutPose a = track.From, b = track.Queue[0].Pose;
                        long span = track.Queue[0].At - track.FromMs, into = shown - track.FromMs;
                        double k = span <= 0 || into <= 0 ? 0.0 : (into >= span ? 1.0 : (double)into / span);
                        x = a.X + (b.X - a.X) * k;
                        y = a.Y + (b.Y - a.Y) * k;
                        z = a.Z + (b.Z - a.Z) * k;
                        fxv = a.Fx + (b.Fx - a.Fx) * k;
                        fzv = a.Fz + (b.Fz - a.Fz) * k;
                    }
                }
            }

            run.Shown.Add(new PlayoutShown(now, x, y, z, fxv, fzv, how, behind, decisions.ToArray(), Math.Sqrt((x - px) * (x - px) + (z - pz) * (z - pz)), dt));
        }

        return run;
    }

    // The server's speed (m/s) around client time t (minus the lag): the fastest of the second centred there and its
    // two halves, so a car that speeds up or slows down inside the second is measured at its own pace.
    private static double PlayoutServerSpeed(PlayoutFixture fx, long t)
    {
        long at = t - fx.Lag;
        return Math.Max(PlayoutSpeedOver(fx, at - 500, at + 500), Math.Max(PlayoutSpeedOver(fx, at - 500, at), PlayoutSpeedOver(fx, at, at + 500)));
    }

    private static double PlayoutSpeedOver(PlayoutFixture fx, long from, long to)
    {
        PlayoutPose? a = fx.Poses.LastOrDefault(p => p.Stamp <= from);
        PlayoutPose? b = fx.Poses.LastOrDefault(p => p.Stamp <= to);
        if (a is null || b is null || b.Stamp <= a.Stamp)
        {
            return 0.0;
        }

        return Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z)) / ((b.Stamp - a.Stamp) / 1000.0);
    }

    // The client's frame stalls: (the update that ended it, its length).
    private static List<(long T, long Ms)> PlayoutFrameStalls(PlayoutFixture fx) =>
        fx.Updates.Zip(fx.Updates.Skip(1), (a, b) => (b.T, b.T - a.T)).Where(g => g.Item2 > PlayoutClock.FrameStallMs).ToList();

    // Writes the shown places in the fixture's own update format plus two columns, for
    // scripts/playout_scorer_check_test.py: u <t> <tick> <x> <y> <z> <fx> <fz> <walking> <state> <how> <behindMs>, where
    // how is PlayoutClock.Shown's (-1: the playout did not move the object in that update) and behindMs is how far the
    // shown time was behind its target (0 at the hold).
    private static void PlayoutWrite(string ride, string rule, PlayoutFixture fx, PlayoutRun run)
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        StringBuilder text = new StringBuilder();
        text.Append("# playout replay v1: PlayoutReplayTests, ").Append(rule).Append(" rule; base ").Append(fx.Base.ToString(c))
            .Append(", lag ").Append(fx.Lag.ToString(c)).Append('\n');
        for (int i = 0; i < run.Shown.Count; i++)
        {
            PlayoutShown s = run.Shown[i];
            PlayoutUpdate u = fx.Updates[i];
            text.Append("u ").Append((s.T - fx.Base).ToString(c)).Append(' ').Append(u.Tick.ToString(c)).Append(' ')
                .Append(s.X.ToString("0.###", c)).Append(' ').Append(s.Y.ToString("0.###", c)).Append(' ').Append(s.Z.ToString("0.###", c))
                .Append(' ').Append(s.Fx.ToString("0.###", c)).Append(' ').Append(s.Fz.ToString("0.###", c)).Append(' ')
                .Append(u.Walking ? '1' : '0').Append(' ').Append(u.State).Append(' ').Append(s.How.ToString(c)).Append(' ')
                .Append(s.BehindMs.ToString(c)).Append('\n');
        }

        string dir = Path.Combine(PlayoutDir(), "replay");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, ride + "." + rule + ".txt");
        string body = text.ToString();
        // A checkout may have turned the file's line ends into CRLF: that is not a change.
        if (!File.Exists(path) || File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal) != body)
        {
            File.WriteAllText(path, body);
        }
    }

    private static (PlayoutFixture Fx, PlayoutRun Today, PlayoutRun Part2) PlayoutBoth(string ride)
    {
        PlayoutFixture fx = PlayoutParse(ride);
        PlayoutRun today = PlayoutReplay(fx, stallResume: false);
        PlayoutRun part2 = PlayoutReplay(fx, stallResume: true);
        PlayoutWrite(ride, "today", fx, today);
        PlayoutWrite(ride, "part2", fx, part2);
        Console.WriteLine("  " + ride + " today: " + today.Tally() + "; part 2: " + part2.Tally());
        return (fx, today, part2);
    }

    // The largest one-update step in [from, to] (client time).
    private static PlayoutShown PlayoutBiggest(PlayoutRun run, long from, long to) =>
        run.Shown.Where(s => s.T >= from && s.T <= to).OrderByDescending(s => s.StepM).First();

    // Part 2's bound after a stall: no step over twice the server's speed over the update's frame plus 0.5 m.
    private static void PlayoutAssertBounded(string ride, PlayoutFixture fx, PlayoutRun run, long from, long to)
    {
        for (int i = 1; i < run.Shown.Count; i++)
        {
            PlayoutShown s = run.Shown[i];
            if (s.T < from || s.T > to)
            {
                continue;
            }

            double frame = (s.T - run.Shown[i - 1].T) / 1000.0;
            double bound = 2.0 * PlayoutServerSpeed(fx, s.T) * frame + 0.5;
            Assert(s.StepM <= bound, ride + " part 2: a " + s.StepM.ToString("F2", CultureInfo.InvariantCulture) + " m step at +"
                + (s.T - fx.Base).ToString(CultureInfo.InvariantCulture) + " ms is over the bound of "
                + bound.ToString("F2", CultureInfo.InvariantCulture) + " m");
        }
    }

    // When part 2 is back at the hold (the shown time on its target) after the update that ended a stall.
    private static long PlayoutBackAtHold(PlayoutRun run, long stallEnd) =>
        run.Shown.FirstOrDefault(s => s.T > stallEnd && s.How == PlayoutClock.OnTarget && s.BehindMs <= 0)?.T ?? long.MaxValue;

    // Part 2 is back at the hold within limitMs of the update that ended the stall.
    private static void PlayoutAssertBackAtHold(string ride, PlayoutFixture fx, PlayoutRun run, long stallEnd, long limitMs)
    {
        PlayoutShown? back = run.Shown.FirstOrDefault(s => s.T > stallEnd && s.How == PlayoutClock.OnTarget && s.BehindMs <= 0);
        Assert(back is not null && back.T - stallEnd <= limitMs, ride + " part 2: not back at the hold within "
            + limitMs.ToString(CultureInfo.InvariantCulture) + " ms of the stall at +" + (stallEnd - fx.Base).ToString(CultureInfo.InvariantCulture)
            + (back is null ? "" : " (back after " + (back.T - stallEnd).ToString(CultureInfo.InvariantCulture) + " ms)"));
    }

    [Test("PlayoutReplay.EveryRideInTheTableHasAFixture")]
    private static void PlayoutReplayEveryRideInTheTableHasAFixture()
    {
        foreach (string ride in PlayoutRides)
        {
            Assert(File.Exists(Path.Combine(PlayoutDir(), ride + ".txt")), "no fixture for " + ride + " (python -m scripts.playout_fixture all)");
        }

        Assert(Directory.GetFiles(PlayoutDir(), "*.txt").Length == PlayoutRides.Length, "a fixture outside the table: add its ride here");
    }

    // rig-360 (230836 and -c2): a 333 ms and a 347 ms frame at the same wall time. Today the update after the stall
    // restarts the track: one step of 9 m or more, then a stand of a hold. Part 2 catches up instead.
    [Test("PlayoutReplay.Rig360FrameStallJumpsTodayAndIsCaughtUp")]
    private static void PlayoutReplayRig360FrameStallJumpsTodayAndIsCaughtUp()
    {
        foreach (string ride in new[] { "rig-360", "rig-360-c2" })
        {
            (PlayoutFixture fx, PlayoutRun today, PlayoutRun part2) = PlayoutBoth(ride);
            List<(long T, long Ms)> stalls = PlayoutFrameStalls(fx);
            Assert(stalls.Count == 1 && stalls[0].Ms >= 333, ride + ": one frame stall of 333 ms or more in the fixture");
            long end = stalls[0].T;
            Assert(today.Of("restart-frame-stall") >= 1, ride + " today: the frame stall restarts the track (" + today.Tally() + ")");
            PlayoutShown jump = PlayoutBiggest(today, end, end + 400);
            Assert(jump.StepM >= 9.0, ride + " today: a step of 9 m or more after the stall, got " + jump.StepM.ToString("F2", CultureInfo.InvariantCulture));
            int at = today.Shown.IndexOf(jump);
            double stood = today.Shown.Skip(at + 1).TakeWhile(s => s.T <= jump.T + 150).Sum(s => s.StepM);
            Assert(stood < 0.5, ride + " today: the track stands after the jump (moved " + stood.ToString("F2", CultureInfo.InvariantCulture) + " m in 150 ms)");

            Assert(part2.Of("restart-frame-stall") == 0 && part2.Of("stall-caught") >= 1, ride + " part 2: the stall is caught, not restarted (" + part2.Tally() + ")");
            // The bound holds over the catch-up (the stall's end until back at the hold); later steps are the server's
            // own sample spacing and the same under both rules.
            PlayoutAssertBackAtHold(ride, fx, part2, end, 1000);
            PlayoutAssertBounded(ride, fx, part2, end, PlayoutBackAtHold(part2, end));
            Assert(PlayoutBiggest(part2, end, end + 400).StepM < jump.StepM / 2, ride + " part 2: no step half today's jump");
        }
    }

    // rig-336 (200731) and rig-325 (184204): the same class, earlier.
    [Test("PlayoutReplay.Rig336AndRig325FrameStallsAreCaughtUp")]
    private static void PlayoutReplayRig336AndRig325FrameStallsAreCaughtUp()
    {
        foreach (string ride in new[] { "rig-336", "rig-325" })
        {
            (PlayoutFixture fx, PlayoutRun today, PlayoutRun part2) = PlayoutBoth(ride);
            List<(long T, long Ms)> stalls = PlayoutFrameStalls(fx);
            Assert(stalls.Count >= 1, ride + ": a frame stall in the fixture");
            long end = stalls[0].T;
            PlayoutShown jump = PlayoutBiggest(today, end, end + 400);
            Assert(today.Of("restart-frame-stall") >= 1 && jump.StepM >= 5.0, ride + " today: the jump, got "
                + jump.StepM.ToString("F2", CultureInfo.InvariantCulture) + " m (" + today.Tally() + ")");
            Assert(part2.Of("restart-frame-stall") == 0, ride + " part 2: no frame-stall restart (" + part2.Tally() + ")");
            PlayoutAssertBackAtHold(ride, fx, part2, end, 1000);
            PlayoutAssertBounded(ride, fx, part2, end, PlayoutBackAtHold(part2, end));
        }
    }

    // meas-3 (194417): the car's poses stop for about 400 ms over normal frames, then it jumps 12.6 m. Today the idle
    // restart makes the jump; part 2 resumes from the last pose and plays the gap at no more than twice the server's
    // speed.
    [Test("PlayoutReplay.Meas3StarvedGapIsPlayedNotJumped")]
    private static void PlayoutReplayMeas3StarvedGapIsPlayedNotJumped()
    {
        (PlayoutFixture fx, PlayoutRun today, PlayoutRun part2) = PlayoutBoth("meas-3");
        Assert(fx.Missing.Count == 1 && PlayoutFrameStalls(fx).Count == 0, "meas-3: one starved stretch, no frame stall");
        (long from, long to) = fx.Missing[0];
        long resume = to + fx.Offset; // the first pose after the stretch arrives
        Assert(today.Idle >= 1, "meas-3 today: the idle restart (" + today.Tally() + ")");
        PlayoutShown jump = PlayoutBiggest(today, resume, resume + 600);
        Assert(jump.StepM >= 9.0, "meas-3 today: a jump of 9 m or more after the stretch, got " + jump.StepM.ToString("F2", CultureInfo.InvariantCulture));
        Assert(part2.Idle == 0 && part2.Of("resumed") >= 1, "meas-3 part 2: resumed, not restarted (" + part2.Tally() + ")");
        PlayoutAssertBounded("meas-3", fx, part2, resume, PlayoutBackAtHold(part2, resume));
    }

    // rig-312, rig-315 and rig-362: car slides with no client frame over 250 ms. The test records which rule fires.
    [Test("PlayoutReplay.SlidesWithoutAFrameStallRecordTheirRule")]
    private static void PlayoutReplaySlidesWithoutAFrameStallRecordTheirRule()
    {
        Dictionary<string, string> want = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ride: (today's restart class) -> part 2's; "none" when nothing restarts the track inside the leg.
            ["rig-312"] = "none -> none",
            ["rig-315"] = "idle -> resumed",
            ["rig-362"] = "none -> none",
        };
        foreach (KeyValuePair<string, string> row in want)
        {
            (PlayoutFixture fx, PlayoutRun today, PlayoutRun part2) = PlayoutBoth(row.Key);
            Assert(PlayoutFrameStalls(fx).Count == 0, row.Key + ": no client frame over 250 ms");
            Assert(today.Of("restart-backlog") == 0 && part2.Of("restart-backlog") == 0 && today.Of("catchup") == 0,
                row.Key + ": MaxQueue never fires (" + today.Tally() + ")");
            string seen = (today.Idle > 0 ? "idle" : "none") + " -> "
                + (part2.Idle > 0 ? "idle" : part2.Of("resumed") > 0 ? "resumed" : "none");
            Assert(seen == row.Value, row.Key + ": expected " + row.Value + ", the replay shows " + seen
                + " (today " + today.Tally() + "; part 2 " + part2.Tally() + ")");
            if (part2.Of("resumed") > 0)
            {
                long resume = fx.Missing[0].To + fx.Offset;
                PlayoutAssertBounded(row.Key, fx, part2, resume, PlayoutBackAtHold(part2, resume));
            }
        }
    }
}
