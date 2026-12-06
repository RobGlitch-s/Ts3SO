using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Leak C: a driver whose server machine finished, by any state, is not re-entered by the clients' resync or rebuild.
/// Before, the server rang Xe only for states on an exit-name list, and the shower's "Exit Working" (663034432) and
/// "Exit Broken" (875006248) were not on it: client 2's Pablo kept 7a215abaa40ef187 across scenarios in suites
/// 20261205-204954 and 20261205-234018. Now the engine's liveness (DriverLiveness.Finished) decides, and the list is gone.
/// </summary>
internal static partial class Program
{
    [Test("LeakC.ADriverFinishedByAnyStateIsNotReentered")]
    private static void LeakCADriverFinishedByAnyStateIsNotReentered()
    {
        const uint actor = 84696423u; // "x"
        // Exit Working, Exit Broken, Loop Shower, and a state no list would name.
        foreach (uint lastState in new[] { 663034432u, 875006248u, 384855767u, 12345u })
        {
            // The server's machine went idle in that state, the Sim moved on: no work pending, not owned, no layer.
            Assert(DriverLiveness.Finished(true, 1, false, false), "the server reads it finished, whatever its last state");

            var states = new ReplayStateCache();
            var setup = new ReplaySetupCache();
            const uint shower = 548569918u;
            const uint standing = 545011936u;
            states.Set(shower, actor, lastState);
            states.Set(standing, actor, 2083806798u);

            // Xe|shower|lastState, as the recorder rings it once the rule says finished.
            uint exitActor;
            states.Exit(shower, out exitActor);
            Assert(states.IsExited(shower), "the finished driver is not current, state " + lastState);
            Assert(!states.IsExited(standing), "the Sim's current machine stays current");

            List<string> showerLines = ReplayDriverRecovery.Lines(shower, "0|A|548569918|1|2|0|8800414904521519495|-2", setup, states, null);
            Assert(!showerLines.Exists(l => l != null && l.Contains("|E|")), "no E for the finished driver, state " + lastState);
            List<string> standingLines = ReplayDriverRecovery.Lines(standing, "0|A|545011936|1|2|0|4930488185183241399|-2", setup, states, null);
            Assert(standingLines.Contains("0|E|545011936|84696423|2083806798"), "the current driver is entered at its last state");
        }
    }

    // Suite 7 dj-booth (run 20261206-021809): the DJ turntable machine loops under DoPlay with nothing pending, in no
    // posture chain, so the rule read it finished, rang Xe and dropped it from the server's compare row and a joiner's
    // history while the clients kept playing it. A machine whose acquiring interaction still runs is in use.
    [Test("LeakC.AMachineIsInUseWhileItsInteractionRuns")]
    private static void LeakCAMachineIsInUseWhileItsInteractionRuns()
    {
        Assert(!DriverLiveness.Finished(true, 1, true, false), "owned (its interaction runs): not finished with nothing pending");
        Assert(DriverLiveness.Finished(true, 1, false, false), "its interaction ended: finished, as for leak C's shower");

        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        int acquire = sacs.IndexOf("public uint AcquireDriver(bool allowYeld", StringComparison.Ordinal);
        int stored = sacs.IndexOf("sDrivers[handle] = driver;", acquire, StringComparison.Ordinal);
        int noted = sacs.IndexOf("driver.Interaction = RunningInteractionOf(driver.Host);", acquire, StringComparison.Ordinal);
        Assert(acquire > 0 && noted > acquire && stored > noted, "the server notes the host's running interaction at acquire");

        int check = sacs.IndexOf("private static void CheckDriverOwnership(", StringComparison.Ordinal);
        int end = sacs.IndexOf("private static object RunningInteractionOf(", check, StringComparison.Ordinal);
        Assert(check > 0 && end > check, "CheckDriverOwnership found");
        string body = sacs.Substring(check, end - check);
        Assert(body.Contains("driver.Interaction == RunningInteractionOf(driver.Host)", StringComparison.Ordinal)
            && body.Contains("owned = true;", StringComparison.Ordinal),
            "owned (never a layer) while the acquiring interaction is the host's running one");
    }

