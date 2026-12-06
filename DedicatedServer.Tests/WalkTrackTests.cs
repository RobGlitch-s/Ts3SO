using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// The walk track (SimsOnlineServerHostMod/Presentation/WalkTrack.cs): the buffer of the server's points, one update's move and
// turn, and the walk's end. The TrackRun tests feed the tracker the stream as the server sends it: Pz once per 250 ms
// observe cycle (PublishPositions), Rs before that batch's Pz (PublishRoutes runs first), with batch jitter, ticked at
// 33 ms like the client's simulator, the way Walks.TrackStep applies the decision.
internal static partial class Program
{
    private static WalkTrackBuffer TrackLine(long fromMs, long everyMs, int points, float x0, float z0, float dx, float dz)
    {
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        for (int i = 0; i < points; i++)
        {
            buffer.Add(fromMs + i * everyMs, x0 + i * dx, z0 + i * dz);
        }

        return buffer;
    }

    private static WalkTrackStep TrackDecide(WalkTrackBuffer? buffer, long now, float copyX, float copyZ)
    {
        return WalkTrack.Decide(true, false, false, buffer!, now, 100f, copyX, copyZ, false, 0f, 0f, 0.18f, 3f);
    }

    // stairs-sit (suites 20261205-204954 and -222342): the record carries the server's Sim's height, so a stair leg
    // played from it moves the copy up a floor instead of leaving it on the ground.
    [Test("WalkTrack.ARecordWithChangingHeightMovesTheCopyHeight")]
    private static void WalkTrackARecordWithChangingHeightMovesTheCopyHeight()
    {
        // A stair leg: 3 m up over 10 points, 100 ms apart, 0.3 m along +x each.
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        for (int i = 0; i <= 10; i++)
        {
            buffer.Add(1000 + i * 100, 1044.5f + i * 0.3f, 43.67f + i * 0.3f, 1010.6f, 1f, 0f);
        }

        float y;
        Assert(buffer.HeightAt(1000, out y) && Math.Abs(y - 43.67f) < 1e-3f, "At the foot of the stairs: the lower floor.");
        Assert(buffer.HeightAt(1500, out y) && Math.Abs(y - 45.17f) < 1e-3f, "Half way, in time: half way up.");
        Assert(buffer.HeightAt(1550, out y) && y > 45.17f && y < 45.47f, "Between two points: on the line between them.");
        Assert(buffer.HeightAt(99999, out y) && Math.Abs(y - 46.67f) < 1e-3f, "After the newest: the upper floor (the Sim stands there).");

        // The copy stands a floor low (suite 3: y 43.67 at the chair's x,z): the tracker places it at the record's height.
        float copyY = 43.67f;
        float placed = WalkTrack.PlaceHeight(buffer, 99999, copyY);
        Assert(Math.Abs(placed - 46.67f) < 1e-3f, "The copy is placed on the server's floor, not left at its own height.");
        float midway = WalkTrack.PlaceHeight(buffer, 1500, copyY);
        Assert(Math.Abs(midway - 45.17f) < 1e-3f, "Mid climb, the copy's height follows the record.");

        // A record without heights (Pz-only points, a seed) leaves the copy's own height.
        WalkTrackBuffer flat = TrackLine(1000, 100, 5, 0f, 0f, 0.3f, 0f);
        Assert(!flat.HeightAt(1200, out y), "No height recorded: none answered.");
        Assert(WalkTrack.PlaceHeight(flat, 1200, 12.5f) == 12.5f, "No height recorded: the copy keeps its own.");
        Assert(WalkTrack.PlaceHeight(null!, 1200, 12.5f) == 12.5f, "No record: the copy keeps its own.");

        // A seed without a height before recorded points: the recorded neighbour's height, never NaN.
        WalkTrackBuffer seeded = new WalkTrackBuffer();
        seeded.Add(1000, 0f, 0f);
        seeded.Add(1100, 0.1f, 50f, 0f, 1f, 0f);
        Assert(seeded.HeightAt(1050, out y) && y == 50f, "One side recorded: that side's height.");
    }

    [Test("WalkTrack.AStoppedWalkIsReplacedNotFinished")]
    private static void WalkTrackAStoppedWalkIsReplacedNotFinished()
    {
        Assert(WalkTrack.FinishesRunningRoute(true, true, false), "On the server's path, to a goal the server reached: finish it, then walk on.");
        Assert(!WalkTrack.FinishesRunningRoute(true, true, true), "The server stopped that walk short: its goal is stale, the new walk replaces it.");
        Assert(!WalkTrack.FinishesRunningRoute(false, true, false) && !WalkTrack.FinishesRunningRoute(true, false, false),
            "Without a path on either side the newest goal replaces the route, as before.");
    }

    [Test("WalkTrack.NormalWalkFollowsTheDelayedTrack")]
    private static void WalkTrackNormalWalkFollowsTheDelayedTrack()
    {
        // FastWalk: 9 cm a tick, a point every 33 ms along +x.
        WalkTrackBuffer buffer = TrackLine(1000, 33, 30, 0f, 0f, 0.09f, 0f);
        float tx, tz;
        Assert(buffer.At(1000 + 33 * 5, out tx, out tz) && Math.Abs(tx - 0.45f) < 1e-4f && tz == 0f, "On a point: that point.");
        Assert(buffer.At(1000 + 33 * 5 + 16, out tx, out tz) && tx > 0.45f && tx < 0.54f, "Between two points: on the line between them.");
        Assert(buffer.At(0, out tx, out tz) && tx == 0f, "Before the oldest: the oldest.");
        Assert(buffer.At(99999, out tx, out tz) && Math.Abs(tx - 29 * 0.09f) < 1e-4f, "After the newest: the newest (the server's Sim stands).");

        // The copy 4 cm behind the server's place 100 ms ago: moved there in one tick.
        long now = 1000 + 33 * 10 + 100;
        buffer.At(now - 100, out tx, out tz);
        WalkTrackStep step = TrackDecide(buffer, now, tx - 0.04f, 0f);
        Assert(step.Action == WalkTrackAction.Move && Math.Abs(step.X - tx) < 1e-4f && Math.Abs(step.Error - 0.04f) < 1e-4f,
            "A small error is closed in the tick.");
        Assert(step.Step < WalkTrack.StepCeiling, "And the tick's step is under the scorer's teleport floor.");

        // Within the dead zone: held.
        step = TrackDecide(buffer, now, tx + 0.002f, 0f);
        Assert(step.Action == WalkTrackAction.Hold && step.Step == 0f, "Under 5 mm the copy is not moved.");
    }

