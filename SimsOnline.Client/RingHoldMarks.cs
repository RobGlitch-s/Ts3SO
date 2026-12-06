namespace SimsOnline.Client;

/// <summary>
/// Where in the dispatch order the front of the ring hold is due. A lifecycle control (a spawn, a despawn, a
/// description) must follow the stream lines held before it. Those lines used to go ahead of it as one bridge event.
/// Run 20261205-135414, client 1 after a restart: a Sim was announced about every 43 s while the join history was
/// still on the bridge, each announcement sent the whole hold (up to 32,000 lines) over the bridge, the bridge applied
/// one such event in 39 s and the next in 183 s, and the ring never took a line again.
///
/// Now the control is preceded in the dispatch queue by a mark: an empty animation event that carries nothing over the
/// bridge. When the dispatch loop has finished the mark, everything queued before it has been applied, and the lines
/// that were held when the mark was made go into the ring. The mod drains the ring before every bridge command, so
/// they are applied before the control that follows the mark.
///
/// Marks are finished in the order they were made. Not thread-safe: the caller holds the ring hold's gate.
/// Source-linked into DedicatedServer.Tests.
/// </summary>
internal sealed class RingHoldMarks
{
    private readonly List<(string Marker, long End)> _marks = new();
    private long _released; // held lines that have left the front of the hold so far

    internal int Count => _marks.Count;

    /// <summary>A control arrives with <paramref name="heldCount"/> lines held: the marker to queue ahead of it.</summary>
    internal string Mark(string marker, int heldCount)
    {
        _marks.Add((marker, _released + heldCount));
        return marker;
    }

    /// <summary>
    /// A dispatched line: when it is a mark, how many lines at the front of the hold are due now (0 when they left
    /// already), else -1. A mark that was skipped (its write failed) goes with the one after it.
    /// </summary>
    internal int Reached(string line, int heldCount)
    {
        for (int i = 0; i < _marks.Count; i++)
        {
            if (!ReferenceEquals(_marks[i].Marker, line)) continue;
            long due = _marks[i].End - _released;
            _marks.RemoveRange(0, i + 1);
            return (int)Math.Clamp(due, 0, heldCount);
        }

        return -1;
    }

    /// <summary>Lines left the front of the hold (into the ring, or over the bridge).</summary>
    internal void Released(int count) => _released += count;

    /// <summary>A new session: no mark is outstanding.</summary>
    internal void Reset()
    {
        _marks.Clear();
        _released = 0;
    }
}
