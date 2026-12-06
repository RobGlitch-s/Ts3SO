using System.Diagnostics;

namespace SimsOnline.DedicatedServer.Mirroring;

// Gathering and draining the ordered live cursor are separate asynchronous phases.
internal sealed class PresentationHistoryDeadline(long started)
{
    private long? _catchupStarted;
    private bool _expired;

    internal bool Wait(bool completed, bool catchingUp, long now, TimeSpan limit)
    {
        if (_expired || limit <= TimeSpan.Zero)
        {
            _expired = true;
            return false;
        }

        if (!completed)
        {
            if (Stopwatch.GetElapsedTime(started, now) < limit)
            {
                return true;
            }

            _expired = true;
            return false;
        }

        if (!catchingUp)
        {
            return false;
        }

        _catchupStarted ??= now;
        if (Stopwatch.GetElapsedTime(_catchupStarted.Value, now) < limit)
        {
            return true;
        }

        _expired = true;
        return false;
    }
}