    [Test("WalkTrack.DefaultDelayCoversThePublishInterval")]
    private static void WalkTrackDefaultDelayCoversThePublishInterval()
    {
        Assert(WalkTrack.PublishIntervalMs == 250f, "The server publishes Pz once per 250 ms observe cycle.");
        Assert(WalkTrack.DefaultDelayMs >= WalkTrack.PublishIntervalMs + 2 * 30f + 33f,
            "The default delay covers the interval, two batches' jitter and a tick: " + WalkTrack.DefaultDelayMs);
    }

    [Test("WalkTrack.PaceMismatchIsLockedToTheServersPace")]
    private static void WalkTrackPaceMismatchIsLockedToTheServersPace()
    {
        // The server runs at 1.82 m/s, a point every 250 ms; the copy's own route would give it half that (182841: 0.94 m/s).
        TrackRun run = RunTrack(new TrackScenario
        {
            Keys = Keys((0, 0f, 0f), (4000, 7.28f, 0f)),
            NativeSpeed = 0.91f,
            NativeDirX = 1f,
        });
        Assert(run.GiveUps == 0, "Tracked the whole walk.");
        float pace = run.SpeedBetween(1500, 3500);
        Assert(pace > 1.82f * 0.9f && pace < 1.82f * 1.1f, "The copy walks the server's pace (0.90x to 1.10x), not its own: " + pace);
    }

    [Test("WalkTrack.SmoothOn250msPzWithJitter")]
    private static void WalkTrackSmoothOn250msPzWithJitter()
    {
        foreach (int jitter in new[] { 0, 30 })
        {
            TrackRun run = RunTrack(new TrackScenario { Keys = Keys((0, 0f, 0f), (4500, 8.1f, 0f)), JitterMs = jitter });
            Assert(run.GiveUps == 0 && run.Drains == 1 && run.Timeouts == 0, "Tracked to the end and drained (jitter " + jitter + ").");
            Assert(run.LongestStillTicks(500, 4300) <= 1, "No multi-tick stand mid-walk (underrun), jitter " + jitter + ": "
                + run.LongestStillTicks(500, 4300) + " ticks.");
            Assert(run.MaxStep <= WalkTrack.DefaultMaxStep + 1e-4f, "Every tick under the step bound.");
            Assert(run.EndOff < 0.03f, "Ends at the server's end: " + run.EndOff);
            float pace = run.SpeedBetween(1000, 4000);
            Assert(pace > 1.8f * 0.9f && pace < 1.8f * 1.1f, "At the server's pace: " + pace);
        }

        // The b3e12add default (100 ms) on the same stream stands still for several ticks of every cycle.
        TrackRun old = RunTrack(new TrackScenario { Keys = Keys((0, 0f, 0f), (4500, 8.1f, 0f)), DelayMs = 100f });
        Assert(old.LongestStillTicks(500, 4300) >= 3, "100 ms underruns a 250 ms stream: " + old.LongestStillTicks(500, 4300));
    }

    [Test("WalkTrack.ShortWalk")]
    private static void WalkTrackShortWalk()
    {
        TrackRun run = RunTrack(new TrackScenario { Keys = Keys((0, 0f, 0f), (450, 0.8f, 0f)), JitterMs = 30 });
        Assert(run.GiveUps == 0 && run.Drains == 1 && run.EndOff < 0.03f, "A 0.8 m walk drains to its end: " + run.EndOff);
    }

    [Test("WalkTrack.PostTaxiExitBatchOrder")]
    private static void WalkTrackPostTaxiExitBatchOrder()
    {
        // In the car seat (carried) at 1246.40,1202.96 with Pz there every cycle; the get-out puts the copy 6.87 m away at
        // 1253.26,1203.50; in the next batch Rs comes before the Pz there, then a 250 ms walk along +x.
        TrackRun run = RunTrack(new TrackScenario
        {
            PrePoints = new List<(long, float, float)> { (-1500, 1246.40f, 1202.96f), (-1250, 1246.40f, 1202.96f), (-1000, 1246.40f, 1202.96f), (-750, 1246.40f, 1202.96f), (-500, 1246.40f, 1202.96f), (-250, 1246.40f, 1202.96f) },
            Keys = Keys((0, 1253.26f, 1203.50f), (3000, 1258.66f, 1203.50f)),
            CopyX = 1253.26f,
            CopyZ = 1203.50f,
        });
        Assert(run.Start == WalkTrackStart.Pruned, "The car-seat points are dropped at the walk's start: " + run.Start);
        Assert(run.GiveUps == 0, "No give-up after the get-out.");
        Assert(run.MinX >= 1253.26f - 0.005f, "Never pulled back toward the car: " + run.MinX);
        Assert(run.Drains == 1 && run.EndOff < 0.03f, "Drained to the server's end.");

        // The same batch with the copy still in the seat when Rs replays (the placement comes with the stream): the jump
        // in the buffer clears the seat's points, and the copy (carried) is skipped, never dragged.
        WalkTrackBuffer buffer = TrackLine(0, 250, 4, 1246.40f, 1202.96f, 0f, 0f);
        Assert(buffer.StartWalk(1000, 350f, 1246.40f, 1202.96f) == WalkTrackStart.Kept, "Seat points next to a seated copy are kept.");
        Assert(buffer.Add(1001, 1253.26f, 1203.50f) == WalkTrackAdd.Jumped && buffer.Count == 1, "A 6.87 m jump clears the older points.");
        float x, z;
        Assert(buffer.At(0, out x, out z) && x == 1253.26f, "No target on the line across the jump.");
    }

