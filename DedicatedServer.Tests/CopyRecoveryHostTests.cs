using System.Collections;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// The wiring of piece 2 (internal documentation, bounded native-task recovery) that can run without the game:
/// CopyRecoveryHost (the shell's owner of the one CopyRecovery, its session registration and the route hold's collapse),
/// the fault notice and clear on RouteAttachmentOrder, and the slot coordinator's admission check with a collapsing
/// HoldForRoute. Spec test 6 is CopyRecoveryHost.AResetWithALiveRun...
/// </summary>
internal static partial class Program
{
    private const ulong HostSim = 9101uL;

    private static CopyRecoveryHost NewRecoveryHost(PresentationSession session, List<string> superseded)
    {
        return new CopyRecoveryHost(session, new SessionLineSink(superseded.Add));
    }

    // ---- 6. A reset with a live run ------------------------------------------------------------------------------

    [Test("CopyRecoveryHost.AResetWithALiveRunRetiresItCountsItOnceAndTheLateReturnAppliesNothing")]
    private static void CopyRecoveryHostAResetWithALiveRunRetiresItCountsItOnceAndTheLateReturnAppliesNothing()
    {
        PresentationSession session = new PresentationSession();
        List<string> superseded = new List<string>();
        CopyRecoveryHost host = NewRecoveryHost(session, superseded);
        host.Recovery.WalkStarted(HostSim, 11uL, 0);
        Assert(host.Recovery.Update(HostSim, 20000) == CopyRecoveryAction.RequestStop, "The stop was asked before the reset.");
        session.Begin("reset");
        Assert(host.Recovery.LiveRuns == 0 && host.Recovery.RetiredRuns == 1, "The record is retired, not cleared.");
        Assert(session.Report().Contains("retiredNative:1"), "retiredNative counts the live run: " + session.Report());
        Assert(session.Dropped(CopyRecoveryHost.OwnerName) == 1, "The session ended one record.");
        session.Begin("reset");
        Assert(session.Report().Contains("retiredNative:1"), "A second reset does not count it again: " + session.Report());
        Assert(!host.ReleaseCollapsed(HostSim, 11uL, true, 30000), "The late return releases nothing collapsed.");
        Assert(host.Recovery.RetiredConfirmed == 1 && host.Recovery.RetiredRuns == 0, "It confirms its retired record.");
        Assert(host.Recovery.Update(HostSim, 30001) == CopyRecoveryAction.None && host.Recovery.Rebaselines == 0,
            "And applies nothing: no rebaseline.");
        Assert(superseded.Count == 0, "Nothing was collapsed.");
    }

    // ---- The route hold's collapse ---------------------------------------------------------------------------------

    [Test("CopyRecoveryHost.ARunningWalkHoldsAsBeforeAndAWaitingOneCollapsesBeforeTheNewLine")]
    private static void CopyRecoveryHostARunningWalkHoldsAsBeforeAndAWaitingOneCollapsesBeforeTheNewLine()
    {
        List<string> superseded = new List<string>();
        CopyRecoveryHost host = NewRecoveryHost(new PresentationSession(), superseded);
        List<string> held = new List<string>(new string[] { "1|A|5|900|0|0|0|10000", "2|E|5|900|s1", "3|E|5|900|s2" });
        host.Recovery.WalkStarted(HostSim, 11uL, 0);
        Assert(host.BeforeHold(HostSim, held) == 0 && held.Count == 3, "A running walk's backlog is held as it is.");
        host.Recovery.Update(HostSim, 20000); // the hold limit: StopRequested
        Assert(host.Waits(HostSim), "A copy asked to stop waits.");
        Assert(host.BeforeHold(HostSim, held) == 1 && held.Count == 2, "The superseded state line goes.");
        Assert(superseded.Count == 1 && superseded[0] == "2|E|5|900|s1", "It goes to the superseded sink (skip 7963).");
        held.Add("4|T|42|99|7|1|0");
        host.AfterHold(HostSim, held.Count);
        Assert(held[held.Count - 1] == "4|T|42|99|7|1|0", "The new line is still last.");
        Assert(host.Recovery.Report(20001, null).EndsWith(":3"), "The held count is noted: " + host.Recovery.Report(20001, null));
        Assert(host.Recovery.CollapsedTotal == 1, "The collapse is counted.");
    }

