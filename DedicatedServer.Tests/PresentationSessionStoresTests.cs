using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// The resolved-early stores of the presentation session (internal documentation, piece 1, lane B, tests 3, 4
/// and 6). TransformPlayout's tracks and ClimbLines's records looked their target up when the work was queued, so they
/// carry a SessionStamp (session and binding of the server id) and hold their lines in StampedLines. The helpers below
/// do what those classes do with them: a track places only while its stamp is current, and a release takes only the
/// lines still current. Server id 77 is the car (or the climbing Sim), 78 a Sim riding in it.
/// </summary>
internal static partial class Program
{
    // One playout release as TransformPlayout does it: no placement for a stale track, then the deferred lines through
    // StampedLines.Take with the track's stamp. Returns the lines that would apply, in order.
    private static List<string> PlayoutRelease(PresentationSession session, SessionStamp track, StampedLines held, List<string> rejected, out bool placed)
    {
        placed = track.Current(session);
        return held.Take(session, track, "playout", new SessionLineSink(rejected.Add));
    }

    // A climb record as ClimbLines keeps it: a session stamp at Begin, bound to the Sim's server id by its first held
    // line, each held line stamped for the id it names.
    private static SessionStamp ClimbHold(PresentationSession session, SessionStamp record, StampedLines held, ulong serverId, string line)
    {
        SessionStamp stamp = SessionStamp.Session(session);
        stamp.BindTo(session, serverId);
        record.BindTo(session, serverId);
        held.Add(line, stamp);
        return stamp;
    }

    [Test("PresentationSessionStores.APlayoutTrackFromBeforeTheResetPlacesNothing")]
    private static void PresentationSessionStoresAPlayoutTrackFromBeforeTheResetPlacesNothing()
    {
        PresentationSession session = new PresentationSession();
        SessionStamp track = SessionStamp.Bind(session, 77);
        StampedLines held = new StampedLines();
        held.Add("20|Pz|78|1|2|3|0|0|1", SessionStamp.Bind(session, 78));

        session.Begin("reset");
        List<string> rejected = new List<string>();
        bool placed;
        List<string> applied = PlayoutRelease(session, track, held, rejected, out placed);

        Assert(!placed, "A track from before the reset places nothing, not even its final snap.");
        Assert(applied.Count == 0 && rejected.Count == 1 && rejected[0].StartsWith("20|Pz|78"), "Its waiting line goes to the skip record.");
        Assert(session.Stale("playout") == 1 && held.Count == 0, "Counted as stale under the playout, and never held again.");
    }

    [Test("PresentationSessionStores.APlayoutTrackAfterTheResetButBeforeTheRebindPlacesNothing")]
    private static void PresentationSessionStoresAPlayoutTrackAfterTheResetButBeforeTheRebindPlacesNothing()
    {
        PresentationSession session = new PresentationSession();
        session.Begin("reset");
        SessionStamp track = SessionStamp.Bind(session, 77);
        StampedLines held = new StampedLines();
        held.Add("21|Pz|78|1|2|3|0|0|1", SessionStamp.Bind(session, 78));

        session.Rebound(77); // the join gives server object 77 its new local copy
        List<string> rejected = new List<string>();
        bool placed;
        List<string> applied = PlayoutRelease(session, track, held, rejected, out placed);

        Assert(!session.IsStale(track.Generation), "The session stamp alone would let the track through.");
        Assert(!placed, "The binding moved: the track never places the replacement object.");
        Assert(applied.Count == 0 && rejected.Count == 1, "The rider's line waited on the old track: rejected with it.");
        Assert(session.Stale("playout") == 1, "Counted as stale: " + session.Report());
    }

    [Test("PresentationSessionStores.PlayoutWorkAfterTheResetAndTheRebindApplies")]
    private static void PresentationSessionStoresPlayoutWorkAfterTheResetAndTheRebindApplies()
    {
        PresentationSession session = new PresentationSession();
        session.Begin("reset");
        session.Rebound(77);
        session.Rebound(78);
        SessionStamp track = SessionStamp.Bind(session, 77);
        StampedLines first = new StampedLines();
        first.Add("22|Pz|78|1|2|3|0|0|1", SessionStamp.Bind(session, 78));
        StampedLines second = new StampedLines();
        second.Add("23|Pz|78|1|2|4|0|0|1", SessionStamp.Bind(session, 78));
        StampedLines due = new StampedLines();
        due.AddFrom(first); // two poses reached in one update, as TransformPlayout.Collect gathers them
        due.AddFrom(second);

        List<string> rejected = new List<string>();
        bool placed;
        List<string> applied = PlayoutRelease(session, track, due, rejected, out placed);

        Assert(placed, "Queued after the reset and the rebind, the track places its object.");
        Assert(applied.Count == 2 && applied[0].StartsWith("22|") && applied[1].StartsWith("23|"), "Its lines apply, in order.");
        Assert(rejected.Count == 0 && session.Stale("playout") == 0 && first.Count == 0, "Nothing over-dropped, and the poses' lists were moved, not copied.");
    }