    [Test("WalkTrack.MidWalkRerouteKeepsTheTrack")]
    private static void WalkTrackMidWalkRerouteKeepsTheTrack()
    {
        // 155347: the server walks +z, a new Rs 1 s in re-routes it round an obstacle (+x); the copy's own plan goes -z.
        TrackRun run = RunTrack(new TrackScenario
        {
            Keys = Keys((0, 0f, 0f), (1000, 0f, 1.8f), (1600, 1.08f, 1.8f), (3000, 1.08f, 4.32f)),
            RerouteMs = new long[] { 1000 },
            NativeSpeed = 1.8f,
            NativeDirZ = -1f,
            JitterMs = 30,
        });
        Assert(run.Reroutes == 1 && run.RerouteStarts[0] == WalkTrackStart.Kept, "The re-route keeps the buffered points.");
        Assert(run.LongestStillTicks(500, 2900) <= 1, "No freeze at the re-route: " + run.LongestStillTicks(500, 2900));
        Assert(run.GiveUps == 0 && run.Drains == 1, "Tracked to the end.");

        // A re-route far from the copy is not continuous: pruned.
        WalkTrackBuffer buffer = TrackLine(0, 250, 4, 0f, 0f, 0f, 0.45f);
        Assert(buffer.StartWalk(800, 350f, 0f, 0.5f) == WalkTrackStart.Kept && buffer.Count == 4, "Near the delayed target: kept.");
        Assert(buffer.StartWalk(800, 350f, 5f, 5f) == WalkTrackStart.Pruned && buffer.Count == 1, "5 m away: pruned to the copy's place.");
        buffer = TrackLine(0, 250, 4, 0f, 0f, 0f, 0.45f);
        Assert(buffer.StartWalk(5000, 350f, 0f, 1.35f) == WalkTrackStart.Reseeded && buffer.Count == 1, "Old points (a stand): reseeded.");
    }

    [Test("WalkTrack.ANewWalkDropsTheWalkBeforeAStand")]
    private static void WalkTrackANewWalkDropsTheWalkBeforeAStand()
    {
        // late-join-bed, suite 20261205-234018: the walk into the bed ended where the get-up slide (no walk, no points)
        // later left the copy. The next walk's Rm points arrive ahead of its delayed Rs, so the newest point is fresh;
        // the bed walk's points behind it were kept, and the facing at the delayed time was that walk's: 180 degrees off.
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        for (int i = 0; i < 4; i++)
        {
            buffer.Add(1000 + i * 33, 1139.20f - i * 0.03f, 984.00f - i * 0.023f, 0.34f, 0.94f); // into the bed
        }

        for (int i = 0; i < 3; i++)
        {
            buffer.Add(46000 + i * 33, 1139.103f, 983.920f, -0.35f, -0.94f); // the new walk's turn, taken on arrival
        }

        WalkTrackStart start = buffer.StartWalk(46100, 350f, 1139.102f, 983.919f);
        Assert(start == WalkTrackStart.Trimmed, "The earlier walk's points go: " + start);
        Assert(buffer.Count == 4, "This walk's own points and the stand's bridge point stay: " + buffer.Count);
        float fx;
        float fz;
        Assert(!buffer.FacingAt(45999, out fx, out fz), "No facing at the stand's bridge point (the copy keeps its own).");
        Assert(buffer.FacingAt(46066, out fx, out fz) && fx < 0f && fz < 0f, "This walk's facing once its points are due.");

        // One walk with no stand in it is kept whole.
        buffer = TrackLine(0, 250, 4, 0f, 0f, 0f, 0.45f);
        Assert(buffer.StartWalk(800, 350f, 0f, 0.5f) == WalkTrackStart.Kept && buffer.Count == 4, "No gap: kept whole.");
    }

    [Test("WalkTrack.EarlyServerStopDrainsWithoutOvershoot")]
    private static void WalkTrackEarlyServerStopDrainsWithoutOvershoot()
    {
        // 190512: the server's walk stopped by an obstacle at 3 m (Re with that batch's last Pz); the copy's own route
        // would walk on 0.41 m to its stair slot.
        TrackRun run = RunTrack(new TrackScenario
        {
            Keys = Keys((0, 0f, 0f), (1667, 3f, 0f)),
            NativeSpeed = 1.8f,
            NativeDirX = 1f,
            JitterMs = 30,
        });
        Assert(run.Drains == 1 && run.Timeouts == 0, "Drained, not timed out.");
        // The route's own step in the update its stop lands (6 cm here) is the most it goes past: not on to the slot.
        Assert(run.MaxX <= 3f + 1.8f / 30f + 0.005f, "Never walks on past the server's stop: " + run.MaxX);
        Assert(run.EndOff < 0.1f, "Ends at the stop: " + run.EndOff);
        Assert(run.RoutingAtEndOfTrajectory, "The route ran until the copy reached the end (no walk-less move).");
        Assert(run.MovedWithoutRoute < 0.01f, "Nothing moved the copy after its route stopped: " + run.MovedWithoutRoute);
    }

