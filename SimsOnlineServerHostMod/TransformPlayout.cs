using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.SimIFace;

namespace SimsOnlineServerHost
{
    // Client side: a playout buffer for the server's streamed object transforms (Ob|object|SetTransform:m, a car on the
    // road). The server's game moves such an object one fixed step per simulator tick and its lines leave in sends that
    // are 30 to 110 ms apart and sometimes clumped; applied on arrival the copy stalls and jumps (two-lots-travel run 19:
    // the copy stood still in half of the ride's samples). Here each object in motion is shown a little in the past
    // (playout.hold-ms) and moved every update along the received poses at their smoothed rate, so an uneven arrival
    // becomes an even ride. 200 ms hold by default (aligned to the game-tick clock); set playout.hold-ms=0 to opt out
    // so every line is applied on arrival as before.
    //
    // Order is kept against the rest of the stream in two ways. A placement line for the object itself or for anything
    // riding in it (the get-out SetPosition) first brings the object to its newest pose, then applies. A position line of
    // a Sim riding in it (Pz) waits until the object reaches the pose that was newest when the line arrived, so the copy
    // is never pulled ahead of its seat. A line that waited is dropped when its Sim has left the object by then.
    //
    // A track belongs to the presentation session (PresentationSession.cs, internal documentation piece 1). Its
    // object was looked up through the alias when its first pose arrived, so the track is stamped with the server id,
    // the session and that id's binding; each waiting line is stamped the same way for its own Sim. A reset drops every
    // track. A track whose stamp is no longer current (a rebind of its id) is rejected before it would place anything,
    // its final snap included, and its waiting lines are recorded as stale, never applied.
    internal static class TransformPlayout
    {
        private sealed class Pose
        {
            public Matrix44 Transform;
            public long ArrivedMs;
            public StampedLines Then; // lines that wait for this pose
        }

        private sealed class Track : PlayoutOrigin<Matrix44>
        {
            public ObjectGuid Object;
            public SessionStamp Stamp;     // the server id this track's object was resolved from, its session and binding
            public readonly List<Pose> Queue = new List<Pose>();
            public bool Playing;
            public long LastArrivalMs;
            public long LastStampMs;       // when the last pose counts as having arrived (its stamp with playout.stamped)
            public readonly long[] Arrivals = new long[ArrivalWindow];
            public int ArrivalCount;
        }

        private const int ArrivalWindow = 16;
        private const int MaxQueue = 48;        // more than this waiting means playout is not keeping up: catch up at once
        private const int MaxParents = 4;
        private const double DefaultIntervalMs = 33.0;

        private static readonly Dictionary<ulong, Track> sTracks = new Dictionary<ulong, Track>();
        private static readonly Dictionary<ulong, ulong> sRiderVehicle = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<ulong, bool> sActiveRiders = new Dictionary<ulong, bool>();
        private static readonly Dictionary<ulong, bool> sPlayoutDriven = new Dictionary<ulong, bool>();
        private static readonly List<ulong> sScratch = new List<ulong>();
        private static bool sScheduled;
        private static bool sApplyingDeferred;
        // The line delay (LineDelay.cs). sOnArrival: a transform offered when it arrived, ahead of its batch. sDelayed:
        // a batch that waited its delay is being applied, and sLineArrivedMs is when that batch arrived.
        private static bool sOnArrival;
        private static bool sDelayed;
        private static long sLineArrivedMs;
        private static long sLastUpdateMs;
        private static Converter<string[], string> sApplyLines;
        private static Converter<ulong, ObjectGuid> sAlias;

        private static long sTaken, sDirect, sPosesPlayed, sUpdates, sBarriers, sDeferred, sCatchUps, sDry, sStalled, sDropped, sErrors;
        private static long sLimited, sLimitJumps, sStaleTracks;
        // Piece 7 part 2 (PlayoutClock.cs): frame stalls the catch-up played through, starved tracks resumed from their
        // last pose; and the largest gap between two arrivals of one track with the stamp gap of the same two poses
        // (stamps close, arrivals far: late on the way or read late; stamps far apart: the server did not send).
        private static long sStallCaught, sResumed, sArrivalGapMaxMs, sStampGapMs;
        private static double sLagMs, sSpeed = 1.0, sIntervalMs;
        private const string OwnerName = "playout";
        private static readonly SessionLineSink sStaleSink = new SessionLineSink(ServerHostMain.RecordStaleGenerationLine);
        private static readonly SessionLineSink sDroppedSink = new SessionLineSink(ServerHostMain.RecordResetDroppedLine);

        static TransformPlayout()
        {
            PresentationSession.Current.Register(new SessionOwner());
        }

        // The tracks as a store of the presentation session: a reset empties them without placing anything.
        private sealed class SessionOwner : ISessionOwned
        {
            public string Name
            {
                get { return OwnerName; }
            }

            public int Drop(int newGeneration)
            {
                int items = 0;
                foreach (KeyValuePair<ulong, Track> pair in sTracks)
                {
                    items += Empty(pair.Value, sDroppedSink);
                }

                sTracks.Clear();
                sRiderVehicle.Clear();
                sActiveRiders.Clear();
                sPlayoutDriven.Clear();
                sLastUpdateMs = 0L;
                return items;
            }
        }

