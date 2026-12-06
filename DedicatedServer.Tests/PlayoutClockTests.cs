using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// PlayoutClock (piece 7, part 2): a client frame stall no longer restarts a track with the stamps on; the shown time
/// catches up at the catch-up rate. Starved input resumes within playout.resume-ms. With playout.stall-resume 0 every
/// decision is TransformPlayout.Take's before piece 7.
/// </summary>
internal static partial class Program
{
    // TransformPlayout.Take before piece 7, verbatim in its decision (TransformPlayout.cs:252-253 at 66559048).
    private static int PcToday(bool known, int queued, long now, long lastUpdate, long lastArrival, double idle)
    {
        bool stalled = queued > 0 && (now - lastUpdate > 250 || queued >= 48);
        if (!known || stalled || now - lastArrival > idle)
        {
            if (!known)
            {
                return PlayoutClock.RestartFirst;
            }

            if (stalled)
            {
                return now - lastUpdate > 250 ? PlayoutClock.RestartFrameStall : PlayoutClock.RestartBacklog;
            }

            return PlayoutClock.RestartIdle;
        }

        return PlayoutClock.Queue;
    }

    // Test 7.
    [Test("PlayoutClock.AFrameStallWithStampsCatchesUpInsteadOfRestarting")]
    private static void PlayoutClockAFrameStallWithStampsCatchesUpInsteadOfRestarting()
    {
        const double hold = 200.0;
        const double rate = 2.0;
        // A 333 ms client frame (rig-360): the pose that arrives in it, with 5 poses waiting and the last 33 ms ago.
        int decision = PlayoutClock.Decide(true, 5, 10333, 10000, 10300, 400.0, true, true, 1500.0);
        Assert(decision == PlayoutClock.StallCaught && !PlayoutClock.Restarts(decision), "With the stamps: no restart.");
        Assert(PlayoutClock.Decide(true, 5, 10333, 10000, 10300, 400.0, false, true, 1500.0) == PlayoutClock.RestartFrameStall,
            "With the stamps off: the restart, as today.");
        Assert(PlayoutClock.CountsStalled(PlayoutClock.RestartFrameStall) && !PlayoutClock.CountsStalled(PlayoutClock.StallCaught),
            "stalled counts only real restarts.");

        // The shown time across the stall: on target before, then at most rate x dt past where it was.
        long now = 10000;
        int how;
        long shown = PlayoutClock.Shown(0L, 0L, now, hold, 33.0, rate, out how);
        Assert(shown == now - 200 && how == PlayoutClock.OnTarget, "Not started: on target.");
        long last = now;
        now = 10333; // the frozen frame
        double dt = PlayoutClock.Dt(now, last);
        Assert(dt == 100.0, "dt is clamped to 100 ms.");
        long before = shown;
        shown = PlayoutClock.Shown(shown, 0L, now, hold, dt, rate, out how);
        Assert(how == PlayoutClock.Limited && shown - before <= (long)(dt * rate) + 1, "Behind: at most 2 x 100 ms (+1) of server time.");
        long stallEnd = now;
        long backAt = 0;
        for (int i = 0; i < 40 && backAt == 0; i++)
        {
            last = now;
            now += 33;
            dt = PlayoutClock.Dt(now, last);
            before = shown;
            shown = PlayoutClock.Shown(shown, 0L, now, hold, dt, rate, out how);
            Assert(shown - before <= (long)(dt * rate) + 1, "Never faster than the catch-up rate.");
            Assert(how != PlayoutClock.LimitJump, "No jump under 1.5 s behind.");
            if (how == PlayoutClock.OnTarget)
            {
                backAt = now;
            }
        }

        Assert(backAt > 0 && backAt - 10000 <= 2 * 333, "Back at the hold within twice the stall (" + (backAt - 10000) + " ms).");
        Assert(backAt > stallEnd, "Caught up after the stall, not during it.");

        // Over 1.5 s behind it jumps, as now.
        PlayoutClock.Shown(10000, 0L, 13000, hold, 100.0, rate, out how);
        Assert(how == PlayoutClock.LimitJump, "Further behind than CatchUpMostMs: the jump.");
        Assert(PlayoutClock.Decide(true, 5, 12000, 10000, 11990, 400.0, true, true, 1500.0) == PlayoutClock.RestartFrameStall,
            "A frame stall past resume-ms still restarts.");
    }

