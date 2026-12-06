using SimsOnline.Handlers;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("SnapshotAutonomyBatch.PresentationOnlyResetKeepsSimulationGuardsUntilFreshJoin")]
    private static void NativeSnapshotGuardResetScope()
    {
        Assert(!SnapshotAutonomyBatch.ReleasesForReset(new[] { "SACS_RECORDER", "corr", "presentation-reset" }),
            "A presentation-only reset cannot invalidate a live controller's acknowledged simulation guard.");
        Assert(!SnapshotAutonomyBatch.ReleasesForReset(new[] { "SACS_RECORDER", "corr", "presentation-load", "keep" }),
            "A renderer hot-reload cannot release the live simulation's guard.");
        Assert(SnapshotAutonomyBatch.ReleasesForReset(new[] { "SACS_RECORDER", "corr", "presentation-reset", SnapshotAutonomyBatch.JoinReset }),
            "The fresh public JoinSession must relinquish the previous controller's native increments.");
    }

    [Test("SnapshotAutonomyBatch.NativeDeferredPositionWaitsForMatchingMaterialization")]
    private static void SnapshotAutonomyPendingPositionFences()
    {
        const ulong description = 555;
        var ready = SnapshotAutonomyBatch.PendingAction.Apply;
        var drop = SnapshotAutonomyBatch.PendingAction.Discard;
        Assert(SnapshotAutonomyBatch.PendingBaseline(17, true, false, description, 0) == SnapshotAutonomyBatch.PendingAction.Wait,
            "When a full alias table is being re-sent, an absent mapping cannot resolve the server id against a different local Sim.");
        Assert(SnapshotAutonomyBatch.PendingBaseline(18, true, false, description, description) == ready,
            "The unchanged restored alias can resolve on its next native pump tick without any public spawn.");
        Assert(SnapshotAutonomyBatch.PendingBaseline(19, false, false, description, description) == drop
            && SnapshotAutonomyBatch.PendingBaseline(19, true, true, description, description) == drop
            && SnapshotAutonomyBatch.PendingBaseline(19, true, false, description, 777) == drop
            && SnapshotAutonomyBatch.PendingBaseline(241, true, false, description, description) == drop,
            "Session/binding change, native ownership, replacement and expiration must discard stale work.");
        List<string> native = new();
        bool present = false;
        char Suppress(ulong id) { native.Add(present ? "guard" : "missing"); return present ? 'A' : 'M'; }
        void Position(ulong id) => native.Add("position");
        Assert(!SnapshotAutonomyBatch.ApplyAfterGuard(7, Suppress, Position), "A missing actor cannot receive a baseline.");
        present = true; // native lot load, with no server spawn or new snapshot
        Assert(SnapshotAutonomyBatch.ApplyAfterGuard(7, Suppress, Position)
            && native.SequenceEqual(new[] { "missing", "guard", "position" }),
            "A pending native tick must establish the guard before applying the retained position.");
        string[] Valid(string tail) => new[] { "BASELINE_GUARDED_POSITIONS", "correlation", tail };
        Assert(SnapshotAutonomyBatch.TryPositions("client", Valid("5:1:2:3;6:-4:5:6"), out var positions)
            && positions.Length == 2 && positions[0].Id == 5 && positions[1].X == -4,
            "Guarded positions use the original native XYZ order.");
        foreach (string invalid in new[] { "5:1:2:3;5:7:8:9", "5:0:0:NaN", "0:1:2:3", "9:1:Infinity:3", "1:0:0:0;" })
            Assert(!SnapshotAutonomyBatch.TryPositions("client", Valid(invalid), out _), "Rejected malformed guarded position batch.");
        Assert(!SnapshotAutonomyBatch.TryPositions("server", Valid("5:1:2:3"), out _), "Wrong native role cannot submit pending positions.");
    }

    [Test("SnapshotAutonomyBatch.NativeRejectsWrongRoleAndMalformedInputsBeforeAnyWrite")]
    private static void SnapshotAutonomyRejectsWrongRoleAndMalformedInputsBeforeAnyWrite()
    {
        int writes = 0;
        char Suppress(ulong id) { writes++; return 'A'; }
        string[] Parts(string ids) => new[] { SnapshotAutonomyBatch.Command, "correlation", ids };
        foreach (string role in new[] { "server", "", "Client" })
        {
            Assert(!SnapshotAutonomyBatch.TrySuppress(role, Parts("1,2"), Suppress, out _), role);
        }
        foreach (string invalid in new[] { "", "1,", ",1", "1,2,0", "1,01", "1,2,,3", "1,+2", "1, 2",
            "1,2\0", "1,18446744073709551616", string.Join(",", Enumerable.Range(1, 17)) })
        {
            Assert(!SnapshotAutonomyBatch.TrySuppress("client", Parts(invalid), Suppress, out _), invalid);
        }
        Assert(!SnapshotAutonomyBatch.TrySuppress("client", Parts("1").Append("0").ToArray(), Suppress, out _),
            "A release flag is invalid even for a client.");
        Assert(writes == 0, "Validation completes before touching the first Sim.");
    }

    [Test("SnapshotAutonomyBatch.NativeIsolatesEachResultWithinTheBound")]
    private static void SnapshotAutonomyIsolatesEachResultWithinTheBound()
    {
        ulong[] ids = Enumerable.Range(1, SnapshotAutonomyBatch.MaxIds - 1).Select(i => (ulong)i)
            .Append(ulong.MaxValue).ToArray();
        List<ulong> observed = new();
        char Suppress(ulong id)
        {
            observed.Add(id);
            return id switch
            {
                2 => 'M', 3 => throw new InvalidOperationException(), 4 => 'F', _ => 'A'
            };
        }
        bool completed = SnapshotAutonomyBatch.TrySuppress("client",
            new[] { SnapshotAutonomyBatch.Command, "correlation", string.Join(",", ids) }, Suppress, out string statuses);
        Assert(completed && statuses == "AMFF" + new string('A', ids.Length - 4),
            "Missing Sims and exceptions keep their row without blocking the rest of the batch.");
        Assert(observed.SequenceEqual(ids), "Suppressions execute in the serialized order with no duplicate call.");
    }
}
