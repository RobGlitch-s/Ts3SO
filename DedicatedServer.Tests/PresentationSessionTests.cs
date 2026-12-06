using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// PresentationSession (internal documentation, piece 1: reset generations): a presentation reset drops every
/// store of delayed work, and a batch from before the reset never reaches the apply, even one taken out of the queue
/// before the reset. The sink stands in for LineDelay.ApplyDue's apply; the check is the one ApplyDue calls (Admit).
/// </summary>
internal static partial class Program
{
    // One drain step as LineDelay.ApplyDue takes it: the due batches, each admitted or rejected, the admitted ones to
    // the sink in order.
    private static void PresentationSessionDrain(PresentationSession session, LineDelayQueue queue, long nowMs, List<string> applied, List<string> rejected)
    {
        for (LineDelayQueue.Batch batch = queue.Next(nowMs); batch != null; batch = queue.Next(nowMs))
        {
            if (session.Admit(queue.Name, batch.Generation, batch.Lines, new SessionLineSink(rejected.Add)))
            {
                applied.AddRange(batch.Lines);
            }
        }
    }

    [Test("PresentationSession.OldDelayedPoseDoesNothingAfterResetAndRebind")]
    private static void PresentationSessionOldDelayedPoseDoesNothingAfterResetAndRebind()
    {
        PresentationSession session = new PresentationSession();
        LineDelayQueue queue = new LineDelayQueue();
        List<string> dropped = new List<string>();
        queue.Dropped = new SessionLineSink(dropped.Add);
        session.Register(queue);
        queue.Add(new[] { "10|Pz|77|1|2|3|0|0|1" }, 1000, 200.0);
        queue.Add(new[] { "11|Sl|77|0|88|0" }, 1010, 200.0); // the detach: its slot line names no parent
        int binding = session.BindingGeneration(77);

        session.Begin("reset");
        Assert(session.Rebound(77) != binding, "The rebind moves 77's binding.");
        List<string> applied = new List<string>();
        List<string> rejected = new List<string>();
        PresentationSessionDrain(session, queue, 5000, applied, rejected);

        Assert(applied.Count == 0, "Nothing from before the reset reaches the apply.");
        Assert(session.Dropped("lineDelay") == 2 && dropped.Count == 2, "Both lines are counted as dropped by the reset.");
        Assert(session.Report().Contains("resetDropped:lineDelay=2"), "The report names them by owner: " + session.Report());
    }

    [Test("PresentationSession.ABatchTakenBeforeTheResetIsRejectedAfterIt")]
    private static void PresentationSessionABatchTakenBeforeTheResetIsRejectedAfterIt()
    {
        PresentationSession session = new PresentationSession();
        LineDelayQueue queue = new LineDelayQueue();
        session.Register(queue);
        queue.Add(new[] { "10|Pz|77|1|2|3|0|0|1", "11|Sl|77|0|88|0" }, 1000, 200.0);
        LineDelayQueue.Batch taken = queue.Next(1200);
        Assert(taken != null, "The batch is due and taken out.");

        session.Begin("reset");
        List<string> rejected = new List<string>();
        bool admitted = session.Admit(queue.Name, taken.Generation, taken.Lines, new SessionLineSink(rejected.Add));

        Assert(!admitted, "Applied after the reset, it is stale.");
        Assert(rejected.Count == 2 && rejected[0].StartsWith("10|Pz|"), "Each of its lines goes to the skip record.");
        Assert(session.Stale("lineDelay") == 2 && session.Dropped("lineDelay") == 0, "Counted as stale, not as dropped.");
        Assert(session.Report().Contains("stale:lineDelay=2"), "The report names them: " + session.Report());
    }

    [Test("PresentationSession.AHeldAnnouncementFromBeforeTheResetIsDropped")]
    private static void PresentationSessionAHeldAnnouncementFromBeforeTheResetIsDropped()
    {
        PresentationSession session = new PresentationSession();
        AnnounceSpread spread = new AnnounceSpread();
        session.Register(spread);
        string announce = "0|O|123456789012345|Sims3.Gameplay.Objects.Chair|1|2|3|fixed|0|0|0|0|0|1";
        string[] now = spread.Take(new[] { announce }, 1000);
        Assert(now.Length == 0 && spread.Held == 1, "The announcement is held.");

        session.Begin("reset");

        Assert(spread.Held == 0, "The reset drops it.");
        Assert(spread.Release(8, 99999, 400).Length == 0 && spread.ReleaseAll().Length == 0, "It is never released.");
        Assert(session.Dropped("announce") == 1, "Counted as dropped by the reset.");
    }

