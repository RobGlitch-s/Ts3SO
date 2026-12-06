// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // A Sim's visible state (APPLY_SIM_STATE) for a Sim this client does not have yet waits here, as the replay's lines
    // for a not-yet-existing object wait in sReplayPending. The controller no longer holds the whole stream behind a
    // lifecycle control (walk pace, suite 20261205-204954: the hold delayed every copy's walk by about 500 ms), and the
    // server may send a Sim's state before its spawn (shower: sim_state_changed at 10.857, its sim_spawned at 11.248),
    // so either order can reach the mod. Keyed by the server's Sim id; the newest state replaces an older one (each is
    // the whole state). A parked state never waits on a timer: it is released when the Sim's spawn lands, dropped on its
    // despawn or its stream leave (Sl), and dropped on a presentation reset.
    // Unit tests: DedicatedServer.Tests/ParkedSimStateTests.cs.
    internal sealed class ParkedSimStates : ISessionOwned
    {
        private readonly Dictionary<ulong, string> mParked = new Dictionary<ulong, string>();
        private long mParkedTotal;
        private long mSuperseded;
        private long mReleased;
        private long mDropped;

        public string Name
        {
            get { return "parkedSimStates"; }
        }

        internal int Count
        {
            get { return mParked.Count; }
        }

        // Parks entry (the SimStateWire entry text) for serverSim. True when it replaced an older parked state.
        internal bool Park(ulong serverSim, string entry)
        {
            bool replaced = mParked.ContainsKey(serverSim);
            mParked[serverSim] = entry;
            mParkedTotal++;
            if (replaced)
            {
                mSuperseded++;
            }

            return replaced;
        }

        // The Sim's spawn landed: its parked state, for the caller to apply now, or null when none waits.
        internal string Release(ulong serverSim)
        {
            string entry;
            if (!mParked.TryGetValue(serverSim, out entry))
            {
                return null;
            }

            mParked.Remove(serverSim);
            mReleased++;
            return entry;
        }

        // The Sim left (despawn, or its stream leave) without a spawn here: its parked state goes unapplied.
        internal bool Drop(ulong serverSim)
        {
            if (!mParked.Remove(serverSim))
            {
                return false;
            }

            mDropped++;
            return true;
        }

        // ISessionOwned: a presentation reset drops every parked state.
        public int Drop(int newGeneration)
        {
            int count = mParked.Count;
            mParked.Clear();
            mDropped += count;
            return count;
        }

        // "parkedStates=now:n/parked:n/superseded:n/released:n/dropped:n" for the replay status.
        internal string Describe()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "parkedStates=now:" + mParked.Count.ToString(c) + "/parked:" + mParkedTotal.ToString(c) + "/superseded:" + mSuperseded.ToString(c)
                + "/released:" + mReleased.ToString(c) + "/dropped:" + mDropped.ToString(c);
        }
    }
}
