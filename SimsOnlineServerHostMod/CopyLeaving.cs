// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Copies the server took away (a despawn) while one of their walk runs was still out. A Sim destroyed in the middle
    // of its route leaves the task that runs the route asleep for good: nothing wakes it, the walk runner never
    // returns, and the reload guard counts the task from then on. So such a copy is not destroyed at once: it is hidden
    // where it stands, its recovery record is retired, and it is destroyed when its last run has returned. No task is
    // woken, cancelled or destroyed (the rule in CopyRecovery). The rebuild's old instances follow the same pattern.
    internal sealed class CopyLeaving
    {
        private readonly List<ulong> mWaiting = new List<ulong>();
        private long mWaited;
        private long mDestroyedAfterReturn;
        private long mCameBack;
        private long mGoneMeanwhile;
        private long mDestroyedNow;

        // The copy is to go. True: no run is out, destroy it now. False: hide it; Returned names it later.
        // runsOut is every run of this copy not yet returned (CopyRecovery.RetiredRunsFor after RetireOne).
        internal bool Leave(ulong copy, int runsOut)
        {
            if (mWaiting.Contains(copy))
            {
                return false; // asked again while it waits: still not before its runs return
            }

            if (runsOut <= 0)
            {
                mDestroyedNow++;
                return true;
            }

            mWaiting.Add(copy);
            mWaited++;
            return false;
        }

        internal bool Waiting(ulong copy)
        {
            return mWaiting.Contains(copy);
        }

        // The server spawned the Sim again before its copy was destroyed: the copy stays (the caller shows it again).
        internal bool CameBack(ulong copy)
        {
            if (!mWaiting.Remove(copy))
            {
                return false;
            }

            mCameBack++;
            return true;
        }

        // The game removed the copy itself while it waited.
        internal void Gone(ulong copy)
        {
            if (mWaiting.Remove(copy))
            {
                mGoneMeanwhile++;
            }
        }

        // Asked each tick for a waiting copy, with its runs still out (CopyRecovery.RetiredRunsFor). True once, when
        // the last run has returned: the copy is off the list and the caller destroys it now.
        internal bool Returned(ulong copy, int runsOut)
        {
            if (runsOut > 0 || !mWaiting.Remove(copy))
            {
                return false;
            }

            mDestroyedAfterReturn++;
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

        internal string Describe()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "waiting:" + mWaiting.Count.ToString(c) + "+waited:" + mWaited.ToString(c) + "+destroyedAfterReturn:"
                + mDestroyedAfterReturn.ToString(c) + "+cameBack:" + mCameBack.ToString(c) + "+goneMeanwhile:" + mGoneMeanwhile.ToString(c);
        }

        // DIAG_STATE's leaving= field (scenario despawn-mid-walk asserts it): waiting now, then counters since the boot.
        // destroyedNow: no run was out at the despawn; destroyedLate: destroyed when its last run returned.
        internal string DiagReport()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "waiting:" + mWaiting.Count.ToString(c) + "/waited:" + mWaited.ToString(c) + "/destroyedNow:" + mDestroyedNow.ToString(c)
                + "/destroyedLate:" + mDestroyedAfterReturn.ToString(c) + "/cameBack:" + mCameBack.ToString(c)
                + "/goneMeanwhile:" + mGoneMeanwhile.ToString(c);
        }
    }
}