    [Test("CopyRecoveryHost.AConfirmedReturnReleasesCollapsedAnOrdinaryOneAsBefore")]
    private static void CopyRecoveryHostAConfirmedReturnReleasesCollapsedAnOrdinaryOneAsBefore()
    {
        List<string> superseded = new List<string>();
        CopyRecoveryHost host = NewRecoveryHost(new PresentationSession(), superseded);
        host.Recovery.WalkStarted(HostSim, 11uL, 0);
        Assert(!host.ReleaseCollapsed(HostSim, 11uL, true, 1000), "An ordinary end releases as before.");
        host.Recovery.WalkStarted(HostSim, 12uL, 2000);
        host.Recovery.WalkStarted(HostSim, 13uL, 2000);
        host.Recovery.Update(HostSim, 22000);
        Assert(!host.ReleaseCollapsed(HostSim, 12uL, false, 23000), "Another run is out: nothing goes yet.");
        Assert(host.ReleaseCollapsed(HostSim, 13uL, true, 24000), "The last return confirms the stop: released collapsed.");
        List<string> held = new List<string>(new string[] { "1|E|5|900|s1", "2|E|5|900|s2" });
        Assert(host.BeforeRelease(HostSim, held) == 1 && held.Count == 1 && held[0] == "2|E|5|900|s2", "The release keeps the latest.");
        Assert(host.Recovery.Update(HostSim, 24001) == CopyRecoveryAction.Rebaseline, "Placement and RebaselineApplied follow.");
        host.Recovery.RebaselineApplied(HostSim, 24002);
        host.Released(HostSim);
        Assert(host.Recovery.Update(HostSim, 24003) == CopyRecoveryAction.None, "Then nothing more.");
    }

    // ---- Faults: the notice and the clear --------------------------------------------------------------------------

    [Test("CopyRecoveryHost.EveryFaultIsNoticedAndClearsOnlyWhenTheRecoverySaysSo")]
    private static void CopyRecoveryHostEveryFaultIsNoticedAndClearsOnlyWhenTheRecoverySaysSo()
    {
        CopyRecoveryHost host = NewRecoveryHost(new PresentationSession(), new List<string>());
        RouteAttachmentOrder order = new RouteAttachmentOrder();
        order.Faulted = delegate (ulong owner) { host.Recovery.OwnerFaulted(owner, 0); };
        RouteAttachmentOrder.Run run = order.Begin(HostSim, 1)!;
        host.Recovery.WalkStarted(HostSim, 11uL, 0);
        order.Fault(HostSim);
        Assert(order.IsFaulted(HostSim) && !host.Recovery.FaultCleared(HostSim), "A fault with a run out stays.");
        Assert(host.Recovery.Update(HostSim, 100) == CopyRecoveryAction.None, "No rebaseline while the run is out.");
        order.Finish(run);
        Assert(host.ReleaseCollapsed(HostSim, 11uL, true, 200), "The return confirms: the rebaseline is owed.");
        Assert(!host.Recovery.FaultCleared(HostSim) && order.IsFaulted(HostSim), "Not before the rebaseline.");
        Assert(host.Recovery.Update(HostSim, 300) == CopyRecoveryAction.Rebaseline, "Rebaseline.");
        host.Recovery.RebaselineApplied(HostSim, 301);
        Assert(host.Recovery.FaultCleared(HostSim) && order.ClearFault(HostSim), "Now the mark clears.");
        Assert(!order.IsFaulted(HostSim) && !order.IsFenced(HostSim), "And the owner is no longer fenced.");
        Assert(!order.ClearFault(HostSim), "A second clear finds nothing.");

        order.RetireFence(HostSim + 1); // a reset's abandoned obligation faults through Fault as well
        Assert(host.Recovery.Update(HostSim + 1, 400) == CopyRecoveryAction.Rebaseline, "A retired fence owes a rebaseline too.");
        order.Faulted = delegate (ulong owner) { throw new InvalidOperationException("notice lost"); };
        order.Fault(HostSim + 2);
        Assert(order.IsFaulted(HostSim + 2), "A notice that throws does not undo the fault.");
    }

