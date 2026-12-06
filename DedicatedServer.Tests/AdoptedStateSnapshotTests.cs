using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static uint[] NativeStateWords(params (uint Actor, uint State)[] actors)
    {
        uint[] words = new uint[actors.Length * AdoptedStateSnapshot.Stride];
        for (int i = 0; i < actors.Length; i++)
        {
            words[18 * i] = actors[i].Actor;
            words[18 * i + 1] = 100; // walker present
            words[18 * i + 2] = 200; // current node present
            words[18 * i + 3] = actors[i].State;
        }
        return words;
    }

    [Test("AdoptedStateSnapshot.RestoresUnknownActorsAcrossMachines")]
    private static void AdoptedStateSnapshotRestoresUnknownActors()
    {
        Dictionary<uint, ulong> bound = new() { { 9, 1001 }, { 11, 1002 } };
        uint[] words = NativeStateWords((9, 2083806798), (11, 12345));
        Assert(AdoptedStateSnapshot.Lines(7, bound, Array.Empty<ulong>(), AdoptedStateSnapshot.Marker | 2, words)
            .SequenceEqual(new[] { "E|7|9|2083806798", "E|7|11|12345" }),
            "An adopted native driver has no managed E/R, but its actual per-actor graph states initialize the copy without clip heuristics.");
    }

    [Test("AdoptedStateSnapshot.PreservesRecordedPathsAndRejectsForeignActors")]
    private static void AdoptedStateSnapshotPreservesPaths()
    {
        uint[] words = NativeStateWords((9, 99), (11, 77));
        Assert(AdoptedStateSnapshot.Lines(7, new Dictionary<uint, ulong> { { 9, 1001 } }, new ulong[] { 1001 },
            AdoptedStateSnapshot.Marker | 2, words).Count == 0,
            "A recorded path or an unbound walker never gets an invented native entry appended.");
    }

    [Test("AdoptedStateSnapshot.UnavailableOrIncompleteSnapshotsAreNotStates")]
    private static void AdoptedStateSnapshotUnavailable()
    {
        Dictionary<uint, ulong> bound = new() { { 9, 1001 } };
        uint[] valid = NativeStateWords((9, 99));
        foreach (int read in new[] { -4, -2, AdoptedStateSnapshot.Marker | 2, AdoptedStateSnapshot.Marker | 65 })
            Assert(AdoptedStateSnapshot.Lines(7, bound, Array.Empty<ulong>(), read, valid).Count == 0,
                "Unsupported, failed or malformed native reads must never become EnterState hashes.");
        foreach (int missing in new[] { 1, 2, 3 })
        {
            uint[] empty = (uint[])valid.Clone();
            empty[missing] = 0;
            Assert(AdoptedStateSnapshot.Lines(7, bound, Array.Empty<ulong>(), AdoptedStateSnapshot.Marker | 1, empty).Count == 0,
                "Absent walker/current node/hash is not a valid state.");
        }
    }

    [Test("AdoptedStateSnapshot.FrozenHistoryCapturesNativeStateAfterSetup")]
    private static void AdoptedStateSnapshotRecorderContract()
    {
        string source = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        int snapshot = source.IndexOf("List<string> all = DriverIntroduction.Snapshot(", StringComparison.Ordinal);
        int native = source.IndexOf("all.AddRange(AdoptedCurrentStates(handle, driver));", StringComparison.Ordinal);
        Assert(snapshot >= 0 && native > snapshot, "Native initial entries belong after recorded actors and parameters.");
        Assert(source.Contains("driver.LastStates.Keys, read, words", StringComparison.Ordinal),
            "The boundary only fills states whose managed history is absent.");
    }
}