        // Empties a track's queue: each waiting line to sink. Returns the poses and lines it held.
        private static int Empty(Track track, SessionLineSink sink)
        {
            int items = track.Queue.Count;
            for (int i = 0; i < track.Queue.Count; i++)
            {
                if (track.Queue[i].Then != null)
                {
                    items += track.Queue[i].Then.Drain(sink);
                }
            }

            track.Queue.Clear();
            return items;
        }

        // True when the track may still place its object. A track of an older session, or whose server id was rebound
        // since it began, is rejected: emptied without a placement, its waiting lines recorded as stale, and removed.
        private static bool Admit(Track track)
        {
            if (track.Stamp == null || track.Stamp.Current(PresentationSession.Current))
            {
                return true;
            }

            sStaleTracks++;
            PresentationSession.Current.NoteStale(OwnerName, Empty(track, sStaleSink));
            Track held;
            if (sTracks.TryGetValue(track.Object.Value, out held) && object.ReferenceEquals(held, track))
            {
                sTracks.Remove(track.Object.Value);
            }

            return false;
        }

        // Milliseconds an object in motion is shown behind its newest received pose; 0 turns the buffer off.
        // With the stamps in use the hold follows the measured lateness (LineClock.Hold); the line delay uses the same.
        // 200 ms by default since 2026-11-16: the fixed hold of the 16 passes of 16 valid two-lots-travel-stability
        // rides on two boots (series g and h), with the game-tick clock (LineClock).
        private static double HoldMs { get { return LineClock.Hold(Tunables.Get("playout.hold-ms", 200.0)); } }
        // A stream with no pose for this long has stopped: the next pose starts over and is applied at once.
        private static double IdleMs { get { return Tunables.Get("playout.idle-ms", 400.0); } }
        // How hard the playout rate follows the buffer's depth (1 = twice the rate when a whole hold behind).
        private static double Gain { get { return Tunables.Get("playout.gain", 1.0); } }
        // The stamps' playout: how fast the shown time may run through poses where the object stands still, to make up
        // a stall (2 = twice real time); while it moves the record plays at its own pace and the copy stays behind
        // (PlayoutClock.ShownAtOwnPace). Under 1 the shown time jumps to where it should be, as before.
        private static double CatchUpRate { get { return Tunables.Get("playout.catchup-rate", 2.0); } }
        // Further behind than this the shown time does jump: a backlog this long is not worth playing.
        private const long CatchUpMostMs = PlayoutClock.CatchUpMostMs;
        // Piece 7 part 2: 1 lets a frame stall be played through and starved input resume from its last pose, with the
        // stamps in use; 0 turns that off. Default 1 so vehicle drives play smoothly across brief client frame stalls.
        private static bool StallResume { get { return Tunables.Get("playout.stall-resume", 1.0) > 0.0; } }
        // How long after the last pose a starved track may still resume (the catch-up limit).
        private static double ResumeMs { get { return Tunables.Get("playout.resume-ms", 1500.0); } }

        private static long NowMs { get { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; } }

        // A transform line as it arrives, while the rest of its batch waits the line delay. True when the buffer took
        // it. The first pose of a move is queued too (it is not shown at once), so it shows a hold after it arrived like
        // the lines that arrived with it.
        internal static bool TakeOnArrival(string[] f, Converter<ulong, ObjectGuid> alias, Predicate<ulong> walking)
        {
            sOnArrival = true;
            try
            {
                return Take(f, alias, walking);
            }
            finally
            {
                sOnArrival = false;
            }
        }

        // Around the apply of a batch that waited the line delay: arrivedMs is when the batch arrived.
        internal static void BeginDelayed(long arrivedMs)
        {
            sDelayed = true;
            sLineArrivedMs = arrivedMs;
        }

        internal static void EndDelayed()
        {
            sDelayed = false;
            sLineArrivedMs = 0L;
        }

        // Another Ob record (SetForward:v, SetPosition:v) has just placed an object that has a track. Take played out
        // the transforms before that record; the track keeps any later poses, but interpolates to them from what
        // the object shows now. Without this the next pose starts from the pose the track last passed, and the
        // object jumps back to it (a parked car turned by SetForward swung back to its driving heading).
        internal static void AfterDirectPlacement(string[] fields, Converter<ulong, ObjectGuid> alias)
        {
            if (sTracks.Count == 0 || fields.Length < 5
                || (fields[3] != "SetForward:v" && fields[3] != "SetPosition:v"))
            {
                return;
            }

            try
            {
                ObjectGuid obj = alias(ulong.Parse(fields[2], CultureInfo.InvariantCulture));
                Track track;
                if (!obj.IsValid || !sTracks.TryGetValue(obj.Value, out track) || !Admit(track))
                {
                    return;
                }

                Matrix44 displayed = Objects.GetTransform(obj);
                if (!PlayoutClock.IsValidTransformPos(displayed.pos.x, displayed.pos.y, displayed.pos.z))
                {
                    return;
                }

                long at = sDelayed ? sLineArrivedMs : LineClock.Effective(NowMs);
                track.PlaceAt(displayed, Math.Max(track.FromMs, at));
            }
            catch (Exception)
            {
                sErrors++;
                SwallowedErrors.Note();
            }
        }