    // ---- The slot coordinator's admission with a collapsing hold ---------------------------------------------------

    private static class CollapsingReplayTestHost
    {
        private static readonly IDictionary sRouteHeldLines = new MissingKeyDictionary();
        private static readonly List<string> sRouteReleasedLines = new();
        private static long sRouteLinesHeld;
        private static long sRouteLinesDropped;
        internal static CopyRecoveryHost? Host;
        internal static long NowMs = long.MinValue; // long.MinValue: no fence check, as before the fence clock

        internal static void Reset()
        {
            sRouteHeldLines.Clear();
            sRouteReleasedLines.Clear();
            sRouteLinesHeld = 0;
            sRouteLinesDropped = 0;
            NowMs = long.MinValue;
        }

        internal static bool Holds(ulong owner) => sRouteHeldLines.Contains(owner);

        // The shell's replay consumed its released prefix.
        internal static string[] TakeReleased()
        {
            string[] work = sRouteReleasedLines.ToArray();
            sRouteReleasedLines.Clear();
            return work;
        }

        internal static string[] Held(ulong owner) => ((List<string>)sRouteHeldLines[owner]).ToArray();

        private static void ReleaseHeldLines(ulong owner)
        {
            if (sRouteHeldLines.Contains(owner))
            {
                var held = (List<string>)sRouteHeldLines[owner];
                sRouteHeldLines.Remove(owner);
                sRouteReleasedLines.AddRange(held);
            }
        }

        // As ServerHostMain.HoldForRoute: collapse first, then the cap, then the append.
        private static void HoldForRoute(ulong owner, string line)
        {
            if (!sRouteHeldLines.Contains(owner)) sRouteHeldLines[owner] = new List<string>();
            var held = (List<string>)sRouteHeldLines[owner];
            Host!.BeforeHold(owner, held, NowMs);
            if (held.Count >= 2000) { sRouteLinesDropped++; return; }
            held.Add(line);
            sRouteLinesHeld++;
            Host.AfterHold(owner, held.Count);
        }

        private static bool ReplayProp(string[] fields, string kind) => true;
    }

    [Test("CopyRecoveryHost.AHoldThatCollapsesIsStillAnAdmission")]
    private static void CopyRecoveryHostAHoldThatCollapsesIsStillAnAdmission()
    {
        CollapsingReplayTestHost.Reset();
        CopyRecoveryHost host = NewRecoveryHost(new PresentationSession(), new List<string>());
        CollapsingReplayTestHost.Host = host;
        var replay = new RouteSlotReplay(typeof(CollapsingReplayTestHost));
        Assert(replay.Hold(42, "1|E|5|900|s1") && replay.Hold(42, "2|E|5|900|s2"), "A running walk holds both.");
        host.Recovery.WalkStarted(42, 11uL, 0);
        host.Recovery.Update(42, 20000);
        Assert(replay.Hold(42, "3|T|42|99|7|1|0"), "A slot line held while the backlog collapses is admitted.");
        Assert(CollapsingReplayTestHost.Held(42).SequenceEqual(new[] { "2|E|5|900|s2", "3|T|42|99|7|1|0" }),
            "The superseded line went, the slot line is last: " + string.Join(" ", CollapsingReplayTestHost.Held(42)));
    }
}