    // park-walk suite 15 (20261206-141458): after a 253 ms client frame, Iliana's ride ran 2.10 m and 1.82 m in about
    // 20 ms each (the catch-up at 2x on a 33 m/s car). The record plays at its own pace while it moves and the copy stays
    // behind; the lag is made up only through a span where the object stands still, and only up to that span's end.
    [Test("PlayoutClock.AStallFallsBehindWhileMovingAndCatchesUpOnlyStandingStill")]
    private static void PlayoutClockAStallFallsBehindWhileMovingAndCatchesUpOnlyStandingStill()
    {
        const double hold = 200.0;
        const double rate = 2.0;
        int how;
        long now = 10000;
        long shown = PlayoutClock.ShownAtOwnPace(0L, 0L, now, hold, 33.0, rate, 0L, out how);
        Assert(shown == now - 200 && how == PlayoutClock.OnTarget, "Not started: on target.");

        // The frozen frame: 253 ms, clamped to 100 ms of record.
        long last = now;
        now = 10253;
        double dt = PlayoutClock.Dt(now, last);
        long before = shown;
        shown = PlayoutClock.ShownAtOwnPace(shown, 0L, now, hold, dt, rate, 0L, out how);
        Assert(how == PlayoutClock.Limited && shown - before <= (long)dt + 1, "Moving: at most real time (" + (shown - before) + " ms).");
        long behind = (now - 200) - shown;
        Assert(behind >= 150, "Behind by the rest of the stall (" + behind + " ms).");

        // A second of driving after it: never faster than real time, and still behind by the same amount.
        for (int i = 0; i < 30; i++)
        {
            last = now;
            now += 33;
            dt = PlayoutClock.Dt(now, last);
            before = shown;
            shown = PlayoutClock.ShownAtOwnPace(shown, 0L, now, hold, dt, rate, 0L, out how);
            Assert(shown - before <= (long)dt + 1, "Moving: never faster than real time.");
            Assert(how != PlayoutClock.LimitJump, "No jump.");
        }

        Assert((now - 200) - shown >= behind - 30, "No catch-up while moving (" + ((now - 200) - shown) + " ms behind).");

        // The car stands still: the next pose is the same place, stamped 40 ms past what is shown. The shown time may
        // run at the rate, but only to that stamp; past it the record moves again and real time rules.
        long stillEnd = shown + 40;
        last = now;
        now += 33;
        dt = PlayoutClock.Dt(now, last);
        before = shown;
        shown = PlayoutClock.ShownAtOwnPace(shown, 0L, now, hold, dt, rate, stillEnd, out how);
        Assert(shown == stillEnd, "Standing still: through the still span to its end, not beyond (" + (shown - before) + " ms).");

        // A long stand (a parked car's poses, each the same place) makes the whole lag up.
        for (int i = 0; i < 30 && how != PlayoutClock.OnTarget; i++)
        {
            last = now;
            now += 33;
            dt = PlayoutClock.Dt(now, last);
            shown = PlayoutClock.ShownAtOwnPace(shown, 0L, now, hold, dt, rate, shown + 1000, out how);
        }

        Assert(how == PlayoutClock.OnTarget && shown == now - 200, "Standing still long enough: back at the hold.");

        // Past CatchUpMostMs behind it still jumps, and a rate under 1 is Shown's jump as before.
        PlayoutClock.ShownAtOwnPace(10000, 0L, 13000, hold, 100.0, rate, 0L, out how);
        Assert(how == PlayoutClock.LimitJump, "Further behind than CatchUpMostMs: the jump.");
        Assert(PlayoutClock.ShownAtOwnPace(10000, 0L, 10500, hold, 33.0, 0.0, 0L, out how) == 10300 && how == PlayoutClock.OnTarget,
            "Rate under 1: the jump to the target, as Shown.");
    }