        // An Ob line. True when the buffer took it (a transform of an object in motion);
        // false when the caller applies it as before, after anything it has to follow was brought up to date.
        internal static bool Take(string[] f, Converter<ulong, ObjectGuid> alias, Predicate<ulong> walking)
        {
            return TakeCore(f, alias, walking);
        }

        internal static bool OwnsObject(ulong localObjectId)
        {
            Track track;
            return HoldMs > 0.0 && sTracks.TryGetValue(localObjectId, out track) && Admit(track) && track.Queue.Count > 0;
        }

        internal static bool IsPlayoutDriven(ulong localObjectId)
        {
            return OwnsObject(localObjectId) || (HoldMs > 0.0 && sPlayoutDriven.ContainsKey(localObjectId));
        }

        internal static void BarrierForObject(ObjectGuid obj)
        {
            if (obj.IsValid && sTracks.Count > 0)
            {
                Barrier(obj);
            }
        }

        internal static void NoteRiderVehicle(ulong localSim, ulong localVehicle)
        {
            if (localSim == 0uL)
            {
                return;
            }

            if (localVehicle == 0uL)
            {
                sRiderVehicle.Remove(localSim);
            }
            else
            {
                sRiderVehicle[localSim] = localVehicle;
            }
        }

        internal static void SetRiderActive(ulong localSim, bool active)
        {
            if (localSim == 0uL)
            {
                return;
            }

            if (active)
            {
                sActiveRiders[localSim] = true;
            }
            else
            {
                sActiveRiders.Remove(localSim);
            }
        }

        // The riders noted in this vehicle (NoteRiderVehicle), for the motion watch: a write on the car a watched Sim
        // rides in is noted on that Sim. Empty when none.
        internal static ulong[] RidersOf(ulong localVehicle)
        {
            if (localVehicle == 0uL || sRiderVehicle.Count == 0)
            {
                return new ulong[0];
            }

            List<ulong> riders = new List<ulong>();
            foreach (KeyValuePair<ulong, ulong> pair in sRiderVehicle)
            {
                if (pair.Value == localVehicle)
                {
                    riders.Add(pair.Key);
                }
            }

            return riders.ToArray();
        }

        internal static bool IsRiderActive(ulong localSim)
        {
            return localSim != 0uL && sActiveRiders.Count > 0 && sActiveRiders.ContainsKey(localSim);
        }

        internal static void ClearRiders()
        {
            sActiveRiders.Clear();
            sRiderVehicle.Clear();
        }

        // Plays out what is buffered when a vehicle route finishes (Ve) and drops the empty track, so Vehicles.Tick can
        // apply Ve's endpoint pose without being blocked. Every pose is the vehicle's Ob SetTransform:m record, which
        // carries no server tick, so all of them go (endTick is kept for the module's call).
        internal static void EndVehicleRoute(ObjectGuid obj, long endTick)
        {
            if (!obj.IsValid || sTracks.Count == 0)
            {
                return;
            }

            Track track;
            if (!sTracks.TryGetValue(obj.Value, out track) || !Admit(track))
            {
                return;
            }

            if (sPlayoutDriven.Count >= 512 && !sPlayoutDriven.ContainsKey(obj.Value))
            {
                sPlayoutDriven.Clear();
            }

            sPlayoutDriven[obj.Value] = true;
            if (track.Queue.Count > 0)
            {
                sBarriers++;
                FinishThrough(track, sDelayed ? sLineArrivedMs : long.MaxValue);
            }

            if (track.Queue.Count == 0)
            {
                sTracks.Remove(obj.Value);
            }
        }