    [Test("WalkTrack.TaxiAndPortalBoundariesAreLeftAlone")]
    private static void WalkTrackTaxiAndPortalBoundariesAreLeftAlone()
    {
        WalkTrackBuffer buffer = TrackLine(0, 33, 10, 0f, 0f, 0.09f, 0f);
        WalkTrackStep step = WalkTrack.Decide(false, false, false, buffer, 300, 100f, 1f, 1f, true, 1f, 1f, 0.18f, 3f);
        Assert(step.Action == WalkTrackAction.Skip, "A copy with no route is never moved (the scorer's slide rule).");
        step = WalkTrack.Decide(true, true, false, buffer, 300, 100f, 1f, 1f, true, 1f, 1f, 0.18f, 3f);
        Assert(step.Action == WalkTrackAction.Skip, "A copy in a car seat or a slot is the vehicle's, not the tracker's.");
        step = WalkTrack.Decide(true, false, true, buffer, 300, 100f, 1f, 1f, true, 1f, 1f, 0.18f, 3f);
        Assert(step.Action == WalkTrackAction.Skip, "A copy in a stair climb is the climb animation's.");

        // A copy still on the far side of a placement it did not get: further than the gap, given up for the walk.
        WalkTrackBuffer taxi = new WalkTrackBuffer();
        taxi.Add(0, 1253.26f, 1203.50f);
        step = WalkTrack.Decide(true, false, false, taxi, 1000, 100f, 1246.40f, 1202.96f, false, 0f, 0f, 0.18f, 3f);
        Assert(step.Action == WalkTrackAction.GiveUp && step.Error > 6f, "6.87 m away: left to the walk's end as today.");

        // The copy's own route stepping it between two updates never trips the gap: measured from the tracker's place too.
        WalkTrackBuffer one = new WalkTrackBuffer();
        one.Add(0, 0f, 0f);
        step = WalkTrack.Decide(true, false, false, one, 1000, 350f, 0.5f, 0f, true, 0f, 0f, 0.18f, 0.4f);
        Assert(step.Action == WalkTrackAction.Hold || step.Action == WalkTrackAction.Move, "Drift past the gap with the tracker's place on target: still tracked.");
    }

    [Test("WalkTrack.StepSafetyBounds")]
    private static void WalkTrackStepSafetyBounds()
    {
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        buffer.Add(0, 2f, 0f);
        // 2 m behind, a max step above the ceiling asked for: never over 0.24 m.
        WalkTrackStep step = WalkTrack.Decide(true, false, false, buffer, 500, 100f, 0f, 0f, false, 0f, 0f, 5f, 3f);
        Assert(step.Action == WalkTrackAction.Move && step.Step <= WalkTrack.StepCeiling + 1e-5f && step.Step > 0.2f,
            "A tick's move is clamped to 0.24 m whatever walk.track-max-step says: " + step.Step);
        step = WalkTrack.Decide(true, false, false, buffer, 500, 100f, 0f, 0f, false, 0f, 0f, 0.18f, 3f);
        Assert(Math.Abs(step.Step - 0.18f) < 1e-5f && Math.Abs(step.X - 0.18f) < 1e-5f, "And to walk.track-max-step under it.");

        // The game's own step this tick counts too: the move is bounded around where the tracker put the copy last tick.
        step = WalkTrack.Decide(true, false, false, buffer, 500, 100f, 0.15f, 0f, true, 0f, 0f, 0.18f, 3f);
        Assert(Math.Abs(step.X - 0.18f) < 1e-5f && Math.Abs(step.Step - 0.18f) < 1e-5f,
            "The copy's route moved it 0.15 m since the last tick: the tick's total is still 0.18 m.");

        // A two-tick frame at the bound: 0.36 m in 67 ms is 5.4 m/s, under the scorer's 6 m/s teleport speed.
        Assert(2 * WalkTrack.DefaultMaxStep / 0.0667f < 6f, "The default bound keeps a two-tick frame under 6 m/s.");
        Assert(WalkTrack.StepCeiling < 0.25f, "The ceiling is under the scorer's 0.25 m teleport floor.");

        // Defaults for unusable settings.
        step = WalkTrack.Decide(true, false, false, buffer, 500, 100f, 0f, 0f, false, 0f, 0f, float.NaN, float.NaN);
        Assert(Math.Abs(step.Step - WalkTrack.DefaultMaxStep) < 1e-5f, "A step setting that is not a number: the default.");
        step = WalkTrack.Decide(true, false, false, buffer, 500, 100f, 0f, 0f, false, 0f, 0f, 0f, -1f);
        Assert(Math.Abs(step.Step - WalkTrack.DefaultMaxStep) < 1e-5f && step.Action == WalkTrackAction.Move,
            "0 or below: the defaults (2 m is inside the default 3 m gap).");
        step = WalkTrack.Decide(true, false, false, buffer, 500, 100f, 0f, 0f, false, 0f, 0f, 0.18f, 1f);
        Assert(step.Action == WalkTrackAction.GiveUp, "Over walk.track-max-gap: given up, not dragged.");
    }

