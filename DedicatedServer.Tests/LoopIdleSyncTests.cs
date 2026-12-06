using System.Text.RegularExpressions;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("LoopIdleSync.MethodSwapGuardsCopyLoopIdle")]
    private static void LoopIdleSyncMethodSwapGuardsCopyLoopIdle()
    {
        string modRoot = Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod");
        string methodSwap = File.ReadAllText(Path.Combine(modRoot, "MethodSwap.cs"));
        string initializer = File.ReadAllText(Path.Combine(modRoot, "Initializer.cs"));
        string packageBuilder = File.ReadAllText(Path.Combine(modRoot, "Sims3PackageBuilder.cs"));

        // Sim.LoopIdle must be swapped via instance-shaped Stub/Hook methods, keeping server/same-task/sync/non-copy Sims untouched.
        Assert(methodSwap.Contains("public sealed class LoopIdleShape", StringComparison.Ordinal)
            && methodSwap.Contains("private static string InstallLoopIdle()", StringComparison.Ordinal)
            && methodSwap.Contains("typeof(Sim).GetMethod(\"LoopIdle\", flags, null, Type.EmptyTypes, null)", StringComparison.Ordinal),
            "MethodSwap swaps instance method Sim.LoopIdle with matching LoopIdleShape Stub/Hook.");

        Assert(methodSwap.Contains("internal static bool ShouldSkipLoopIdleDecision(", StringComparison.Ordinal)
            && methodSwap.Contains("private static bool ShouldSkipLoopIdle(Sim sim)", StringComparison.Ordinal)
            && methodSwap.Contains("ServerHostMain.IsServerRole", StringComparison.Ordinal)
            && methodSwap.Contains("sim.SynchronizationTarget != null", StringComparison.Ordinal)
            && methodSwap.Contains("Sims3.SimIFace.Simulator.CurrentTask == sim.ObjectId", StringComparison.Ordinal)
            && methodSwap.Contains("IsPuppet(sim.ObjectId.Value)", StringComparison.Ordinal)
            && methodSwap.Contains("Sim.ActiveActor", StringComparison.Ordinal),
            "LoopIdle guard skips only off-task client presenter-owned copies without a sync target (leaving server, own-task, sync-pair, and local player Sims untouched).");

        Assert(methodSwap.Contains("LoopIdleCalls++;", StringComparison.Ordinal)
            && methodSwap.Contains("LoopIdleSkips++;", StringComparison.Ordinal)
            && methodSwap.Contains("LoopIdleLast = sim.ObjectId.Value;", StringComparison.Ordinal)
            && methodSwap.Contains("MotionWatch.Note(LoopIdleLast", StringComparison.Ordinal),
            "LoopIdle hook records counters and MotionWatch notes when skipping.");

        Assert(initializer.Contains("protected static bool kLoopIdleSwap = false;", StringComparison.Ordinal)
            && initializer.Contains("public static bool LoopIdleSwapWanted", StringComparison.Ordinal)
            && packageBuilder.Contains("SIMSONLINE_LOOPIDLE_SWAP", StringComparison.Ordinal)
            && packageBuilder.Contains("<kLoopIdleSwap value=\\\"True\\\" />", StringComparison.Ordinal),
            "LoopIdle swap is wired through Initializer.kLoopIdleSwap and enabled by default in Sims3PackageBuilder unless SIMSONLINE_LOOPIDLE_SWAP=0.");

        // Zero silent catch blocks in MethodSwap.cs.
        int hookStart = methodSwap.IndexOf("public void Hook()", StringComparison.Ordinal);
        int isPuppetStart = methodSwap.IndexOf("internal static bool IsPuppet(ulong simId)", StringComparison.Ordinal);
        Assert(hookStart >= 0 && isPuppetStart > hookStart, "MethodSwap Hook and IsPuppet sections must exist.");
        Assert(!Regex.IsMatch(methodSwap, @"catch\s*(?:\([^)]*\))?\s*\{\s*\}", RegexOptions.CultureInvariant),
            "MethodSwap.cs must contain zero empty catch blocks.");
        Assert(methodSwap.Substring(hookStart, isPuppetStart - hookStart).Contains("SwallowedErrors.Note();", StringComparison.Ordinal)
            && methodSwap.Substring(isPuppetStart).Contains("SwallowedErrors.Note();", StringComparison.Ordinal),
            "LoopIdle hook and IsPuppet reflection catches must record SwallowedErrors.Note().");
    }

    [Test("LoopIdleSync.WalkCopyPushAndGoalWaitContracts")]
    private static void LoopIdleSyncWalkCopyPushAndGoalWaitContracts()
    {
        string modRoot = Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod");
        string walks = File.ReadAllText(Path.Combine(modRoot, "Presentation", "Walks.cs"));

        // c0797c1d + copy walks run off-task with push-off, goal-wait-off, avoidance-off, and obstacle-ignore guards.
        Assert(walks.Contains("route.ExecutionFromNonSimTaskIsSafe = true;", StringComparison.Ordinal),
            "Copy routes mark ExecutionFromNonSimTaskIsSafe so presentation-task DoRoute runs on copies.");
        Assert(walks.Contains("sim.SimRoutingComponent.DisallowBeingPushed = on && PuppetPushOff;", StringComparison.Ordinal)
            && walks.Contains("sim.SimRoutingComponent.ShouldIgnoreAllObstacles = true;", StringComparison.Ordinal),
            "ConfigurePuppetRoute keeps c0797c1d DisallowBeingPushed and ShouldIgnoreAllObstacles.");
        Assert(walks.Contains("KeepCopyFromWaitingAtItsGoal(", StringComparison.Ordinal)
            && walks.Contains("steering.DestinationObstructedEnabled = false;", StringComparison.Ordinal)
            && walks.Contains("steering.AvoidanceEnabled = false;", StringComparison.Ordinal),
            "Walks clears DestinationObstructedEnabled and AvoidanceEnabled on active copy legs.");

        int trackStepAt = walks.IndexOf("private static void TrackStep(ulong id, long now", StringComparison.Ordinal);
        int trackDrainAt = walks.IndexOf("private static void TrackDrain(", trackStepAt, StringComparison.Ordinal);
        Assert(trackStepAt >= 0 && trackDrainAt > trackStepAt, "Walks.TrackStep must exist.");
        string trackStepBody = walks.Substring(trackStepAt, trackDrainAt - trackStepAt);
        Assert(trackStepBody.Contains("PresentationApi.LocalContext = \"walk track\";", StringComparison.Ordinal)
            && trackStepBody.Contains("finally", StringComparison.Ordinal)
            && trackStepBody.Contains("PresentationApi.LocalContext = context;", StringComparison.Ordinal),
            "TrackStep restores PresentationApi.LocalContext inside a finally block.");
    }

    [Test("LoopIdleSync.CopyReconcileTailAndDoublePlaceContracts")]
    private static void LoopIdleSyncCopyReconcileTailAndDoublePlaceContracts()
    {
        List<string> lines = new List<string>();
        CopyReconcile reconcile = new CopyReconcile();
        reconcile.Limits = new ReconcileLimits
        {
            TailWindowMs = 1000L,
            TailMinM = 0.3,
            DoublePlaceMs = 1000L,
            SnapM = 1.0,
        };
        reconcile.Watch(null!, delegate(ulong sim, string line) { lines.Add(sim + ":" + line); });

        ServerView server = new ServerView
        {
            Sim = 101uL,
            Bound = true,
            X = 10.0,
            Z = 10.0,
            ForwardX = 0.0,
            ForwardZ = 1.0,
            Walking = false,
            PzStamp = 10000000L,
            StreamStamp = 10000000L,
        };
        CopyView copy = new CopyView
        {
            Exists = true,
            X = 10.0,
            Z = 10.0,
            ForwardX = 0.0,
            ForwardZ = 1.0,
            ClientWalk = true,
            Routing = true,
        };

        reconcile.Observe(server, copy, 10000000L, 1L);
        copy.ClientWalk = false;
        copy.Routing = false;
        reconcile.Observe(server, copy, 10000033L, 2L);

        // Native drift after walk end triggers a piece-6 tail flag once summed motion crosses TailMinM.
        copy.X = 10.45;
        reconcile.Observe(server, copy, 10000100L, 3L);
        Assert(lines.Any(l => l.Contains("reconcile tail ", StringComparison.Ordinal)),
            "Walk-end native drift over TailMinM within TailWindowMs flags reconcile tail.");

        // Double-place flags a reconcile placement closely following a non-reconcile placement.
        lines.Clear();
        copy.PlacedM = 1.25;
        copy.PlaceContext = "walk track";
        reconcile.Observe(server, copy, 10000200L, 4L);
        copy.PlacedM = 1.15;
        copy.PlaceContext = "reconcile place";
        reconcile.Observe(server, copy, 10000400L, 5L);

        Assert(lines.Any(l => l.Contains("reconcile double-place walk-track:1.25m then reconcile-place:1.15m", StringComparison.Ordinal)),
            "Two placements within DoublePlaceMs including a reconcile rung must flag reconcile double-place.");
        Assert(CopyReconcile.SnapContext("walk end snap") == "walk-end"
            && CopyReconcile.SnapContext("mirror Pz") == "mirror-pz"
            && CopyReconcile.SnapContext("mirror posture snap") == "posture-snap"
            && CopyReconcile.SnapContext("walk track") == "walk-track"
            && CopyReconcile.PieceOf("tail") == "6"
            && CopyReconcile.PieceOf("double-place") == "6",
            "CopyReconcile SnapContext and PieceOf map piece-6 walk sync tokens cleanly.");
    }

    [Test("LoopIdleSync.WalkTrackPortalSkipAndInfinityGuards")]
    private static void LoopIdleSyncWalkTrackPortalSkipAndInfinityGuards()
    {
        WalkTrackBuffer buffer = new WalkTrackBuffer();
        Assert(buffer.StartWalk(1000L, 350f, float.PositiveInfinity, 0f) == WalkTrackStart.Pruned && buffer.Count == 0,
            "StartWalk prunes and does not seed non-finite coordinates.");
        Assert(buffer.Add(1000L, 0f, 0f) == WalkTrackAdd.Added, "Seed valid point.");
        Assert(buffer.Add(1250L, 0.45f, 0f) == WalkTrackAdd.Added, "Second valid point.");

        WalkTrackStep climbSkip = WalkTrack.Decide(true, false, true, buffer, 1500L, 350f, 0.1f, 0f, true, 0.1f, 0f, 0.18f, 3f);
        Assert(climbSkip.Action == WalkTrackAction.Skip,
            "Stair/portal climbing skips tracker moves so native stair clips stay untouched.");

        WalkTrackStep infCopy = WalkTrack.Decide(true, false, false, buffer, 1500L, 350f, float.NegativeInfinity, 0f, false, 0f, 0f, 0.18f, 3f);
        Assert(infCopy.Action == WalkTrackAction.NoData,
            "Non-finite copy coordinates return NoData cleanly.");

        WalkTrackStep infPrev = WalkTrack.Decide(true, false, false, buffer, 1500L, 350f, 0.0f, 0f, true, float.PositiveInfinity, 0f, 0.18f, 3f);
        Assert(infPrev.Action == WalkTrackAction.Move && infPrev.Step <= 0.18f + 1e-5f,
            "Non-finite previous coordinates fall back to current copy position.");
    }
}