    [Test("PresentationSessionStores.AHeldClimbRecordFromBeforeTheResetReleasesNothing")]
    private static void PresentationSessionStoresAHeldClimbRecordFromBeforeTheResetReleasesNothing()
    {
        PresentationSession session = new PresentationSession();
        SessionStamp record = SessionStamp.Session(session);
        StampedLines held = new StampedLines();
        ClimbHold(session, record, held, 77, "30|An|77|s|10000");
        ClimbHold(session, record, held, 77, "31|An|77|f|1");

        session.Begin("reset");
        List<string> rejected = new List<string>();
        List<string> released = held.Take(session, record, "climb", new SessionLineSink(rejected.Add));

        Assert(!record.Current(session), "The record began before the reset.");
        Assert(released.Count == 0 && rejected.Count == 2, "It releases nothing; both held lines go to the skip record.");
        Assert(session.Stale("climb") == 2, "Counted as stale under the climb: " + session.Report());

        SessionStamp late = SessionStamp.Session(session);
        session.Begin("reset");
        late.BindTo(session, 77);
        Assert(!late.Current(session), "Binding a stamp after a reset keeps the session it was made under.");
    }

    [Test("PresentationSessionStores.AResetDropsTheHeldClimbLines")]
    private static void PresentationSessionStoresAResetDropsTheHeldClimbLines()
    {
        PresentationSession session = new PresentationSession();
        SessionStamp record = SessionStamp.Session(session);
        StampedLines held = new StampedLines();
        ClimbHold(session, record, held, 77, "32|An|77|s|10000");
        List<string> dropped = new List<string>();

        int n = held.Drain(new SessionLineSink(dropped.Add)); // what ClimbLines's owner does at Drop
        List<string> released = held.Take(session, record, "climb", null);

        Assert(n == 1 && dropped.Count == 1 && dropped[0].StartsWith("32|An|77"), "The drop records each held line.");
        Assert(released.Count == 0 && session.Stale("climb") == 0, "Nothing is left to release, and nothing counts as stale.");
    }

    [Test("PresentationSessionStores.ARebindOfOneIdRejectsOnlyThatIdsWork")]
    private static void PresentationSessionStoresARebindOfOneIdRejectsOnlyThatIdsWork()
    {
        PresentationSession session = new PresentationSession();
        SessionStamp record77 = SessionStamp.Session(session);
        StampedLines held77 = new StampedLines();
        ClimbHold(session, record77, held77, 77, "40|An|77|s|10000");
        SessionStamp record78 = SessionStamp.Session(session);
        StampedLines held78 = new StampedLines();
        ClimbHold(session, record78, held78, 78, "41|An|78|s|10000");
        // One store holding lines of both ids under a stamp that names neither (a pose's waiting riders).
        StampedLines mixed = new StampedLines();
        mixed.Add("42|Pz|77|1|2|3|0|0|1", SessionStamp.Bind(session, 77));
        mixed.Add("43|Pz|78|1|2|3|0|0|1", SessionStamp.Bind(session, 78));

        session.Rebound(77);
        List<string> rejected = new List<string>();
        List<string> released77 = held77.Take(session, record77, "climb", new SessionLineSink(rejected.Add));
        List<string> released78 = held78.Take(session, record78, "climb", new SessionLineSink(rejected.Add));
        List<string> releasedMixed = mixed.Take(session, null, "playout", new SessionLineSink(rejected.Add));

        Assert(!record77.Current(session) && record78.Current(session), "Only 77's record went stale.");
        Assert(released77.Count == 0 && released78.Count == 1 && released78[0].StartsWith("41|"), "78's held line still applies.");
        Assert(releasedMixed.Count == 1 && releasedMixed[0].StartsWith("43|"), "In one store, only 77's line is rejected.");
        Assert(rejected.Count == 2 && session.Stale("climb") == 1 && session.Stale("playout") == 1, "One stale line per store: " + session.Report());
    }
}
