// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // Piece 7, part 0 (internal documentation): what each simulator update cost, split into the mod's own work by
    // class and the rest (the game and the machine).
    //
    // Until this, only steps of 100 ms or more and the slowest stage were kept (SlowStepMs, SetReplayStage), and nothing
    // said what the game did in the rest of a frame. A client frame of 333 ms on rig-360 (230836) made a 6 to 13 m car-leg
    // jump on both clients at once, 261 ms after a resync; whether the mod's work or the game's made that frame was not
    // measured. The ledger answers it per frame.
    //
    // Use, once per update on the game thread:
    //   string note = ledger.Begin(nowMs, ticksSincePreviousBegin);   // closes the previous frame; note for a long one
    //   string note = ledger.Begin(nowMs, ticks, gcCollections);      // the same, and the collections in that frame
    //   ledger.Spend(FrameLedger.DrainLines, ms);                     // any number of spans, any class
    //   ledger.SpendLines(FrameLedger.DrainLines, ms, lines);         // a batch's time shared out by its line kinds
    //   ledger.End(nowMs);                                            // the mod's work for this update is over
    //   ledger.Report()                                               // the DIAG_STATE value of frames= (one field)
    //
    // Rules (unit tests in DedicatedServer.Tests/FrameLedgerTests.cs):
    //   - A frame is the wall time from one Begin to the next, with the ticks the next Begin names. Its own work is what
    //     was spent between the first Begin and the next one (a Spend after End still counts; End only closes the span
    //     the ledger times itself). The rest is the frame minus its own work, never below 0.
    //   - Classes nest by name: "drain.batch-end.walks.expire" is its own class; Report sums nothing across classes.
    //   - Class and kind names never carry a report separator: ':' ';' '|' ',' '=' '/' '+' and blanks become '.'.
    //   - Per class: the total and the most in one frame. Frames by length: under 50, 50 to 100, 100 to 250, 250 to 500,
    //     500 ms and over. The WorstKept longest frames, longest first, each with its class split and line kinds.
    //   - Per line kind: the running mean cost in microseconds (KindCostUs). A kind never measured costs its seed, the
    //     11-16 timing of one kind at a time: Z and An 2 ms, any other 0.1 ms.
    internal sealed class FrameLedger
    {
        // Client classes.
        internal const string DrainLines = "drain.lines";
        internal const string BatchEnd = "drain.batch-end";
        internal const string Playout = "playout";
        internal const string Announce = "announce";
        internal const string ReconcileRepair = "reconcile.repair";
        internal const string Watch = "watch";
        // Server classes.
        internal const string Push = "push";
        internal const string Snapshot = "snapshot";
        internal const string Scan = "scan";
        internal const string Outbound = "outbound";
        internal const string Census = "census";

        internal const int WorstKept = 16;
        // A frame this long or longer gives a motion watch note (Begin's return).
        internal const double NoteMs = 150.0;
        private const int KindsKept = 64;
        private const int ClassesShown = 3;

        // One closed frame.
        internal sealed class Frame
        {
            internal double Ms;
            internal double OwnMs;
            internal int Ticks;
            // Garbage collections the runtime ran during the frame (GC.CollectionCount difference), -1 when not read. A
            // collection stops the game thread wherever it lands, so its pause is booked to whichever class was running.
            internal long Gc = -1L;
            internal readonly Dictionary<string, double> Classes = new Dictionary<string, double>();
            internal readonly Dictionary<string, double> Kinds = new Dictionary<string, double>();

            internal double RestMs
            {
                get { return Ms - OwnMs > 0.0 ? Ms - OwnMs : 0.0; }
            }

            internal string TopClass
            {
                get
                {
                    string top = "-";
                    double most = -1.0;
                    foreach (KeyValuePair<string, double> pair in Classes)
                    {
                        if (pair.Value > most || (pair.Value == most && string.CompareOrdinal(pair.Key, top) < 0))
                        {
                            most = pair.Value;
                            top = pair.Key;
                        }
                    }

                    return top;
                }
            }
        }

        private bool mOpen;
        private double mBeganMs;
        private long mGcAtBegin = -1L;
        private Frame mCurrent = new Frame();
        private long mFrames;
        private double mOwnTotal;
        private readonly long[] mHist = new long[5];
        private readonly Dictionary<string, double> mOwn = new Dictionary<string, double>();
        private readonly Dictionary<string, double> mOwnMax = new Dictionary<string, double>();
        private readonly List<Frame> mWorst = new List<Frame>();
        private readonly Dictionary<string, double> mKindSumUs = new Dictionary<string, double>();
        private readonly Dictionary<string, long> mKindLines = new Dictionary<string, long>();
        private double mSelfMs;

        // A batch-end stage as a class: "drain.batch-end.walks.expire" for SetReplayStage's "walks:expire". Each name is
        // built once: the position mirror switches stage for its copies on every pass, and each switch built two strings
        // and a StringBuilder (suite 8: walks.mirror 36-42% of the mod's own frame time). The names are the modules'
        // constants, so the cache holds a handful; past StageNamesKept a name is built as before, never refused.
        private const int StageNamesKept = 64;
        private static readonly Dictionary<string, string> sStageNames = new Dictionary<string, string>();

        internal static string Stage(string stage)
        {
            if (string.IsNullOrEmpty(stage))
            {
                return BatchEnd;
            }

            string name;
            if (sStageNames.TryGetValue(stage, out name))
            {
                return name;
            }

            name = BatchEnd + "." + Clean(stage);
            if (sStageNames.Count < StageNamesKept)
            {
                sStageNames[stage] = name;
            }

            return name;
        }

        // A new update begins at nowMs; ticks: the game ticks since the previous Begin. Closes the previous frame and
        // returns its motion watch note when it lasted NoteMs or more, else null.
        internal string Begin(double nowMs, int ticks)
        {
            return Begin(nowMs, ticks, -1L);
        }

        // Suite 12: 364 client frames of 200 ms or more, 89% of them booked to the mod's own classes (walks.mirror, the
        // line drain), on heaps of 120-270 MB. Whether a long frame held a collection says whether its classes did the
        // work or a collection paused them. gcCollections: GC.CollectionCount now, or -1 when it could not be read.
        internal string Begin(double nowMs, int ticks, long gcCollections)
        {
            string note = null;
            if (mOpen)
            {
                Frame frame = mCurrent;
                frame.Ms = nowMs - mBeganMs > 0.0 ? nowMs - mBeganMs : 0.0;
                frame.Ticks = ticks;
                frame.Gc = gcCollections >= 0L && mGcAtBegin >= 0L && gcCollections >= mGcAtBegin ? gcCollections - mGcAtBegin : -1L;
                Close(frame);
                if (frame.Ms >= NoteMs)
                {
                    note = Note(frame);
                }
            }

            mOpen = true;
            mBeganMs = nowMs;
            mGcAtBegin = gcCollections;
            mCurrent = new Frame();
            return note;
        }

        // ms of the mod's own work of class workClass inside the current update.
        internal void Spend(string workClass, double ms)
        {
            if (ms <= 0.0 || double.IsNaN(ms))
            {
                return;
            }

            string name = Clean(workClass);
            double sum;
            mCurrent.Classes.TryGetValue(name, out sum);
            mCurrent.Classes[name] = sum + ms;
            mCurrent.OwnMs += ms;
        }

        // ms of workClass that applied these lines: shared out by line kind (by count), feeding the per-kind cost.
        internal void SpendLines(string workClass, double ms, IList<string> lines)
        {
            Spend(workClass, ms);
            if (lines == null || lines.Count == 0 || ms <= 0.0 || double.IsNaN(ms))
            {
                return;
            }

            Dictionary<string, int> counts = new Dictionary<string, int>();
            for (int i = 0; i < lines.Count; i++)
            {
                string kind = Clean(LineKindCounts.KindOf(lines[i]));
                int n;
                counts.TryGetValue(kind, out n);
                counts[kind] = n + 1;
            }

            double perLineUs = ms * 1000.0 / lines.Count;
            foreach (KeyValuePair<string, int> pair in counts)
            {
                double kindMs = perLineUs * pair.Value / 1000.0;
                double sum;
                mCurrent.Kinds.TryGetValue(pair.Key, out sum);
                mCurrent.Kinds[pair.Key] = sum + kindMs;
                if (!mKindLines.ContainsKey(pair.Key) && mKindLines.Count >= KindsKept)
                {
                    continue;
                }

                double us;
                mKindSumUs.TryGetValue(pair.Key, out us);
                mKindSumUs[pair.Key] = us + perLineUs * pair.Value;
                long count;
                mKindLines.TryGetValue(pair.Key, out count);
                mKindLines[pair.Key] = count + pair.Value;
            }
        }

        // The mod's own work for the current update is over.
        internal void End(double nowMs)
        {
            if (mOpen && nowMs > mBeganMs)
            {
                mSelfMs = nowMs - mBeganMs;
            }
        }

        // The span from the last Begin to the last End (what the update took on its own).
        internal double LastUpdateMs
        {
            get { return mSelfMs; }
        }

        // Running mean cost of one line of this kind in microseconds; the 11-16 seed when none was measured.
        internal double KindCostUs(string kind)
        {
            string name = Clean(kind);
            long count;
            if (mKindLines.TryGetValue(name, out count) && count > 0)
            {
                return mKindSumUs[name] / count;
            }

            return SeedUs(name);
        }

        internal static double SeedUs(string kind)
        {
            return kind == "Z" || kind == "An" ? 2000.0 : 100.0;
        }

        internal long Frames
        {
            get { return mFrames; }
        }

        // The closed frames by length: under 50, 50 to 100, 100 to 250, 250 to 500, 500 ms and over.
        internal long Bucket(int index)
        {
            return index >= 0 && index < mHist.Length ? mHist[index] : 0L;
        }

        // The longest closed frames, longest first.
        internal IList<Frame> Worst
        {
            get { return mWorst.AsReadOnly(); }
        }

        // The closed frames' own work, every class together.
        internal double OwnTotalMs
        {
            get { return mOwnTotal; }
        }

        internal double OwnMs(string workClass)
        {
            double ms;
            return mOwn.TryGetValue(Clean(workClass), out ms) ? ms : 0.0;
        }

        internal double OwnMaxMs(string workClass)
        {
            double ms;
            return mOwnMax.TryGetValue(Clean(workClass), out ms) ? ms : 0.0;
        }

        // n:<frames>/hist:<lt50>.<lt100>.<lt250>.<lt500>.<ge500>/own:<class>:<ms>+.../ownMax:<class>:<ms>+...
        // /worst:<ms>:<own>:<rest>:<ticks>:<topclass>+.../kindUs:<kind>:<us>+...  No ';' '|' ',' '=' in it.
        internal string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder text = new StringBuilder();
            text.Append("n:").Append(mFrames.ToString(c)).Append("/hist:");
            for (int i = 0; i < mHist.Length; i++)
            {
                text.Append(i == 0 ? "" : ".").Append(mHist[i].ToString(c));
            }

            text.Append("/own:");
            AppendSorted(text, mOwn, "F1");
            text.Append("/ownMax:");
            AppendSorted(text, mOwnMax, "F1");
            text.Append("/worst:");
            for (int i = 0; i < mWorst.Count; i++)
            {
                Frame frame = mWorst[i];
                text.Append(i == 0 ? "" : "+").Append(frame.Ms.ToString("F0", c)).Append(':').Append(frame.OwnMs.ToString("F0", c))
                    .Append(':').Append(frame.RestMs.ToString("F0", c)).Append(':').Append(frame.Ticks.ToString(c)).Append(':')
                    .Append(frame.TopClass);
            }

            text.Append("/kindUs:");
            List<string> kinds = new List<string>(mKindLines.Keys);
            kinds.Sort(string.CompareOrdinal);
            for (int i = 0; i < kinds.Count; i++)
            {
                text.Append(i == 0 ? "" : "+").Append(kinds[i]).Append(':').Append(KindCostUs(kinds[i]).ToString("F0", c));
            }

            return text.ToString();
        }

        // "frame 333 ms: own 290 (drain.lines.Z 180, reconcile.repair 90), rest 43, ticks 10": the motion watch note.
        internal static string Note(Frame frame)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            List<KeyValuePair<string, double>> parts = new List<KeyValuePair<string, double>>();
            foreach (KeyValuePair<string, double> pair in frame.Classes)
            {
                string name = pair.Key;
                if (name == DrainLines && frame.Kinds.Count > 0)
                {
                    continue;
                }

                parts.Add(pair);
            }

            foreach (KeyValuePair<string, double> pair in frame.Kinds)
            {
                parts.Add(new KeyValuePair<string, double>(DrainLines + "." + pair.Key, pair.Value));
            }

            parts.Sort(ByMsDescending);
            StringBuilder text = new StringBuilder();
            text.Append("frame ").Append(frame.Ms.ToString("F0", c)).Append(" ms: own ").Append(frame.OwnMs.ToString("F0", c));
            if (parts.Count > 0)
            {
                text.Append(" (");
                for (int i = 0; i < parts.Count && i < ClassesShown; i++)
                {
                    text.Append(i == 0 ? "" : ", ").Append(parts[i].Key).Append(' ').Append(parts[i].Value.ToString("F0", c));
                }

                text.Append(')');
            }

            text.Append(", rest ").Append(frame.RestMs.ToString("F0", c)).Append(", ticks ").Append(frame.Ticks.ToString(c));
            if (frame.Gc >= 0L)
            {
                text.Append(", gc ").Append(frame.Gc.ToString(c));
            }

            return text.ToString();
        }

        private void Close(Frame frame)
        {
            mFrames++;
            mOwnTotal += frame.OwnMs;
            // No static array initializer: the game's runtime can overwrite the fields next to one (FieldRVA).
            int bucket = frame.Ms < 50.0 ? 0 : frame.Ms < 100.0 ? 1 : frame.Ms < 250.0 ? 2 : frame.Ms < 500.0 ? 3 : 4;

            mHist[bucket]++;
            foreach (KeyValuePair<string, double> pair in frame.Classes)
            {
                double sum;
                mOwn.TryGetValue(pair.Key, out sum);
                mOwn[pair.Key] = sum + pair.Value;
                double most;
                if (!mOwnMax.TryGetValue(pair.Key, out most) || pair.Value > most)
                {
                    mOwnMax[pair.Key] = pair.Value;
                }
            }

            // Longest first; an equal frame goes after the ones already kept.
            int at = mWorst.Count;
            while (at > 0 && mWorst[at - 1].Ms < frame.Ms)
            {
                at--;
            }

            if (at < WorstKept)
            {
                mWorst.Insert(at, frame);
                if (mWorst.Count > WorstKept)
                {
                    mWorst.RemoveAt(mWorst.Count - 1);
                }
            }
        }

        private static int ByMsDescending(KeyValuePair<string, double> a, KeyValuePair<string, double> b)
        {
            int order = b.Value.CompareTo(a.Value);
            return order != 0 ? order : string.CompareOrdinal(a.Key, b.Key);
        }

        private static void AppendSorted(StringBuilder text, Dictionary<string, double> values, string format)
        {
            List<string> keys = new List<string>(values.Keys);
            keys.Sort(string.CompareOrdinal);
            for (int i = 0; i < keys.Count; i++)
            {
                text.Append(i == 0 ? "" : "+").Append(keys[i]).Append(':')
                    .Append(values[keys[i]].ToString(format, CultureInfo.InvariantCulture));
            }
        }

        // A class or kind name with no report separator in it.
        internal static string Clean(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return "?";
            }

            StringBuilder clean = null;
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                bool bad = ch == ':' || ch == ';' || ch == '|' || ch == ',' || ch == '=' || ch == '/' || ch == '+' || ch <= ' ';
                if (bad && clean == null)
                {
                    clean = new StringBuilder(name.Length);
                    clean.Append(name, 0, i);
                }

                if (clean != null)
                {
                    clean.Append(bad ? '.' : ch);
                }
            }

            return clean == null ? name : clean.ToString();
        }
    }
}
