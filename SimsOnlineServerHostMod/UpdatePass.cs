// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
namespace SimsOnlineServerHost
{
    // A pass over state the game changes once per simulator update runs once per update, however many replay batches
    // that update applies.
    //
    // The client applies every batch that has come due in one update (LineDelay.ApplyDue, then the ring reads), and
    // each batch ends with the module's tick. A pass in that tick that reads every copy's place (the position mirror,
    // Walks.SettleMirror) therefore ran once per batch. At 30 frames a second that is one pass a frame. In a long
    // frame more batches are due in the next one, each ran the whole pass again, and the frame after was longer still:
    // run 20261205-122043, client 3, frames of 190 to 430 ms with the mirror their largest part (6.5 s over 66 long
    // frames in phone-seated). Between two batches of one update the game has not run, so the later passes read the
    // same places as the first.
    //
    // Use:
    //   pass.NextUpdate();          // once per simulator update, before its batches (and before a batch that comes
    //                               // outside an update's drain, over the bridge: that batch is its own update)
    //   if (pass.Due(targets)) ...  // from the batch-end tick: true for the first batch of the update only
    internal sealed class UpdatePass
    {
        private long mUpdate;
        private long mRanIn = -1L;
        private long mPasses;
        private long mSkips;
        private int mTargets;

        internal void NextUpdate()
        {
            mUpdate++;
        }

        // Whether the pass runs now: not yet in this update. targets is what it would walk over (kept for the report).
        internal bool Due(int targets)
        {
            mTargets = targets;
            if (mRanIn == mUpdate)
            {
                mSkips++;
                return false;
            }

            mRanIn = mUpdate;
            mPasses++;
            return true;
        }

        internal long Passes
        {
            get { return mPasses; }
        }

        // Batch ends that did not run the pass because their update already had.
        internal long Skips
        {
            get { return mSkips; }
        }

        internal int Targets
        {
            get { return mTargets; }
        }
    }
}
