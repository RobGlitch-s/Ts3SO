using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// Piece 4's resync (and the faulted-copy rebuild) re-enter a Sim's drivers at their last state only while the
/// server still runs them. A driver whose server machine left for its exit state (the Xe line) is not current: it
/// gets no re-acquire and no E, so the copy is never given a machine the server no longer runs (client 2's Pablo,
/// suite 20261205-204954: 7a215abaa40ef187:663034432 kept from two-chairs on).
/// </summary>
internal static partial class Program
{
    [Test("ResyncCurrentDriver.ExitedDriverIsLeftOut")]
    private static void ResyncCurrentDriverExitedDriverIsLeftOut()
    {
        var states = new ReplayStateCache();
        var setup = new ReplaySetupCache();
        const uint standing = 548569918u; // the Sim's machine the server left behind
        const uint chair = 545011936u;    // the machine the server's Sim is in now
        states.Set(standing, 84696423u, 663034432u);
        states.Set(chair, 84696423u, 3948043036u);

        uint actor;
        uint was = states.Exit(standing, out actor);
        Assert(was == 663034432u && actor == 84696423u, "Xe returns the state the client last had for the driver, and its actor");

        Assert(states.IsExited(standing), "the exited driver is not current: the resync leaves it out");
        Assert(!states.IsExited(chair), "the driver the server's Sim is in stays current");

        List<string> standingLines = ReplayDriverRecovery.Lines(standing, "0|A|548569918|1|2|0|8800414904521519495|-2", setup, states, null);
        Assert(!standingLines.Exists(l => l != null && l.Contains("|E|")), "no E for the exited driver even on a re-resolve");
        List<string> chairLines = ReplayDriverRecovery.Lines(chair, "0|A|545011936|1|2|0|4930488185183241399|-2", setup, states, null);
        Assert(chairLines.Contains("0|E|545011936|84696423|3948043036"), "the current driver is entered at its last state");
    }

    [Test("ResyncCurrentDriver.NewStateMakesItCurrentAgain")]
    private static void ResyncCurrentDriverNewStateMakesItCurrentAgain()
    {
        var states = new ReplayStateCache();
        states.Set(7u, 1u, 10u);
        states.Exit(7u, out uint _);
        states.Set(7u, 1u, 11u);
        Assert(!states.IsExited(7u) && states.TryGet(7u, out uint _, out uint state) && state == 11u,
            "a state the stream gives the driver after its exit makes it current again");

        states.Exit(7u, out uint _);
        states.Forget(7u);
        Assert(!states.IsExited(7u), "a release (Forget) clears the exit mark with the rest");
        Assert(states.Exit(8u, out uint noActor) == 0u && noActor == 0u && states.IsExited(8u),
            "an exit for a driver with no state known: marked, nothing to leave");
    }
}