        private static bool TakeCore(string[] f, Converter<ulong, ObjectGuid> alias, Predicate<ulong> walking)
        {
            double hold = HoldMs;
            if (f == null || f.Length < 3 || alias == null)
            {
                return false;
            }

            if ((hold <= 0.0 && sTracks.Count == 0) || f.Length < 5)
            {
                return false;
            }

            try
            {
                ulong serverId;
                serverId = ulong.Parse(f[2], CultureInfo.InvariantCulture);

                ObjectGuid obj = alias(serverId);
                if (!obj.IsValid)
                {
                    return false;
                }

                if (f[3] != "SetTransform:m")
                {
                    Barrier(obj); // some other placement of it, or of something riding in a buffered object
                    return false;
                }

                // BoundaryState join snapshots (seq 0) must apply inline in snapshot order (after Z, before Po/A/E/R),
                // run TransformGuard + PromoteSimAndLotDetail, and never mark parked snapshot vehicles as playout-driven.
                if (f[0] == "0")
                {
                    Barrier(obj);
                    return false;
                }

                Track track;
                bool known = sTracks.TryGetValue(obj.Value, out track);
                if (known && !Admit(track))
                {
                    known = false; // rejected and removed: this pose begins a new track under the current binding
                    track = null;
                }

                Matrix44 transform;
                if (!ParseTransform(f[4], out transform))
                {
                    if (known)
                    {
                        Finish(track);
                    }

                    return false;
                }

                if (!PlayoutClock.IsValidTransformPos(transform.pos.x, transform.pos.y, transform.pos.z))
                {
                    Barrier(obj); // out-of-world teleport (-20000): flush buffered poses and let BoundaryReplay move & detach
                    return false;
                }

                if (sDelayed)
                {
                    return false; // offered when it arrived (LineDelay.Arrive) and left to the caller then
                }

                if (hold <= 0.0 || (walking != null && walking(obj.Value)))
                {
                    if (known)
                    {
                        Finish(track);
                        sTracks.Remove(obj.Value);
                    }

                    return false;
                }

                long now = NowMs;
                long at = LineClock.Effective(now); // now, or with playout.stamped the pose's stamp plus the offset
                if (!known)
                {
                    track = new Track();
                    track.Object = obj;
                    track.Stamp = SessionStamp.Bind(PresentationSession.Current, serverId);
                    sTracks[obj.Value] = track;
                }

                if (hold > 0.0)
                {
                    if (sPlayoutDriven.Count >= 512 && !sPlayoutDriven.ContainsKey(obj.Value))
                    {
                        sPlayoutDriven.Clear();
                    }

                    sPlayoutDriven[obj.Value] = true;
                }

                if (known)
                {
                    long arrivalGap = now - track.LastArrivalMs;
                    if (arrivalGap > sArrivalGapMaxMs)
                    {
                        sArrivalGapMaxMs = arrivalGap;
                        sStampGapMs = at - track.LastStampMs;
                    }
                }

                // PlayoutClock: with playout.stall-resume 0 or the stamps off, the rule before piece 7 (a frame stall, a
                // backlog or starved input restarts the track); with it on, a stall is played through and starved input
                // resumes from the last pose.
                int decision = PlayoutClock.Decide(known, track.Queue.Count, now, sLastUpdateMs, track.LastArrivalMs, IdleMs,
                    LineClock.Stamped, StallResume, ResumeMs);
                if (decision == PlayoutClock.StallCaught)
                {
                    sStallCaught++;
                }
                else if (decision == PlayoutClock.Resumed)
                {
                    sResumed++;
                }

                if (PlayoutClock.Restarts(decision))
                {
                    // The first pose of a move (or the updates stopped coming): shown at once, the buffer starts behind it.
                    if (PlayoutClock.CountsStalled(decision))
                    {
                        sStalled++;
                    }

                    Finish(track);
                    track.From = transform;
                    track.FromMs = at;
                    track.ShownMs = 0L;
                    track.Progress = 0.0;
                    track.Playing = false;
                    track.ArrivalCount = 0;
                    NoteArrival(track, now, at);
                    sDirect++;
                    Schedule();
                    if (!sOnArrival)
                    {
                        return false;
                    }

                    // With the line delay on, this pose waits as the first of the queue: nothing is placed until it
                    // has waited the hold.
                    Pose first = new Pose();
                    first.Transform = transform;
                    first.ArrivedMs = at;
                    track.Queue.Add(first);
                    BoundaryReplay.Objects.Applied++;
                    sTaken++;
                    return true;
                }

                if (track.Queue.Count > 0 && track.Queue[track.Queue.Count - 1].ArrivedMs == at)
                {
                    track.Queue[track.Queue.Count - 1].Transform = transform;
                }
                else
                {
                    Pose pose = new Pose();
                    pose.Transform = transform;
                    pose.ArrivedMs = at;
                    track.Queue.Add(pose);
                }

                NoteArrival(track, now, at);
                BoundaryReplay.Objects.Applied++;
                sTaken++;
                Schedule();
                return true;
            }
            catch (Exception)
            {
                sErrors++;
                SwallowedErrors.Note();
                return false;
            }
        }

