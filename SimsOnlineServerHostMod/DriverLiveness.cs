namespace SimsOnlineServerHost
{
    // Leak C: whether the server's machine for a SACS driver is finished, from the engine alone, never from a state's
    // name. The shower's "Exit Working" and "Exit Broken" were on no exit-name list, so the clients' resync entered them
    // again (client 2's Pablo, suites 20261205-204954 and 20261205-234018). SacsRecorder.DriverFinished reads the
    // engine and asks this; the answer hides a joiner's history, marks the server's compare row dead and rings Xe.
    internal static class DriverLiveness
    {
        // queueValid: the engine still has the driver's event queue. noPendingWork: HasNoPendingWork's answer (1: none
        // pending), -1 where the native has none. owned: the machine is in one of its Sims' posture chains; ownedLayer:
        // one of its Sims' layers is on it.
        internal static bool Finished(bool queueValid, int noPendingWork, bool owned, bool ownedLayer)
        {
            if (!queueValid)
            {
                return true;
            }

            if (ownedLayer)
            {
                return false;
            }

            return noPendingWork == 1 && !owned;
        }
    }
}
