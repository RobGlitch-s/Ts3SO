using System;
using System.IO;
using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Suite 7 phone-seated (run 20261206-021809, motion 024525): the fork's seat settle snapped a seated copy onto the
/// seat's containment slot on the server's 10 s posture repeat, 0.42-0.52 m and 50-67 deg, while the stream animated
/// the copy; the server's Sim was not on that slot (its root sits off it after the sit). The fork's posture apply now
/// places nothing, and the mirror places a seated copy where the server's Sim is (Pz), held while the stream animates.
/// </summary>
internal static partial class Program
{
    [Test("SeatPlacement.TheForkPlacesNoSeatedCopy")]
    private static void SeatPlacementTheForkPlacesNoSeatedCopy()
    {
        string hookPath = Path.Combine(SolutionRoot(), "fork", "SimsOnlineHooks", "PresenterHook.cs");
        if (!File.Exists(hookPath))
            throw Skipped("fork hook source excluded in public mirror");
        string hook = File.ReadAllText(hookPath);
        foreach (string gone in new[] { "SettleSeat", "ScheduleSettle", "OffSeat", "Resettles", "SettlePending",
                     "Slots.GetPositionOfSlot", "STOPGAP(boundary-recording): seat-settle" })
        {
            Assert(!hook.Contains(gone, StringComparison.Ordinal), "the fork no longer has " + gone);
        }

        int apply = hook.IndexOf("public static string ApplyServerPosture4(", StringComparison.Ordinal);
        int end = hook.IndexOf("public static int ClearAll()", apply, StringComparison.Ordinal);
        Assert(apply > 0 && end > apply, "ApplyServerPosture4 found");
        string body = hook.Substring(apply, end - apply);
        Assert(!body.Contains("SetPosition", StringComparison.Ordinal) && !body.Contains("SetForward", StringComparison.Ordinal),
            "the posture apply sets the posture only; it never moves the copy");
    }

    [Test("SeatPlacement.TheMirrorSettlesASeatedCopyOnTheServersPlace")]
    private static void SeatPlacementTheMirrorSettlesASeatedCopyOnTheServersPlace()
    {
        string walks = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Walks.cs"));
        Assert(walks.Contains("JoinSettlePlan.ShouldSettle(joinDue, joinPlayed, onObject,", StringComparison.Ordinal),
            "a seat is an object posture for the settle plan");
        int hold = walks.IndexOf("mirror held: the stream is animating the copy", StringComparison.Ordinal);
        int settle = walks.IndexOf("if (joinDue || onObject)", StringComparison.Ordinal);
        Assert(hold > 0 && settle > hold, "the settle comes after the stream-animation hold");
        Assert(!walks.Contains("onObject && !onSeat", StringComparison.Ordinal), "no seat exclusion left");

        TimeSpan s = TimeSpan.FromSeconds(1), h = TimeSpan.FromSeconds(2);
        Assert(JoinSettlePlan.ShouldSettle(false, true, true, true, s, s, h, s, h),
            "a seated copy off the server's place settles once everything rests");
        Assert(!JoinSettlePlan.ShouldSettle(false, true, true, true, s, s, TimeSpan.FromSeconds(1), s, h),
            "not while the stream animates it");
    }
}