    [Test("PresentationSession.WorkAfterTheResetAndRebindAppliesOnTimeInOrder")]
    private static void PresentationSessionWorkAfterTheResetAndRebindAppliesOnTimeInOrder()
    {
        PresentationSession session = new PresentationSession();
        LineDelayQueue queue = new LineDelayQueue();
        AnnounceSpread spread = new AnnounceSpread();
        session.Register(queue);
        session.Register(spread);
        queue.Add(new[] { "1|Pz|77|0|0|0|0|0|1" }, 1000, 200.0);
        session.Begin("reset");
        session.Rebound(77);

        queue.Add(new[] { "20|Pz|77|1|2|3|0|0|1" }, 2000, 200.0);
        queue.Add(new[] { "21|Sl|77|0|88|0" }, 2010, 200.0);
        List<string> applied = new List<string>();
        List<string> rejected = new List<string>();
        PresentationSessionDrain(session, queue, 2199, applied, rejected);
        Assert(applied.Count == 0, "Not before its delay.");
        PresentationSessionDrain(session, queue, 2200, applied, rejected);
        Assert(applied.Count == 1 && applied[0].StartsWith("20|Pz|"), "The pose at its due time.");
        PresentationSessionDrain(session, queue, 2210, applied, rejected);
        Assert(applied.Count == 2 && applied[1].StartsWith("21|Sl|"), "Then the detach, in order.");
        Assert(rejected.Count == 0 && session.Stale("lineDelay") == 0, "Nothing of the new session is rejected.");

        string announce = "0|O|123456789012345|Sims3.Gameplay.Objects.Chair|1|2|3|fixed|0|0|0|0|0|1";
        spread.Take(new[] { announce }, 3000);
        Assert(spread.Release(8, 3000, 400).Length == 1, "An announcement held in the new session is released.");
    }

    [Test("PresentationSession.ABindingMovesOnlyWhenItsAliasChanges")]
    private static void PresentationSessionABindingMovesOnlyWhenItsAliasChanges()
    {
        PresentationSession session = new PresentationSession();
        int before77 = session.BindingGeneration(77);
        int before78 = session.BindingGeneration(78);
        session.Rebound(77);
        Assert(session.BindingGeneration(77) == before77 + 1 && session.BindingGeneration(78) == before78, "Only the rebound id moves.");
        int stamp = session.BindingGeneration(77);
        session.Begin("reset");
        Assert(session.BindingGeneration(77) == stamp, "A reset does not move a binding by itself.");
        Assert(!session.BindingCurrent(77, 0, stamp) && session.BindingCurrent(77, session.Generation, stamp),
            "Work stamped before the reset is stale by session; after it, current while the binding stays.");
        session.ReboundAll();
        Assert(session.BindingGeneration(77) == stamp + 1 && session.BindingGeneration(78) == before78 + 1, "ReboundAll moves every id.");
    }

    [Test("PresentationSession.AReSetOfTheSameAliasDoesNotMoveItsBinding")]
    private static void PresentationSessionAReSetOfTheSameAliasDoesNotMoveItsBinding()
    {
        // As SET_SIM_ALIASES ... reset with the whole table (a full snapshot): 77 and 78 come back the same, 79 moves
        // to another Sim, 80 is gone, 81 is new.
        PresentationSession session = new PresentationSession();
        Dictionary<ulong, ulong> before = new Dictionary<ulong, ulong>();
        before[77] = 1001;
        before[78] = 1002;
        before[79] = 1003;
        before[80] = 1004;
        Dictionary<ulong, ulong> after = new Dictionary<ulong, ulong>();
        after[77] = 1001;
        after[78] = 1002;
        after[79] = 1009;
        after[81] = 1005;
        int b77 = session.BindingGeneration(77);
        int b78 = session.BindingGeneration(78);

        int moved = session.ReboundChanged<ulong>(before, after);

        Assert(moved == 3, "Three aliases changed: " + moved);
        Assert(session.BindingGeneration(77) == b77 && session.BindingGeneration(78) == b78, "A re-set to the same Sim keeps the binding.");
        Assert(session.BindingGeneration(79) == 1 && session.BindingGeneration(80) == 1 && session.BindingGeneration(81) == 1,
            "Moved, removed and new aliases each move once.");
        Assert(session.ReboundChanged<ulong>(after, new Dictionary<ulong, ulong>(after)) == 0, "Sending the same table again moves nothing.");
    }