        // A Sim position line (Pz). True when it now waits for the object the Sim rides in.
        internal static bool Defer(string line, string[] f, Converter<ulong, ObjectGuid> alias, Converter<string[], string> applyLines)
        {
            if (sTracks.Count == 0 || sApplyingDeferred || f.Length < 3)
            {
                return false;
            }

            try
            {
                sApplyLines = applyLines;
                sAlias = alias;
                ulong simId = ulong.Parse(f[2], CultureInfo.InvariantCulture);
                Track carrier = Carrier(alias(simId));
                if (carrier == null || !Admit(carrier) || carrier.Queue.Count == 0)
                {
                    return false;
                }

                Pose newest = null;
                for (int i = carrier.Queue.Count - 1; i >= 0; i--)
                {
                    if (!sDelayed || carrier.Queue[i].ArrivedMs <= sLineArrivedMs)
                    {
                        newest = carrier.Queue[i];
                        break;
                    }
                }

                if (newest == null)
                {
                    return false; // the object has already passed every pose that had arrived when this line did
                }

                if (newest.Then == null)
                {
                    newest.Then = new StampedLines();
                }

                // The Sim was resolved now: if its id is rebound before the line is released, the line is stale.
                newest.Then.Add(line, SessionStamp.Bind(PresentationSession.Current, simId));
                sDeferred++;
                return true;
            }
            catch (Exception)
            {
                sErrors++;
                SwallowedErrors.Note();
                return false;
            }
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "hold_ms:" + HoldMs.ToString("F0", c) + "/tracks:" + sTracks.Count.ToString(c) + "/taken:" + sTaken.ToString(c)
                + "/direct:" + sDirect.ToString(c) + "/played:" + sPosesPlayed.ToString(c) + "/updates:" + sUpdates.ToString(c)
                + "/barriers:" + sBarriers.ToString(c) + "/deferred:" + sDeferred.ToString(c) + "/catchups:" + sCatchUps.ToString(c)
                + "/dry:" + sDry.ToString(c) + "/stalled:" + sStalled.ToString(c) + "/dropped:" + sDropped.ToString(c) + "/errors:" + sErrors.ToString(c)
                + "/lag_ms:" + sLagMs.ToString("F0", c) + "/speed:" + sSpeed.ToString("F2", c) + "/interval_ms:" + sIntervalMs.ToString("F1", c)
                + "/limited:" + sLimited.ToString(c) + "/limit_jumps:" + sLimitJumps.ToString(c)
                + "/stale_tracks:" + sStaleTracks.ToString(c)
                + "/stallCaught:" + sStallCaught.ToString(c) + "/resumed:" + sResumed.ToString(c)
                + "/stallResume:" + (StallResume ? "1" : "0") + "/arrivalGapMaxMs:" + sArrivalGapMaxMs.ToString(c)
                + "/stampGapMs:" + sStampGapMs.ToString(c)
                + "/" + LineDelay.Report();
        }

        // Piece 7 part 3 (BaselineTxn's NotRiding): true while obj rides a buffered object whose track has poses waiting.
        internal static bool RidesBuffered(ObjectGuid obj)
        {
            if (sTracks.Count == 0 || !obj.IsValid)
            {
                return false;
            }

            Track carrier = Carrier(obj);
            return carrier != null && carrier.Queue.Count > 0;
        }

        // The buffered object this one rides in (itself excluded), through its slot parents or active rider link.
        private static Track Carrier(ObjectGuid obj)
        {
            ObjectGuid at = obj;
            for (int i = 0; i < MaxParents && at.IsValid; i++)
            {
                at = Slots.GetParentId(at);
                Track track;
                if (at.IsValid && sTracks.TryGetValue(at.Value, out track))
                {
                    return track;
                }
            }

            ulong vehicleId;
            Track riderTrack;
            if (obj.IsValid && sRiderVehicle.TryGetValue(obj.Value, out vehicleId)
                && sTracks.TryGetValue(vehicleId, out riderTrack))
            {
                return riderTrack;
            }

            return null;
        }

        private static void Barrier(ObjectGuid obj)
        {
            Track track;
            if (!sTracks.TryGetValue(obj.Value, out track))
            {
                track = Carrier(obj);
            }

            if (track != null && track.Queue.Count > 0)
            {
                sBarriers++;
                // A line that waited the line delay follows the object only up to the poses that had arrived when the
                // line did: the newer ones are still ahead of what the client shows.
                FinishThrough(track, sDelayed ? sLineArrivedMs : long.MaxValue);
            }
        }

        // Bring the copy to its newest received pose now and release every line that waited on the way.
        private static void Finish(Track track)
        {
            FinishThrough(track, long.MaxValue);
        }

        // The same, up to the newest pose that arrived no later than arrivedBy; later poses stay queued.
        private static void FinishThrough(Track track, long arrivedBy)
        {
            if (!Admit(track))
            {
                return; // a stale track places nothing, not even its newest pose
            }

            int count = 0;
            while (count < track.Queue.Count && track.Queue[count].ArrivedMs <= arrivedBy)
            {
                count++;
            }

            FinishCount(track, count);
        }

        private static void FinishCount(Track track, int count)
        {
            if (count <= 0)
            {
                return;
            }

            if (count > track.Queue.Count)
            {
                count = track.Queue.Count;
            }

            StampedLines due = null;
            for (int i = 0; i < count; i++)
            {
                due = Collect(due, track.Queue[i]);
            }

            track.PlaceAt(track.Queue[count - 1].Transform, track.Queue[count - 1].ArrivedMs);
            track.Queue.RemoveRange(0, count);
            Place(track.Object, track.From);
            Release(track, due);
        }

        private static StampedLines Collect(StampedLines due, Pose pose)
        {
            if (pose.Then != null && pose.Then.Count > 0)
            {
                if (due == null)
                {
                    due = new StampedLines();
                }

                due.AddFrom(pose.Then);
            }

            return due;
        }

