using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// (b') for the walk-pace hold (suite 20261205-204954, shower): the controller no longer holds the stream behind a
/// lifecycle control, so a Sim's visible state (APPLY_SIM_STATE) can reach the mod before or after the Sim's spawn
/// (the server itself sent one before its spawn: 10.857 against 11.248). A state for a Sim not here yet waits in
/// ParkedSimStates and is applied when the spawn lands; it never waits on a timer and never leaks.
/// </summary>
internal static partial class Program
{
    private const ulong ParkedSim = 18031288058612545888uL;
    private const string ParkedEntry = "18031288058612545888:50,50,50,50,50,50:-";

    [Test("ParkedSimState.AStateBeforeItsSpawnAppliesWhenTheSpawnLands")]
    private static void ParkedSimStateAStateBeforeItsSpawnAppliesWhenTheSpawnLands()
    {
        var parked = new ParkedSimStates();
        Assert(!parked.Park(ParkedSim, ParkedEntry), "The state arrives first and waits (no 'Sim not found').");
        Assert(parked.Park(ParkedSim, ParkedEntry + "x"), "A newer state for the same Sim replaces it: each is the whole state.");
        Assert(parked.Count == 1, "One waits per Sim.");
        Assert(parked.Release(ParkedSim) == ParkedEntry + "x", "The spawn lands: the newest state is applied.");
        Assert(parked.Count == 0 && parked.Release(ParkedSim) == null, "Nothing is left, and nothing applies twice.");
        Assert(parked.Describe() == "parkedStates=now:0/parked:2/superseded:1/released:1/dropped:0", parked.Describe());
    }

    [Test("ParkedSimState.AStateAfterItsSpawnIsNeverParked")]
    private static void ParkedSimStateAStateAfterItsSpawnIsNeverParked()
    {
        // The handler parks only when the Sim is not found; after its spawn the Sim is found and the state applies at
        // once. The spawn's release finds nothing to apply then.
        var parked = new ParkedSimStates();
        Assert(parked.Release(ParkedSim) == null, "A spawn with no state waiting applies nothing.");
        Assert(parked.Count == 0 && parked.Describe() == "parkedStates=now:0/parked:0/superseded:0/released:0/dropped:0", parked.Describe());
    }

    [Test("ParkedSimState.ASimThatLeavesWithoutASpawnIsDroppedNotLeaked")]
    private static void ParkedSimStateASimThatLeavesWithoutASpawnIsDroppedNotLeaked()
    {
        var parked = new ParkedSimStates();
        parked.Park(ParkedSim, ParkedEntry);
        Assert(parked.Drop(ParkedSim) && parked.Count == 0, "Its stream leave (Sl) or despawn drops the parked state.");
        Assert(parked.Release(ParkedSim) == null, "A spawn after that applies nothing old.");
        Assert(!parked.Drop(ParkedSim), "A second leave finds nothing.");

        var session = new PresentationSession();
        var reset = new ParkedSimStates();
        session.Register(reset);
        reset.Park(ParkedSim, ParkedEntry);
        reset.Park(ParkedSim + 1, ParkedEntry);
        session.Begin("reset");
        Assert(reset.Count == 0 && reset.Describe().EndsWith("/dropped:2"), "A presentation reset drops every parked state: " + reset.Describe());
    }
}
