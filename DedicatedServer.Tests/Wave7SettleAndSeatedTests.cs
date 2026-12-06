using System;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static double PlanarAngleDeg(float ax, float az, float bx, float bz)
    {
        double la = Math.Sqrt((double)ax * ax + (double)az * az);
        double lb = Math.Sqrt((double)bx * bx + (double)bz * bz);
        if (la <= 1e-6 || lb <= 1e-6)
        {
            return 0.0;
        }

        double nax = ax / la;
        double naz = az / la;
        double nbx = bx / lb;
        double nbz = bz / lb;
        double cross = nax * nbz - naz * nbx;
        double dot = nax * nbx + naz * nbz;
        return Math.Atan2(cross, dot) * 180.0 / Math.PI;
    }

    [Test("Wave7.StepPlanarFacingClampsLargeTurnsAndConverges")]
    private static void Wave7StepPlanarFacingClampsLargeTurnsAndConverges()
    {
        // 58 degree turn (matches park-menu-parity facing settle delta): each step stays <= 25 deg.
        const double maxStep = 25.0;
        float curX = 1.0f;
        float curZ = 0.0f;
        double targetRad = 58.0 * Math.PI / 180.0;
        float targetX = (float)Math.Cos(targetRad);
        float targetZ = (float)Math.Sin(targetRad);

        float nextX;
        float nextZ;
        bool done1 = SettlePolicy.StepPlanarFacing(curX, curZ, targetX, targetZ, maxStep, out nextX, out nextZ);
        double step1 = PlanarAngleDeg(curX, curZ, nextX, nextZ);
        Assert(!done1, "58 deg turn must not finish in a single 25 deg step.");
        Assert(Math.Abs(step1 - 25.0) < 0.05, "First step must advance +25 deg: " + step1);
        Assert(Math.Abs(step1) <= 45.0, "Single-frame step must stay below snap-turn threshold.");

        float nextX2;
        float nextZ2;
        bool done2 = SettlePolicy.StepPlanarFacing(nextX, nextZ, targetX, targetZ, maxStep, out nextX2, out nextZ2);
        double step2 = PlanarAngleDeg(nextX, nextZ, nextX2, nextZ2);
        Assert(!done2, "33 deg remaining must still require one more step.");
        Assert(Math.Abs(step2 - 25.0) < 0.05, "Second step must advance +25 deg: " + step2);

        float nextX3;
        float nextZ3;
        bool done3 = SettlePolicy.StepPlanarFacing(nextX2, nextZ2, targetX, targetZ, maxStep, out nextX3, out nextZ3);
        double step3 = PlanarAngleDeg(nextX2, nextZ2, nextX3, nextZ3);
        Assert(done3, "Final 8 deg remainder must reach target.");
        Assert(Math.Abs(step3 - 8.0) < 0.05, "Final step must advance remaining +8 deg: " + step3);
        Assert(Math.Abs(PlanarAngleDeg(nextX3, nextZ3, targetX, targetZ)) < 0.01, "Final facing matches target.");

        // Negative short-way turn (-58 deg) turns clockwise without wrapping.
        float negTargetZ = -targetZ;
        float negNextX;
        float negNextZ;
        bool negDone = SettlePolicy.StepPlanarFacing(1.0f, 0.0f, targetX, negTargetZ, maxStep, out negNextX, out negNextZ);
        double negStep = PlanarAngleDeg(1.0f, 0.0f, negNextX, negNextZ);
        Assert(!negDone && Math.Abs(negStep + 25.0) < 0.05, "Negative angle steps shortest way (-25 deg): " + negStep);

        // 180 degree reversal converges monotonically in 8 steps of <= 25 deg without oscillation.
        float fx = 0.0f;
        float fz = 1.0f;
        int steps = 0;
        bool reached = false;
        while (steps < 12 && !reached)
        {
            float outFx;
            float outFz;
            reached = SettlePolicy.StepPlanarFacing(fx, fz, 0.0f, -1.0f, maxStep, out outFx, out outFz);
            double delta = Math.Abs(PlanarAngleDeg(fx, fz, outFx, outFz));
            Assert(delta <= maxStep + 0.05, "180 deg turn step must never exceed maxStep: " + delta);
            fx = outFx;
            fz = outFz;
            steps++;
        }
        Assert(reached && steps == 8, "180 deg turn must complete in 8 steps of 25 deg: steps=" + steps);
        Assert(Math.Abs(PlanarAngleDeg(fx, fz, 0.0f, -1.0f)) < 0.01, "180 deg turn lands on target.");

        // Small turn <= 25 deg completes in one step; invalid inputs are safe.
        float smallX;
        float smallZ;
        Assert(SettlePolicy.StepPlanarFacing(1.0f, 0.0f, (float)Math.Cos(0.2), (float)Math.Sin(0.2), maxStep, out smallX, out smallZ),
            "Turn within maxStep finishes in one step.");
        float nanX;
        float nanZ;
        Assert(SettlePolicy.StepPlanarFacing(1.0f, 0.0f, float.NaN, 0.0f, maxStep, out nanX, out nanZ) && nanX == 1.0f && nanZ == 0.0f,
            "Invalid target keeps current facing.");
        float zeroCurX;
        float zeroCurZ;
        Assert(SettlePolicy.StepPlanarFacing(0.0f, 0.0f, 0.0f, 2.0f, maxStep, out zeroCurX, out zeroCurZ)
            && Math.Abs(zeroCurX) < 0.001f && Math.Abs(zeroCurZ - 1.0f) < 0.001f,
            "Zero current facing snaps cleanly to normalized target.");
    }

    [Test("Wave7.SeatedLateJoinEntersStateBeforeAndAfterPo")]
    private static void Wave7SeatedLateJoinEntersStateBeforeAndAfterPo()
    {
        const uint seatDriver = 101u;
        const uint otherDriver = 202u;

        // Before Po arrives in a late-join session, a seat posture machine's non-Exit/non-Enter history
        // state still enters directly so sit-down entry root motion does not slide the copy off its seat.
        Assert(CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: false,
            postureMachineDriver: 0u,
            serverDriver: seatDriver,
            postureKnownForJoin: false,
            isSeatPostureMachine: true,
            isExitOrEnterState: false),
            "Seat posture history line must enter directly before Po arrives.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: false,
            postureMachineDriver: 0u,
            serverDriver: seatDriver,
            postureKnownForJoin: false,
            isSeatPostureMachine: true,
            isExitOrEnterState: true),
            "Exit/Enter states must keep using RequestState/normal transition even before Po arrives.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: false,
            postureMachineDriver: 0u,
            serverDriver: otherDriver,
            postureKnownForJoin: false,
            isSeatPostureMachine: false,
            isExitOrEnterState: false),
            "Non-seat machines before Po arrives must keep using RequestState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: false,
            bridge: 0u,
            serverOnSeat: false,
            postureMachineDriver: 0u,
            serverDriver: seatDriver,
            postureKnownForJoin: false,
            isSeatPostureMachine: true,
            isExitOrEnterState: false),
            "Live R lines must never skip RequestState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 55u,
            serverOnSeat: false,
            postureMachineDriver: 0u,
            serverDriver: seatDriver,
            postureKnownForJoin: false,
            isSeatPostureMachine: true,
            isExitOrEnterState: false),
            "Bridged R lines must keep using RequestState.");

        // Once Po has arrived for this join, authoritative Po fields govern.
        Assert(CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: true,
            postureMachineDriver: seatDriver,
            serverDriver: seatDriver,
            postureKnownForJoin: true,
            isSeatPostureMachine: false,
            isExitOrEnterState: false),
            "Known Po seat driver match enters state directly.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: false,
            postureMachineDriver: 0u,
            serverDriver: seatDriver,
            postureKnownForJoin: true,
            isSeatPostureMachine: true,
            isExitOrEnterState: false),
            "Known non-seat Po overrides seat machine fallback so standing/bed copies keep RequestState.");

        Assert(!CopyReconcile.ShouldEnterSeatedJoinState(
            isHistoryLine: true,
            bridge: 0u,
            serverOnSeat: true,
            postureMachineDriver: seatDriver,
            serverDriver: otherDriver,
            postureKnownForJoin: true,
            isSeatPostureMachine: true,
            isExitOrEnterState: false),
            "Secondary machine on a known seated Sim keeps RequestState.");
    }

    [Test("Wave7.SourceContractsForWave7SettleAndSeatedFixes")]
    private static void Wave7SourceContractsForWave7SettleAndSeatedFixes()
    {
        string root = SolutionRoot();
        string walks = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        string hostMain = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));

        Assert(walks.Contains("StepPendingFacings();"),
            "Walks.Tick must advance pending stepped facing turns.");
        Assert(walks.Contains("SettlePolicy.StepPlanarFacing("),
            "ApplyFacing/StepPendingFacings must clamp single-tick rotation via StepPlanarFacing.");
        Assert(!walks.Contains("JoinSettle(") && !walks.Contains("ShouldDeferSeatedJoinSettle")
            && walks.Contains("sJoinOnObject++;"),
            "A copy on an object is placed by the record: the mirror marks its join played out and never moves it.");
        Assert(!walks.Contains("ShouldSkipSeatedJoinSettle") && !walks.Contains("mirror.join-seats"),
            "A seated copy is not left to a seat settle: the mirror places it at the server's place.");
        Assert(hostMain.Contains("sReplayAcquireLines.TryGetValue(serverDriver, out acquireLine)")
            && hostMain.Contains("ResourceUtils.HashString64(\"sit_template\")"),
            "ShouldEnterSeatedJoinStateForLine must recognize sit_template history before Po arrives.");
    }
}
