// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests (Linked\WalkTrack.cs).
// NO var, NO LINQ, NO lambdas, NO auto-properties, NO engine types.
using System;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // The walk track (Round 1 travel experiment, 2026-11-16; internal documentation
    // section 4), the only way a copy walks: the copy of a walking Sim takes its place and facing from the server's own
    // record of the walk (Rm, RouteMotionRecorder, the IWorld seam), not from its own route follower: each simulator
    // update the copy is put where the server's Sim was one line delay ago on the stream's timeline, never further from
    // where it was put the update before than walk.track-max-step, and it faces as the record says. The copy's route
    // keeps running only so its legs animate (its root motion is off while the record is played); its steering and its
    // own stop decide nothing about where the copy is. A copy that is not routing, is carried (a car seat, a slot) or is
    // in a stair climb is left alone: the tracker never moves a copy that has no route (it only faces one that stands
    // where the record turns in place, StandingFacing).
    //
    // The buffer never joins points across a jump, and a new walk keeps the points it continues (a mid-walk re-route)
    // and drops the ones it does not (a get-out): Rs replays before the same batch's points, so the newest point at a
    // walk's start can still be from before a placement (the taxi's get-out puts the copy 6.87 m from its car seat).
    //
    // This file is the decision only: the buffer of the server's points, one update's move, and when the walk's end is
    // reached. Walks.cs applies it.
    internal enum WalkTrackAction
    {
        Skip = 1,     // the copy is not routing, is carried or climbs stairs: left to the game and the walk's end
        NoData = 2,   // no server point for this Sim, or a place that is not a number
        Hold = 3,     // the copy is where the server's Sim was (within DeadZone): not moved
        Move = 4,     // put the copy at (X, Z)
        GiveUp = 5    // further than walk.track-max-gap from the server's Sim: this walk is left as it is today
    }

    // What WalkTrackBuffer.Add did with a point (Walks.cs counts them).
    internal enum WalkTrackAdd
    {
        Added = 0,
        Replaced = 1,   // at or before the newest point's time (two lines in one replay batch): the newest is replaced
        Dropped = 2,    // not a number
        Jumped = 3,     // further from the newest than a walk goes (a get-out, a portal, a teleport): older points cleared
        Stood = 4,      // after a gap with no point (the server sends none while its Sim stands): a stand point put first
        Restamped = 5   // the only point (a walk's seed) was moments ago: moved back in time to the walk's pace
    }

    // What WalkTrackBuffer.StartWalk did at a new walk.
    internal enum WalkTrackStart
    {
        Seeded = 0,     // nothing buffered: the copy's place now is the first point
        Kept = 1,       // the buffered points run on from where the copy is (a re-route mid-walk): kept, no freeze
        Pruned = 2,     // the buffered points are away from the copy (from before a get-out or a placement): dropped
        Reseeded = 3,   // the buffered points are old (the Sim stood): dropped, the copy's place now is the first point
        Trimmed = 4     // an earlier walk's points sat before a stand: dropped; this walk's own (taken on arrival) kept
    }

    internal struct WalkTrackStep
    {
        public WalkTrackAction Action;
        public float X;      // where to put the copy (Move), or the target (Hold)
        public float Z;
        public float Step;   // metres the copy moves this update from where it was put last (Move)
        public float Error;  // metres between the copy and the target before the move
    }

    // The server's points of one Sim, (ms on this client's clock, x, z), oldest first, at most Capacity.
    internal sealed class WalkTrackBuffer
    {
        public const int Capacity = 128;
        private readonly long[] mMs = new long[Capacity];
        private readonly float[] mX = new float[Capacity];
        private readonly float[] mZ = new float[Capacity];
        // The recorded facing with each point (Rm's fx, fz); NaN when the point carries none (Pz, a seed, a stand point).
        private readonly float[] mFx = new float[Capacity];
        private readonly float[] mFz = new float[Capacity];
        // The recorded height with each point (Rm's y); NaN when the point carries none (a seed, a stand point of a point
        // without one). The copy is placed at it, so a stair leg plays on the server's floor.
        private readonly float[] mY = new float[Capacity];
        private int mStart;
        private int mCount;
        private long mShownMs;

        public int Count { get { return mCount; } }

        public long ShownMs { get { return mShownMs; } }

        public long NewestMs { get { return mCount == 0 ? 0L : mMs[Index(mCount - 1)]; } }

        public float NewestX { get { return mCount == 0 ? 0f : mX[Index(mCount - 1)]; } }

        public float NewestZ { get { return mCount == 0 ? 0f : mZ[Index(mCount - 1)]; } }

        private int Index(int i)
        {
            return (mStart + i) % Capacity;
        }

        // A point at or before the newest one's time replaces the newest (two lines in one replay batch); a point that is
        // not a number is dropped. A point further from the newest than a walk goes in the time between them (over
        // WalkTrack.JumpMetres and over WalkTrack.JumpSpeed) clears the older points first, so a target never lies on the
        // line across a get-out or a portal. A point after a gap over WalkTrack.StaleMs (the server sends none while its
        // Sim stands) gets a stand point before it, at the newest place, so the walk starts from there at the walk's pace
        // and not on a slow line from the start of the stand. A walk's seed (the only point) a moment before is moved
        // back in time the same way.
        public WalkTrackAdd Add(long ms, float x, float z)
        {
            return Add(ms, x, z, float.NaN, float.NaN);
        }

        // The same with the record's facing at the point (NaN, NaN: none).
        public WalkTrackAdd Add(long ms, float x, float z, float fx, float fz)
        {
            return Add(ms, x, float.NaN, z, fx, fz);
        }

        // The same with the record's height at the point (NaN: none).
        public WalkTrackAdd Add(long ms, float x, float y, float z, float fx, float fz)
        {
            if (float.IsInfinity(y))
            {
                y = float.NaN;
            }

            if (float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z))
            {
                return WalkTrackAdd.Dropped;
            }

            WalkTrackAdd result = WalkTrackAdd.Added;
            if (mCount > 0)
            {
                int last = Index(mCount - 1);
                float dx = x - mX[last];
                float dz = z - mZ[last];
                float d = (float)Math.Sqrt(dx * dx + dz * dz);
                long dt = ms - mMs[last];
                if (d > WalkTrack.JumpMetres && (dt <= 0L || d / (dt / 1000f) > WalkTrack.JumpSpeed))
                {
                    Clear();
                    Append(ms, x, y, z, fx, fz);
                    return WalkTrackAdd.Jumped;
                }

                if (mCount == 1 && dt < WalkTrack.SeedRestampMs && d > WalkTrack.DeadZone)
                {
                    // The walk's seed (the copy's place at Rs) and the same batch's Pz: the server's Sim already walked
                    // d since its walk began, so the seed is put that walk's time earlier and the line is walked at pace.
                    mMs[last] = ms - WalkTrack.LeadMs(d);
                    Append(ms, x, y, z, fx, fz);
                    return WalkTrackAdd.Restamped;
                }

                if (dt <= 0L)
                {
                    mX[last] = x;
                    mY[last] = y;
                    mZ[last] = z;
                    mFx[last] = fx;
                    mFz[last] = fz;
                    return WalkTrackAdd.Replaced;
                }

                if (dt > WalkTrack.StaleMs)
                {
                    if (d > WalkTrack.JumpMetres)
                    {
                        Clear(); // stood, then somewhere else: nothing to walk between
                        Append(ms, x, y, z, fx, fz);
                        return WalkTrackAdd.Jumped;
                    }

                    if (d > WalkTrack.DeadZone)
                    {
                        // Where the Sim stood, with no facing: what it faced while it stood is not recorded (a get-up slide
                        // turns it without a walk). Mid-walk FacingAt then reads the point before the pause, the same
                        // facing as before; at a new walk StartWalk drops that older walk, so nothing stale is faced.
                        Append(ms - WalkTrack.LeadMs(d), mX[last], mY[last], mZ[last], float.NaN, float.NaN);
                        result = WalkTrackAdd.Stood;
                    }
                }
            }

            Append(ms, x, y, z, fx, fz);
            return result;
        }

        private void Append(long ms, float x, float z)
        {
            Append(ms, x, float.NaN, z, float.NaN, float.NaN);
        }

        private void Append(long ms, float x, float y, float z, float fx, float fz)
        {
            if (mCount == Capacity)
            {
                mStart = (mStart + 1) % Capacity;
                mCount--;
            }

            int at = Index(mCount);
            mMs[at] = ms;
            mX[at] = x;
            mY[at] = y;
            mZ[at] = z;
            mFx[at] = fx;
            mFz[at] = fz;
            mCount++;
        }

        public void Clear()
        {
            mStart = 0;
            mCount = 0;
            mShownMs = 0L;
        }

        // The timestamp up to which the buffer remains stationary from ms (same position, height and no facing turn), or
        // 0 when the record is moving at ms. Used by PlayoutClock.ShownAtOwnPace so catch-up runs only during stands.
        public long StillUntil(long ms)
        {
            if (mCount == 0)
            {
                return 0L;
            }

            int startIdx = -1;
            int first = Index(0);
            if (ms < mMs[first])
            {
                startIdx = 0;
            }
            else
            {
                int newest = Index(mCount - 1);
                if (ms >= mMs[newest])
                {
                    return 0L;
                }

                for (int i = 0; i < mCount - 1; i++)
                {
                    if (mMs[Index(i)] <= ms && ms < mMs[Index(i + 1)])
                    {
                        startIdx = i;
                        break;
                    }
                }
            }

            if (startIdx < 0)
            {
                return 0L;
            }

            int anchor = Index(startIdx);
            int lastStill = startIdx;
            for (int j = startIdx + 1; j < mCount; j++)
            {
                int next = Index(j);
                if (!SameStationarySample(anchor, next))
                {
                    break;
                }

                lastStill = j;
            }

            if (lastStill == startIdx && ms >= mMs[anchor])
            {
                return 0L;
            }

            return mMs[Index(lastStill)];
        }

        private bool SameStationarySample(int a, int b)
        {
            if (WalkTrack.Distance(mX[a], mZ[a], mX[b], mZ[b]) > WalkTrack.DeadZone)
            {
                return false;
            }

            if (!float.IsNaN(mY[a]) && !float.IsNaN(mY[b]) && Math.Abs(mY[b] - mY[a]) > WalkTrack.DeadZone)
            {
                return false;
            }

            if (WalkTrack.IsGroundDirection(mFx[a], mFz[a]) && WalkTrack.IsGroundDirection(mFx[b], mFz[b])
                && WalkTrack.TurnDegrees(mFx[a], mFz[a], mFx[b], mFz[b]) > WalkTrack.StandFacedDegrees)
            {
                return false;
            }

            return true;
        }

        // Advances the buffer's playout cursor via PlayoutClock.ShownAtOwnPace: clamped dt (100 ms), 1x real time while
        // moving, catch-up only across stationary spans or post-Re holds, never advancing past NewestMs while active.
        public long AdvanceShown(long nowMs, float delayMs, double dtMs, double rate, bool serverEnded)
        {
            long delay = WalkTrack.DelayOf(delayMs);
            if (mCount == 0)
            {
                mShownMs = 0L;
                return nowMs - delay;
            }

            long oldestMs = mMs[Index(0)];
            long newestMs = mMs[Index(mCount - 1)];
            long target = nowMs - delay;
            long stillUntil = 0L;
            if (mShownMs != 0L)
            {
                stillUntil = mShownMs >= newestMs ? (serverEnded && target > newestMs ? target : 0L) : StillUntil(mShownMs);
            }

            int how;
            long shown = PlayoutClock.ShownAtOwnPace(mShownMs, oldestMs, nowMs, (double)delay, dtMs, rate, stillUntil, out how);
            if (!serverEnded && shown > newestMs)
            {
                shown = newestMs;
            }

            mShownMs = shown;
            return shown;
        }

        // A new walk of the server's (Rs), the copy at (x, z) now. Rs replays before the same batch's Pz, so the newest
        // point can be from before a placement the copy already got (the taxi's get-out, 6.87 m from the car seat): when
        // neither the delayed target nor the newest point is within WalkTrack.ContinuityMetres of the copy, the points go
        // and the copy's place is the first point (the batch's Pz then replaces or follows it). Points that run on from
        // the copy (a re-route mid-walk, 155347) are kept, so the delayed target does not stall. Old points (a stand) go
        // too: the walk starts from where the copy stands.
        public WalkTrackStart StartWalk(long nowMs, float delayMs, float x, float z)
        {
            if (float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z))
            {
                Clear();
                return WalkTrackStart.Pruned;
            }

            if (mCount == 0)
            {
                Append(nowMs, x, z);
                mShownMs = 0L;
                return WalkTrackStart.Seeded;
            }

            // This walk's record is taken on arrival (TakeRouteMotion), ahead of its delayed Rs, so the newest point is
            // fresh even when an earlier walk's points sit behind it. A gap over StaleMs between two points is a stand:
            // what came before it is another walk, and its facing is not this one's (late-join-bed, suite
            // 20261205-234018: the walk into the bed ended about 1 cm from where the get-up slide left the copy, the
            // points were kept, and FacingAt at the delayed time gave that walk's facing, 180 degrees off).
            bool trimmed = DropBeforeLastStand() > 0;
            if (mCount == 0)
            {
                Append(nowMs, x, z);
                mShownMs = 0L;
                return WalkTrackStart.Reseeded;
            }

            if (trimmed && mShownMs != 0L && mShownMs < mMs[Index(0)])
            {
                mShownMs = 0L;
            }

            long delay = WalkTrack.DelayOf(delayMs);
            float tx;
            float tz;
            At(nowMs - delay, out tx, out tz);
            float near = Math.Min(WalkTrack.Distance(x, z, tx, tz), WalkTrack.Distance(x, z, NewestX, NewestZ));
            // After a client frame stall, mShownMs trails nowMs - delay: a re-route starting where the copy stands now
            // (At(mShownMs)) must keep the buffer and its playout cursor rather than resetting mShownMs to 0.
            float sx;
            float sz;
            if (mShownMs != 0L && At(mShownMs, out sx, out sz))
            {
                near = Math.Min(near, WalkTrack.Distance(x, z, sx, sz));
            }
            if (near > WalkTrack.ContinuityMetres)
            {
                Clear();
                Append(nowMs, x, z);
                return WalkTrackStart.Pruned;
            }

            if (nowMs - NewestMs > WalkTrack.StaleMs)
            {
                Clear();
                Append(nowMs, x, z);
                return WalkTrackStart.Reseeded;
            }

            return trimmed ? WalkTrackStart.Trimmed : WalkTrackStart.Kept;
        }

        // Drops every point before the newest gap of more than WalkTrack.StaleMs (the server sends no point while its Sim
        // stands). The number dropped.
        private int DropBeforeLastStand()
        {
            for (int i = mCount - 1; i > 0; i--)
            {
                if (mMs[Index(i)] - mMs[Index(i - 1)] > WalkTrack.StaleMs)
                {
                    mStart = Index(i);
                    mCount -= i;
                    return i;
                }
            }

            return 0;
        }

        // The server's Sim at ms: between two points, on the straight line between them by time; before the oldest,
        // the oldest; after the newest, the newest (the server sends no point while its Sim stands).
        public bool At(long ms, out float x, out float z)
        {
            x = 0f;
            z = 0f;
            if (mCount == 0)
            {
                return false;
            }

            int first = Index(0);
            if (ms <= mMs[first])
            {
                x = mX[first];
                z = mZ[first];
                return true;
            }

            int newest = Index(mCount - 1);
            if (ms >= mMs[newest])
            {
                x = mX[newest];
                z = mZ[newest];
                return true;
            }

            for (int i = mCount - 1; i > 0; i--)
            {
                int b = Index(i);
                int a = Index(i - 1);
                if (mMs[a] <= ms && ms <= mMs[b])
                {
                    long span = mMs[b] - mMs[a];
                    float t = span <= 0L ? 1f : (float)(ms - mMs[a]) / (float)span;
                    x = mX[a] + (mX[b] - mX[a]) * t;
                    z = mZ[a] + (mZ[b] - mZ[a]) * t;
                    return true;
                }
            }

            x = mX[newest];
            z = mZ[newest];
            return true;
        }

        // The record's path left after ms: from the server's Sim at ms (At) along the buffered points to the newest one. 0
        // when ms is at or after the newest point or nothing is buffered. Points the server has not sent yet are not in it.
        public float PathAfter(long ms)
        {
            float x;
            float z;
            if (!At(ms, out x, out z))
            {
                return 0f;
            }

            float length = 0f;
            for (int i = 0; i < mCount; i++)
            {
                int at = Index(i);
                if (mMs[at] <= ms)
                {
                    continue;
                }

                length += WalkTrack.Distance(x, z, mX[at], mZ[at]);
                x = mX[at];
                z = mZ[at];
            }

            return length;
        }

        // The server's Sim's facing at ms: the record's facing of the newest point at or before ms that carries one
        // (points come a simulator update apart, so no blend). False when no such point is buffered.
        public bool FacingAt(long ms, out float fx, out float fz)
        {
            long pointMs;
            return FacingAt(ms, out fx, out fz, out pointMs);
        }

        // The next facing the copy takes from the record (2026-12-06, walk-track start rule): the record's facings in
        // order, never further in one update than the record's own largest step among the samples this update covers.
        // The span is the facing points after cursorMs (the last sample the copy took; 0: none yet this walk) up to atMs
        // (the delayed time). Its bound is the largest turn between two consecutive points of the span, the server's own
        // largest turn in one of its updates. The copy takes the latest point of the span within that bound of its own
        // facing (copyFx, copyFz): at once over a straight record, at the record's own speed through a turn. With none
        // within it (the copy disagreed with the record before the span began), the span's first point, the record's next
        // facing. With no point after the cursor: the newest facing at or before atMs, as FacingAt. A walk that starts
        // late (two-social-cut, suite 11: the copy's walk began 396 ms after the server's) then plays the opening turn
        // instead of taking the delayed facing in one update (48 degrees in 34 ms). False: no facing at all.
        public bool NextFacing(long cursorMs, long atMs, float copyFx, float copyFz, out float fx, out float fz, out long pointMs)
        {
            fx = 0f;
            fz = 0f;
            pointMs = 0L;
            int first = -1;
            int last = -1;
            int spanPoints = 0;
            float bound = 0f;
            float prevX = float.NaN;
            float prevZ = float.NaN;
            for (int i = 0; i < mCount; i++)
            {
                int at = Index(i);
                if (mMs[at] <= cursorMs || mMs[at] > atMs || float.IsNaN(mFx[at]) || float.IsNaN(mFz[at]))
                {
                    continue;
                }

                if (first < 0)
                {
                    first = at;
                }
                else
                {
                    float step = WalkTrack.TurnDegrees(prevX, prevZ, mFx[at], mFz[at]);
                    if (step > bound)
                    {
                        bound = step;
                    }
                }

                prevX = mFx[at];
                prevZ = mFz[at];
                last = at;
                spanPoints++;
            }

            if (first < 0)
            {
                return FacingAt(atMs, out fx, out fz, out pointMs);
            }

            int take = first;
            if (spanPoints > 1 && WalkTrack.IsGroundDirection(copyFx, copyFz))
            {
                for (int i = mCount - 1; i >= 0; i--)
                {
                    int at = Index(i);
                    if (mMs[at] <= cursorMs || mMs[at] > atMs || float.IsNaN(mFx[at]) || float.IsNaN(mFz[at]))
                    {
                        continue;
                    }

                    if (WalkTrack.TurnDegrees(copyFx, copyFz, mFx[at], mFz[at]) <= bound)
                    {
                        take = at;
                        break;
                    }
                }
            }
            else if (spanPoints == 1)
            {
                take = last;
            }

            fx = mFx[take];
            fz = mFz[take];
            pointMs = mMs[take];
            return true;
        }

        // The same, with the time of the point the facing is from.
        public bool FacingAt(long ms, out float fx, out float fz, out long pointMs)
        {
            fx = 0f;
            fz = 0f;
            pointMs = 0L;
            for (int i = mCount - 1; i >= 0; i--)
            {
                int at = Index(i);
                if (mMs[at] <= ms && !float.IsNaN(mFx[at]) && !float.IsNaN(mFz[at]))
                {
                    fx = mFx[at];
                    fz = mFz[at];
                    pointMs = mMs[at];
                    return true;
                }
            }

            return false;
        }

        // The server's Sim's height at ms, as At places it: between two points that both carry a height, on the line
        // between them by time; with one of them carrying one, that one; before the oldest or after the newest, that
        // point's. False when the points around ms carry none (the copy then keeps its own height).
        public bool HeightAt(long ms, out float y)
        {
            y = float.NaN;
            if (mCount == 0)
            {
                return false;
            }

            int first = Index(0);
            int newest = Index(mCount - 1);
            if (ms <= mMs[first])
            {
                y = mY[first];
            }
            else if (ms >= mMs[newest])
            {
                y = mY[newest];
            }
            else
            {
                for (int i = mCount - 1; i > 0; i--)
                {
                    int b = Index(i);
                    int a = Index(i - 1);
                    if (mMs[a] <= ms && ms <= mMs[b])
                    {
                        bool hasA = !float.IsNaN(mY[a]);
                        bool hasB = !float.IsNaN(mY[b]);
                        if (hasA && hasB)
                        {
                            long span = mMs[b] - mMs[a];
                            float t = span <= 0L ? 1f : (float)(ms - mMs[a]) / (float)span;
                            y = mY[a] + (mY[b] - mY[a]) * t;
                        }
                        else
                        {
                            y = hasB ? mY[b] : mY[a];
                        }

                        break;
                    }
                }
            }

            return !float.IsNaN(y);
        }
    }

    internal static class WalkTrack
    {
        // A portal leg (a door, a stair leg) no longer closes the walk window: the record carries the server's Sim's height
        // (Rm's y), so it places the copy on the stairs as it does through a door (the client is a display, user
        // decision 2026-11-16; stairs-sit, suites 20261205-204954 and -222342: the copy's own stair leg died in its first
        // route action and the x,z-only record left it a floor low).
        // A new walk arrives while the copy's route for the last one still runs. The copy finishes that route first only
        // when it is on the server's path, the new walk has a path, and the server's Sim reached the last walk's goal
        // (or is still walking to it). A walk the server stopped short has a goal nobody reached: the new walk replaces it.
        public static bool FinishesRunningRoute(bool runningFromPath, bool newHasPath, bool previousStoppedShort)
        {
            return runningFromPath && newHasPath && !previousStoppedShort;
        }

        // Closer than this the copy is where the server's Sim was: not moved (a stand, rounding).
        public const float DeadZone = 0.005f;
        // Report-only: a routing copy whose shown time is this far past its record's newest point is holding on the end
        // of a record that stopped growing (the motion watch notes it once per gap; nothing is moved by it).
        public const long RecordGapNoteMs = 150L;

        // True when the time the copy shows (nowMs less the delay) is RecordGapNoteMs or more past the newest point:
        // the record of a walk still running stopped growing on this client.
        public static bool PastRecord(long nowMs, float delayMs, long newestMs)
        {
            return newestMs > 0L && nowMs - DelayOf(delayMs) - newestMs >= RecordGapNoteMs;
        }
        // A tick's move never reaches the scorer's teleport floor (scripts/motion_watch.py: over 0.25 m and 6 m/s).
        public const float StepCeiling = 0.24f;

        // Between two of the walk track's updates a routing copy moved further than any update's step: another writer
        // placed it. Suites 8 and 10 (2026-12-06): the copy's own route put it back on a door's entry for one sample as
        // the door leg handed over to the next walking leg (docs/design/copy-walk-door-handoff.md).
        public static bool IsOtherPlacement(bool routing, float drift)
        {
            return routing && drift > StepCeiling;
        }

        // ---- The door leg reading (docs/design/copy-walk-door-handoff.md, "Still open") ----------------------------
        // At a door's hand-off the copy's native follower writes the door's anchor: its door traversal added no movement.
        // Each door leg of a copy walk is summed up at its end so every suite says which of the three candidates holds:
        // (1) the traversal does not move the follower, (2) the follower waits at the door, (3) the follower measures
        // itself against the copy and the walk track holds the copy off the door's lane.

        // How far a point is from the segment a-b (x,z), and how far along it its foot lies (clamped to the segment).
        public static float SegmentOffset(float px, float pz, float ax, float az, float bx, float bz)
        {
            float along = SegmentProgress(px, pz, ax, az, bx, bz);
            float len = Distance(ax, az, bx, bz);
            if (len < 0.0001f)
            {
                return Distance(px, pz, ax, az);
            }

            float fx = ax + (bx - ax) * along / len;
            float fz = az + (bz - az) * along / len;
            return Distance(px, pz, fx, fz);
        }

        public static float SegmentProgress(float px, float pz, float ax, float az, float bx, float bz)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float len = (float)Math.Sqrt(dx * dx + dz * dz);
            if (len < 0.0001f)
            {
                return 0f;
            }

            float along = ((px - ax) * dx + (pz - az) * dz) / len;
            return along < 0f ? 0f : (along > len ? len : along);
        }

        // Route event types (RouteEvent.tEventType) that say the follower waited or was held at the door.
        public static bool IsDoorWaitEvent(int type)
        {
            return type == 9 || type == 13 || type == 16 || type == 17 || type == 18; // NeedReplan, ApproachingPortalObject,
            // AtPortalObject, EncounteredObstacles, DestinationObstructed
        }

        // The record's writers on a copy that is not walking (the walk window playing out, and the standing facing,
        // StandStep) give the copy to the stream's clip while the stream animates it through an acquired machine: the
        // same rule as the position mirror and reconcile (mirror.anim-hold). Never animated reads as a very large age.
        // (docs/design/copy-walk-window-clip.md)
        public static bool RecordYieldsToClip(double msSinceStreamAnimated, double holdMs)
        {
            return msSinceStreamAnimated >= 0.0 && msSinceStreamAnimated < holdMs;
        }

        // The smallest turn of the copy, between two of the window's updates, that is another writer's and not the
        // float rounding of the window's own SetForward read back.
        public const float ClipTurnDegrees = 0.25f;

        // A walk the copy could not lay (Authority.Lay's not-laid word: off-goal, far, type, no-path, refused-..., here)
        // still has the server's record: the walk window opens at once and places and faces the copy from it, as on a laid
        // walk's last stretch. Without it nothing moved a copy that does not route (Decide skips one), and the
        // reconciler placed it after the fact. Suite 12 and 13 fridge-snack, every client (motion 093432, 111147 and
        // their -c2/-c3): the server's 3.4 m walk to the fridge ended 2.55 m from the walk's goal (off-goal); the copy
        // stood, then "reconcile place" moved it 1-2 m and "reconcile resync" 1.3-1.65 m with a 60-67 deg turn. A
        // vehicle leg keeps its window shut: the copy rides, and the attachment places it.
        // (docs/design/copy-walk-not-laid.md)
        public static bool NotLaidWindowOpens(string why)
        {
            return why != "vehicle";
        }

        // The walk window gives the copy to the stream's clip only when a clip moves or turns it: the stream animates
        // the copy (RecordYieldsToClip) and, since the window's last update, the copy moved at least DeadZone or turned
        // at least ClipTurnDegrees from where the window left it. A clip that leaves the root alone (the standing idle
        // the stream replays between a walk and the interaction after it) does not end the record: the window plays it
        // out, the server's turn in place and its end facing included. Suite 13 two-chairs (motion 114154-c2): the
        // window closed at the replayed idle, before the record's 65 deg turn to the chair was shown; the sit started
        // facing the walk's last heading and its root motion left the copy 0.70 m off the server's Sim.
        // (docs/design/copy-walk-end-facing.md)
        public static bool WindowYieldsToClip(double msSinceStreamAnimated, double holdMs, float movedMetres, float turnedDegrees)
        {
            return RecordYieldsToClip(msSinceStreamAnimated, holdMs)
                && (movedMetres >= DeadZone || turnedDegrees >= ClipTurnDegrees);
        }

        // Non-idle interaction posture clips (e.g. sit_template:Enter_N) cannot move or turn the root until OpenWindow
        // turns native RootMotion back on, so the window must yield immediately rather than waiting for root displacement.
        // Standing idle clips keep the 4-arg root-displacement guard above (docs/design/copy-walk-end-facing.md).
        public static bool WindowYieldsToClip(double msSinceStreamAnimated, double msSincePostureClip, double holdMs,
            float movedMetres, float turnedDegrees)
        {
            if (RecordYieldsToClip(msSincePostureClip, holdMs))
            {
                return true;
            }

            return WindowYieldsToClip(msSinceStreamAnimated, holdMs, movedMetres, turnedDegrees);
        }

        // The record ends the copy's walk when the server's walk was cut: an end line (Rx) whose "by" is inactive (the
        // server's route went inactive short of its goal, not arrived and not a Stop the copy replays at the same point)
        // stops the copy's own walk at the one place Rx is applied. Its runner's return then clears the walk, and the
        // position mirror has no stale walk to wait on (suite 10, two-park-meet: client 1's Iliana stood 329 m off where
        // a stairs walk the server cut at 20:13:43 had left her, every Pz deferred to a settle that never came).
        public static bool ServerCutEndsCopyWalk(string by, bool running, bool stopRequested)
        {
            return by == "inactive" && running && !stopRequested;
        }

        // A leg the copy's own route traverses natively, on its own root motion: a stair leg (climb lines, a stop hold, a
        // stair object) or a door (a leg whose route starts with a portal path). The walk window closes (root motion back
        // on) and the tracker skips while it runs, so the traversal moves the copy and the follower's hand-off writes where
        // the copy is, not the door's anchor (suite 11: 1.4 to 2.5 m jumps back with root motion off). One rule for every
        // portal leg, not a door case; the record takes over again at the leg's end.
        public static bool NativePortalLeg(bool climbLines, bool stopHeld, bool onStairs, bool portalPath)
        {
            return climbLines || stopHeld || onStairs || portalPath;
        }

        public const float DoorMovedMetres = 0.30f;
        public const float DoorOffLaneMetres = 0.30f;

        // The reading of one door leg: the follower's own movement along the door's lane (progress, metres), whether it
        // waited (a wait-type route event, or an approach the door never completed) and the copy's largest distance from
        // the lane while the walk track placed it.
        public static string DoorLegVerdict(float followerProgress, bool waited, float copyOffLane)
        {
            if (followerProgress >= DoorMovedMetres)
            {
                return "follower walked the door (not 1 or 2)" + (copyOffLane > DoorOffLaneMetres ? ", copy off the lane" : "");
            }

            if (waited)
            {
                return "candidate 2: the follower stood and waited at the door";
            }

            if (copyOffLane > DoorOffLaneMetres)
            {
                return "candidate 3: the follower stood, the copy was off the door's lane";
            }

            return "candidate 1: the follower stood with no wait, the copy on the lane (the traversal did not move it)";
        }
        public const float DefaultMaxStep = 0.18f;
        public const float DefaultMaxGap = 3f;
        // The server's Pz cadence (PublishPositions once per 250 ms observe cycle) plus batch jitter and a tick: under
        // 250 + 2 x 30 + 33 the copy stands still at the newest point for part of every cycle (stutter).
        public const float PublishIntervalMs = 250f;
        public const float DefaultDelayMs = 350f;
        // Buffer continuity: no walk or run covers JumpMetres at over JumpSpeed (6 m/s, the scorer's teleport speed).
        public const float JumpMetres = 1.5f;
        public const float JumpSpeed = 6f;
        // No point for this long: the server's Sim stood (the server sends no point while its Sim stands).
        public const long StaleMs = 750L;
        // A walk's seed this recent when the first point comes is moved back to the walk's pace.
        public const long SeedRestampMs = 100L;
        public const float NominalSpeed = 1.8f; // Walk: about 6 cm a tick
        // A new walk keeps the buffered points if the copy is this close to the delayed target or the newest point.
        public const float ContinuityMetres = 1f;
        // The walk's end (the server's Re): drained when the delayed time is past the newest point and the copy is this
        // close to it; the tracker then stops the copy's route. Not drained within walk.track-delay-ms + this: stopped
        // anyway (the walk's end places what is left).
        public const float EndTolerance = 0.02f;
        public const float DefaultDrainGraceMs = 1000f;
        // A copy that is not routing faces the record only where the record is (StandingFacing): within this of the
        // copy's place (the position mirror's rest tolerance is well inside it; a placement elsewhere is not a turn).
        public const float StandMetres = 0.5f;
        // Within this of the record's facing the copy already faces it: nothing is set.
        public const float StandFacedDegrees = 0.5f;
        public const float OutOfWorldCoordFloor = -10000f;
        public const long MaxStartLeadMs = 5000L;
        public const int MaxStartLeadLoops = 300;
        public const int MaxPendingRoutePasses = 32;

        public static bool IsFiniteNumber(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        public static bool IsValidWorldPoint(float x, float y, float z)
        {
            return IsFiniteNumber(x) && IsFiniteNumber(y) && IsFiniteNumber(z)
                && x > OutOfWorldCoordFloor && y > OutOfWorldCoordFloor && z > OutOfWorldCoordFloor;
        }

        // True when a non-walk reconcile placement would emit a sub-deadband jump or snap mid-posture/chair clip.
        public static bool ShouldSkipReconcilePlace(float off, float deadband, float postureSnapDistance,
            bool onObject, bool postureClip, bool recentlyPostured, bool serverStanding, bool copyStanding)
        {
            if (!IsFiniteNumber(off) || off <= deadband)
            {
                return true;
            }

            if (onObject && off <= postureSnapDistance)
            {
                return true;
            }

            if (postureClip || (!serverStanding && recentlyPostured))
            {
                return true;
            }

            return !copyStanding && off <= postureSnapDistance;
        }

        // True when SettleMirror should not snap root position (e.g. copy still seated/postured within postureSnapDistance).
        public static bool ShouldSkipSettlePlace(float off, float postureSnapDistance,
            bool onObject, bool postureClip, bool recentlyPostured, bool serverStanding, bool copyStanding)
        {
            if (!IsFiniteNumber(off))
            {
                return true;
            }

            if (onObject && off <= postureSnapDistance)
            {
                return true;
            }

            if (postureClip || (!serverStanding && recentlyPostured))
            {
                return true;
            }

            return !copyStanding && off <= postureSnapDistance;
        }

        // Bounds the start-lead sleep loop on the simulator thread so clock skew or huge tunables cannot spin unboundedly.
        public static bool ShouldContinueLeadWait(long elapsedSinceReceivedMs, long startLeadMs, long waitedMs, int loops)
        {
            if (startLeadMs <= 0L || loops >= MaxStartLeadLoops)
            {
                return false;
            }

            long cap = startLeadMs > MaxStartLeadMs ? MaxStartLeadMs : startLeadMs;
            if (waitedMs < 0L || waitedMs >= cap)
            {
                return false;
            }

            return elapsedSinceReceivedMs >= 0L && elapsedSinceReceivedMs < cap;
        }

        // The height the tracker places the copy at for the delayed time ms: the record's (WalkTrackBuffer.HeightAt), or the
        // copy's own when the record carries none there.
        public static float PlaceHeight(WalkTrackBuffer buffer, long ms, float ownY)
        {
            float y;
            return buffer != null && buffer.HeightAt(ms, out y) && IsFiniteNumber(y) && y > OutOfWorldCoordFloor ? y : ownY;
        }

        public static long DelayOf(float delayMs)
        {
            return float.IsNaN(delayMs) || float.IsInfinity(delayMs) || delayMs < 0f ? 0L : (long)delayMs;
        }

        public static float Distance(float ax, float az, float bx, float bz)
        {
            float dx = ax - bx;
            float dz = az - bz;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        // How long before a point its stand point (or a moved seed) is: the time to walk there at NominalSpeed, at least
        // a tick, at most one publish interval.
        public static long LeadMs(float metres)
        {
            float ms = metres / NominalSpeed * 1000f;
            if (ms < 33f) ms = 33f;
            if (ms > PublishIntervalMs) ms = PublishIntervalMs;
            return (long)ms;
        }

        public static float StepLimitForDt(float maxStep, double dtMs)
        {
            float baseLimit = float.IsNaN(maxStep) || float.IsInfinity(maxStep) || maxStep <= 0f
                ? DefaultMaxStep : Math.Min(maxStep, StepCeiling);
            if (dtMs <= 34.0 || double.IsNaN(dtMs) || double.IsInfinity(dtMs))
            {
                return baseLimit;
            }

            double clampedDt = dtMs > PlayoutClock.DtClampMs ? PlayoutClock.DtClampMs : dtMs;
            float scaled = (float)(baseLimit * (clampedDt / (1000.0 / 30.0)));
            float teleportCap = (float)(clampedDt * 0.0055);
            if (scaled > teleportCap)
            {
                scaled = teleportCap;
            }

            return scaled > baseLimit ? scaled : baseLimit;
        }

        // The update's move. prevX/prevZ: where the tracker put the copy last update (hasPrev false at a walk's first
        // update: the copy's place now counts). The move is bounded around that place, so the game's own step this
        // update and the tracker's together stay under maxStep (clamped to StepCeiling). The give-up gap is measured from
        // that place too, so the game's own route moving the copy between two updates never ends the tracking.
        public static WalkTrackStep Decide(bool routing, bool carried, bool climbing, WalkTrackBuffer buffer,
            long nowMs, float delayMs, float copyX, float copyZ, bool hasPrev, float prevX, float prevZ, float maxStep, float maxGap)
        {
            return DecideCore(routing, carried, climbing, buffer, nowMs - DelayOf(delayMs), copyX, copyZ,
                hasPrev, prevX, prevZ, maxStep, maxGap, 0.0);
        }

        // Own-pace entry: queries buffer directly at the playout cursor sampleAtMs and scales step allowance to clamped dtMs.
        public static WalkTrackStep DecideAt(bool routing, bool carried, bool climbing, WalkTrackBuffer buffer,
            long sampleAtMs, float copyX, float copyZ, bool hasPrev, float prevX, float prevZ, float maxStep, float maxGap, double dtMs)
        {
            return DecideCore(routing, carried, climbing, buffer, sampleAtMs, copyX, copyZ,
                hasPrev, prevX, prevZ, maxStep, maxGap, dtMs);
        }

        private static WalkTrackStep DecideCore(bool routing, bool carried, bool climbing, WalkTrackBuffer buffer,
            long sampleAtMs, float copyX, float copyZ, bool hasPrev, float prevX, float prevZ, float maxStep, float maxGap, double dtMs)
        {
            WalkTrackStep result = new WalkTrackStep();
            if (!routing || carried || climbing)
            {
                result.Action = WalkTrackAction.Skip;
                return result;
            }

            float tx;
            float tz;
            if (buffer == null || float.IsNaN(copyX) || float.IsNaN(copyZ)
                || float.IsInfinity(copyX) || float.IsInfinity(copyZ)
                || !buffer.At(sampleAtMs, out tx, out tz))
            {
                result.Action = WalkTrackAction.NoData;
                return result;
            }

            bool usePrev = hasPrev && !float.IsNaN(prevX) && !float.IsNaN(prevZ)
                && !float.IsInfinity(prevX) && !float.IsInfinity(prevZ);
            float fromX = usePrev ? prevX : copyX;
            float fromZ = usePrev ? prevZ : copyZ;
            float error = Distance(tx, tz, copyX, copyZ);
            result.X = tx;
            result.Z = tz;
            result.Error = error;
            float gap = float.IsNaN(maxGap) || float.IsInfinity(maxGap) || maxGap <= 0f ? DefaultMaxGap : maxGap;
            if (Math.Min(error, Distance(tx, tz, fromX, fromZ)) > gap)
            {
                result.Action = WalkTrackAction.GiveUp;
                return result;
            }

            if (error < DeadZone)
            {
                result.Action = WalkTrackAction.Hold;
                return result;
            }

            float limit = StepLimitForDt(maxStep, dtMs);
            float wx = tx - fromX;
            float wz = tz - fromZ;
            float want = (float)Math.Sqrt(wx * wx + wz * wz);
            float px = tx;
            float pz = tz;
            if (want > limit)
            {
                px = fromX + wx * (limit / want);
                pz = fromZ + wz * (limit / want);
            }

            result.Action = WalkTrackAction.Move;
            result.X = px;
            result.Z = pz;
            result.Step = Distance(px, pz, fromX, fromZ);
            return result;
        }

        // The degrees between two facings (0..180).
        public static float TurnDegrees(float ax, float az, float bx, float bz)
        {
            if (!IsFiniteNumber(ax) || !IsFiniteNumber(az) || !IsFiniteNumber(bx) || !IsFiniteNumber(bz))
            {
                return 0f;
            }

            double d = Math.Atan2(bx, bz) - Math.Atan2(ax, az);
            while (d > Math.PI) d -= 2.0 * Math.PI;
            while (d < -Math.PI) d += 2.0 * Math.PI;
            return (float)(Math.Abs(d) * 180.0 / Math.PI);
        }

        // After the server's walk ended (Re): the copy has reached the end of the server's trajectory. The delayed time is
        // past the newest point (no more of the walk to play) and the copy is within EndTolerance of it.
        public static bool Drained(WalkTrackBuffer buffer, long nowMs, float delayMs, float copyX, float copyZ)
        {
            return DrainedAt(buffer, nowMs - DelayOf(delayMs), copyX, copyZ);
        }

        public static bool DrainedAt(WalkTrackBuffer buffer, long atMs, float copyX, float copyZ)
        {
            if (buffer == null || buffer.Count == 0)
            {
                return true; // nothing to play: the walk's end places the copy
            }

            return atMs >= buffer.NewestMs && Distance(copyX, copyZ, buffer.NewestX, buffer.NewestZ) <= EndTolerance;
        }

        // Whether a recorded route end (Re) ends the copy's walk, given the server's legs left with the current one (the
        // path count of its latest Rs, CopyRoutePath.PathsLeft; -1: not known). Until 2026-12-06 this counted the copy's own
        // route actions, which matched the server's legs only while the copy laid a leg per door path. The server walks a route through a door or stair as one Route.Start per leg, and its
        // follower reports AtDestination (5) at the end of every leg, not only the last. The copy's route is laid for the
        // whole walk, so while a leg follows the one it is on (a door, a stair, the walk after it) an AtDestination is a
        // point of the trajectory, as Stopped (3) already is; the walk ends on the last leg's end, or by its end line (Rx).
        // Failed (6) ends the walk on any leg. Suite 12 (run 20261206-092025): carry-paper and dj-booth, the copy's route
        // stopped hard at the leg before each door ("the server's recorded end (route event 5)") while the server walked
        // on through it; the walk track then gave up 3 m behind and the copy's own route turned it 73 to 142 degrees.
        // At a server leg's end that is not the walk's end (RecordedEndEndsWalk false), the copy's route hands its walking
        // leg off too when the copy is still on the walking path before a door: the record, not the copy's native
        // follower, says when the copy reaches the door (the 12-04 decision: a copy's walk takes its place, facing and end
        // from the record; its own route is only for legs). The walk track has the copy on the server's leg end at that
        // moment, the door leg's start reads the object's own transform, and the door's end write then lands where the
        // record is. Suite 12 sleep-bed client 2: the copy's follower took 6.8 s for the leg the server walked in 3.65 s,
        // reached its door 3.4 s late, and the door's end write put the copy 5.42 m behind the walk track.
        // A copy already on a door (portal path now) or past it has nothing to hand off.
        // Metres a second over a leg (0 for no time), for the walking leg reading (Walks.NoteWalkLeg).
        public static double Pace(float metres, double seconds)
        {
            return seconds > 0.0 && IsFiniteNumber(metres) ? metres / seconds : 0.0;
        }

        public static bool CopyLegHandsOff(bool copyOnWalkingPath, bool copyNextPathIsPortal)
        {
            return copyOnWalkingPath && copyNextPathIsPortal;
        }

        // The last leg's twin of CopyLegHandsOff (suite 13 two-nap-refused, motion 121523). On the copy's last walking leg
        // of the server's last leg, the copy's follower runs on its own clock while the walk track places the copy from the
        // record. When the follower's path left is shorter than the record's, the follower is ahead and would finish
        // first: its native arrival puts the Sim at the route's end while the record is still short of it (0.25 m in
        // 121523). The leg ends then with the engine's own success kill, as at a door, and the walk track places the rest
        // from the record. Two path lengths compared, no distance threshold. The record's path left counts only what the
        // server has sent (and its end once known), so a record still arriving only makes the hand-off later.
        public static bool LastLegHandsOff(bool copyOnLastWalkingLeg, int serverLegsLeft, float copyPathLeft, float recordPathLeft)
        {
            return copyOnLastWalkingLeg && serverLegsLeft == 1 && IsFiniteNumber(copyPathLeft) && IsFiniteNumber(recordPathLeft)
                && copyPathLeft <= StandMetres && copyPathLeft < recordPathLeft;
        }

        public static bool RecordedEndEndsWalk(uint type, int copyLegsLeft)
        {
            const uint AtDestination = 5u;
            return type != AtDestination || copyLegsLeft <= 1;
        }

        // The server's route follower ended the walk at (endX, endZ) at endMs on this client's timeline (Re, the IWorld
        // seam): the copy's walk ends when the delayed time has come to that moment and the tracker has put the copy on
        // that point. Both are the record's: no distance tolerance beyond DeadZone and no wait.
        public static bool AtRecordedEnd(long nowMs, float delayMs, long endMs, float copyX, float copyZ, float endX, float endZ)
        {
            return AtRecordedEndAt(nowMs - DelayOf(delayMs), endMs, copyX, copyZ, endX, endZ);
        }

        public static bool AtRecordedEndAt(long atMs, long endMs, float copyX, float copyZ, float endX, float endZ)
        {
            if (float.IsNaN(copyX) || float.IsNaN(copyZ) || float.IsNaN(endX) || float.IsNaN(endZ))
            {
                return false;
            }

            return atMs >= endMs && Distance(copyX, copyZ, endX, endZ) <= DeadZone;
        }

        // A facing the record carries: a direction on the ground (the recorder sends 0,0 when it could not read one).
        public static bool IsGroundDirection(float fx, float fz)
        {
            if (!IsFiniteNumber(fx) || !IsFiniteNumber(fz))
            {
                return false;
            }

            float length = (float)Math.Sqrt(fx * fx + fz * fz);
            return length > 0.5f && length < 1.5f;
        }

        // A copy that is not routing, at (x, z) facing (copyFx, copyFz), faces the record (2026-12-05, fast turns): the
        // server's Sim turning in place sends its root every update like a walk (Rm, RouteRecorder.OpenTurn) and no Rs,
        // so the copy has no walk of its own. Its facing is the record's at the walk's delay, from a point no older than
        // StaleMs then (an older one is a past walk's, not this turn's), while the record's place then is within
        // StandMetres of the copy. One recorded facing per update, no blend: the copy turns no faster than the server's
        // Sim did. False: nothing to set (no recent facing, the record is somewhere else, or the copy already faces it).
        public static bool StandingFacing(WalkTrackBuffer buffer, long nowMs, float delayMs, float x, float z, float copyFx,
            float copyFz, out float fx, out float fz)
        {
            return StandingFacingAt(buffer, nowMs - DelayOf(delayMs), x, z, copyFx, copyFz, out fx, out fz);
        }

        public static bool StandingFacingAt(WalkTrackBuffer buffer, long at, float x, float z, float copyFx,
            float copyFz, out float fx, out float fz)
        {
            fx = 0f;
            fz = 0f;
            if (buffer == null || buffer.Count == 0 || !IsFiniteNumber(x) || !IsFiniteNumber(z))
            {
                return false;
            }

            long pointMs;
            float rfx;
            float rfz;
            if (!buffer.FacingAt(at, out rfx, out rfz, out pointMs) || at - pointMs > StaleMs || !IsGroundDirection(rfx, rfz))
            {
                return false;
            }

            float px;
            float pz;
            if (!buffer.At(at, out px, out pz) || Distance(x, z, px, pz) > StandMetres)
            {
                return false;
            }

            if (IsGroundDirection(copyFx, copyFz) && TurnDegrees(copyFx, copyFz, rfx, rfz) <= StandFacedDegrees)
            {
                return false;
            }

            fx = rfx;
            fz = rfz;
            return true;
        }

        // The drain's bound: the server's walk ended endedMs ago and the copy has not reached its end within the delay
        // and graceMs: its route is stopped anyway (a route never hangs on the tracker).
        public static bool DrainOverdue(long sinceEndMs, float delayMs, float graceMs)
        {
            float grace = float.IsNaN(graceMs) || graceMs < 0f ? DefaultDrainGraceMs : graceMs;
            return sinceEndMs > DelayOf(delayMs) + (long)grace;
        }
    }
}
