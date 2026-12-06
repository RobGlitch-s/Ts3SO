namespace SimsOnlineServerHost
{
    // How the client's seed-coverage record (SacsSeedCopy.CoverageReport) classes one mirrored driver. Pure, so the tests
    // link it. A driver the server released has nothing left to seed: the server's copy-on resend skips it
    // (SacsRecorder.CopyOnTick sends only drivers still in sDrivers), so its own lines, its release (X) line included,
    // are not coverage. Suite 11's copy-flip-resend counted 4 such drivers as unseeded: mapped while the copy was off,
    // released before the resend, their last lines applied after seed-reset.
    internal enum SeedCoverageKind
    {
        Idle,          // no replay line since seed-reset
        Released,      // the server released it: out of the record
        Seeded,
        SpareOnly,     // acquired before the copy turned on: the spare seed only
        BorrowedSpare, // a borrowed driver keeps its own context seed: the spare only
        Borrowed,      // borrowed, no seed line yet: listed, not counted unseeded
        Finished,      // the server's engine finished the machine (Xe) before any seed reached the copy: nothing to seed
        Unseeded,
    }

    internal static class SeedCoverage
    {
        // A new mapping of the same server driver keeps the finish (Xe) only when it maps the same machine and the server
        // did not release the handle in between.
        public static bool FinishedCarries(bool previousFinished, bool previousReleased, ulong previousMachine, ulong machine)
        {
            return previousFinished && !previousReleased && previousMachine == machine;
        }

        public static SeedCoverageKind Classify(bool released, long lines, bool borrowed, int result, bool spareOnly)
        {
            return Classify(released, lines, borrowed, result, spareOnly, false);
        }

        // finished: the server sent Xe for the driver (its engine says the machine is finished). Its seeds no longer
        // resolve on the server, so the copy-on resend sends its parameters (ResendParams) and no AS| line
        // (SpareLine null). Suite 14 copy-flip-resend (run 20261206-123506): a townie's conversation machine met at the
        // warm rejoin with the copy off, finished 2 s later, and read unseeded on every client from its resent P lines.
        public static SeedCoverageKind Classify(bool released, long lines, bool borrowed, int result, bool spareOnly, bool finished)
        {
            if (released)
            {
                return SeedCoverageKind.Released;
            }

            if (lines == 0)
            {
                return SeedCoverageKind.Idle;
            }

            if (finished && result != 1)
            {
                return SeedCoverageKind.Finished;
            }

            if (borrowed)
            {
                return result == 1 ? SeedCoverageKind.BorrowedSpare : SeedCoverageKind.Borrowed;
            }

            if (result == 1)
            {
                return spareOnly ? SeedCoverageKind.SpareOnly : SeedCoverageKind.Seeded;
            }

            return SeedCoverageKind.Unseeded;
        }
    }
}