    [Test("WalkTrack.MalformedAndMissingStreams")]
    private static void WalkTrackMalformedAndMissingStreams()
    {
        WalkTrackStep step = TrackDecide(null, 1000, 0f, 0f);
        Assert(step.Action == WalkTrackAction.NoData, "No buffer for this Sim: no data, no move.");
        step = TrackDecide(new WalkTrackBuffer(), 1000, 0f, 0f);
        Assert(step.Action == WalkTrackAction.NoData, "An empty buffer: no data.");

        WalkTrackBuffer buffer = new WalkTrackBuffer();
        Assert(buffer.Add(0, float.NaN, 1f) == WalkTrackAdd.Dropped && buffer.Add(10, 1f, float.PositiveInfinity) == WalkTrackAdd.Dropped
            && buffer.Count == 0, "Points that are not numbers are dropped.");
        buffer.Add(0, 0.5f, 0.5f);
        buffer.Add(100, 1f, 1f);
        Assert(buffer.Add(100, 1.2f, 1.2f) == WalkTrackAdd.Replaced && buffer.Add(50, 1.3f, 1.3f) == WalkTrackAdd.Replaced, "At or before the newest: replaced.");
        float x, z;
        Assert(buffer.Count == 2 && buffer.At(100, out x, out z) && x == 1.3f && z == 1.3f,
            "A point at or before the newest time replaces the newest (one replay batch), never reorders.");
        step = TrackDecide(buffer, 1000, float.NaN, 0f);
        Assert(step.Action == WalkTrackAction.NoData, "A copy place that is not a number: no data.");
        step = TrackDecide(buffer, 1000, float.PositiveInfinity, 0f);
        Assert(step.Action == WalkTrackAction.NoData, "An infinite copy place: no data.");
        step = WalkTrack.Decide(true, false, false, buffer, 1000, 100f, 1.0f, 1.0f, true, float.PositiveInfinity, 1.0f, 0.18f, 3f);
        Assert(step.Action == WalkTrackAction.Move && step.Step <= 0.18f + 1e-5f,
            "An infinite previous tracker place falls back to the copy's current position.");

        // A walk's seed and the same batch's Pz: the seed is moved back to the walk's pace, not a 1 ms line.
        buffer = new WalkTrackBuffer();
        Assert(buffer.StartWalk(1000, 350f, 0f, 0f) == WalkTrackStart.Seeded, "First point: seeded.");
        Assert(buffer.Add(1001, 0.36f, 0f) == WalkTrackAdd.Restamped && buffer.Count == 2, "Seed restamped.");
        Assert(buffer.At(1001 - 100, out x, out z) && x > 0.1f && x < 0.26f, "Walked at about 1.8 m/s from the seed: " + x);

        // A stand (no point for over 750 ms), then a walk: a stand point first, so the walk starts at pace.
        buffer = TrackLine(0, 250, 3, 0f, 0f, 0.45f, 0f);
        Assert(buffer.Add(3000, 1.35f, 0f) == WalkTrackAdd.Stood && buffer.Count == 5, "Stand point put first.");
        Assert(buffer.At(2000, out x, out z) && Math.Abs(x - 0.9f) < 1e-4f, "Stood at the last place until the walk.");

        // A NaN delay counts as 0; a negative one too.
        buffer = TrackLine(0, 100, 5, 0f, 0f, 0.1f, 0f);
        WalkTrackStep a = WalkTrack.Decide(true, false, false, buffer, 250, float.NaN, 0f, 0f, false, 0f, 0f, 0.18f, 3f);
        WalkTrackStep b = WalkTrack.Decide(true, false, false, buffer, 250, -50f, 0f, 0f, false, 0f, 0f, 0.18f, 3f);
        Assert(a.Action == WalkTrackAction.Move && Math.Abs(a.Error - 0.25f) < 1e-4f && Math.Abs(b.Error - 0.25f) < 1e-4f,
            "An unusable delay is no delay.");

        // A long stream wraps the ring and keeps the newest Capacity points in order.
        buffer = TrackLine(0, 10, WalkTrackBuffer.Capacity + 40, 0f, 0f, 0.01f, 0f);
        Assert(buffer.Count == WalkTrackBuffer.Capacity && buffer.NewestMs == (WalkTrackBuffer.Capacity + 39) * 10L, "The ring keeps the newest points.");
        Assert(buffer.At(0, out x, out z) && Math.Abs(x - 0.40f) < 1e-4f, "The oldest kept point is the 41st sent.");
        Assert(buffer.At(405, out x, out z) && Math.Abs(x - 0.405f) < 1e-4f, "Interpolation works across the ring's wrap.");
        buffer.Clear();
        Assert(buffer.Count == 0 && buffer.NewestMs == 0L, "Cleared.");
        Assert(WalkTrack.Drained(null!, 0, 350f, 0f, 0f) && WalkTrack.DrainOverdue(1351, 350f, 1000f) && !WalkTrack.DrainOverdue(1350, 350f, 1000f),
            "Nothing buffered is drained; the drain's bound is the delay plus the grace.");
    }

    // ---- The stream as the server sends it, ticked as the client runs it ----

    internal sealed class TrackScenario
    {
        public List<(long Ms, float X, float Z)> Keys = new();
        public List<(long, float, float)> PrePoints = new(); // Pz before the walk (a car seat), server ms
        public long[] RerouteMs = Array.Empty<long>();       // a new Rs at these server ms (mid-walk re-routes)
        public float? CopyX, CopyZ;                          // where the copy is when the walk starts (else the first key)
        public int JitterMs;
        public float DelayMs = WalkTrack.DefaultDelayMs;
        public float NativeSpeed;                            // the copy's own route between two updates (its own plan)
        public float NativeDirX, NativeDirZ;
        public long LatencyMs = 40;
        public long BatchPhaseMs;                            // where the walk's start falls in the 250 ms cycle
        public int Seed = 7;
    }

