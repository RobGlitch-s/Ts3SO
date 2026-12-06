using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyReconcile against recorded rides (internal documentation, piece 4, the replay table). Each fixture under
/// DedicatedServer.Tests/Fixtures/reconcile is one copy and its server Sim as the motion watch sampled them
/// (scripts/reconcile_fixture.py: our own recorded numbers only, the server already aligned to T by the client lag).
/// The replay feeds every client sample to Observe with the server's newest sample at or before it, runs Next and
/// Repaired as a caller would (a step is reported run: what the copy did next is what the ride recorded), and checks
/// each "expect" window against the reconciler's notes and counts.
///
/// What the fixture cannot carry is modelled, and only this:
/// - the received Pz stamp is the newest server sample's time, and the stream's stamp is the same, except inside a
///   derived stall or server-gap mark, where the copy's input is taken as stopped (the server view and its stamp hold at
///   the mark's start while the stream's stamp runs on): the input-starved shape the classifier names;
/// - the copy's parent is mapped to a server id by pairing the n-th client parent event with the n-th server one (the
///   shell maps through its aliases);
/// - a client placement is the distance from the copy's previous sample to the placed point, on the first sample at or
///   after the placement; a portal leg starts at a stair or portal-leg event and ends at a stair end, a path leg or a walk
///   end.
/// </summary>
internal static partial class Program
{
    private static readonly string[] ReplayRides =
    {
        "ride-223", "rig-336", "rig-325", "meas-3", "rig-332", "rig-330", "rig-331", "meas-1", "rig-312", "rig-315",
        // Piece 6 (internal documentation, the replay table's added fixtures).
        "p6-rig-332", "p6-rig-336", "p6-rig-337", "p6-meas-p5-1",
    };

    // A client walk that failed this soon after its start is a fast fail (the module's rule is one game tick; the car
    // exit's walks died in 1 to 2 ms). scripts/reconcile_fixture.py's FAST_FAIL_MS.

    private sealed class ReplayFixture
    {
        internal readonly Dictionary<string, string> Header = new Dictionary<string, string>(StringComparer.Ordinal);
        internal readonly List<(long From, long To, string Token)> Expect = new List<(long, long, string)>();
        internal readonly List<ReplayClientRow> Client = new List<ReplayClientRow>();
        internal readonly List<ReplayServerRow> Server = new List<ReplayServerRow>();
        internal readonly List<(long T, string Side, string Kind, string[] Args)> Events = new List<(long, string, string, string[])>();
        internal readonly List<(long T, string Kind, string[] Args)> Marks = new List<(long, string, string[])>();
    }

    private sealed record ReplayClientRow(long T, long Tick, double X, double Z, double Fx, double Fz, bool Walking);

    private sealed record ReplayServerRow(long T, double X, double Z, double Fx, double Fz, bool Walking);

    private sealed record ReplayNote(long T, string Text);

    private static string ReplayFixturePath(string ride)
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

