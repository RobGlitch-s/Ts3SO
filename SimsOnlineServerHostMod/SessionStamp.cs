// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System.Collections.Generic;

namespace SimsOnlineServerHost
{
    // The stamp on work that resolved its target when it was queued (internal documentation, piece 1, lane B):
    // the presentation session it was queued under and, when it names a server id, that id's binding generation.
    //
    // The playout's tracks and the climb records hold lines whose object was looked up through the alias when they
    // arrived. A reset, or a rebind of that one id, can give the server id a new local object; the old work must then
    // never reach either object. A stamp is current only while both its session and its binding are.
    internal sealed class SessionStamp
    {
        private ulong mServerId;
        private bool mBound;
        private readonly int mGeneration;
        private int mBinding;

        private SessionStamp(int generation)
        {
            mGeneration = generation;
        }

        internal ulong ServerId
        {
            get { return mServerId; }
        }

        internal bool Bound
        {
            get { return mBound; }
        }

        internal int Generation
        {
            get { return mGeneration; }
        }

        // The current session only: for work whose server id is not known yet.
        internal static SessionStamp Session(PresentationSession session)
        {
            return new SessionStamp(session.Generation);
        }

        // The current session and serverId's binding now.
        internal static SessionStamp Bind(PresentationSession session, ulong serverId)
        {
            SessionStamp stamp = new SessionStamp(session.Generation);
            stamp.BindTo(session, serverId);
            return stamp;
        }

        // Ties a session-only stamp to serverId's binding now; the session stays the one it was made under, so a stamp
        // made before a reset stays stale. A stamp already bound keeps its id.
        internal void BindTo(PresentationSession session, ulong serverId)
        {
            if (mBound)
            {
                return;
            }

            mServerId = serverId;
            mBinding = session.BindingGeneration(serverId);
            mBound = true;
        }

        internal bool Current(PresentationSession session)
        {
            return mBound ? session.BindingCurrent(mServerId, mGeneration, mBinding) : !session.IsStale(mGeneration);
        }
    }

    // Lines held for later, each with its own stamp, in the order they were held. Take hands back only the ones still
    // current; a stale line is counted and recorded, never released and never held again.
    internal sealed class StampedLines
    {
        private readonly List<string> mLines = new List<string>();
        private readonly List<SessionStamp> mStamps = new List<SessionStamp>();

        internal int Count
        {
            get { return mLines.Count; }
        }

        internal void Add(string line, SessionStamp stamp)
        {
            mLines.Add(line);
            mStamps.Add(stamp);
        }

        // Moves every line of other to the end of this one, stamps and order kept.
        internal void AddFrom(StampedLines other)
        {
            if (other == null)
            {
                return;
            }

            mLines.AddRange(other.mLines);
            mStamps.AddRange(other.mStamps);
            other.Clear();
        }

        // Takes every line out. Returns the ones still current, in order. A line is stale when its own stamp is, or when
        // whole (the stamp of the track or record holding the lines; null: none) is: each stale line goes to rejected
        // and the count to session's stale count under owner.
        internal List<string> Take(PresentationSession session, SessionStamp whole, string owner, SessionLineSink rejected)
        {
            List<string> current = new List<string>(mLines.Count);
            bool wholeCurrent = whole == null || whole.Current(session);
            int stale = 0;
            for (int i = 0; i < mLines.Count; i++)
            {
                if (wholeCurrent && (mStamps[i] == null || mStamps[i].Current(session)))
                {
                    current.Add(mLines[i]);
                    continue;
                }

                stale++;
                if (rejected != null)
                {
                    rejected(mLines[i]);
                }
            }

            Clear();
            session.NoteStale(owner, stale);
            return current;
        }

        // Takes every line out without a check, each to sink (null: only counted). Returns how many there were.
        internal int Drain(SessionLineSink sink)
        {
            int n = mLines.Count;
            for (int i = 0; sink != null && i < n; i++)
            {
                sink(mLines[i]);
            }

            Clear();
            return n;
        }

        private void Clear()
        {
            mLines.Clear();
            mStamps.Clear();
        }
    }
}
