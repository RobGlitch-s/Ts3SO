using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Sl|<sim>: the stream stopped carrying this Sim. The push streams a Sim's lines only while it is one of the
    // targets its controller names (push-on, push-targets: the claimed Sims, every Sim on an interest lot and every Sim
    // within sight of those, PresentationStream.Targets; the parked Rust stream.rs interest_targets still stops at the
    // lot). A Sim that goes out of sight leaves the targets, and from then on SacsRecorder's filter drops every line of
    // it (NearTargets never passes a Sim), its walk's end (Re, Rh) included: a client copy then
    // walked on by itself for minutes and its walk task blocked every presentation reload (Meeka Raccoon, a "Go to Lot"
    // walk, 2026-12-05). Entering the targets already has its record (the fresh target's history snapshot); leaving had
    // none. This is that record: one line per Sim that left, rung when the controller retargets, and always delivered
    // (SacsRecorder lets Sl through as it does Od). The client ends what it still plays from the stream for that copy.
    public static partial class ServerHostMain
    {
        private static long sStreamLeaves;

        // Before `after` replaces `before` as the push's targets: an Sl line for each Sim that is in `before` only. A null
        // `before` (no push running) has no Sim to leave.
        private static void RingStreamLeaves(Dictionary<ulong, bool> before, Dictionary<ulong, bool> after)
        {
            if (before == null || after == null || !SacsRecorder.RingEnabled)
            {
                return;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            foreach (ulong id in before.Keys)
            {
                if (!after.ContainsKey(id))
                {
                    SacsRecorder.RingLine("Sl|" + id.ToString(c));
                    sStreamLeaves++;
                    // The motion watch does not compare a watched Sim between these two notes: the games are not
                    // meant to show the same thing then (motion_watch.py stream_gaps).
                    MotionWatch.Note(id, "left the stream");
                }
            }

            foreach (ulong id in after.Keys)
            {
                if (!before.ContainsKey(id))
                {
                    MotionWatch.Note(id, "joined the stream");
                }
            }
        }
    }
}
