using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Client side: the stream lines applied while a copy is in a stair climb, and the hold on its animation lines
    //.
    //
    // A copy that is left in the game's stair wait never walks again. Which copy does it is not known ahead (Kaylynn on
    // one boot, Mortimer on the next, at the same point of the same stairs), so the motion watch, which follows named
    // Sims, was never on the right one. The walks module opens a record here when a copy's climb begins and closes it
    // when the climb ends; in between, every line the replay loop applies is looked at once:
    //  - a line that names the Sim (its id is in the line, or the line's driver was created for the Sim by an A line)
    //    is kept with its time since the climb began;
    //  - every other line is counted by kind.
    // With no climb under way the cost is one count check a line, plus a dictionary write for each A line
    // (driver -> host), kept so a later line that names only the driver finds its Sim.
    //
    // What the record showed (boot claude-climblines1, Bella): 666 ms into the copy's climb the client applied
    // An|s|10000, a StartPose. The game's stairs start the Sim's default pose when its native traversal ends
    // (Stairs.OnStairsCompleted -> Sim.StartDefaultPose); the animation recorder sends that call. On a copy that is
    // behind the server the pose lands in the middle of the copy's own traversal, replaces the stair animation, and the
    // traversal never reports back. Staged on the same boot: the same pose started 300 ms into a healthy climb on one
    // client left that copy in the stair wait, the other client's copy finished the climb.
    //
    // The hold: an animation line for a Sim whose copy is in the stair wait is kept and applied, in order, when the
    // climb ends. A native traversal owns the copy's animation until it reports back. walk.stair-line-hold 0 turns the
    // hold off; walk.stair-line-hold-cap is how long (s) a climb may hold lines before they are applied anyway.
    //
    // The pose at the climb's end (walk.stair-pose-drop, 1 by default since 2026-11-16: on in the 16 passes of 16
    // valid two-lots-travel-stability rides of series g and h; 0 applies the pose as before). The game's stairs
    // start the Sim's default pose when a traversal ends (Stairs.OnStairsCompleted -> Sim.StartDefaultPose), on
    // whichever game ran the traversal: the copy's own climb does it for the copy. The server's line for the same
    // call is held with the others and was applied when the climb ended, by which time the copy's next leg had
    // begun: the pose replaced that leg's first steps and the copy stood about 200 ms longer at the top of the stairs
    // than the server's Sim (rides 191351 and 192850-c2 on boot claude-follow1: the copy within 60 ms of the server
    // through the climb, its first step after it 264 ms after the held lines went on in both, against 231 and 132 ms
    // after the top on the server; the scorer read 0.65x and 0.48x the server's pace for 1 s). With the tunable at 1
    // a StartPose held through a climb that ended is dropped; the other held lines (flags) are applied as before.
    // The server's pose can also arrive after the copy's climb ended (the copy climbs within about 60 ms of the
    // server's Sim, the line is played later by the playout hold): nothing was held then, the pose landed on the
    // copy's next leg and it stood 399 ms at the top against 200 on the server (ride 005441 client 1, boot
    // claude-pose1; with the pose held and dropped: 200 and 178 ms, ride 201355). So a climb that ended without a
    // pose among its held lines waits for one: the first StartPose for that Sim within walk.stair-pose-late-ms of the
    // climb's end, while the copy is still in its own walk, is dropped too. A copy whose walk has ended gets the pose.
    //
    // The records belong to the presentation session (PresentationSession.cs, internal documentation piece 1).
    // The walks module opens a record under the copy's local id, and a held line resolved its Sim when it was held, so
    // a record is stamped with the session it began in and, from its first held line, the Sim's server id and binding;
    // each held line carries the same stamp for the id it names. A reset drops every record and the pose bookkeeping.
    // A record whose stamp is no longer current (its Sim's server id was rebound) releases nothing: End and Peek hand
    // back nothing for it and its held lines are recorded as stale. sWalkKinds stays: it counts what was applied, for
    // the report, and telemetry.epoch is what restarts it.
    // Public: the walks module is its own assembly.
    public static class ClimbLines
    {
        private const int KeptPerClimb = 40;
        private const int KeptLength = 150;
        private const int DriverCap = 6000;
        private const int HeldCap = 64;
        private const string OwnerName = "climb";

        private sealed class Record
        {
            public string IdText;
            public long BeganMs;
            public SessionStamp Stamp;
            public List<string> Lines = new List<string>();
            public int Dropped;
            public Dictionary<string, int> Others = new Dictionary<string, int>();
            public StampedLines Held = new StampedLines();
            public bool HoldOver;
            public int ReleasedEarly;
        }

        private static readonly SessionLineSink sStaleSink = new SessionLineSink(ServerHostMain.RecordStaleGenerationLine);
        private static readonly SessionLineSink sDroppedSink = new SessionLineSink(ServerHostMain.RecordResetDroppedLine);

        static ClimbLines()
        {
            PresentationSession.Current.Register(new SessionOwner());
        }

        // The records and the pose bookkeeping as a store of the presentation session. Returns the held lines dropped.
        private sealed class SessionOwner : ISessionOwned
        {
            public string Name
            {
                get { return OwnerName; }
            }

            public int Drop(int newGeneration)
            {
                int lines = 0;
                foreach (KeyValuePair<ulong, Record> pair in sRecords)
                {
                    lines += pair.Value.Held.Drain(sDroppedSink);
                }

                sRecords.Clear();
                sDriverHosts.Clear();
                sPoseDue.Clear();
                sLateSims.Clear();
                sLateMs.Clear();
                return lines;
            }
        }

        // True when the record may still release its lines. A stale record is closed: removed, and its held lines
        // recorded as stale, never applied.
        private static bool Admit(ulong sim, Record record)
        {
            if (record.Stamp == null || record.Stamp.Current(PresentationSession.Current))
            {
                return true;
            }

            sRecords.Remove(sim);
            record.HoldOver = true;
            PresentationSession.Current.NoteStale(OwnerName, record.Held.Drain(sStaleSink));
            return false;
        }

        private static readonly Dictionary<ulong, Record> sRecords = new Dictionary<ulong, Record>();
        private static readonly Dictionary<string, string> sDriverHosts = new Dictionary<string, string>();
        public static long Opened;
        public static long Kept;
        public static long HeldTotal;
        public static long ReleasedTotal;
        public static long PosesDropped;
        // The calls of the lines the last release applied, and how many poses it dropped: for the walk's note.
        public static string LastRelease = "";
        // Climbs that ended without a pose among their held lines, by Sim: when (ms). And the late poses dropped
        // since the walks module last asked (for its notes).
        private static readonly Dictionary<ulong, long> sPoseDue = new Dictionary<ulong, long>();
        private static readonly List<ulong> sLateSims = new List<ulong>();
        private static readonly List<long> sLateMs = new List<long>();
        public static long LatePosesDropped;
        private static int sLastDropped;
        // Lines that named a Sim and were applied while its copy was in a walk of its own, by kind (An by its call):
        // the count of chances for a line from the server's future to land on a copy that is not there yet
        // (sync architecture review 2026-11-15, stage 0c). The walk's own lines are left out.
        public static long WalkLines;
        private static readonly Dictionary<string, int> sWalkKinds = new Dictionary<string, int>();
        private static double sEpoch;

        private static long NowMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        public static void Begin(ulong sim)
        {
            sPoseDue.Remove(sim);
            Record old;
            if (sRecords.TryGetValue(sim, out old))
            {
                sRecords.Remove(sim);
                Release(old, false);
            }

            Record record = new Record();
            record.IdText = sim.ToString(CultureInfo.InvariantCulture);
            record.BeganMs = NowMs();
            record.Stamp = SessionStamp.Session(PresentationSession.Current);
            sRecords[sim] = record;
            Opened++;
        }

        private static string OthersText(Record record)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            foreach (KeyValuePair<string, int> pair in record.Others)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(pair.Key).Append('x').Append(pair.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (record.Dropped > 0)
            {
                sb.Append(" (and ").Append(record.Dropped.ToString(CultureInfo.InvariantCulture)).Append(" more naming the Sim)");
            }

            if (record.ReleasedEarly > 0)
            {
                sb.Append(" (the hold's cap applied ").Append(record.ReleasedEarly.ToString(CultureInfo.InvariantCulture)).Append(" held animation lines early)");
            }

            return sb.ToString();
        }

        // The record so far, left open: the lines kept ("+ms line"), the other lines by kind, the animation lines held.
        public static string[] Peek(ulong sim, out string others, out int held)
        {
            others = "";
            held = 0;
            Record record;
            if (!sRecords.TryGetValue(sim, out record) || !Admit(sim, record))
            {
                return new string[0];
            }

            others = OthersText(record);
            held = record.Held.Count;
            return record.Lines.ToArray();
        }

        // Closes the record: the lines kept for this Sim's climb, oldest first, the other lines by kind, and how many
        // held animation lines were applied now.
        public static string[] End(ulong sim, out string others, out int released)
        {
            others = "";
            released = 0;
            Record record;
            if (!sRecords.TryGetValue(sim, out record) || !Admit(sim, record))
            {
                return new string[0];
            }

            sRecords.Remove(sim); // first: a line applied below must not be held again
            released = Release(record, true);
            if (sLastDropped == 0 && Tunables.Get("walk.stair-pose-drop", 1.0) >= 1.0)
            {
                if (sPoseDue.Count >= 64)
                {
                    sPoseDue.Clear();
                }

                sPoseDue[sim] = NowMs();
            }

            others = OthersText(record);
            return record.Lines.ToArray();
        }

        // The server's end-of-stairs pose, arriving after this copy's own climb ended: true = dropped.
        private static bool LatePose(ulong obj, string[] f)
        {
            long since;
            if (!sPoseDue.TryGetValue(obj, out since))
            {
                return false;
            }

            long late = NowMs() - since;
            if (late > (long)Tunables.Get("walk.stair-pose-late-ms", 1000.0) || !ServerHostMain.IsClientWalking(obj))
            {
                sPoseDue.Remove(obj);
                return false;
            }

            if (f.Length <= 3 || f[3] != "s")
            {
                return false;
            }

            sPoseDue.Remove(obj);
            PosesDropped++;
            LatePosesDropped++;
            if (sLateSims.Count < 16)
            {
                sLateSims.Add(obj);
                sLateMs.Add(late);
            }

            return true;
        }

        // One late pose dropped since the last call (the walks module notes it against the Sim); false = none.
        public static bool TakeLateDrop(out ulong sim, out long lateMs)
        {
            sim = 0;
            lateMs = 0L;
            if (sLateSims.Count == 0)
            {
                return false;
            }

            sim = sLateSims[0];
            lateMs = sLateMs[0];
            sLateSims.RemoveAt(0);
            sLateMs.RemoveAt(0);
            return true;
        }

        // climbEnded: the copy's own traversal reported back (it has started its default pose itself).
        // Lines of a stale record, or naming an id rebound since they were held, are recorded as stale and not counted.
        private static int Release(Record record, bool climbEnded)
        {
            record.HoldOver = true;
            LastRelease = "";
            sLastDropped = 0;
            if (record.Held.Count == 0)
            {
                return 0;
            }

            List<string> lines = record.Held.Take(PresentationSession.Current, record.Stamp, OwnerName, sStaleSink);
            int n = lines.Count;
            if (n == 0)
            {
                return 0;
            }

            bool dropPoses = climbEnded && Tunables.Get("walk.stair-pose-drop", 1.0) >= 1.0;
            int dropped = 0;
            System.Text.StringBuilder calls = new System.Text.StringBuilder();
            string[][] held = new string[n][];
            for (int i = 0; i < n; i++)
            {
                held[i] = lines[i].Split('|');
            }

            for (int i = 0; i < held.Length; i++)
            {
                try
                {
                    string call = held[i].Length > 3 ? held[i][3] : "?";
                    if (calls.Length < 40)
                    {
                        calls.Append(calls.Length == 0 ? "" : " ").Append(call);
                    }

                    if (dropPoses && call == "s")
                    {
                        dropped++;
                        PosesDropped++;
                        continue;
                    }

                    ServerHostMain.ReplayAnimation(held[i]);
                }
                catch (Exception)
                {
                    SwallowedErrors.Note();
                }
            }

            sLastDropped = dropped;
            LastRelease = calls.ToString() + (dropped > 0 ? "; " + dropped.ToString(CultureInfo.InvariantCulture) + " end-of-stairs pose dropped" : "");
            ReleasedTotal += n - dropped;
            return n;
        }

        // The animation replay asks before it applies a line for this object: true when the line was kept for the end
        // of the object's stair climb.
        internal static bool HoldAnimation(ulong obj, string[] f)
        {
            if (sPoseDue.Count != 0 && LatePose(obj, f))
            {
                return true;
            }

            if (sRecords.Count == 0)
            {
                return false;
            }

            Record record;
            if (!sRecords.TryGetValue(obj, out record) || record.HoldOver || !Admit(obj, record))
            {
                return false;
            }

            if (Tunables.Get("walk.stair-line-hold", 1.0) < 1.0)
            {
                return false;
            }

            if (record.Held.Count >= HeldCap || NowMs() - record.BeganMs > (long)(Tunables.Get("walk.stair-line-hold-cap", 15.0) * 1000.0))
            {
                record.ReleasedEarly += Release(record, false); // in order, then this line after them
                return false;
            }

            // The line names the Sim by its server id (f[2]); obj is what that id resolved to now. The record takes the
            // id's binding from its first held line: the walks module opens it under the local id only.
            ulong serverId;
            SessionStamp stamp = SessionStamp.Session(PresentationSession.Current);
            if (f.Length > 2 && ulong.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out serverId))
            {
                stamp.BindTo(PresentationSession.Current, serverId);
                record.Stamp.BindTo(PresentationSession.Current, serverId);
            }

            record.Held.Add(string.Join("|", f), stamp);
            HeldTotal++;
            return true;
        }

        private static void CountWalkLine(string[] f)
        {
            if (f.Length < 3)
            {
                return;
            }

            string kind = f[1];
            if (kind == "Pz" || kind == "Rs" || kind == "Rt" || kind == "Rte" || kind == "Rx" || kind == "Rh" || kind == "Ru" || kind == "Ne" || kind == "Vp")
            {
                return;
            }

            string idText = f[2];
            string host;
            if (sDriverHosts.TryGetValue(idText, out host))
            {
                idText = host;
            }

            ulong id;
            if (idText.Length < 12 || !ulong.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out id) || !ServerHostMain.IsClientWalking(id))
            {
                return;
            }

            double epoch = Tunables.Get("telemetry.epoch", 0.0);
            if (epoch != sEpoch)
            {
                sEpoch = epoch;
                sWalkKinds.Clear();
                WalkLines = 0;
            }

            if (kind == "An" && f.Length > 3)
            {
                kind = "An:" + f[3];
            }

            int n;
            sWalkKinds.TryGetValue(kind, out n);
            sWalkKinds[kind] = n + 1;
            WalkLines++;
        }

        // "total (kind xN ...)" for the lines applied to walking copies since the counts began.
        public static string WalkLinesReport()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append(WalkLines.ToString(CultureInfo.InvariantCulture)).Append(" (");
            bool first = true;
            foreach (KeyValuePair<string, int> pair in sWalkKinds)
            {
                if (!first) sb.Append(' ');
                first = false;
                sb.Append(pair.Key).Append('x').Append(pair.Value.ToString(CultureInfo.InvariantCulture));
            }

            return sb.Append(')').ToString();
        }

        internal static void Applied(string line, string[] f)
        {
            try
            {
                if (f.Length > 3 && f[1] == "A")
                {
                    if (sDriverHosts.Count >= DriverCap)
                    {
                        sDriverHosts.Clear();
                    }

                    sDriverHosts[f[2]] = f[3];
                }

                CountWalkLine(f);
                if (sRecords.Count == 0)
                {
                    return;
                }

                string host = null;
                if (f.Length > 2)
                {
                    sDriverHosts.TryGetValue(f[2], out host);
                }

                long now = NowMs();
                foreach (KeyValuePair<ulong, Record> pair in sRecords)
                {
                    Record record = pair.Value;
                    if (line.IndexOf(record.IdText) >= 0 || (host != null && host == record.IdText))
                    {
                        if (record.Lines.Count >= KeptPerClimb)
                        {
                            record.Dropped++;
                            continue;
                        }

                        record.Lines.Add("+" + (now - record.BeganMs).ToString(CultureInfo.InvariantCulture) + " "
                            + (line.Length > KeptLength ? line.Substring(0, KeptLength) : line).Replace('|', '/'));
                        Kept++;
                    }
                    else
                    {
                        int n;
                        record.Others.TryGetValue(f[1], out n);
                        record.Others[f[1]] = n + 1;
                    }
                }
            }
            catch (Exception)
            {
                SwallowedErrors.Note();
            }
        }
    }
}