    internal sealed class TrackRun
    {
        // (client ms, x, z, fx, fz, routing, tick) after each tick; the server's (server ms, x, z, fx, fz, walking, tick).
        public readonly List<(long Ms, float X, float Z, float Fx, float Fz, bool Walking, long Tick)> Client = new();
        public readonly List<(long Ms, float X, float Z, float Fx, float Fz, bool Walking, long Tick)> Server = new();
        public int GiveUps, Drains, Timeouts, Reroutes;
        public WalkTrackStart Start;
        public readonly List<WalkTrackStart> RerouteStarts = new();
        public float MaxStep, EndOff, MovedWithoutRoute;
        public bool RoutingAtEndOfTrajectory;
        public float MinX = float.MaxValue, MaxX = float.MinValue;

        public int LongestStillTicks(long fromMs, long toMs)
        {
            int worst = 0, run = 0;
            for (int i = 1; i < Client.Count; i++)
            {
                var a = Client[i - 1];
                var b = Client[i];
                if (b.Ms < fromMs || b.Ms > toMs || !b.Walking) { run = 0; continue; }
                bool still = Math.Abs(b.X - a.X) + Math.Abs(b.Z - a.Z) < 0.001f;
                run = still ? run + 1 : 0;
                worst = Math.Max(worst, run);
            }

            return worst;
        }

