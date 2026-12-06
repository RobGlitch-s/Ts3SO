using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// copy-flip-resend, suite 11 (20261206-072806): four drivers mapped while the seed copy was off and released by the
/// server before its copy-on resend read "unseeded" on client 1. The resend skips released drivers (nothing to seed); the
/// coverage record kept counting their late lines, the release line included.
/// </summary>
internal static partial class Program
{
    [Test("SeedCoverage.AReleasedDriverIsNotUnseeded")]
    private static void SeedCoverageAReleasedDriverIsNotUnseeded()
    {
        Assert(SeedCoverage.Classify(true, 1, false, int.MinValue, false) == SeedCoverageKind.Released,
            "a released driver with only its X line after seed-reset is out of the record");
        Assert(SeedCoverage.Classify(false, 3, false, int.MinValue, false) == SeedCoverageKind.Unseeded,
            "a live driver with lines and no seed line is still unseeded");
        Assert(SeedCoverage.Classify(false, 0, false, int.MinValue, false) == SeedCoverageKind.Idle, "no lines: idle");
        Assert(SeedCoverage.Classify(false, 2, false, 1, false) == SeedCoverageKind.Seeded, "seeded");
        Assert(SeedCoverage.Classify(false, 2, false, 1, true) == SeedCoverageKind.SpareOnly, "spare only");
        Assert(SeedCoverage.Classify(false, 2, true, 1, false) == SeedCoverageKind.BorrowedSpare, "borrowed, spare seeded");
        Assert(SeedCoverage.Classify(false, 2, true, int.MinValue, false) == SeedCoverageKind.Borrowed,
            "borrowed with no seed line is listed, not counted unseeded (as before)");
    }

    // Suite 14 copy-flip-resend (run 20261206-123506): driver 551839819, a townie's conversation machine, was met at the
    // warm rejoin with the copy off and finished on the server 2 s later (Xe). The copy-on resend sent its 9 P lines and
    // no AS| line (a finished machine's seeds do not resolve), and every client read unseeded:1.
    [Test("SeedCoverage.AFinishedDriverWithNoSeedIsNotUnseeded")]
    private static void SeedCoverageAFinishedDriverWithNoSeedIsNotUnseeded()
    {
        Assert(SeedCoverage.Classify(false, 9, false, int.MinValue, false, true) == SeedCoverageKind.Finished,
            "finished before a seed reached it: the server has none to send");
        Assert(SeedCoverage.Classify(false, 9, false, 1, false, true) == SeedCoverageKind.Seeded, "seeded, then finished: seeded");
        Assert(SeedCoverage.Classify(false, 9, false, int.MinValue, false, false) == SeedCoverageKind.Unseeded,
            "a live driver with lines and no seed line is still unseeded");
        Assert(SeedCoverage.Classify(true, 1, false, int.MinValue, false, true) == SeedCoverageKind.Released, "released wins");
        Assert(SeedCoverage.FinishedCarries(true, false, 0xFA744EC1FF90A9A8UL, 0xFA744EC1FF90A9A8UL),
            "a resync maps the same finished machine");
        Assert(!SeedCoverage.FinishedCarries(true, true, 1UL, 1UL), "a handle reused after the server's release starts unfinished");
        Assert(!SeedCoverage.FinishedCarries(true, false, 1UL, 2UL), "another machine starts unfinished");
        Assert(!SeedCoverage.FinishedCarries(false, false, 1UL, 1UL), "not finished");
    }

    [Test("SacsSeedCopy.TheXeLineMarksTheMirrorFinished")]
    private static void SacsSeedCopyTheXeLineMarksTheMirrorFinished()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int xe = main.IndexOf("case 'X' | ('e' << 16):", StringComparison.Ordinal);
        int end = main.IndexOf("break;", xe, StringComparison.Ordinal);
        Assert(xe > 0 && main.IndexOf("SacsSeedCopy.NoteFinished(serverDriver);", xe, StringComparison.Ordinal) is int at && at > xe && at < end,
            "the client's Xe case marks the mirror");
        string seed = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsSeedCopy.cs"));
        Assert(seed.Contains("SeedCoverage.Classify(m.Released, m.Lines, m.Borrowed, m.Result, m.SpareOnly, m.Finished)", StringComparison.Ordinal)
            && seed.Contains("\",finished:\"", StringComparison.Ordinal), "the report classes and counts finished drivers");
    }
}