        // The lines that waited for a pose this object has now reached. Each is a seat position of a Sim that rode in
        // the object when the line arrived. A Sim that has left it since (the slot detach of a get-out is applied on
        // arrival, while the object is still a hold behind) is no longer where that line says: applied, the line put
        // the copy back at the taxi's seat 6.9 m from where the get-out had just placed it, as a "mirror posture snap"
        // (two-lots-travel-stability with playout.hold-ms 120, 2026-11-15: motion 061417-c2 at 19:14:44.464 and
        // 062012). Such a line is dropped.
        // A line whose Sim was rebound since it was deferred (or whose track went stale) is recorded as stale instead.
        private static void Release(Track track, StampedLines held)
        {
            if (held == null || sApplyLines == null)
            {
                return;
            }

            List<string> due = held.Take(PresentationSession.Current, track.Stamp, OwnerName, sStaleSink);
            for (int i = due.Count - 1; i >= 0; i--)
            {
                if (!StillRides(due[i], track))
                {
                    due.RemoveAt(i);
                    sDropped++;
                }
            }

            if (due.Count == 0)
            {
                return;
            }

            bool before = sApplyingDeferred;
            sApplyingDeferred = true;
            try
            {
                sApplyLines(due.ToArray());
            }
            catch (Exception)
            {
                sErrors++;
                SwallowedErrors.Note();
            }
            finally
            {
                sApplyingDeferred = before;
            }
        }

        private static bool StillRides(string line, Track track)
        {
            try
            {
                string[] f = line.Split('|');
                return sAlias == null || f.Length < 3 || Carrier(sAlias(ulong.Parse(f[2], CultureInfo.InvariantCulture))) == track;
            }
            catch (Exception)
            {
                sErrors++;
                SwallowedErrors.Note();
                return false;
            }
        }

        private static void NoteArrival(Track track, long now, long at)
        {
            track.LastArrivalMs = now;
            track.LastStampMs = at;
            if (track.ArrivalCount < ArrivalWindow)
            {
                track.Arrivals[track.ArrivalCount++] = now;
                return;
            }

            Array.Copy(track.Arrivals, 1, track.Arrivals, 0, ArrivalWindow - 1);
            track.Arrivals[ArrivalWindow - 1] = now;
        }

        // The mean time between this object's recent poses: clumps and gaps average out over the window.
        private static double Interval(Track track)
        {
            if (track.ArrivalCount < 3)
            {
                return DefaultIntervalMs;
            }

            double mean = (track.Arrivals[track.ArrivalCount - 1] - track.Arrivals[0]) / (double)(track.ArrivalCount - 1);
            return Math.Max(8.0, Math.Min(mean, 250.0));
        }

        private static void Schedule()
        {
            if (!sScheduled)
            {
                sScheduled = true;
                sLastUpdateMs = NowMs;
                try
                {
                    if (!Simulator.AddObject(new PlayoutTask()).IsValid)
                    {
                        sScheduled = false;
                        sErrors++;
                    }
                }
                catch (Exception)
                {
                    sScheduled = false;
                    sErrors++;
                    SwallowedErrors.Note();
                }
            }
        }