        public float SpeedBetween(long fromMs, long toMs)
        {
            var a = Client.First(s => s.Ms >= fromMs);
            var b = Client.Last(s => s.Ms <= toMs);
            return (float)Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z)) / ((b.Ms - a.Ms) / 1000f);
        }
    }

    internal static List<(long Ms, float X, float Z)> Keys(params (long, float, float)[] keys)
    {
        return keys.Select(k => (k.Item1, k.Item2, k.Item3)).ToList();
    }

    private static (float X, float Z) ServerAt(List<(long Ms, float X, float Z)> keys, double ms)
    {
        if (ms <= keys[0].Ms) return (keys[0].X, keys[0].Z);
        for (int i = 1; i < keys.Count; i++)
        {
            if (ms <= keys[i].Ms)
            {
                double t = (ms - keys[i - 1].Ms) / (keys[i].Ms - keys[i - 1].Ms);
                return ((float)(keys[i - 1].X + (keys[i].X - keys[i - 1].X) * t), (float)(keys[i - 1].Z + (keys[i].Z - keys[i - 1].Z) * t));
            }
        }

        return (keys[^1].X, keys[^1].Z);
    }

    // One ride of the tracker as Walks.TrackStep runs it: replay batches (Rs first, then Pz, then Re), then each simulator
    // tick the copy's own route step (NativeSpeed along its own plan) and the tracker's update, then the sample.
    internal static TrackRun RunTrack(TrackScenario s)
    {
        var run = new TrackRun();
        var rng = new Random(s.Seed);
        long walkStart = s.Keys[0].Ms, walkEnd = s.Keys[^1].Ms;
        var end = (s.Keys[^1].X, s.Keys[^1].Z);
        // Batches: every 250 ms of server time, delivered after latency plus jitter (never out of order).
        var batches = new List<(long Arrive, long ServerMs)>();
        long lastArrive = long.MinValue;
        long firstBatch = (s.PrePoints.Count > 0 ? s.PrePoints.Min(p => p.Item1) : walkStart - 250) + s.BatchPhaseMs;
        for (long tb = firstBatch; tb <= walkEnd + 500; tb += 250)
        {
            long arrive = tb + s.LatencyMs + (s.JitterMs == 0 ? 0 : rng.Next(-s.JitterMs, s.JitterMs + 1));
            arrive = Math.Max(arrive, lastArrive + 1);
            lastArrive = arrive;
            batches.Add((arrive, tb));
        }

        var buffer = new WalkTrackBuffer();
        float cx = s.CopyX ?? s.Keys[0].X, cz = s.CopyZ ?? s.Keys[0].Z;
        float fx = 0f, fz = 1f;
        bool routing = false, hasPrev = false, ended = false, stopped = false, rsSent = false, reSent = false, gaveUp = false;
        float px = 0f, pz = 0f;
        long endedAt = 0, stopAt = -1;
        var reroutes = new Queue<long>(s.RerouteMs);
        (float X, float Z)? lastPz = null;
        int next = 0;
        long tick = 0;
        float stoppedX = 0f, stoppedZ = 0f;
        for (double t = firstBatch + s.LatencyMs; t < walkEnd + s.LatencyMs + s.DelayMs + 2500; t += 1000.0 / 30)
        {
            long now = (long)t;
            tick++;
            // The replay batches due by now.
            while (next < batches.Count && batches[next].Arrive <= now)
            {
                long tb = batches[next].ServerMs;
                long arrive = batches[next].Arrive;
                next++;
                if (!rsSent && tb >= walkStart)
                {
                    rsSent = true;
                    routing = true;
                    run.Start = buffer.StartWalk(arrive, s.DelayMs, cx, cz);
                    hasPrev = false;
                }
                else if (reroutes.Count > 0 && tb >= reroutes.Peek())
                {
                    reroutes.Dequeue();
                    run.Reroutes++;
                    ended = false;
                    run.RerouteStarts.Add(buffer.StartWalk(arrive, s.DelayMs, cx, cz));
                    if (run.RerouteStarts[^1] != WalkTrackStart.Kept) { hasPrev = false; }
                }

                (float X, float Z) p;
                if (tb < walkStart)
                {
                    var pre = s.PrePoints.Where(q => q.Item1 <= tb && q.Item1 > tb - 250).ToList();
                    if (pre.Count == 0) continue;
                    p = (pre[^1].Item2, pre[^1].Item3);
                }
                else
                {
                    p = ServerAt(s.Keys, Math.Min(tb, walkEnd));
                }

                if (lastPz == null || Math.Abs(p.X - lastPz.Value.X) + Math.Abs(p.Z - lastPz.Value.Z) > 0.001f)
                {
                    buffer.Add(arrive, p.X, p.Z);
                    lastPz = p;
                }

                if (!reSent && tb >= walkEnd)
                {
                    reSent = true;
                    ended = true;
                    endedAt = arrive;
                }
            }

            // The copy's own route between two updates.
            if (routing && s.NativeSpeed > 0f)
            {
                cx += s.NativeDirX * s.NativeSpeed / 30f;
                cz += s.NativeDirZ * s.NativeSpeed / 30f;
                fx = s.NativeDirX;
                fz = s.NativeDirZ;
            }

            if (stopAt >= 0 && now >= stopAt && routing)
            {
                routing = false; // the stop the tracker asked for ended the route
                stoppedX = cx; stoppedZ = cz;
                run.EndOff = WalkTrack.Distance(cx, cz, end.X, end.Z);
            }

            // The tracker's update (Walks.TrackStep).
            if (rsSent && routing && !gaveUp)
            {
                WalkTrackStep step = WalkTrack.Decide(true, false, false, buffer, now, s.DelayMs, cx, cz, hasPrev, px, pz, WalkTrack.DefaultMaxStep, WalkTrack.DefaultMaxGap);
                float placedX = cx, placedZ = cz;
                if (step.Action == WalkTrackAction.GiveUp) { run.GiveUps++; gaveUp = true; }
                else if (step.Action == WalkTrackAction.Hold)
                {
                    hasPrev = true; px = cx; pz = cz;
                }
                else if (step.Action == WalkTrackAction.Move)
                {
                    run.MaxStep = Math.Max(run.MaxStep, step.Step);
                    cx = step.X; cz = step.Z;
                    placedX = cx; placedZ = cz;
                    hasPrev = true; px = cx; pz = cz;
                }

                if (ended && !stopped && step.Action != WalkTrackAction.GiveUp)
                {
                    bool drained = WalkTrack.Drained(buffer, now, s.DelayMs, placedX, placedZ);
                    if (drained || WalkTrack.DrainOverdue(now - endedAt, s.DelayMs, WalkTrack.DefaultDrainGraceMs))
                    {
                        stopped = true;
                        if (drained) run.Drains++; else run.Timeouts++;
                        run.RoutingAtEndOfTrajectory = drained;
                        stopAt = now + 1; // the route returns on the next update
                    }
                }
            }

            if (!routing && stopped)
            {
                // What moved the copy after its route returned.
                run.MovedWithoutRoute = Math.Max(run.MovedWithoutRoute, WalkTrack.Distance(cx, cz, stoppedX, stoppedZ));
            }

            if (rsSent)
            {
                run.MinX = Math.Min(run.MinX, cx);
                run.MaxX = Math.Max(run.MaxX, cx);
            }

            run.Client.Add((now, cx, cz, fx, fz, routing, tick));
        }

        // The server's own samples at 30 a second over the same span (server clock), walking between the walk's ends.
        long serverTick = 0;
        for (double t = walkStart - 500; t < walkEnd + 1500; t += 1000.0 / 30)
        {
            serverTick++;
            var p = ServerAt(s.Keys, t);
            var q = ServerAt(s.Keys, t + 33);
            float dx = q.X - p.X, dz = q.Z - p.Z;
            float len = (float)Math.Sqrt(dx * dx + dz * dz);
            run.Server.Add(((long)t, p.X, p.Z, len > 1e-4f ? dx / len : 0f, len > 1e-4f ? dz / len : 1f, t >= walkStart && t <= walkEnd, serverTick));
        }

        return run;
    }

    [Test("WalkTrack.RecordedEndIsTheRecordsPointAtItsMoment")]
    private static void WalkTrackRecordedEndIsTheRecordsPointAtItsMoment()
    {
        // The server's follower reports its place every 100 ms (Rm) and its end (Re) between two reports: 0.9 m at
        // 1000 ms, the end at 0.93 m at 1040 ms. The copy plays it 200 ms behind.
        WalkTrackBuffer buffer = TrackLine(0, 100, 11, 0f, 0f, 0.09f, 0f);
        Assert(buffer.Add(1040, 0.93f, 0f) == WalkTrackAdd.Added && buffer.NewestMs == 1040 && buffer.NewestX == 0.93f,
            "The end is the trajectory's last point.");
        const float delay = 200f;
        float copyX = 0f;
        bool hasPrev = false;
        long endedAt = -1;
        for (long now = 200; now <= 1500 && endedAt < 0; now += 33)
        {
            WalkTrackStep step = WalkTrack.Decide(true, false, false, buffer, now, delay, copyX, 0f, hasPrev, copyX, 0f,
                WalkTrack.DefaultMaxStep, WalkTrack.DefaultMaxGap);
            if (step.Action == WalkTrackAction.Move)
            {
                copyX = step.X;
                hasPrev = true;
            }

            Assert(copyX <= 0.93f + 1e-4f, "The copy never passes the server's end: " + copyX);
            if (WalkTrack.AtRecordedEnd(now, delay, 1040, copyX, 0f, 0.93f, 0f))
            {
                endedAt = now;
            }
        }

        Assert(endedAt >= 1240 && endedAt < 1240 + 2 * 33, "The walk ends in the update the delayed time reaches the end: " + endedAt);
        Assert(Math.Abs(copyX - 0.93f) <= WalkTrack.DeadZone, "On the server's end point: " + copyX);
        Assert(!WalkTrack.AtRecordedEnd(1239, delay, 1040, 0.93f, 0f, 0.93f, 0f), "Not before its moment, even on the point.");
        Assert(!WalkTrack.AtRecordedEnd(5000, delay, 1040, 0.90f, 0f, 0.93f, 0f), "Not off the point, however late.");
        Assert(!WalkTrack.AtRecordedEnd(5000, delay, 1040, float.NaN, 0f, 0.93f, 0f), "A place that is not a number is not the end.");
        Assert(WalkTrack.IsGroundDirection(0f, 1f) && WalkTrack.IsGroundDirection(-0.6f, 0.8f), "A unit facing is used.");
        Assert(!WalkTrack.IsGroundDirection(0f, 0f) && !WalkTrack.IsGroundDirection(float.NaN, 1f),
            "No facing read (0,0) or not a number: the copy keeps the facing it has.");
    }

    [Test("WalkTrack.InfinityInputsNeverHangOrPropagateNaN")]
    private static void WalkTrackInfinityInputsNeverHangOrPropagateNaN()
    {
        WalkTrackBuffer buffer = TrackLine(1000, 33, 10, 0f, 0f, 0.09f, 0f);

        WalkTrackStep infPos = WalkTrack.Decide(true, false, false, buffer, 1200, 100f,
            float.PositiveInfinity, 0f, false, 0f, 0f, 0.18f, 3f);
        Assert(infPos.Action == WalkTrackAction.NoData, "Infinity copy position produces NoData instead of NaN math.");

        WalkTrackStep infLimits = WalkTrack.Decide(true, false, false, buffer, 1200, 100f,
            0.30f, 0f, true, 0.20f, 0f, float.PositiveInfinity, float.PositiveInfinity);
        Assert(infLimits.Action == WalkTrackAction.Move
            && WalkTrack.IsFiniteNumber(infLimits.X) && WalkTrack.IsFiniteNumber(infLimits.Z)
            && infLimits.Step <= WalkTrack.StepCeiling + 1e-4f,
            "Infinity maxStep/maxGap falls back to finite bounded step.");
        Assert(WalkTrack.TurnDegrees(float.NaN, 1f, 0f, 1f) == 0f
            && WalkTrack.TurnDegrees(0f, 1f, float.PositiveInfinity, 1f) == 0f,
            "TurnDegrees returns 0 on NaN or Infinity inputs.");
    }

    [Test("WalkTrack.FacingAtReadsTheRecordedFacing")]
    private static void WalkTrackFacingAtReadsTheRecordedFacing()
    {
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        float fx;
        float fz;
        Assert(!buffer.FacingAt(1000L, out fx, out fz), "An empty buffer has no recorded facing.");
        buffer.Add(1000L, 0f, 0f); // a Pz point: no facing
        Assert(!buffer.FacingAt(1000L, out fx, out fz), "A point with no facing gives none.");
        buffer.Add(1033L, 0.06f, 0f, 1f, 0f);
        buffer.Add(1066L, 0.06f, 0f, 0f, 1f); // a turn in place: same spot, new facing
        Assert(buffer.FacingAt(1050L, out fx, out fz) && fx == 1f && fz == 0f,
            "Between two points the older point's facing holds (no blend).");
        Assert(buffer.FacingAt(5000L, out fx, out fz) && fx == 0f && fz == 1f,
            "After the newest point its facing holds, the final turn included.");
        Assert(!buffer.FacingAt(1010L, out fx, out fz), "Before the first faced point there is none.");
    }

    [Test("WalkTrack.StartWalkPreservesShownMsAfterFrameStall")]
    private static void WalkTrackStartWalkPreservesShownMsAfterFrameStall()
    {
        // stairs-sit 234356 (12:44:44): after two ~300 ms stall frames, ShownMs trails now - delay by ~400 ms.
        // A continuing leg arriving where the copy stands (At(ShownMs)) must keep the buffer and ShownMs
        // instead of clearing and jumping forward on the next AdvanceShown tick.
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        for (int i = 0; i <= 40; i++)
        {
            buffer.Add(1000L + i * 50L, 0f, i * 0.12f); // 2.4 m/s along +z from t=1000..3000
        }

        // Advance normally up to shown = 1800 (now = 2150, delay = 350).
        long shown = buffer.AdvanceShown(1350L, 350f, 33.0, 2.0, false);
        Assert(shown == 1000L, "Seeded at delayed target.");
        for (int t = 1400; t <= 2150; t += 50)
        {
            shown = buffer.AdvanceShown(t, 350f, 50.0, 2.0, false);
        }

        Assert(shown == 1800L, "Tracked evenly at 1800 ms.");
        // Two 300 ms stalls advance real clock to 2750, but DtClampMs (100 ms per frame) limits shown to 2002 ms (100 + 1 ms
        // per PlayoutClock.Shown tick), while target (now - 350 = 2400 ms) is at z=3.36 m (> ContinuityMetres = 0.75 m away).
        shown = buffer.AdvanceShown(2450L, 350f, 100.0, 2.0, false);
        shown = buffer.AdvanceShown(2750L, 350f, 100.0, 2.0, false);
        Assert(shown == 2002L, "After stalls, ShownMs trails at 2002 ms (z=2.40 m): " + shown);

        float copyX;
        float copyZ;
        Assert(buffer.At(shown, out copyX, out copyZ), "Copy position exists at ShownMs.");
        WalkTrackStart start = buffer.StartWalk(2780L, 350f, copyX, copyZ);
        Assert(start == WalkTrackStart.Kept, "Continuing walk from ShownMs stays Kept, not Pruned: " + start);
        Assert(buffer.ShownMs == 2002L, "ShownMs is preserved across StartWalk: " + buffer.ShownMs);

        long nextShown = buffer.AdvanceShown(2813L, 350f, 33.0, 2.0, false);
        Assert(nextShown == 2036L, "Next tick advances 1x own pace without catch-up jump: " + nextShown);
    }
}