    // The table of server Sim ids from..to, each aliased to description id + 1000.
    private static Dictionary<ulong, ulong> PresentationSessionAliases(ulong from, ulong to)
    {
        Dictionary<ulong, ulong> table = new Dictionary<ulong, ulong>();
        for (ulong id = from; id <= to; id++)
        {
            table[id] = id + 1000;
        }

        return table;
    }

    private static Dictionary<ulong, bool> PresentationSessionNamed(Dictionary<ulong, ulong> pairs)
    {
        Dictionary<ulong, bool> named = new Dictionary<ulong, bool>();
        foreach (ulong id in pairs.Keys)
        {
            named[id] = true;
        }

        return named;
    }

    // A full snapshot's SET_SIM_ALIASES: reset with the first 64 pairs, then the rest without (SimAliasTracker).
    // Returns the table after the first chunk.
    private static Dictionary<ulong, ulong> PresentationSessionResetChunk(PresentationSession session, Dictionary<ulong, ulong> before, ulong last, long nowMs)
    {
        Dictionary<ulong, ulong> chunk = PresentationSessionAliases(1, Math.Min(64uL, last));
        session.AliasesChanged(before, chunk, true, PresentationSessionNamed(chunk), nowMs);
        return chunk;
    }

    private static void PresentationSessionLaterChunk(PresentationSession session, Dictionary<ulong, ulong> before, Dictionary<ulong, ulong> pairs, long nowMs)
    {
        Dictionary<ulong, ulong> after = new Dictionary<ulong, ulong>(before);
        foreach (KeyValuePair<ulong, ulong> pair in pairs)
        {
            after[pair.Key] = pair.Value;
        }

        session.AliasesChanged(before, after, false, PresentationSessionNamed(pairs), nowMs);
    }

    [Test("PresentationSession.AChunkedResetOfTheSameSimsMovesNoBinding")]
    private static void PresentationSessionAChunkedResetOfTheSameSimsMovesNoBinding()
    {
        PresentationSession session = new PresentationSession();
        Dictionary<ulong, ulong> table = PresentationSessionAliases(1, 71);
        int generation = session.Generation;
        int stamp70 = session.BindingGeneration(70); // work for Sim 70 (a riding Sim's deferred pose) queued now
        int stamp5 = session.BindingGeneration(5);

        Dictionary<ulong, ulong> first = PresentationSessionResetChunk(session, table, 71, 1000);
        Assert(session.Suspended == 7, "Ids 65 to 71 wait for the later chunk: " + session.Suspended);
        PresentationSessionLaterChunk(session, first, PresentationSessionAliases(65, 71), 1010);

        Assert(session.Suspended == 0, "All seven came back.");
        Assert(session.BindingCurrent(70, generation, stamp70) && session.BindingCurrent(5, generation, stamp5),
            "Work queued before the snapshot still applies, in either chunk.");
        Assert(session.Settle(1010 + PresentationSession.AliasSettleMs) == 0 && session.BindingGeneration(70) == stamp70, "Nothing settles later either.");
    }

    [Test("PresentationSession.ALaterChunkIdBackToAnotherSimMoves")]
    private static void PresentationSessionALaterChunkIdBackToAnotherSimMoves()
    {
        PresentationSession session = new PresentationSession();
        Dictionary<ulong, ulong> table = PresentationSessionAliases(1, 71);
        int stamp70 = session.BindingGeneration(70);
        int stamp69 = session.BindingGeneration(69);
        Dictionary<ulong, ulong> first = PresentationSessionResetChunk(session, table, 71, 1000);
        Dictionary<ulong, ulong> rest = PresentationSessionAliases(65, 71);
        rest[70] = 9070;
        PresentationSessionLaterChunk(session, first, rest, 1010);

        Assert(session.BindingGeneration(70) != stamp70, "Sim 70 now names another local Sim: its binding moves.");
        Assert(session.BindingGeneration(69) == stamp69 && session.Suspended == 0, "Its neighbours keep theirs.");
    }

