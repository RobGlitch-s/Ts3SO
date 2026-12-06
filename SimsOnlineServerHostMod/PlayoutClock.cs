// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;

namespace SimsOnlineServerHost
{
    // Where a track interpolates from. After an explicit placement (the queue played out, or the object placed
    // directly by another Ob record) the origin is what the object shows now, so the next pose starts from there
    // and not from the pose the track last passed. The queue and its timestamps belong to the track.
    internal class PlayoutOrigin<T> where T : struct
    {
        public T From;          // the pose the copy last passed (what it shows when Progress is 0)
        public long FromMs;     // when From counts as having arrived (the stamps' playout, LineClock)
        public long ShownMs;    // the stamps' playout: the time on the server's timeline shown now; 0 = not yet
        public double Progress; // 0..1 from From to the next queued pose

        public void PlaceAt(T displayed, long at)
        {
            From = displayed;
            FromMs = at;
            if (ShownMs != 0L && ShownMs < at) ShownMs = at;
            Progress = 0.0;
        }
    }

    // Piece 7, part 2 (internal documentation): the transform playout's decisions, out of TransformPlayout.cs so
    // they have unit tests. TransformPlayout calls them (lane C).
    //
    // Before piece 7 a pose that arrived after a client frame stall (the playout's last update over 250 ms ago), with
    // 48 poses waiting, or more than playout.idle-ms after the track's last pose restarted the track: the object was
    // placed at its newest pose at once and then stood a whole hold. On rig-360 (230836) that was a 6 to 13 m car-leg
    // step on both clients after a 333 ms frame. The stamped playout's catch-up (at most playout.catchup-rate times
    // real time, a jump only past CatchUpMostMs) can play through such a gap instead.
    //
    // Rules (unit tests in DedicatedServer.Tests/PlayoutClockTests.cs):
    //   - stallResume off, or the stamps off: every decision is the one TransformPlayout.Take made before piece 7.
    //   - stallResume on with the stamps: a frame stall up to resumeMs is played through (StallCaught); an arrival gap
    //     past idleMs but within resumeMs continues from the last pose (Resumed); past resumeMs either restarts as
    //     before. MaxQueue waiting poses restart in both modes (a backlog of 1.5 s or more at 33 ms).
    //   - A dry track (no pose waiting) is kept while a resume may still come (KeepDry), so its next pose finds it.
    //   - Shown is the stamped playout's shown time exactly as TransformPlayout.Update computed it.
    public static class PlayoutClock
    {
        internal const long FrameStallMs = 250;   // the playout's last update longer ago than this: a client frame stall
        internal const int MaxQueue = 48;         // this many poses waiting: the playout is not keeping up
        internal const long CatchUpMostMs = 1500; // further behind than this the shown time jumps
        public const double DtClampMs = 100.0;    // an update advances at most this much real time

        // Decide's answers. The Restart* ones finish the track at its newest pose and start it over (today's rule).
        internal const int Queue = 0;             // queue the pose as any other
        internal const int RestartFirst = 1;      // no track yet (the first pose of a move)
        internal const int RestartFrameStall = 2; // a client frame stall (counted stalled)
        internal const int RestartBacklog = 3;    // MaxQueue poses wait (counted stalled)
        internal const int RestartIdle = 4;       // the input stopped for longer than allowed
        internal const int StallCaught = 5;       // a frame stall the catch-up plays through: queue it (stallCaught)
        internal const int Resumed = 6;           // starved input that continues from the last pose: queue it

        // What to do with a pose that arrives at nowMs. known: the object has a track; queued: its poses waiting;
        // lastUpdateMs: the playout's last update; lastArrivalMs: the track's last pose; stamped: LineClock.Stamped;
        // stallResume: playout.stall-resume; resumeMs: playout.resume-ms.
        internal static int Decide(bool known, int queued, long nowMs, long lastUpdateMs, long lastArrivalMs, double idleMs,
            bool stamped, bool stallResume, double resumeMs)
        {
            if (!known)
            {
                return RestartFirst;
            }

            bool frameStall = queued > 0 && nowMs - lastUpdateMs > FrameStallMs;
            bool backlog = queued >= MaxQueue;
            bool idle = nowMs - lastArrivalMs > idleMs;
            if (!stamped || !stallResume)
            {
                // Before piece 7 (TransformPlayout.Take): stalled = queued and (a frame stall or a backlog), then idle.
                if (queued > 0 && (frameStall || backlog))
                {
                    return frameStall ? RestartFrameStall : RestartBacklog;
                }

                return idle ? RestartIdle : Queue;
            }

            if (backlog)
            {
                return RestartBacklog;
            }

            if (idle)
            {
                return nowMs - lastArrivalMs <= resumeMs ? Resumed : RestartIdle;
            }

            if (frameStall)
            {
                return nowMs - lastUpdateMs <= resumeMs ? StallCaught : RestartFrameStall;
            }

            return Queue;
        }