        // One simulator update: every buffered object moves on. False when nothing is left to move.
        private static bool Update()
        {
            long now = NowMs;
            double dt = PlayoutClock.Dt(now, sLastUpdateMs);
            sLastUpdateMs = now;
            sUpdates++;
            double hold = HoldMs;
            double idle = IdleMs;
            bool stamped = LineClock.Stamped;
            bool stallResume = StallResume;
            double resumeMs = ResumeMs;
            sScratch.Clear();
            sScratch.AddRange(sTracks.Keys);
            for (int i = 0; i < sScratch.Count; i++)
            {
                // A line released earlier in this loop can remove or reject another track (a barrier, a reset).
                Track track;
                if (!sTracks.TryGetValue(sScratch[i], out track) || !Admit(track))
                {
                    continue;
                }

                if (hold <= 0.0)
                {
                    Finish(track);
                    sTracks.Remove(sScratch[i]);
                    continue;
                }

                if (track.Queue.Count == 0)
                {
                    // A dry track stays while a resume may still come (PlayoutClock.KeepDry): dropped at idle-ms, it
                    // would restart on its next pose before it could resume.
                    if (!PlayoutClock.KeepDry(now, track.LastArrivalMs, idle, stamped, stallResume, resumeMs))
                    {
                        sTracks.Remove(sScratch[i]);
                    }
                    else if (track.Playing && dt > 0.0)
                    {
                        sDry++;
                    }

                    continue;
                }

                int maxQueue = MaxQueue;
                if (track.Queue.Count >= maxQueue)
                {
                    sCatchUps++;
                    Finish(track);
                    continue;
                }

                if (!track.Playing)
                {
                    if (now - track.Queue[0].ArrivedMs < hold)
                    {
                        continue;
                    }

                    track.Playing = true;
                    if (track.ShownMs == 0L)
                    {
                        track.ShownMs = track.FromMs;
                    }
                }

                if (LineClock.Stamped)
                {
                    // The stamps' playout: the object is shown where the server had it a hold ago. Each pose counts as
                    // having arrived at its stamp plus the clocks' offset, so the poses keep the server's own spacing
                    // however they arrived, and no rate is guessed.
                    // Whole milliseconds, in integers: a double in this game keeps single precision, and a timestamp
                    // of 6e13 ms rounds to a multiple of about 70 minutes in it (boot claude-stage0b: with "now - hold"
                    // in doubles the buffer took 1,429 poses and played none). Only differences become doubles.
                    //
                    // A pose later than the hold was a stall and then a jump to where the object should be by then
                    // (rides fs-2 and fs-3 on boot claude-follow1, another project's build running: slides of 2.9 to
                    // 21.6 m on both clients). So the shown time is the track's own: it follows now minus the hold, and
                    // when it is behind (poses came late, or this client stood still for a frame) it plays the record at
                    // its own pace and stays behind; it makes the lag up only through poses where the object stands
                    // still (PlayoutClock.ShownAtOwnPace, docs/design/playout-stall-own-pace.md). When the poses run out
                    // it stays at the last one's stamp, so what comes next is played from there and nothing is skipped.
                    long target = now - (long)hold;
                    double rate = CatchUpRate;
                    int how;
                    long shown;
                    long stillUntil = 0L;
                    for (int qi = 0; qi < track.Queue.Count && SamePlace(track.From, track.Queue[qi].Transform); qi++)
                    {
                        stillUntil = track.Queue[qi].ArrivedMs;
                    }
                    shown = PlayoutClock.ShownAtOwnPace(track.ShownMs, track.FromMs, now, hold, dt, rate, stillUntil, out how);
                    if (how == PlayoutClock.LimitJump)
                    {
                        sLimitJumps++;
                    }
                    else if (how == PlayoutClock.Limited)
                    {
                        sLimited++;
                    }

                    track.ShownMs = shown;
                    StampedLines reachedLines = null;
                    while (track.Queue.Count > 0 && shown >= track.Queue[0].ArrivedMs)
                    {
                        Pose passed = track.Queue[0];
                        track.Queue.RemoveAt(0);
                        track.From = passed.Transform;
                        track.FromMs = passed.ArrivedMs;
                        reachedLines = Collect(reachedLines, passed);
                        sPosesPlayed++;
                    }

                    if (track.Queue.Count == 0)
                    {
                        track.Progress = 0.0;
                        track.ShownMs = track.FromMs;
                        Place(track.Object, track.From);
                    }
                    else
                    {
                        long span = track.Queue[0].ArrivedMs - track.FromMs;
                        long into = shown - track.FromMs;
                        track.Progress = span <= 0L || into <= 0L ? 0.0 : (into >= span ? 1.0 : (double)into / (double)span);
                        sIntervalMs = span;
                        Place(track.Object, Between(track.From, track.Queue[0].Transform, (float)track.Progress));
                    }

                    sLagMs = hold + (double)(target - shown);
                    sSpeed = how == PlayoutClock.Limited && stillUntil != 0L ? rate : 1.0;
                    Release(track, reachedLines);
                    continue;
                }

                double interval = Interval(track);
                // How far behind its arrival the shown point is; the rate leans towards keeping that at the hold.
                double lag = (now - track.Queue[0].ArrivedMs) + (1.0 - track.Progress) * interval;
                double speed = Math.Max(0.5, Math.Min(1.0 + Gain * (lag - hold) / hold, 2.0));
                sLagMs = lag;
                sSpeed = speed;
                sIntervalMs = interval;
                track.Progress += dt * speed / interval;
                StampedLines due = null;
                while (track.Progress >= 1.0 && track.Queue.Count > 0)
                {
                    Pose reached = track.Queue[0];
                    track.Queue.RemoveAt(0);
                    track.From = reached.Transform;
                    track.FromMs = reached.ArrivedMs;
                    track.Progress -= 1.0;
                    due = Collect(due, reached);
                    sPosesPlayed++;
                }

                if (track.Queue.Count == 0)
                {
                    track.Progress = 0.0;
                    Place(track.Object, track.From);
                }
                else
                {
                    Place(track.Object, Between(track.From, track.Queue[0].Transform, (float)track.Progress));
                }

                Release(track, due);
            }

            return sTracks.Count > 0;
        }

        private static void Place(ObjectGuid obj, Matrix44 transform)
        {
            if (!Sims3.SimIFace.Objects.IsValid(obj) || !PlayoutClock.IsValidTransformPos(transform.pos.x, transform.pos.y, transform.pos.z))
            {
                return;
            }

            BoundaryReplay.Target target = BoundaryReplay.Objects;
            if (target.Instance == null && target.Holder != null)
            {
                target.Instance = target.Holder.GetValue(null);
            }

            IObjects objects = target.Instance as IObjects;
            if (objects == null)
            {
                return;
            }

            string context = SacsRecorder.LocalContext;
            SacsRecorder.LocalContext = "server placement (Ob)";
            try
            {
                objects.SetTransform(obj, transform);
                TransformGuard.After(objects, obj, transform); // a facing the game left invalid (TransformGuard.cs)
            }
            catch (Exception)
            {
                sErrors++;
                SwallowedErrors.Note();
            }
            finally
            {
                SacsRecorder.LocalContext = context;
            }
        }