        return Path.Combine(dir.FullName, "DedicatedServer.Tests", "Fixtures", "reconcile", ride + ".txt");
    }

    private static long ReplayLong(string text) => long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static double ReplayDouble(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    // The rules scripts/reconcile_fixture.py's parse reads by: a malformed fixture fails the test, never replays short.
    private static ReplayFixture ReplayParse(string ride)
    {
        ReplayFixture fx = new ReplayFixture();
        string? end = null;
        foreach (string raw in File.ReadAllLines(ReplayFixturePath(ride)))
        {
            string line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            Assert(end is null, ride + ": a line after end");
            string[] p = line.Split(' ');
            switch (p[0])
            {
                case "c":
                    Assert(p.Length == 10, ride + ": client row " + line);
                    fx.Client.Add(new ReplayClientRow(ReplayLong(p[1]), ReplayLong(p[2]), ReplayDouble(p[3]), ReplayDouble(p[5]),
                        ReplayDouble(p[6]), ReplayDouble(p[7]), p[8] == "1"));
                    break;
                case "s":
                    Assert(p.Length == 9, ride + ": server row " + line);
                    fx.Server.Add(new ReplayServerRow(ReplayLong(p[1]), ReplayDouble(p[2]), ReplayDouble(p[4]), ReplayDouble(p[5]),
                        ReplayDouble(p[6]), p[7] == "1"));
                    break;
                case "e":
                    Assert(p.Length >= 4 && (p[2] == "c" || p[2] == "s"), ride + ": event " + line);
                    fx.Events.Add((ReplayLong(p[1]), p[2], p[3], p[4..]));
                    break;
                case "d":
                    Assert(p.Length >= 3, ride + ": mark " + line);
                    fx.Marks.Add((ReplayLong(p[1]), p[2], p[3..]));
                    break;
                case "expect":
                    Assert(p.Length == 4, ride + ": expect " + line);
                    fx.Expect.Add((ReplayLong(p[1]), ReplayLong(p[2]), p[3]));
                    break;
                case "end":
                    end = line;
                    break;
                default:
                    Assert(p.Length == 2, ride + ": header " + line);
                    fx.Header[p[0]] = p[1];
                    break;
            }
        }

        Assert(end == $"end c:{fx.Client.Count} s:{fx.Server.Count} e:{fx.Events.Count} d:{fx.Marks.Count}",
            ride + ": the end line does not match the rows (" + end + ")");
        foreach (string key in new[] { "ride", "sim", "lag", "base" })
        {
            Assert(fx.Header.ContainsKey(key), ride + ": no " + key + " header");
        }

        Assert(fx.Header["ride"] == ride, ride + ": the fixture names ride " + fx.Header["ride"]);
        Assert(fx.Client.Count > 0 && fx.Server.Count > 0 && fx.Expect.Count > 0, ride + ": empty fixture");
        return fx;
    }

    private sealed class ReplayRun
    {
        internal readonly List<ReplayNote> Notes = new List<ReplayNote>();
        internal readonly List<long> HitchAt = new List<long>();
        internal readonly List<ReplayNote> Steps = new List<ReplayNote>();
        internal CopyReconcile Reconcile = null!;

        internal bool Any(long from, long to, Func<string, bool> match)
        {
            foreach (ReplayNote note in Notes)
            {
                if (note.T >= from && note.T <= to && match(note.Text))
                {
                    return true;
                }
            }

            return false;
        }

        internal string Around(long from, long to)
        {
            StringBuilder text = new StringBuilder();
            foreach (ReplayNote note in Notes)
            {
                if (note.T >= from - 1000L && note.T <= to + 1000L)
                {
                    text.Append("\n  ").Append(note.T).Append(' ').Append(note.Text);
                }
            }

            foreach (long t in HitchAt)
            {
                if (t >= from - 1000L && t <= to + 1000L)
                {
                    text.Append("\n  ").Append(t).Append(" (hitch)");
                }
            }

            return text.Length == 0 ? " (no notes)" : text.ToString();
        }
    }

    // runRepairs: a route re-apply's mirror walk is taken as working (the copy walks until the server's route ends). The
    // recording cannot show a repair nobody ran; without it the replay shows what the recorded copy did instead.
    private static ReplayRun ReplayRide(ReplayFixture fx, bool runRepairs = true)
    {
        ulong sim = ulong.Parse(fx.Header["sim"], CultureInfo.InvariantCulture);
        ReplayRun run = new ReplayRun();
        long now = 0L;
        CopyReconcile reconcile = new CopyReconcile();
        run.Reconcile = reconcile;
        reconcile.Watch(null!, delegate(ulong who, string what) { run.Notes.Add(new ReplayNote(now, what)); });

        // Piece 6: the copy's walks through CopyAuthority as the walk runner drives it, at each event's own time: a
        // recorded plan failure is a walk with no route (not-laid), a recorded walk start a laid walk.
        long eventNow = 0L;
        CopyNote authorityNote = delegate(ulong who, string what) { run.Notes.Add(new ReplayNote(eventNow, what)); };
        CopyAuthority authority = new CopyAuthority();
        authority.Watch(null!, authorityNote);

        // The copy's parent ids mapped to the server's: the n-th client parent event pairs with the n-th server one.
        List<string> clientParents = new List<string>();
        List<string> serverParents = new List<string>();
        foreach ((long _, string side, string kind, string[] args) in fx.Events)
        {
            if (kind == "parent")
            {
                (side == "c" ? clientParents : serverParents).Add(args[0]);
            }
        }

        Dictionary<string, ulong> alias = new Dictionary<string, ulong>(StringComparer.Ordinal);
        for (int i = 0; i < clientParents.Count; i++)
        {
            alias[clientParents[i]] = i < serverParents.Count
                ? ulong.Parse(serverParents[i], CultureInfo.InvariantCulture)
                : ulong.Parse(clientParents[i], CultureInfo.InvariantCulture);
        }

        // Each placement lands on the first client sample at or after it.
        Dictionary<int, (double M, string Context)> placed = new Dictionary<int, (double, string)>();
        foreach ((long t, string side, string kind, string[] args) in fx.Events)
        {
            if (side != "c" || kind != "place")
            {
                continue;
            }

            int at = fx.Client.FindIndex(r => r.T >= t);
            if (at < 0)
            {
                continue;
            }

            ReplayClientRow from = fx.Client[at > 0 ? at - 1 : 0];
            double m = Math.Sqrt(Math.Pow(ReplayDouble(args[0]) - from.X, 2) + Math.Pow(ReplayDouble(args[2]) - from.Z, 2));
            if (!placed.TryGetValue(at, out (double M, string Context) old) || m > old.M)
            {
                placed[at] = (m, args.Length > 3 ? args[3] : "game");
            }
        }

        List<(long From, long To)> stopped = new List<(long, long)>();
        foreach ((long t, string kind, string[] args) in fx.Marks)
        {
            if (kind == "stall" || kind == "server-gap")
            {
                stopped.Add((t, t + ReplayLong(args[0])));
            }
        }

        ServerView server = new ServerView { Sim = sim, Bound = true };
        CopyView copy = new CopyView { Exists = true };
        int serverAt = -1;
        int eventAt = 0;
        ulong serverParent = 0uL;
        ulong copyParent = 0uL;
        bool serverRoutes = false;
        bool mirrorWalk = false;
        long mismatches = 0L;
        long portalLeg = -1L;
        long hitches = 0L;
        for (int i = 0; i < fx.Client.Count; i++)
        {
            ReplayClientRow row = fx.Client[i];
            now = row.T;
            while (eventAt < fx.Events.Count && fx.Events[eventAt].T <= now)
            {
                (long t, string side, string kind, string[] args) = fx.Events[eventAt++];
                eventNow = t;
                ReplayAuthority(authority, sim, side, kind, args);
                if (side == "s" && kind == "route-start")
                {
                    serverRoutes = true;
                }
                else if (side == "s" && (kind == "route-end" || kind == "route-halt"))
                {
                    serverRoutes = false;
                }
                else if (side == "s" && kind == "parent")
                {
                    serverParent = ulong.Parse(args[0], CultureInfo.InvariantCulture);
                }
                else if (side == "s" && kind == "unparent")
                {
                    serverParent = 0uL;
                }
                else if (side == "c" && kind == "parent")
                {
                    copyParent = alias[args[0]];
                }
                else if (side == "c" && kind == "unparent")
                {
                    copyParent = 0uL;
                }
                else if (side == "c" && (kind == "stairs-leg" || kind == "stairs-begin" || (kind == "walk-leg" && args.Length > 1 && args[1] == "portal")))
                {
                    portalLeg = t;
                }
                else if (side == "c" && (kind == "stairs-end" || kind == "walk-leg" || kind == "walk-end" || kind == "walk-stop"))
                {
                    portalLeg = -1L;
                }
            }

            // The server's newest sample at or before now; held at a stopped mark's start while the mark lasts.
            long horizon = now;
            bool held = false;
            foreach ((long from, long to) in stopped)
            {
                if (now >= from && now <= to)
                {
                    horizon = from;
                    held = true;
                }
            }

            while (serverAt + 1 < fx.Server.Count && fx.Server[serverAt + 1].T <= horizon)
            {
                serverAt++;
            }

            if (serverAt >= 0)
            {
                ReplayServerRow s = fx.Server[serverAt];
                server.X = s.X;
                server.Z = s.Z;
                server.ForwardX = s.Fx;
                server.ForwardZ = s.Fz;
                server.PzStamp = s.T;
                server.ParentPzStamp = s.T;
                server.StreamStamp = held ? now : s.T;
                server.Speed = 0.0;
                if (serverAt > 0)
                {
                    ReplayServerRow p = fx.Server[serverAt - 1];
                    double dt = (s.T - p.T) / 1000.0;
                    server.Speed = dt > 0.0 ? Math.Sqrt(Math.Pow(s.X - p.X, 2) + Math.Pow(s.Z - p.Z, 2)) / dt : 0.0;
                }
            }

            server.ParentId = serverParent;
            server.Walking = serverRoutes; // the route lines (Rt/Rs/Rte), as the shell fills it
            mirrorWalk = mirrorWalk && serverRoutes;
            copy.X = row.X;
            copy.Z = row.Z;
            copy.ForwardX = row.Fx;
            copy.ForwardZ = row.Fz;
            copy.ClientWalk = row.Walking || mirrorWalk;
            copy.ParentId = copyParent;
            copy.PortalLegMs = portalLeg >= 0L ? now - portalLeg : -1L;
            copy.PlacedM = 0.0;
            copy.PlaceContext = string.Empty;
            if (placed.TryGetValue(i, out (double M, string Context) place))
            {
                copy.PlacedM = place.M;
                copy.PlaceContext = place.Context;
            }

            reconcile.Observe(server, copy, now, row.Tick);
            long mismatched = ReplayMismatches(reconcile.Counts(now));
            if (mismatched > mismatches)
            {
                mismatches = mismatched;
                run.Notes.Add(new ReplayNote(now, "mismatch total:" + mismatched.ToString(CultureInfo.InvariantCulture)));
            }

            if (reconcile.Hitches > hitches)
            {
                hitches = reconcile.Hitches;
                run.HitchAt.Add(now);
            }

            ReconcileStep step = reconcile.Next(sim);
            if (step.Any)
            {
                run.Steps.Add(new ReplayNote(now, CopyReconcile.RungName(step.Rung) + " " + CopyReconcile.FieldName(step.Field)));
                reconcile.Repaired(step, true, now);
                if (runRepairs && step.Rung == ReconcileRung.Reapply && step.Field == ReconcileField.Route && !step.Place)
                {
                    mirrorWalk = serverRoutes;
                }
            }
        }

        return run;
    }

    // One recorded event through the authority: a client plan failure is a walk with no route (the copy stands), and a
    // client walk start a walk laid from the server's path.
    private static void ReplayAuthority(CopyAuthority authority, ulong sim, string side, string kind, string[] args)
    {
        if (side == "c" && kind == "plan-failed")
        {
            authority.NotLaid(sim, args.Length > 0 ? args[0] : null);
        }
        else if (side == "c" && kind == "walk-start")
        {
            authority.Laid(sim, false);
        }
    }

    // The sum of the report's mismatch tally (mismatch:<field>:n+...): a field outside its tolerance and not excused.
    private static long ReplayMismatches(string counts)
    {
        foreach (string item in counts.Split('/'))
        {
            if (!item.StartsWith("mismatch:", StringComparison.Ordinal))
            {
                continue;
            }

            long total = 0L;
            string tally = item.Substring("mismatch:".Length);
            if (tally != "-")
            {
                foreach (string entry in tally.Split('+'))
                {
                    total += ReplayLong(entry.Substring(entry.LastIndexOf(':') + 1));
                }
            }

            return total;
        }

        throw new InvalidOperationException("no mismatch tally in " + counts);
    }

    private static bool ReplayExpected(ReplayRun run, long from, long to, string token)
    {
        switch (token)
        {
            case "hitches":
                return run.HitchAt.Exists(t => t >= from && t <= to);
            case "starved":
                return run.Any(from, to, n => n.StartsWith("reconcile starved", StringComparison.Ordinal)
                    || n.StartsWith("reconcile move starved", StringComparison.Ordinal));
            case "nomismatch":
                return !run.Any(from, to, n => n.StartsWith("mismatch ", StringComparison.Ordinal)
                    || n.StartsWith("reconcile counted", StringComparison.Ordinal)
                    || n.StartsWith("reconcile diverged", StringComparison.Ordinal));
            case "nomove":
                return !run.Any(from, to, n => n.StartsWith("reconcile unexplained-move", StringComparison.Ordinal));
            case "unexplained-move":
            case "portal-step":
            case "snap":
            case "tail":
            case "double-place":
                return run.Any(from, to, n => n.StartsWith("reconcile " + token + " ", StringComparison.Ordinal));
        }

        if (token.StartsWith("snap:", StringComparison.Ordinal))
        {
            // A snap by placement context, as the snaps tally names it (CopyReconcile.SnapContext).
            string context = token.Substring("snap:".Length);
            return run.Any(from, to, n => n.StartsWith("reconcile snap ", StringComparison.Ordinal) && ReplaySnapContext(n) == context);
        }

        if (token.StartsWith("not-laid:", StringComparison.Ordinal))
        {
            // The copy's walk has no route and it stands (CopyAuthority's fallback note).
            return run.Any(from, to, n => n == "authority " + token + " stands");
        }

        if (token.StartsWith("counted:", StringComparison.Ordinal))
        {
            string field = token.Substring("counted:".Length);
            return run.Any(from, to, n => n.StartsWith("reconcile counted " + field + " ", StringComparison.Ordinal));
        }

        if (token.StartsWith("repaired:", StringComparison.Ordinal))
        {
            string rung = token.Substring("repaired:".Length);
            return run.Any(from, to, n => n.StartsWith("reconcile repaired ", StringComparison.Ordinal)
                && n.EndsWith(" rung:" + rung, StringComparison.Ordinal));
        }

        throw new InvalidOperationException("unknown expect token " + token);
    }

    // "reconcile snap 12.09m context:walk-end ended:-": the context as the snaps tally names it.
    private static string ReplaySnapContext(string note)
    {
        int at = note.IndexOf(" context:", StringComparison.Ordinal);
        if (at < 0)
        {
            return "";
        }

        string rest = note.Substring(at + " context:".Length);
        int end = rest.IndexOf(" ended:", StringComparison.Ordinal);
        return CopyReconcile.SnapContext(end < 0 ? rest : rest.Substring(0, end));
    }

    // What the design's table asks for and CopyReconcile does not yet do (none since lane A's car and drift fix). Each is asserted
    // still missing, so a fix flips its test: then take it out of this table.
    private static readonly Dictionary<(string Ride, string Token), string> ReplayKnownGaps =
        new Dictionary<(string, string), string>
        {
        };

    private static void ReplayCheck(string ride, bool runRepairs = true)
    {
        ReplayFixture fx = ReplayParse(ride);
        ReplayRun run = ReplayRide(fx, runRepairs);
        foreach ((long from, long to, string token) in fx.Expect)
        {
            string where = $"{ride}: {token} in {from}..{to} ms (clock {fx.Header.GetValueOrDefault("clock", "?")} + t)";
            bool seen = ReplayExpected(run, from, to, token);
            if (ReplayKnownGaps.TryGetValue((ride, token), out string? gap))
            {
                Assert(!seen, where + " now holds: take it out of ReplayKnownGaps (" + gap + ")");
                Console.WriteLine("  known gap " + where + ": " + gap);
                continue;
            }

            Assert(seen, "expected " + where + ":" + run.Around(from, to));
        }

        string report = run.Reconcile.Report(fx.Client[^1].T);
        Assert(report.StartsWith("reconcile=checked:" + fx.Client.Count.ToString(CultureInfo.InvariantCulture) + "/copies:1/",
            StringComparison.Ordinal), ride + ": every sample is one check of the one copy: " + report);
    }

    [Test("CopyReconcileReplay.EveryRideInTheTableHasAFixture")]
    private static void CopyReconcileReplayEveryRideInTheTableHasAFixture()
    {
        foreach (string ride in ReplayRides)
        {
            Assert(File.Exists(ReplayFixturePath(ride)), "no fixture for " + ride + " (python -m scripts.reconcile_fixture all)");
        }

        Assert(Directory.GetFiles(Path.GetDirectoryName(ReplayFixturePath("x"))!, "*.txt").Length == ReplayRides.Length,
            "a fixture outside the replay table: add its ride here");
    }

    // ride 223 (152646): the copy stood 1.97 m short of the taxi for 2 s on its own walk.
    [Test("CopyReconcileReplay.Ride223CountsRouteBehind")]
    private static void CopyReconcileReplayRide223CountsRouteBehind() => ReplayCheck("ride-223");

    // rig-336 (200731): a car-leg hitch excused; then the server walks and the copy stands (its plan failed): route
    // counted within 1 s and repaired by the re-apply rung.
    [Test("CopyReconcileReplay.Rig336HitchThenRouteCountedAndReapplied")]
    private static void CopyReconcileReplayRig336HitchThenRouteCountedAndReapplied()
    {
        ReplayCheck("rig-336");

        // Without the mirror walk the copy stands as it did in the ride: the ladder climbs to resync, then the route
        // field diverges about 2 s after it was counted (piece 2 or 5 takes it from there).
        ReplayFixture fx = ReplayParse("rig-336");
        ReplayRun recorded = ReplayRide(fx, runRepairs: false);
        Assert(recorded.Any(19977L, 23677L, n => n.StartsWith("reconcile diverged route ", StringComparison.Ordinal)
                && n.EndsWith(" rung:resync", StringComparison.Ordinal)),
            "rig-336 as recorded: the route field diverges after resync:" + recorded.Around(19977L, 23677L));
        Assert(!recorded.Any(19977L, 23677L, n => n.StartsWith("reconcile repaired route", StringComparison.Ordinal)),
            "rig-336 as recorded: nothing repaired the route");
    }

    // rig-325 (184204): the client's samples stop for 309 ms in the car: a hitch, no mismatch.
    [Test("CopyReconcileReplay.Rig325HitchNoMismatch")]
    private static void CopyReconcileReplayRig325HitchNoMismatch() => ReplayCheck("rig-325");

    // meas-3 (194417): the car's shown pose stays put over normal ticks, then jumps 12.6 m: starved, no mismatch.
    [Test("CopyReconcileReplay.Meas3StarvedNoMismatch")]
    private static void CopyReconcileReplayMeas3StarvedNoMismatch() => ReplayCheck("meas-3");

    // rig-332 (195912): overshoot after the walk ended (walking=0): an unexplained move, then the walk-end snap.
    [Test("CopyReconcileReplay.Rig332UnexplainedMoveThenSnap")]
    private static void CopyReconcileReplayRig332UnexplainedMoveThenSnap() => ReplayCheck("rig-332");

    // rig-330, rig-331, meas-1: the client's native stair entry, a one-tick step: a portal step, no mismatch.
    [Test("CopyReconcileReplay.StairEntriesArePortalSteps")]
    private static void CopyReconcileReplayStairEntriesArePortalSteps()
    {
        ReplayCheck("rig-330");
        ReplayCheck("rig-331");
        ReplayCheck("meas-1");
    }

    // rig-312, rig-315: the car legs the table left between hitch and starved. The classifier says starved for both (a
    // creep or a stand over normal ticks, then the jump); the replay records the reconciler agrees.
    [Test("CopyReconcileReplay.Rig312AndRig315CarLegsAreStarved")]
    private static void CopyReconcileReplayRig312AndRig315CarLegsAreStarved()
    {
        ReplayCheck("rig-312");
        ReplayCheck("rig-315");
    }

    // Piece 6, p6-rig-332 (195912): the copy's tail after its walk end arrived, then the walk end snap, named by context.
    [Test("CopyReconcileReplay.P6Rig332TailThenWalkEndSnap")]
    private static void CopyReconcileReplayP6Rig332TailThenWalkEndSnap() => ReplayCheck("p6-rig-332");

    // Piece 6, p6-rig-336 (200731): the copy's own plans fail (no path, then a locked door) and it stands.
    [Test("CopyReconcileReplay.P6Rig336OwnPlansFailed")]
    private static void CopyReconcileReplayP6Rig336OwnPlansFailed() => ReplayCheck("p6-rig-336");

    // Piece 6, p6-rig-337 (212238-c2): two walks die within 2 ms after the car exit, then the 12.09 m walk end snap
    // (a recorded placement the comparator names).
    [Test("CopyReconcileReplay.P6Rig337WalkEndSnap")]
    private static void CopyReconcileReplayP6Rig337WalkEndSnap() => ReplayCheck("p6-rig-337");

    // Piece 6, p6-meas-p5-1 (000558): the position rung's placement, then the walk end snap back within a second.
    [Test("CopyReconcileReplay.P6MeasP51DoublePlace")]
    private static void CopyReconcileReplayP6MeasP51DoublePlace() => ReplayCheck("p6-meas-p5-1");
}