        internal static bool Restarts(int decision)
        {
            return decision >= RestartFirst && decision <= RestartIdle;
        }

        // Today's `stalled` counter: a restart for a frame stall or a backlog.
        internal static bool CountsStalled(int decision)
        {
            return decision == RestartFrameStall || decision == RestartBacklog;
        }

        // Update's rule for a track with no poses waiting: keep it (true) or drop it (its next pose starts over). Before
        // piece 7 a dry track went once idleMs passed; with the resume on it stays until resumeMs.
        internal static bool KeepDry(long nowMs, long lastArrivalMs, double idleMs, bool stamped, bool stallResume, double resumeMs)
        {
            double limit = stamped && stallResume && resumeMs > idleMs ? resumeMs : idleMs;
            return nowMs - lastArrivalMs <= limit;
        }

        // An update's real time step: since the last update, clamped to [0, DtClampMs].
        public static double Dt(long nowMs, long lastUpdateMs)
        {
            return Math.Max(0.0, Math.Min(nowMs - lastUpdateMs, DtClampMs));
        }

        // Shown's how.
        internal const int OnTarget = 0;
        internal const int Limited = 1;   // behind: advanced at the catch-up rate (sLimited)
        internal const int LimitJump = 2; // more than CatchUpMostMs behind: jumped to the target (sLimitJumps)

        // The stamped playout's shown time for this update: now minus the hold, or, when behind, at most rate times dt
        // past where it was. shownMs 0: not started. Whole milliseconds in integers (a double keeps single precision in
        // this game; TransformPlayout.Update's note).
        internal static long Shown(long shownMs, long fromMs, long nowMs, double holdMs, double dtMs, double rate, out int how)
        {
            how = OnTarget;
            long target = nowMs - (long)holdMs;
            long shown = target;
            if (rate >= 1.0 && shownMs != 0L)
            {
                long from = shownMs < fromMs ? fromMs : shownMs;
                long most = from + (long)(dtMs * rate) + 1L;
                if (target - from > CatchUpMostMs)
                {
                    how = LimitJump;
                }
                else if (most < target)
                {
                    shown = most;
                    how = Limited;
                }
            }

            return shown;
        }

        // The shown time when the record's own pace decides (docs/design/playout-stall-own-pace.md). While the object
        // moves the shown time runs at real time (rate 1): after a client frame stall, which Dt clamps to 100 ms, the
        // copy stays behind by the rest of the stall instead of rushing back. Before, Shown at playout.catchup-rate (2)
        // ran a 33 m/s car at 60-100 m/s for a few frames after a 253 ms frame: park-walk suite 15 (20261206-141458),
        // Iliana's ride on client 1, 2.10 m and 1.82 m in about 20 ms each while the server's poses came every 33 ms.
        // The lag is made up only where the record stands still: stillUntilMs is the stamp of the next pose when it is
        // the pose the copy shows now (the same position), and there the shown time may run at rate up to that stamp,
        // where nothing it skips can show. 0 when the object moves. rate under 1: Shown as before (the jump).
        public static long ShownAtOwnPace(long shownMs, long fromMs, long nowMs, double holdMs, double dtMs, double rate,
            long stillUntilMs, out int how)
        {
            if (rate < 1.0)
            {
                return Shown(shownMs, fromMs, nowMs, holdMs, dtMs, rate, out how);
            }

            long shown = Shown(shownMs, fromMs, nowMs, holdMs, dtMs, 1.0, out how);
            if (how != Limited || stillUntilMs == 0L || rate <= 1.0)
            {
                return shown;
            }

            int fastHow;
            long fast = Shown(shownMs, fromMs, nowMs, holdMs, dtMs, rate, out fastHow);
            long still = fast < stillUntilMs ? fast : stillUntilMs;
            if (still > shown)
            {
                shown = still;
                how = fastHow;
            }

            return shown;
        }

        internal const float OutOfWorldCoordFloor = -10000f;

        // True when a transform position is finite and inside the playable world (not the -20000 lot-transition/hidden sentinel).
        internal static bool IsValidTransformPos(float x, float y, float z)
        {
            return !float.IsNaN(x) && !float.IsInfinity(x)
                && !float.IsNaN(y) && !float.IsInfinity(y)
                && !float.IsNaN(z) && !float.IsInfinity(z)
                && x > OutOfWorldCoordFloor && y > OutOfWorldCoordFloor && z > OutOfWorldCoordFloor;
        }
    }
}