        private static bool ParseTransform(string text, out Matrix44 transform)
        {
            transform = new Matrix44();
            string[] p = text.Split('~');
            if (p.Length < 16)
            {
                return false;
            }

            float[] v = new float[16];
            for (int i = 0; i < 16; i++)
            {
                v[i] = float.Parse(p[i], CultureInfo.InvariantCulture);
                if (float.IsNaN(v[i]) || float.IsInfinity(v[i]))
                {
                    return false;
                }
            }

            transform = new Matrix44(new Vector4(v[0], v[1], v[2], v[3]), new Vector4(v[4], v[5], v[6], v[7]),
                new Vector4(v[8], v[9], v[10], v[11]), new Vector4(v[12], v[13], v[14], v[15]));
            return true;
        }

        // The pose a fraction t of the way from a to b: the place in a straight line, each axis turned towards b's and
        // kept at its own length (a plain mix of two rotations would shrink the object mid-turn).
        // The same position, exactly: a pose of an object standing still (the server sends what its game holds).
        private static bool SamePlace(Matrix44 a, Matrix44 b)
        {
            return a.pos.x == b.pos.x && a.pos.y == b.pos.y && a.pos.z == b.pos.z;
        }

        private static Matrix44 Between(Matrix44 a, Matrix44 b, float t)
        {
            if (t <= 0f)
            {
                return a;
            }

            if (t >= 1f)
            {
                return b;
            }

            return new Matrix44(Axis(a.right, b.right, t), Axis(a.up, b.up, t), Axis(a.at, b.at, t),
                new Vector4(a.pos.x + (b.pos.x - a.pos.x) * t, a.pos.y + (b.pos.y - a.pos.y) * t, a.pos.z + (b.pos.z - a.pos.z) * t, b.pos.w));
        }

        private static Vector4 Axis(Vector4 a, Vector4 b, float t)
        {
            float x = a.x + (b.x - a.x) * t;
            float y = a.y + (b.y - a.y) * t;
            float z = a.z + (b.z - a.z) * t;
            double mixed = Math.Sqrt(x * x + y * y + z * z);
            double from = Math.Sqrt(a.x * a.x + a.y * a.y + a.z * a.z);
            double to = Math.Sqrt(b.x * b.x + b.y * b.y + b.z * b.z);
            if (mixed < 1e-6 || double.IsNaN(mixed))
            {
                return b; // opposite axes (a half turn in one step): no direction between them, take the new one
            }

            float scale = (float)((from + (to - from) * t) / mixed);
            return new Vector4(x * scale, y * scale, z * scale, b.w);
        }

        private sealed class PlayoutTask : Sims3.SimIFace.Task
        {
            public override void Simulate()
            {
                bool keep;
                ServerHostMain.SpanEnter(FrameLedger.Playout); // piece 7: the playout's update as its own class
                try
                {
                    keep = Update();
                }
                catch (Exception)
                {
                    sErrors++;
                    SwallowedErrors.Note();
                    keep = false;
                    try
                    {
                        List<Track> snapshot = new List<Track>(sTracks.Values);
                        sTracks.Clear();
                        for (int i = 0; i < snapshot.Count; i++)
                        {
                            Finish(snapshot[i]);
                        }
                    }
                    catch (Exception)
                    {
                        // Best-effort track cleanup during Simulate exception teardown before dropping remaining tracks.
                        SwallowedErrors.Note();
                        sTracks.Clear();
                    }

                    if (sTracks.Count > 0)
                    {
                        keep = true;
                    }
                }
                finally
                {
                    ServerHostMain.SpanLeave();
                }

                if (!keep)
                {
                    sScheduled = false;
                    Simulator.DestroyObject(ObjectId);
                }
            }
        }
    }

    // Public bridge for the reloadable Presentation assembly (Presentation/Vehicles.cs) to ask whether the playout
    // is placing a vehicle and to coordinate barriers and riders without duplicating playout state. The playout takes
    // a vehicle's transform from its Ob SetTransform:m record only; the module feeds it nothing.
    public static class VehiclePlayoutBridge
    {
        public static bool OwnsObject(ulong localObjectId)
        {
            return TransformPlayout.OwnsObject(localObjectId);
        }

        public static bool IsPlayoutDriven(ulong localObjectId)
        {
            return TransformPlayout.IsPlayoutDriven(localObjectId);
        }

        public static void BarrierForObject(ObjectGuid obj)
        {
            TransformPlayout.BarrierForObject(obj);
        }

        public static void EndVehicleRoute(ObjectGuid obj, long endTick)
        {
            TransformPlayout.EndVehicleRoute(obj, endTick);
        }

        public static void NoteRiderVehicle(ulong localSim, ulong localVehicle)
        {
            TransformPlayout.NoteRiderVehicle(localSim, localVehicle);
        }

        public static void SetRiderActive(ulong localSim, bool active)
        {
            TransformPlayout.SetRiderActive(localSim, active);
        }

        public static ulong[] RidersOf(ulong localVehicle)
        {
            return TransformPlayout.RidersOf(localVehicle);
        }

        public static bool IsRiderActive(ulong localSim)
        {
            return TransformPlayout.IsRiderActive(localSim);
        }

        public static void ClearRiders()
        {
            TransformPlayout.ClearRiders();
        }
    }
}
