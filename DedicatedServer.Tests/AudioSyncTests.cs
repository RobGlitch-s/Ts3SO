using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("AudioSync.DuplicateHistoryStartSuppressesReplayAndPreservesLocalOwnership")]
    private static void AudioSyncDuplicateHistoryStartSuppressesReplayAndPreservesLocalOwnership()
    {
        Dictionary<uint, uint> mirrored = new();
        ClientAudioState client = new ClientAudioState(mirrored);

        // Looping object sound (o), flagged object sound (w), sound array (a), and point sound (t).
        string[] oStart = "0|Au|100|o|919|74657374|1".Split('|');
        string[] wStart = "0|Au|100|w|920|776176|2".Split('|');
        string[] aStart = "0|Au|200|a|921|646a|200~6331;201~6332".Split('|');
        string[] tStart = "0|Au|0|t|922|1.5|2.5|3.5|706f696e74".Split('|');

        Assert(client.PlanStart(0, oStart, out _, out _, out _) == AudioStartDecision.StartFresh, "Initial o start runs.");
        client.RecordStarted(0, oStart, 5001u);

        Assert(client.PlanStart(0, wStart, out _, out _, out _) == AudioStartDecision.StartFresh, "Initial w start runs.");
        client.RecordStarted(0, wStart, 5002u);

        Assert(client.PlanStart(0, aStart, out _, out _, out _) == AudioStartDecision.StartFresh, "Initial a start runs.");
        client.RecordStarted(0, aStart, 5003u);

        Assert(client.PlanStart(0, tStart, out _, out _, out _) == AudioStartDecision.StartFresh, "Initial t start runs.");
        client.RecordStarted(0, tStart, 5004u);

        // repeated history snapshots re-emit 0|Au|... for the same server handles.
        Assert(client.PlanStart(0, oStart, out uint existingLocal, out _, out _) == AudioStartDecision.SuppressDuplicate && existingLocal == 5001u,
            "Repeated 0|Au|...|o must be suppressed without losing the original local handle.");
        Assert(client.PlanStart(0, wStart, out existingLocal, out _, out _) == AudioStartDecision.SuppressDuplicate && existingLocal == 5002u,
            "Repeated 0|Au|...|w must be suppressed.");
        Assert(client.PlanStart(0, aStart, out existingLocal, out _, out _) == AudioStartDecision.SuppressDuplicate && existingLocal == 5003u,
            "Repeated 0|Au|...|a must be suppressed.");
        Assert(client.PlanStart(0, tStart, out existingLocal, out _, out _) == AudioStartDecision.SuppressDuplicate && existingLocal == 5004u,
            "Repeated 0|Au|0|t must be suppressed.");
        Assert(client.DuplicateSuppressed == 4, $"Expected 4 suppressed duplicates, got {client.DuplicateSuppressed}.");
        Assert(mirrored[919u] == 5001u && mirrored[921u] == 5003u, "Mirrored handle dictionary must retain original local handles.");

        // Live stop (x / y) must stop the original local handle.
        Assert(client.TakeForStop(919u, out uint stoppedLocal, out char stoppedKind, out ulong stoppedObj)
            && stoppedLocal == 5001u && stoppedKind == 'o' && stoppedObj == 100uL,
            "Stop must return the original local handle 5001 for server handle 919.");
        Assert(!mirrored.ContainsKey(919u), "Stopped handle must be removed from mirrored handles.");

        // Once stopped, a subsequent start on that server handle is fresh again.
        Assert(client.PlanStart(0, oStart, out _, out _, out _) == AudioStartDecision.StartFresh,
            "After x stop, starting handle 919 again runs fresh.");
    }

    [Test("AudioSync.HandleReuseWithChangedSignatureReplacesAndExposesPriorLocalHandle")]
    private static void AudioSyncHandleReuseWithChangedSignatureReplacesAndExposesPriorLocalHandle()
    {
        Dictionary<uint, uint> mirrored = new();
        ClientAudioState client = new ClientAudioState(mirrored);

        string[] first = "10|Au|100|o|774|6161|1".Split('|');
        Assert(client.PlanStart(10, first, out _, out _, out _) == AudioStartDecision.StartFresh, "First sound starts fresh.");
        client.RecordStarted(10, first, 8001u);

        string[] replacement = "45|Au|100|o|774|6262|1".Split('|');
        AudioStartDecision decision = client.PlanStart(45, replacement, out uint oldLocal, out char oldKind, out ulong oldObj);
        Assert(decision == AudioStartDecision.ReplaceExisting && oldLocal == 8001u && oldKind == 'o' && oldObj == 100uL,
            "Different sound on reused server handle must expose old local handle for explicit stop before replacement.");
        Assert(!mirrored.ContainsKey(774u) && client.ReplacedCount == 1, "Old handle entry must be retired before starting replacement.");

        client.RecordStarted(45, replacement, 8002u);
        Assert(mirrored[774u] == 8002u, "Replacement local handle must be tracked.");
    }

    [Test("AudioSync.ActiveHandleCapEvictsOldestWithoutClearingLiveHandles")]
    private static void AudioSyncActiveHandleCapEvictsOldestWithoutClearingLiveHandles()
    {
        Dictionary<uint, uint> mirrored = new();
        ClientAudioState client = new ClientAudioState(mirrored);

        for (uint i = 1; i <= ClientAudioState.HandleCapacity + 5; i++)
        {
            string[] start = $"1|Au|100|o|{i}|736e|1".Split('|');
            client.RecordStarted(1, start, i + 10000u);
        }

        Assert(client.ActiveCount == ClientAudioState.HandleCapacity,
            $"Active handle count must stay bounded at {ClientAudioState.HandleCapacity}, got {client.ActiveCount}.");
        Assert(client.EvictedCount == 5, $"Expected 5 oldest evictions, got {client.EvictedCount}.");
        Assert(!mirrored.ContainsKey(1u) && !mirrored.ContainsKey(5u), "Oldest 5 handles must be evicted.");
        Assert(mirrored[6u] == 10006u && mirrored[ClientAudioState.HandleCapacity + 5u] == ClientAudioState.HandleCapacity + 10005u,
            "Surviving active handles must NOT be wiped by Clear() on overflow.");
    }

    [Test("AudioSync.UpdateSoundArrayUpdatesRememberedStartInPlaceForLateJoiner")]
    private static void AudioSyncUpdateSoundArrayUpdatesRememberedStartInPlaceForLateJoiner()
    {
        Dictionary<uint, ulong> mirroredObj = new();
        ServerAudioHistory history = new ServerAudioHistory(mirroredObj);

        history.NoteStart(100uL, 42u, 'a', "646a");
        Assert(history.TryGetObject(42u, out ulong trackedObj) && trackedObj == 100uL && mirroredObj[42u] == 100uL,
            "Started sound array must track primary object in both ServerAudioHistory and sObjectOfHandle mirror.");

        // 1. StartSoundArray -> Remember key Au|100|a|42
        history.PlanBoundaryUpdate(100uL, "a|42|646a|100~6331;101~6332",
            out string rememberA, out int keyFieldsA, out bool inPlaceA, out string[] forgetA, out string[] forgetPrefA);
        Assert(rememberA == "Au|100|a|42|646a|100~6331;101~6332" && keyFieldsA == 4 && !inPlaceA && forgetA == null && forgetPrefA == null,
            "StartSoundArray must remember key-4 entry for late joiners.");

        // 2. SetSoundArrayGain (q) -> Remember key Au|100|q|42
        history.PlanBoundaryUpdate(100uL, "q|42|0.5",
            out string rememberQ, out int keyFieldsQ, out bool inPlaceQ, out _, out _);
        Assert(rememberQ == "Au|100|q|42|0.5" && keyFieldsQ == 4 && !inPlaceQ,
            "SetSoundArrayGain must be remembered so late joiners inherit current volume.");

        // 3. UpdateSoundArray (A) -> folds new children into remembered Au|100|a|42 IN PLACE (keeping a before q!)
        history.PlanBoundaryUpdate(100uL, "A|42|202~6333",
            out string rememberUpdate, out int keyFieldsU, out bool inPlaceU, out string[] forgetU, out _);
        Assert(rememberUpdate == "Au|100|a|42|646a|202~6333" && keyFieldsU == 4 && inPlaceU,
            "n8: UpdateSoundArray (A) must update remembered start line in-place with latest children.");
        Assert(forgetU != null && forgetU.Length == 1 && forgetU[0] == "Au|100|A|42",
            "Folded update should forget any stray standalone A key.");

        // 4. StopSoundArray (y) -> forgets a, A, and q cleanly
        history.PlanBoundaryUpdate(100uL, "y|42",
            out string rememberY, out _, out _, out string[] forgetY, out _);
        Assert(rememberY == null && forgetY != null && forgetY.Length == 3
            && forgetY[0] == "Au|100|a|42" && forgetY[1] == "Au|100|A|42" && forgetY[2] == "Au|100|q|42",
            "StopSoundArray must forget a, A, and q keys.");

        // 5. StopAllObjectSound (z) clears only o/w handles, leaving sound arrays intact.
        history.NoteStart(100uL, 77u, 'o', null);
        history.RemoveObjectHandles(100uL, false);
        Assert(!history.TryGetObject(77u, out _) && history.TryGetObject(42u, out _),
            "StopAllObjectSound cleanup must retire o/w handles without removing SoundArray handles.");
    }

    [Test("AudioSync.SoundArrayDefersWhenChildUnmappedAndReplaysWithGainInOrder")]
    private static void AudioSyncSoundArrayDefersWhenChildUnmappedAndReplaysWithGainInOrder()
    {
        Dictionary<ulong, bool> mapped = new() { { 100uL, true } }; // child 201 is NOT mapped yet!
        AudioObjectCheck check = id => mapped.ContainsKey(id);
        ClientAudioState client = new ClientAudioState();

        string aLine = "0|Au|100|a|42|646a|100~6331;201~6332";
        string[] aFields = aLine.Split('|');
        List<ulong> deps = new();
        Assert(AudioSyncProtocol.CollectClientDependencies(aFields, 1, deps) && deps.Count == 2 && deps[0] == 100uL && deps[1] == 201uL,
            "StartSoundArray must require all non-zero child object IDs.");

        // Child 201 missing -> defer instead of dropping (n8).
        client.BufferPending(aLine, aFields, deps.ToArray());
        // Duplicate 0|a arrives before 201 maps -> dedup cleanly!
        client.BufferPending(aLine, aFields, deps.ToArray());
        Assert(client.PendingCount == 1 && client.DuplicateSuppressed == 1,
            "Duplicate pending 0|Au|...|a must deduplicate without double queueing.");

        // Live q arrives for pending array handle 42 -> must defer behind 42 even though q names 0 objects.
        Assert(client.HasPendingHandle(42u), "Pending array handle 42 must report pending.");
        string q1 = "10|Au|100|q|42|0.3";
        string q2 = "12|Au|100|q|42|0.8";
        client.BufferPending(q1, q1.Split('|'), System.Array.Empty<ulong>());
        client.BufferPending(q2, q2.Split('|'), System.Array.Empty<ulong>());
        Assert(client.PendingCount == 2, "Newer pending gain q must coalesce behind pending start 42.");

        Assert(!client.HasReady(check) && client.TakeReady(check).Count == 0,
            "Gain q must stay blocked while array start 42 still waits on unmapped child 201.");

        // Child 201 arrives!
        mapped[201uL] = true;
        Assert(client.HasReady(check), "Array must become ready once child 201 maps.");
        List<string> ready = client.TakeReady(check);
        Assert(ready.Count == 2 && ready[0] == aLine && ready[1] == q2,
            $"Expected [aLine, latest q] in causal order, got {ready.Count} entries.");
        Assert(client.PendingCount == 0, "Pending audio queue must be empty after drain.");

        // Execute start + live A update + check stale 0|a/0|A dedup once active.
        client.RecordStarted(0, aFields, 7001u);
        Assert(client.PlanArrayUpdate(25, 42u, "100~6331;201~6332;202~6333", out uint local) == AudioUpdateDecision.ApplyUpdate && local == 7001u,
            "Live A update after a start must apply to existing local array handle.");
        client.NoteArrayUpdated(25, 42u, "100~6331;201~6332;202~6333");

        // Stale snapshot sends old 0|a again -> must NOT restart or downgrade live children!
        string staleA = "0|Au|100|a|42|646a|100~6331;201~6332";
        Assert(client.PlanStart(0, staleA.Split('|'), out uint keptLocal, out _, out _) == AudioStartDecision.SuppressDuplicate && keptLocal == 7001u,
            "Repeated snapshot 0|a must not restart or overwrite newer live A state.");
        Assert(client.PlanArrayUpdate(0, 42u, "100~6331;201~6332", out _) == AudioUpdateDecision.SuppressDuplicate,
            "Repeated snapshot 0|A must not overwrite newer live A state.");
    }

    [Test("AudioSync.UpdateSoundArrayFoldsIntoPendingStartRemovingDeadChild")]
    private static void AudioSyncUpdateSoundArrayFoldsIntoPendingStartRemovingDeadChild()
    {
        Dictionary<ulong, bool> mapped = new() { { 100uL, true }, { 300uL, true } }; // child 999 never resolves
        AudioObjectCheck check = id => mapped.ContainsKey(id);
        ClientAudioState client = new ClientAudioState();

        string aLine = "0|Au|100|a|42|646a|100~6331;999~6332";
        client.BufferPending(aLine, aLine.Split('|'), new ulong[] { 100uL, 999uL });
        string qLine = "15|Au|100|q|42|0.75";
        client.BufferPending(qLine, qLine.Split('|'), System.Array.Empty<ulong>());

        // A arrives removing dead child 999 and replacing with mapped 300.
        string updateLine = "20|Au|100|A|42|100~6331;300~6333";
        Assert(client.TryFoldPendingArrayUpdate(updateLine.Split('|')),
            "A arriving while a is pending must fold into pending a.");

        // A stale repeat of 0|a with old children must NOT revert the folded update!
        client.BufferPending(aLine, aLine.Split('|'), new ulong[] { 100uL, 999uL });

        Assert(client.HasReady(check), "Folded pending array with mapped children must become ready immediately.");
        List<string> ready = client.TakeReady(check);
        Assert(ready.Count == 2 && ready[0] == "0|Au|100|a|42|646a|100~6331;300~6333" && ready[1] == qLine,
            "Folded pending a must preserve sound name and drain ahead of pending q.");
    }

    [Test("AudioSync.CancelPendingAndRetireActiveOnStopAndDropObject")]
    private static void AudioSyncCancelPendingAndRetireActiveOnStopAndDropObject()
    {
        Dictionary<uint, uint> mirrored = new();
        ClientAudioState client = new ClientAudioState(mirrored);

        // Pending sound array canceled cleanly by y.
        string pendingA = "0|Au|100|a|42|646a|999~6331";
        client.BufferPending(pendingA, pendingA.Split('|'), new ulong[] { 999uL });
        string pendingQ = "5|Au|100|q|42|0.5";
        client.BufferPending(pendingQ, pendingQ.Split('|'), System.Array.Empty<ulong>());
        Assert(!client.TakeForStop(42u, out _, out _, out _) && client.PendingCount == 0,
            "Stopping a never-started pending sound array via y must cancel all pending entries for handle 42.");

        // DropObject retires active o/w on that object while leaving active SoundArray intact for y.
        string activeO = "1|Au|100|o|11|7761|1";
        string activeArray = "2|Au|100|a|43|646a|100~6331;200~6332";
        client.RecordStarted(1, activeO.Split('|'), 6001u);
        client.RecordStarted(2, activeArray.Split('|'), 6002u);

        List<uint> droppedLocals = new();
        List<char> droppedKinds = new();
        client.DropObject(100uL, droppedLocals, droppedKinds);
        Assert(droppedLocals.Count == 1 && droppedLocals[0] == 6001u && droppedKinds[0] == 'o',
            "Od on object must stop active object sounds for that object.");
        Assert(!mirrored.ContainsKey(11u) && mirrored[43u] == 6002u,
            "Od must retire o/w on that object while keeping SoundArray handle until y/ResetPresentation.");

        List<uint> resetLocals = new();
        List<char> resetKinds = new();
        List<ulong> resetObjs = new();
        client.TakeAllForReset(resetLocals, resetKinds, resetObjs);
        Assert(resetLocals.Count == 1 && resetLocals[0] == 6002u && client.ActiveCount == 0 && mirrored.Count == 0,
            "Reset must expose remaining active local handles for stop and clear all maps.");
    }

    [Test("AudioSync.ProtocolCollectsArrayChildrenTargetsAndMaintainsCSharp2Purity")]
    private static void AudioSyncProtocolCollectsArrayChildrenTargetsAndMaintainsCSharp2Purity()
    {
        List<ulong> ids = new();
        AudioSyncProtocol.CollectAnnouncedObjects("5|Au|100|a|42|646a|100~6331;201~6332;0~6333;302~6334".Split('|'), 1, ids);
        Assert(ids.Count == 3 && ids[0] == 100uL && ids[1] == 201uL && ids[2] == 302uL,
            "CollectAnnouncedObjects must include all non-zero unique child objects for a.");

        ids.Clear();
        AudioSyncProtocol.CollectAnnouncedObjects("6|Au|100|p|405".Split('|'), 1, ids);
        Assert(ids.Count == 2 && ids[0] == 100uL && ids[1] == 405uL,
            "CollectAnnouncedObjects must include target object on put/get (p/g).");

        Dictionary<ulong, bool> targets = new() { { 302uL, true } };
        Dictionary<ulong, bool> props = new();
        Assert(AudioSyncProtocol.AnyChildIn("Au|100|a|42|646a|100~6331;302~6334".Split('|'), 0, targets, props),
            "BoundaryState AnyChildIn must match when a secondary array child is a streamed target or prop.");

        // Static source sanity: pure helper must stay engine-free and C#2-safe; mod call sites wired cleanly.
        string root = SolutionRoot();
        string pure = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "AudioSyncState.cs"));
        string pureCode = Regex.Replace(pure, @"//[^\r\n]*", string.Empty);
        Assert(!pureCode.Contains("Sims3."), "AudioSyncState.cs must remain engine-free.");
        Assert(!Regex.IsMatch(pureCode, @"\bvar\b|=>|\$\"""), "AudioSyncState.cs must stick to strict C# 2 syntax.");

        string audioRecorder = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "AudioRecorder.cs"));
        Assert(audioRecorder.Contains("ServerAudioHistory") && audioRecorder.Contains("PlanBoundaryUpdate"),
            "AudioRecorder must route boundary tracking through ServerAudioHistory.");

        string boundaryState = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "BoundaryState.cs"));
        Assert(boundaryState.Contains("AudioSyncProtocol.AnyChildIn") && boundaryState.Contains("AnnounceSnapshotAudio"),
            "BoundaryState must check array children and announce audio objects in snapshots.");

        string sacsRecorder = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        Assert(sacsRecorder.Contains("AnnounceSnapshotAudio") && sacsRecorder.Contains("AudioSyncProtocol.CollectAnnouncedObjects"),
            "SacsRecorder must announce primary and child audio objects.");

        string serverMain = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(serverMain.Contains("sAudioReplay.TakeReady") && serverMain.Contains("sAudioReplay.PlanStart")
            && serverMain.Contains("sAudioReplay.TryFoldPendingArrayUpdate")
            && serverMain.Contains("sAudioReplay.DropObject")
            && serverMain.Contains("sAudioReplay.TakeAllForReset"),
            "ServerHostMain must route ReplayAudio, ResetPresentation, DropStreamObject, and ApplyReplayBatch through ClientAudioState.");
    }
}
