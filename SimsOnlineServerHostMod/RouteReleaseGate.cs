// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // The lines a copy's walk holds back (state requests, clips) may only be released once the engine's route body on
    // that copy has ended. In the game an interaction's clips start after its route returns. A clip started on a Sim
    // whose route body is still alive puts both on one animation queue, and the engine's queue drain can then run
    // without end (client 3, 2026-12-05: the simulator thread never left it and the whole game stopped answering).
    // The walk module can give a walk up while its route body lives on (a wedged walk, a vehicle taking the copy); the
    // release it asks for then waits here until the engine says the copy is no longer routing.
    internal sealed class RouteReleaseGate
    {
        private readonly List<ulong> mWaiting = new List<ulong>();
        private long mDeferred;
        private long mReleasedLater;

        // A release was asked for this copy. True: release now. False: the route body is alive, the release waits.
        internal bool Ask(ulong copy, bool engineRouting)
        {
            if (!engineRouting)
            {
                mWaiting.Remove(copy);
                return true;
            }

            if (!mWaiting.Contains(copy))
            {
                mWaiting.Add(copy);
                mDeferred++;
            }

            return false;
        }

        // The copy's lines are still held for its route, though no walk of the module runs.
        internal bool Waiting(ulong copy)
        {
            return mWaiting.Contains(copy);
        }

        // Asked each tick for a waiting copy. True once, when its route body has ended (or the copy is gone): the
        // caller releases its lines now.
        internal bool Due(ulong copy, bool engineRouting)
        {
            if (engineRouting || !mWaiting.Remove(copy))
            {
                return false;
            }

            mReleasedLater++;
            return true;
        }

        internal List<ulong> WaitingCopies()
        {
            return new List<ulong>(mWaiting);
        }

        internal int Count
        {
            get { return mWaiting.Count; }
        }

        internal void Clear()
        {
            mWaiting.Clear();
        }

        internal string Describe()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "waiting:" + mWaiting.Count.ToString(c) + "+deferred:" + mDeferred.ToString(c) + "+releasedLater:" + mReleasedLater.ToString(c);
        }
    }
}