    // Suite 7 (run 20261206-021809): shower, sleep-bed and phone-standing compared "! machines" with the finished machine
    // (shower 7a215abaa40ef187:663034432, phone 8c544a4837c2f1ef) dead on the server and its replayed copy alive on every
    // client. The client's row now reads the server's Xe and applies the server's rule.
    [Test("LeakC.AClientListsACopyOfAFinishedMachineByTheServersRule")]
    private static void LeakCAClientListsACopyOfAFinishedMachineByTheServersRule()
    {
        var states = new ReplayStateCache();
        states.Set(548569918u, 84696423u, 663034432u);
        uint exitActor;
        states.Exit(548569918u, out exitActor);
        Assert(states.IsExited(548569918u), "Xe marks the server driver on the client");

        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        int body = sacs.IndexOf("internal static List<string> ActorMachines(ulong actor, Dictionary<uint, bool> exitedCopies)", StringComparison.Ordinal);
        Assert(body > 0, "ActorMachines takes the client's exited copies");
        string rows = sacs.Substring(body, 2200);
        Assert(rows.Contains("bool exited = entry.Value.Exited || (exitedCopies != null && exitedCopies.ContainsKey(entry.Key));", StringComparison.Ordinal)
            && rows.Contains("if (alive && exited)", StringComparison.Ordinal) && rows.Contains("alive = ownedLayer;", StringComparison.Ordinal),
            "one rule for both sides: an exited machine is alive only while it holds a layer of its Sim");

        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(main.Contains("SacsRecorder.ActorMachines(actorId, sCurrentRole == \"server\" ? null : ExitedReplayCopies())", StringComparison.Ordinal)
            && main.Contains("if (pair.Value != 0u && sReplayStates.IsExited(pair.Key))", StringComparison.Ordinal),
            "the client passes the local copies of the drivers the server rang Xe for");
    }

    [Test("LeakC.LivenessReplacesTheExitNameList")]
    private static void LeakCLivenessReplacesTheExitNameList()
    {
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        Assert(!sacs.Contains("AddExitState", StringComparison.Ordinal) && !sacs.Contains("IsExitState", StringComparison.Ordinal)
            && !sacs.Contains("PendingExit", StringComparison.Ordinal),
            "no exit-state name list: completion is the engine's");

        int mark = sacs.IndexOf("private static void MarkIfFinished(uint handle, Driver driver)", StringComparison.Ordinal);
        Assert(mark >= 0, "one place marks a driver finished");
        string markBody = sacs.Substring(mark, 900);
        Assert(markBody.Contains("DriverFinished(handle, driver)", StringComparison.Ordinal)
            && markBody.Contains("Ring(\"Xe|\"", StringComparison.Ordinal)
            && markBody.Contains("TrackLocal", StringComparison.Ordinal),
            "the server rings Xe when the liveness rule says finished; a client never marks its copies");
        Assert(sacs.Contains("return DriverLiveness.Finished(queueValid, noPending, owned, ownedLayer);", StringComparison.Ordinal),
            "the recorder asks the tested rule");
        Assert(sacs.Contains("if (leaderType == 11u)", StringComparison.Ordinal)
            && sacs.Contains("MarkIfFinished(driverHandle, driver);", StringComparison.Ordinal),
            "the machine's idle is checked at once");

        string main = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(main.Contains("SacsRecorder.LivenessTick();", StringComparison.Ordinal), "the server sweeps drivers each update");
        Assert(main.Contains("if (exitActor != 0u && exitState != 0u && lastState != exitState)", StringComparison.Ordinal),
            "an Xe with no last state enters nothing on the copy");
    }
}
