using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// AnnounceSpread: a client spreads the server's object announcements (sequence 0 lines) over several updates
/// (AnnounceSpread.cs in the mod). Announcements nothing else needs wait, by object and in order; an object a line
/// names is applied before that line; each update releases the oldest objects up to the budget and every one too old.
/// </summary>
internal static partial class Program
{
    private const string A = "150476533089797085601";
    private const string B = "150476533089783513762";
    private const string Pablo = "18031287978496800272";

    [Test("AnnounceSpread.AnnouncementsNothingNamesWaitByObject")]
    private static void AnnounceSpreadAnnouncementsNothingNamesWaitByObject()
    {
        AnnounceSpread spread = new AnnounceSpread();
        string[] now = spread.Take(new[]
        {
            "0|Z|" + A, "0|An|" + A + "|p|10000|1|2|3|1", "0|Z|" + B, "7|Pz|" + Pablo + "|1.5|2.5", "0|Wd|" + A + "|ObjectSetOpacity:f|1",
        }, 1000);
        Assert(now.Length == 1 && now[0].StartsWith("7|Pz|"), "Only the line that is not an announcement is applied now.");
        Assert(spread.Held == 2, "Two objects wait.");
        string[] first = spread.Release(1, 1010, 400);
        Assert(first.Length == 3 && first[0] == "0|Z|" + A && first[1].StartsWith("0|An|") && first[2].StartsWith("0|Wd|"),
            "The oldest object comes first, all its lines in their order.");
        string[] second = spread.Release(1, 1020, 400);
        Assert(second.Length == 1 && second[0] == "0|Z|" + B && spread.Held == 0, "Then the next object.");
    }

    [Test("AnnounceSpread.AnObjectTheBatchNamesIsNotHeld")]
    private static void AnnounceSpreadAnObjectTheBatchNamesIsNotHeld()
    {
        AnnounceSpread spread = new AnnounceSpread();
        string[] now = spread.Take(new[] { "0|Z|" + Pablo, "0|An|" + Pablo + "|s|1", "12|R|5|6|7|" + Pablo + "|0" }, 1000);
        Assert(now.Length == 3 && spread.Held == 0, "A streamed Sim's announcement goes with the lines that use it.");
    }

    [Test("AnnounceSpread.ALaterLineNamingAHeldObjectPullsItAhead")]
    private static void AnnounceSpreadALaterLineNamingAHeldObjectPullsItAhead()
    {
        AnnounceSpread spread = new AnnounceSpread();
        spread.Take(new[] { "0|O|" + A + "|Sims3.Gameplay.Objects.Lamp|1|2|3", "0|Z|" + A, "0|Z|" + B }, 1000);
        string[] now = spread.Take(new[] { "9|Pl|" + A + "|" + Pablo + "|1|2" }, 1100);
        Assert(now.Length == 3 && now[0].StartsWith("0|O|" + A) && now[1] == "0|Z|" + A && now[2].StartsWith("9|Pl|"),
            "The held object is applied first, then the line that names it.");
        Assert(spread.Held == 1, "The other object still waits.");
        Assert(spread.Report().Contains("pulled:1"), "Counted as pulled ahead.");
    }

    [Test("AnnounceSpread.AReleasedGroupBringsTheHeldObjectsItNames")]
    private static void AnnounceSpreadAReleasedGroupBringsTheHeldObjectsItNames()
    {
        AnnounceSpread spread = new AnnounceSpread();
        spread.Take(new[] { "0|Z|" + A, "0|Z|" + B }, 1000);
        spread.Take(new[] { "0|Ob|" + A + "|SetParent:" + B }, 1001); // joins A's group, names B
        string[] first = spread.Release(1, 1010, 400);
        Assert(first.Length == 3 && first[0] == "0|Z|" + A && first[1] == "0|Z|" + B && first[2].StartsWith("0|Ob|" + A),
            "B is applied before the line of A that names it.");
        Assert(spread.Held == 0, "Nothing is left.");
    }

    [Test("AnnounceSpread.NothingWaitsLongerThanTheAgeLimit")]
    private static void AnnounceSpreadNothingWaitsLongerThanTheAgeLimit()
    {
        AnnounceSpread spread = new AnnounceSpread();
        spread.Take(new[] { "0|Z|" + A }, 1000);
        spread.Take(new[] { "0|Z|" + B }, 1300);
        Assert(spread.Release(0, 1399, 400).Length == 0, "Within the limit, a budget of 0 releases nothing.");
        string[] aged = spread.Release(0, 1400, 400);
        Assert(aged.Length == 1 && aged[0] == "0|Z|" + A && spread.Held == 1, "The object held 400 ms goes.");
        Assert(spread.ReleaseAll().Length == 1 && spread.Held == 0, "Switching off releases the rest.");
    }

    [Test("AnnounceSpread.SequencedLinesAndOtherKindsAreNeverHeld")]
    private static void AnnounceSpreadSequencedLinesAndOtherKindsAreNeverHeld()
    {
        Assert(!AnnounceSpread.IsAnnouncement("10|Z|" + A), "A sequenced line is not an announcement.");
        Assert(!AnnounceSpread.IsAnnouncement("0|R|1|2|3"), "A state request is never held.");
        Assert(AnnounceSpread.IsAnnouncement("0|Wd|" + A + "|ObjectSetHiddenFlags:u|0"), "A world-state announcement is.");
        AnnounceSpread spread = new AnnounceSpread();
        string[] now = spread.Take(new[] { "0|R|1|2|3", "0|Z|12345" }, 1000);
        Assert(now.Length == 2 && spread.Held == 0, "A short id is not an object id: applied now.");
    }
}