    [Test("PresentationSession.AnIdThatNeverComesBackMovesAtTheSettleDeadline")]
    private static void PresentationSessionAnIdThatNeverComesBackMovesAtTheSettleDeadline()
    {
        PresentationSession session = new PresentationSession();
        Dictionary<ulong, ulong> table = PresentationSessionAliases(1, 71);
        int stamp71 = session.BindingGeneration(71);
        Dictionary<ulong, ulong> first = PresentationSessionResetChunk(session, table, 71, 1000);
        PresentationSessionLaterChunk(session, first, PresentationSessionAliases(65, 70), 1010); // 71 left the world

        Assert(session.Suspended == 1, "Sim 71 waits.");
        Assert(session.Settle(1000 + PresentationSession.AliasSettleMs - 1) == 0 && session.BindingGeneration(71) == stamp71, "Not before the deadline.");
        Assert(session.Settle(1000 + PresentationSession.AliasSettleMs) == 1 && session.BindingGeneration(71) != stamp71, "At the deadline its binding moves.");
        Assert(session.Suspended == 0 && session.Settle(99999) == 0, "Once.");
    }

    [Test("PresentationSession.ASecondResetMovesTheLeftoversFirst")]
    private static void PresentationSessionASecondResetMovesTheLeftoversFirst()
    {
        PresentationSession session = new PresentationSession();
        Dictionary<ulong, ulong> table = PresentationSessionAliases(1, 71);
        int stamp71 = session.BindingGeneration(71);
        int stamp66 = session.BindingGeneration(66);
        Dictionary<ulong, ulong> first = PresentationSessionResetChunk(session, table, 71, 1000);
        PresentationSessionLaterChunk(session, first, PresentationSessionAliases(65, 70), 1010);
        Dictionary<ulong, ulong> settled = PresentationSessionAliases(1, 70);

        // The next full snapshot, well before the deadline: 71 still is not back.
        Dictionary<ulong, ulong> second = PresentationSessionResetChunk(session, settled, 70, 1500);
        Assert(session.BindingGeneration(71) != stamp71, "The leftover from the first reset moves before the second's removals.");
        Assert(session.Suspended == 6 && session.BindingGeneration(66) == stamp66, "The second reset's own removals wait in turn.");
        PresentationSessionLaterChunk(session, second, PresentationSessionAliases(65, 70), 1510);
        Assert(session.Suspended == 0 && session.BindingGeneration(66) == stamp66, "And come back without moving.");

        Dictionary<ulong, ulong> third = PresentationSessionResetChunk(session, settled, 70, 2000);
        session.Begin("reset");
        Assert(session.Suspended == 0 && third.Count == 64, "A presentation reset clears what still waits.");
    }

    [Test("PresentationSession.ARetiredStoreCountsItsEntriesOnceAndKeepsThem")]
    private static void PresentationSessionARetiredStoreCountsItsEntriesOnceAndKeepsThem()
    {
        // As the stand-up tasks: entries stamped with the session they were handed out in, never dropped by a reset.
        PresentationSession session = new PresentationSession();
        Dictionary<ulong, int> tasks = new Dictionary<ulong, int>();
        session.Register(new SessionOwner("standUpTasks", delegate(int newGeneration)
        {
            int retired = 0;
            foreach (int generation in tasks.Values)
            {
                if (generation == newGeneration - 1)
                {
                    retired++;
                }
            }

            session.NoteRetiredNative(retired);
            return 0;
        }));
        tasks[77] = session.Generation;
        tasks[78] = session.Generation;
        session.Begin("reset");
        session.Begin("reset");

        Assert(tasks.Count == 2, "The entries stay until their tasks end.");
        Assert(session.Report().Contains("retiredNative:2") && session.Dropped("standUpTasks") == 0,
            "Each counted as retired once, none as dropped: " + session.Report());
    }

    [Test("PresentationSession.ARegisteredStoreStampsTheCurrentSession")]
    private static void PresentationSessionARegisteredStoreStampsTheCurrentSession()
    {
        PresentationSession session = new PresentationSession();
        session.Begin("reset");
        session.Begin("reset");
        LineDelayQueue queue = new LineDelayQueue();
        session.Register(queue);
        session.Register(queue);
        queue.Add(new[] { "1|Pz|77|0|0|0|0|0|1" }, 1000, 0.0);
        LineDelayQueue.Batch batch = queue.Next(1000);
        Assert(batch != null && !session.IsStale(batch.Generation), "A store first used after resets stamps the current session.");
        Assert(session.Report().StartsWith("session:2,resets:2/last:reset,resetDropped:lineDelay=0,stale:lineDelay=0"),
            "One owner, registered once: " + session.Report());
    }
}
