using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

// Suite 13 late-join-bed: the AW| line for Pablo's bed driver, sent for client 1's join, also landed on clients 2 and 3,
// whose copies had followed the driver live. They then took a different machine path from the server's (a 2 s relax
// path, BedRelax entered again) while client 1 matched it. (docs/design/walker-copy-midlife-only.md)
internal static partial class Program
{
    [Test("WalkerCopyLine.TakesCopyOnlyForACopyThatMetTheDriverMidLife")]
    private static void WalkerCopyLineTakesCopyOnlyForACopyThatMetTheDriverMidLife()
    {
        string history = "0|A|546455603|18031287978496800272|47570707|0|15379187275114487588|10000";
        string live = "1078119|A|546455603|18031287978496800272|47570707|0|15379187275114487588|10000";
        Assert(WalkerCopyLine.TakesCopy(history, false, false), "client 1: acquired from the join history");
        Assert(!WalkerCopyLine.TakesCopy(live, false, false), "clients 2 and 3: acquired from the live A| line");
        Assert(WalkerCopyLine.TakesCopy(live, true, false), "a borrowed driver met the server's mid-life");
        Assert(WalkerCopyLine.TakesCopy(null, false, false), "no acquire line kept: as before");
        Assert(!WalkerCopyLine.TakesCopy(history, false, true) && !WalkerCopyLine.TakesCopy(live, true, true),
            "once per acquire: a later AW| is another client's join");
    }

    [Test("WalkerCopyLine.ClientPassesTheAcquireLineAndForgetsTheCopyOnRelease")]
    private static void WalkerCopyLineClientPassesTheAcquireLineAndForgetsTheCopyOnRelease()
    {
        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        int aw = main.IndexOf("case 'A' | ('W' << 16):", StringComparison.Ordinal);
        int end = main.IndexOf("break;", aw, StringComparison.Ordinal);
        Assert(aw > 0 && end > aw, "the AW| case found");
        string body = main.Substring(aw, end - aw);
        Assert(body.Contains("sReplayAcquireLines.TryGetValue(serverDriver, out walkerAcquire);", StringComparison.Ordinal)
            && body.Contains("sReplayBorrowed.ContainsKey(serverDriver)", StringComparison.Ordinal)
            && body.Contains("sReplayWalkersCopied.ContainsKey(serverDriver)", StringComparison.Ordinal),
            "The AW| case decides from the copy's own acquire line, its borrow and whether it was copied.");

        int release = main.IndexOf("private static void ReleaseReplayDriver(ISacsProxy proxy, uint serverDriver, uint driver)", StringComparison.Ordinal);
        Assert(release > 0 && main.IndexOf("sReplayWalkersCopied.Remove(serverDriver);", release, StringComparison.Ordinal) > release
            && main.IndexOf("sReplayWalkersCopied.Remove(serverDriver);", release, StringComparison.Ordinal)
                < main.IndexOf("sReplayDrivers.Remove(serverDriver);", release, StringComparison.Ordinal),
            "A released mapping forgets its copy: the next acquire may take one again.");
        Assert(main.Contains("sReplayWalkersCopied.Clear();", StringComparison.Ordinal), "cleared with the replay tables");
    }
}
