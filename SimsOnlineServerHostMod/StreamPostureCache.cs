using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Game-thread state for the live Po stream. Object IDs can name a different
    // SimDescription after an actor is removed or a new world is loaded.
    internal sealed class StreamPostureCache
    {
        private struct Sample
        {
            internal ulong Description;
            internal string Posture;
            internal long PublishedAt;
        }

        private readonly Dictionary<ulong, Sample> mSamples = new Dictionary<ulong, Sample>();
        private readonly Dictionary<ulong, long> mEntries = new Dictionary<ulong, long>();
        private Dictionary<ulong, bool> mPushTargets;

        internal void SetTargets(Dictionary<ulong, bool> targets, long since)
        {
            if (targets == null) return;
            // A confirmed push target command can enter and leave a filter between
            // observer passes. Record that transition even when nobody was sampled.
            if (mPushTargets != null)
            {
                foreach (ulong id in targets.Keys)
                {
                    if (!mPushTargets.ContainsKey(id) && mSamples.ContainsKey(id)) mEntries[id] = since;
                }
                foreach (ulong id in mPushTargets.Keys)
                {
                    if (!targets.ContainsKey(id)) mEntries.Remove(id);
                }
            }
            mPushTargets = new Dictionary<ulong, bool>(targets);
        }

        internal void EndPush()
        {
            mPushTargets = null;
        }

        internal void Clear()
        {
            mSamples.Clear();
            mEntries.Clear();
            EndPush();
        }

        internal void Forget(ulong id)
        {
            mSamples.Remove(id);
            mEntries.Remove(id);
        }

        // The normal controller marks true entrants on its already scoped dump/push
        // command. A missing or malformed field cannot invalidate other actors.
        internal void MarkDump(string targetField, string marker, long since)
        {
            const string subset = "posture-entry=";
            if (since < 0L || marker == null || !marker.StartsWith(subset, System.StringComparison.Ordinal)) return;
            Dictionary<ulong, bool> targets = ReadIds(targetField, false);
            if (targets == null) return;
            Dictionary<ulong, bool> entries = ReadIds(marker.Substring(subset.Length), true);
            if (entries == null) return;
            foreach (ulong id in entries.Keys)
            {
                if (!targets.ContainsKey(id)) return;
            }
            foreach (ulong id in entries.Keys)
            {
                // A never-observed actor already needs its first row. Retain no
                // pending state for arbitrary missing IDs in a scoped request.
                if (mSamples.ContainsKey(id)) mEntries[id] = since;
            }
        }

        private static Dictionary<ulong, bool> ReadIds(string field, bool sorted)
        {
            if (string.IsNullOrEmpty(field)) return null;
            Dictionary<ulong, bool> result = new Dictionary<ulong, bool>();
            ulong prior = 0uL;
            foreach (string word in field.Split(','))
            {
                ulong id;
                if (!ulong.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                    || id == 0uL || word != id.ToString(CultureInfo.InvariantCulture) || result.ContainsKey(id)
                    || (sorted && id <= prior)) return null;
                result.Add(id, true);
                prior = id;
            }
            return result;
        }

        // Near the slot limit the controller sends steady and entering IDs once
        // each. Expand after the wire read, then use the ordinary recorder path.
        internal static string[] ExpandCompact(string[] parts)
        {
            if (parts == null || parts.Length < 5 || parts[0] != "SACS_RECORDER") return null;
            string verb = parts[2];
            if (verb != "d" && verb != "p" && verb != "t") return null;
            int steadyIndex = verb == "t" ? 3 : 4;
            int count = steadyIndex + 2;
            bool trace = verb == "d" && parts.Length == count + 1 && parts[count] == "trace";
            if (parts.Length != count && !trace) return null;
            if (verb != "t")
            {
                long cursor;
                if (!long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out cursor)
                    || parts[3] != cursor.ToString(CultureInfo.InvariantCulture)) return null;
            }
            string entering = parts[steadyIndex + 1];
            Dictionary<ulong, bool> entries = ReadIds(entering, true);
            Dictionary<ulong, bool> steady = parts[steadyIndex] == "-" ? new Dictionary<ulong, bool>() : ReadIds(parts[steadyIndex], true);
            if (entries == null || steady == null) return null;
            List<ulong> ids = new List<ulong>(steady.Keys);
            foreach (ulong id in entries.Keys)
            {
                if (steady.ContainsKey(id)) return null;
                ids.Add(id);
            }
            ids.Sort();
            List<string> expanded = new List<string>();
            expanded.Add(parts[0]);
            expanded.Add(parts[1]);
            expanded.Add(verb == "d" ? "dump" : (verb == "p" ? "push-on" : "push-targets"));
            if (verb != "t") expanded.Add(parts[3]);
            expanded.Add(SimScopeWire.Format(ids));
            if (trace) expanded.Add("trace");
            expanded.Add("posture-entry=" + entering);
            return expanded.ToArray();
        }

        internal bool ShouldPublish(ulong id, ulong description, string posture, bool resend, long sequence, int capacity)
        {
            if (id == 0uL || description == 0uL || string.IsNullOrEmpty(posture)) return false;
            Sample last;
            long since;
            bool entry = mEntries.TryGetValue(id, out since);
            bool same = mSamples.TryGetValue(id, out last) && last.PublishedAt > 0L
                && last.Description == description && last.Posture == posture;
            // Retried dumps can still deliver the first Po from the native ring.
            // Only the latest successfully published matching row can cover this entry.
            bool retained = same && last.PublishedAt > since && last.PublishedAt <= sequence && sequence - last.PublishedAt < capacity;
            if (entry) mEntries.Remove(id);
            if (!resend && same && (!entry || retained)) return false;
            Sample sample = new Sample();
            sample.Description = description;
            sample.Posture = posture;
            mSamples[id] = sample;
            return true;
        }

        internal void PublishedAt(ulong id, long sequence)
        {
            Sample sample;
            if (mSamples.TryGetValue(id, out sample))
            {
                sample.PublishedAt = sequence;
                mSamples[id] = sample;
            }
        }
    }
}
