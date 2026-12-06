// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types, NO System.IO.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Client side: one record per copy walk and the authority= report (internal documentation, piece 6). Since
    // 2026-12-06 a copy walk's route is the server's path laid at the RouteCtor seam with no search (CopyRoutePath,
    // docs/design/client-walks-without-search.md): Laid counts a walk that has it, NotLaid one that has none (the copy
    // stands and the walk track places it from the record), by why: not-laid:<why>. Pure: the caller does every native
    // thing. As an ISessionOwned its Drop forgets every walk; the totals stay, so the report never moves backwards.
    // Unit tests: DedicatedServer.Tests/CopyAuthorityTests.cs.
    public sealed class CopyAuthority : ISessionOwned
    {
        private readonly Dictionary<ulong, string> mWalks = new Dictionary<ulong, string>();
        private readonly Dictionary<string, long> mFallbacks = new Dictionary<string, long>();
        private CopyWatched mWatched;
        private CopyNote mNote;
        private int mGeneration;
        private long mWalkCount;
        private long mLaid;
        private long mTyped;
        private long mReactions;

        internal int Generation
        {
            get { return mGeneration; }
        }

        // The motion watch's notes ("authority <kind> ..."). Null: none.
        internal void Watch(CopyWatched watched, CopyNote note)
        {
            mWatched = watched;
            mNote = note;
        }

        // ---- The walks -----------------------------------------------------------------------------------------------

        // A new walk on copy sim was laid from the server's path (typed: from the typed legs, field 17).
        public void Laid(ulong sim, bool typed)
        {
            mWalks[sim] = null;
            mWalkCount++;
            if (typed)
            {
                mTyped++;
            }
            else
            {
                mLaid++;
            }
        }

        // A new walk on copy sim has no laid route (why: CopyRoutePath's word): the copy stands, counted by why.
        public void NotLaid(ulong sim, string why)
        {
            string kind = "not-laid:" + Why(why);
            mWalks[sim] = kind;
            mWalkCount++;
            Bump(mFallbacks, kind);
            Say(sim, "authority " + kind + " stands");
        }

        // The current walk's fallback kind (null: laid, or no walk).
        public string FallbackOf(ulong sim)
        {
            string kind;
            return mWalks.TryGetValue(sim, out kind) ? kind : null;
        }

        // The copy reacted to an obstacle on its own (the route interrupt): counted, not prevented.
        public void NoteReaction(ulong sim)
        {
            mReactions++;
            Say(sim, "authority own-reaction");
        }

        // ---- Report --------------------------------------------------------------------------------------------------

        // The walk report's authority= body (no ';', '|', ',' or '='):
        // arm:1/walks:n/laid:n+typed:n/fallback:not-laid:<why>:n+.../searches:n/replans:n/ownReactions:n/tails:n/
        // portalSteps:n/snaps:<context>:n+...
        // arm 1: every copy walk is laid or stands (presentation_status.py reads laid+typed against walks). searches is
        // PlanCensus's copy-walk plan entries other than replans (0 when nothing searches); replans, tails, portalSteps and
        // snaps (CopyReconcile.SnapTally) are the sources' totals as given. A list entry is name:n, n its last ':' token;
        // an empty list is "-".
        public string Report(long searches, long replans, long tails, long portalSteps, string snaps)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "arm:1/walks:" + mWalkCount.ToString(c) + "/laid:" + mLaid.ToString(c) + "+typed:" + mTyped.ToString(c)
                + "/fallback:" + Tally(mFallbacks) + "/searches:" + searches.ToString(c)
                + "/replans:" + replans.ToString(c) + "/ownReactions:" + mReactions.ToString(c) + "/tails:" + tails.ToString(c)
                + "/portalSteps:" + portalSteps.ToString(c) + "/snaps:" + Field(snaps);
        }

        public string Name
        {
            get { return "copyAuthority"; }
        }

        // ISessionOwned: forgets every walk; the totals stay.
        public int Drop(int newGeneration)
        {
            int walks = mWalks.Count;
            mWalks.Clear();
            mGeneration = newGeneration;
            return walks;
        }

        // ---- Helpers -------------------------------------------------------------------------------------------------

        // A refusal as a tally key: the words that do not start with a digit, '-'-joined, no separator inside; "none".
        internal static string Why(string why)
        {
            if (why == null)
            {
                return "none";
            }

            string[] words = why.Split(' ', '\t', ',', ';', '|', '=', ':', '/', '+', '(', ')', '@');
            string text = string.Empty;
            for (int i = 0; i < words.Length; i++)
            {
                string word = words[i];
                if (word.Length == 0 || (word[0] >= '0' && word[0] <= '9') || word[0] == '-' || word[0] == '.')
                {
                    continue;
                }

                text += (text.Length > 0 ? "-" : string.Empty) + word;
            }

            if (text.Length > 48)
            {
                text = text.Substring(0, 48);
            }

            return text.Length == 0 ? "none" : text;
        }

        private static string Field(string value)
        {
            if (value == null || value.Length == 0)
            {
                return "-";
            }

            char[] chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (ch == ';' || ch == '|' || ch == ',' || ch == '=' || ch == '/' || ch == ' ')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        private static string Tally(Dictionary<string, long> counts)
        {
            List<string> keys = new List<string>(counts.Keys);
            keys.Sort(StringComparer.Ordinal);
            string text = string.Empty;
            for (int i = 0; i < keys.Count; i++)
            {
                text += (text.Length > 0 ? "+" : string.Empty) + keys[i] + ":" + counts[keys[i]].ToString(CultureInfo.InvariantCulture);
            }

            return text.Length == 0 ? "-" : text;
        }

        private static void Bump(Dictionary<string, long> counts, string key)
        {
            long n;
            counts.TryGetValue(key, out n);
            counts[key] = n + 1L;
        }

        private void Say(ulong sim, string what)
        {
            if (mNote != null && (mWatched == null || mWatched(sim)))
            {
                mNote(sim, what);
            }
        }
    }
}
