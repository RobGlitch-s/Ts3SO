using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// The walk track's start rule (2026-12-06): the copy takes the record's facings in order, never turning further in one
// update than the record's own largest step among the samples the update covers (WalkTrackBuffer.NextFacing).
internal static partial class Program
{
    private static (float, float) Facing(double degrees)
    {
        double r = degrees * Math.PI / 180.0;
        return ((float)Math.Sin(r), (float)Math.Cos(r));
    }

    private static double Degrees(float fx, float fz)
    {
        return Math.Atan2(fx, fz) * 180.0 / Math.PI;
    }

    // two-social-cut, suite 11, client 1 (motion 085339): the server's opening turn in place, -53 to 36 degrees,
    // sampled every update from 17.759 (ms 759 here).
    private static WalkTrackBuffer OpeningTurn()
    {
        long[] ms = { 759, 792, 827, 859, 914, 926, 959, 994, 1026, 1059, 1092, 1127, 1159, 1193, 1226, 1260, 1293 };
        double[] deg = { -53, -51, -47, -42, -25, -15, -15, -5, 4, 13, 22, 28, 33, 35, 36, 36, 36 };
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        for (int i = 0; i < ms.Length; i++)
        {
            (float fx, float fz) = Facing(deg[i]);
            buffer.Add(ms[i], 1128.40f, 988.00f, fx, fz);
        }

        return buffer;
    }

    [Test("WalkTrack.ALateWalkPlaysTheOpeningTurnInsteadOfTakingTheDelayedFacing")]
    private static void WalkTrackALateWalkPlaysTheOpeningTurnInsteadOfTakingTheDelayedFacing()
    {
        WalkTrackBuffer buffer = OpeningTurn();
        (float cx, float cz) = Facing(-53);
        long cursor = 0;
        double copy = -53;
        double largest = 0;
        // The copy's first tracked update came when the delayed time was 994 (the record said -5): today 48 degrees at once.
        for (long at = 994; at <= 1400; at += 33)
        {
            Assert(buffer.NextFacing(cursor, at, cx, cz, out float fx, out float fz, out long pointMs), "a facing at " + at);
            double next = Degrees(fx, fz);
            double turned = Math.Abs(next - copy);
            largest = Math.Max(largest, turned);
            Assert(pointMs >= cursor, "the cursor never goes back");
            cursor = pointMs;
            copy = next;
            cx = fx;
            cz = fz;
        }

        Assert(largest <= 17.5, "never more than the record's own largest step (-42 to -25): " + largest.ToString("F1"));
        Assert(Math.Abs(copy - 36) < 0.5, "and the copy ends on the record's last facing: " + copy.ToString("F1"));
    }

    [Test("WalkTrack.AnOnTimeCopyTakesEachSampleAsBefore")]
    private static void WalkTrackAnOnTimeCopyTakesEachSampleAsBefore()
    {
        WalkTrackBuffer buffer = OpeningTurn();
        long cursor = 0;
        (float cx, float cz) = Facing(-53);
        foreach (long at in new long[] { 759, 792, 827, 859, 914 })
        {
            Assert(buffer.NextFacing(cursor, at, cx, cz, out float fx, out float fz, out long pointMs), "a facing");
            buffer.FacingAt(at, out float ox, out float oz);
            Assert(Math.Abs(fx - ox) < 1e-6 && Math.Abs(fz - oz) < 1e-6, "one sample per update: the delayed facing, as FacingAt");
            cursor = pointMs;
            cx = fx;
            cz = fz;
        }
    }

    [Test("WalkTrack.ACopyThatDisagreedBeforeTheWalkTakesTheRecordsNextFacing")]
    private static void WalkTrackACopyThatDisagreedBeforeTheWalkTakesTheRecordsNextFacing()
    {
        // A straight walk record at 90 degrees; the copy faced 0 from an earlier stand. No sample is within the record's
        // step of the copy: the copy takes the span's first sample, as the delayed facing would (no slow crawl).
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        (float rx, float rz) = Facing(90);
        for (int i = 0; i < 6; i++)
        {
            buffer.Add(1000 + i * 33, 1f + i * 0.05f, 2f, rx, rz);
        }

        (float cx, float cz) = Facing(0);
        Assert(buffer.NextFacing(0, 1200, cx, cz, out float fx, out float fz, out long _), "a facing");
        Assert(Math.Abs(Degrees(fx, fz) - 90) < 0.5, "the record's facing, not a partial turn");
        Assert(!new WalkTrackBuffer().NextFacing(0, 1200, cx, cz, out _, out _, out _), "no record: nothing");
    }
}
