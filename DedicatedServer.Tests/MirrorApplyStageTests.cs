namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    // B, suite 5: the position mirror's pass is two costs, the reads of every copy and the moves of the few at rest that
    // are off. The frame ledger charges them apart (walks.mirror, walks.mirror-apply) and the status reports both, so a
    // slow frame names which one it was.
    [Test("Walks.MirrorMovesAreTheirOwnLedgerClass")]
    private static void WalksMirrorMovesAreTheirOwnLedgerClass()
    {
        string root = SolutionRoot();
        string walks = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        string hostMain = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));

        int body = walks.IndexOf("internal static void SettleMirror()", StringComparison.Ordinal);
        int end = walks.IndexOf("private static void ReportSettled(", body, StringComparison.Ordinal);
        Assert(body >= 0 && end > body, "SettleMirror found");
        string pass = walks.Substring(body, end - body);
        // The dismount check is asked first, outside the apply stage: only a copy with a dismount to apply switches the
        // ledger (two switches for every copy on every pass were a cost of their own).
        int check = pass.IndexOf("sVehicleDismounts.ShouldApplyNow(pair.Key", StringComparison.Ordinal);
        int dismount = pass.IndexOf("ApplyVehicleDismount(pair.Key", StringComparison.Ordinal);
        Assert(check > 0 && dismount > check
            && pass.IndexOf("PresentationApi.Stage(MirrorApplyStage);", check, StringComparison.Ordinal) < dismount
            && pass.LastIndexOf("PresentationApi.Stage(MirrorApplyStage);", check, StringComparison.Ordinal) < 0,
            "the mirror asks ShouldApplyNow before it enters walks:mirror-apply");
        foreach (string move in new[] { "ApplyVehicleDismount(pair.Key", "ApplyPlacementAndFacing(pair.Key" })
        {
            int at = pass.IndexOf(move, StringComparison.Ordinal);
            int enter = pass.LastIndexOf("PresentationApi.Stage(MirrorApplyStage);", at, StringComparison.Ordinal);
            int back = pass.IndexOf("PresentationApi.Stage(MirrorStage);", at, StringComparison.Ordinal);
            Assert(at > 0 && enter >= 0 && at - enter < 200 && back > at && back - at < 300,
                move + " runs in the walks:mirror-apply stage and returns to walks:mirror");
        }

        Assert(walks.Contains("private const string MirrorApplyStage = \"walks:mirror-apply\";", StringComparison.Ordinal),
            "the stage's name");
        Assert(hostMain.Contains("\";mirrorApplyMs=\" + ((long)Ledger.OwnMs(FrameLedger.Stage(\"walks:mirror-apply\")))", StringComparison.Ordinal),
            "the frame status reports the moves");
    }
}