    // Test 8.
    [Test("PlayoutClock.StarvedInputResumesAndOffMatchesToday")]
    private static void PlayoutClockStarvedInputResumesAndOffMatchesToday()
    {
        // An arrival gap of 400 ms to 1.5 s resumes from the last pose; past 1.5 s a restart.
        Assert(PlayoutClock.Decide(true, 0, 20000, 19967, 19600, 400.0, true, true, 1500.0) == PlayoutClock.Queue, "400 ms exactly: not idle.");
        Assert(PlayoutClock.Decide(true, 0, 20000, 19967, 19599, 400.0, true, true, 1500.0) == PlayoutClock.Resumed, "401 ms: resumed.");
        Assert(PlayoutClock.Decide(true, 2, 20000, 19967, 18500, 400.0, true, true, 1500.0) == PlayoutClock.Resumed, "1.5 s: resumed.");
        Assert(PlayoutClock.Decide(true, 2, 20000, 19967, 18499, 400.0, true, true, 1500.0) == PlayoutClock.RestartIdle, "Past 1.5 s: restart.");
        Assert(PlayoutClock.Decide(true, 48, 20000, 19967, 19990, 400.0, true, true, 1500.0) == PlayoutClock.RestartBacklog,
            "MaxQueue restarts with the resume on.");
        Assert(PlayoutClock.Decide(false, 0, 20000, 19967, 0, 400.0, true, true, 1500.0) == PlayoutClock.RestartFirst, "No track: start.");

        // A dry track stays while a resume may still come.
        Assert(PlayoutClock.KeepDry(20000, 19000, 400.0, true, true, 1500.0), "Dry for 1 s, resume on: kept.");
        Assert(!PlayoutClock.KeepDry(20000, 18000, 400.0, true, true, 1500.0), "Dry for 2 s: dropped.");
        Assert(!PlayoutClock.KeepDry(20000, 19000, 400.0, true, false, 1500.0), "Resume off: dropped after idle-ms, as today.");

        // With playout.stall-resume 0 (or the stamps off), every decision is today's.
        int[] queuedValues = { 0, 1, 5, 47, 48, 60 };
        long[] updateAges = { 0, 33, 250, 251, 333, 1600 };
        long[] arrivalAges = { 0, 33, 399, 400, 401, 1500, 1501, 5000 };
        int checkedCount = 0;
        foreach (bool known in new[] { false, true })
        {
            foreach (int queued in queuedValues)
            {
                foreach (long updateAge in updateAges)
                {
                    foreach (long arrivalAge in arrivalAges)
                    {
                        long now = 50000;
                        int today = PcToday(known, queued, now, now - updateAge, now - arrivalAge, 400.0);
                        Assert(PlayoutClock.Decide(known, queued, now, now - updateAge, now - arrivalAge, 400.0, true, false, 1500.0) == today,
                            "stall-resume 0 equals today's (" + known + "," + queued + "," + updateAge + "," + arrivalAge + ").");
                        Assert(PlayoutClock.Decide(known, queued, now, now - updateAge, now - arrivalAge, 400.0, false, true, 1500.0) == today,
                            "The stamps off equal today's.");
                        bool todayKeep = !(now - (now - arrivalAge) > 400.0);
                        Assert(PlayoutClock.KeepDry(now, now - arrivalAge, 400.0, true, false, 1500.0) == todayKeep, "KeepDry off equals today's.");
                        checkedCount++;
                    }
                }
            }
        }

        Assert(checkedCount == 2 * 6 * 6 * 8, "Every combination checked.");
    }
}
