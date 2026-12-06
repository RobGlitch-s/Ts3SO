namespace SimsOnline.Client;

/// <summary>
/// Which stream lines wait in the ring hold while a lifecycle control (a spawn, a despawn, a description) is still
/// to be applied over the bridge: the lines of the object that control concerns, and the lines that must follow
/// those. Every other line goes into the ring at once.
///
/// Before this, one waiting control held every Sim's stream. Run 20261205-122043, dj-booth: the spawn of a Sim 140 m
/// away held a walking Sim's lines for a second on all three clients; the copy stood still, then ran at twice the
/// server's speed to catch up.
///
/// The rule reads no line kinds. A line names objects by their ids (any run of 11 digits or more, wherever it stands
/// in the line) and has a subject, its third field: an object id, or a small number such as a driver's handle.
///   - A line waits when it names a held id, or when its subject is held, or when its subject was last seen on lines
///     that named a held id (a driver's later calls carry its handle only).
///   - A line that waits holds everything it names: a later line of any of those objects must not pass it.
///   - A control holds its own ids. A hold that already concerns them goes ahead of the control (Concerns).
///   - HoldAll: a stream event went over the bridge, and the whole stream follows it, as it always did.
/// Holding too much is the old behaviour and safe. Holding too little is the risk; the two known ways are a handle
/// that stands in another field than the third, and a handle not seen with its object since Forget.
///
/// Not thread-safe: the caller holds the ring hold's gate. Source-linked into DedicatedServer.Tests.
/// </summary>
internal sealed class RingHoldScope
{
    internal const int IdDigits = 11; // a driver handle is a uint: 10 digits at most
    internal const int IdsPerSubject = 8;
    internal const int MaxSubjects = 65536;

    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _subjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _seenWith = new(StringComparer.Ordinal);
    private readonly List<string> _lineIds = new();
    private bool _all;

    /// <summary>True while nothing is held back: every line passes.</summary>
    internal bool Empty => !_all && _ids.Count == 0 && _subjects.Count == 0;

    internal bool All => _all;

    /// <summary>Whether lines already held may concern these ids, so they must go ahead of a control for them.</summary>
    internal bool Concerns(IReadOnlyList<ulong> ids)
    {
        if (_all) return true;
        foreach (ulong id in ids)
        {
            if (_ids.Contains(id.ToString(System.Globalization.CultureInfo.InvariantCulture))) return true;
        }

        return false;
    }

    /// <summary>A control for these ids waits to be applied: their lines wait behind it.</summary>
    internal void Control(IReadOnlyList<ulong> ids)
    {
        foreach (ulong id in ids)
        {
            if (id != 0uL) _ids.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A stream event went over the bridge: every later line waits until it has been applied.</summary>
    internal void HoldAll() => _all = true;

    /// <summary>Nothing waits any more (the hold went into the ring, or no control and no bridge event is left).</summary>
    internal void Clear()
    {
        _all = false;
        _ids.Clear();
        _subjects.Clear();
    }

    /// <summary>A new session: what was seen with what is forgotten too.</summary>
    internal void Forget()
    {
        Clear();
        _seenWith.Clear();
    }

    /// <summary>Whether this line waits in the hold. Call once per line, in arrival order.</summary>
    internal bool Holds(string line)
    {
        string? subject = Subject(line);
        bool subjectIsId = subject != null && subject.Length >= IdDigits;
        _lineIds.Clear();
        Ids(line, _lineIds);

        List<string>? seen = null;
        if (subject != null && !subjectIsId)
        {
            _seenWith.TryGetValue(subject, out seen);
        }

        bool hold = _all || (subject != null && !subjectIsId && _subjects.Contains(subject));
        for (int i = 0; !hold && i < _lineIds.Count; i++)
        {
            hold = _ids.Contains(_lineIds[i]);
        }

        for (int i = 0; !hold && seen != null && i < seen.Count; i++)
        {
            hold = _ids.Contains(seen[i]);
        }

        if (hold)
        {
            for (int i = 0; i < _lineIds.Count; i++) _ids.Add(_lineIds[i]);
            for (int i = 0; seen != null && i < seen.Count; i++) _ids.Add(seen[i]);
            if (subject != null && !subjectIsId) _subjects.Add(subject);
        }

        if (subject != null && !subjectIsId && _lineIds.Count > 0)
        {
            Remember(subject, seen);
        }

        return hold;
    }

    private void Remember(string subject, List<string>? seen)
    {
        if (seen == null)
        {
            if (_seenWith.Count >= MaxSubjects) _seenWith.Clear();
            seen = new List<string>(_lineIds.Count);
            _seenWith[subject] = seen;
        }

        for (int i = 0; i < _lineIds.Count; i++)
        {
            string id = _lineIds[i];
            seen.Remove(id);
            seen.Add(id); // the newest last
        }

        if (seen.Count > IdsPerSubject) seen.RemoveRange(0, seen.Count - IdsPerSubject);
    }

    /// <summary>The line's third field when it is a number (an object id or a handle), else null.</summary>
    internal static string? Subject(string line)
    {
        int first = line.IndexOf('|');
        int second = first < 0 ? -1 : line.IndexOf('|', first + 1);
        if (second < 0) return null;
        int end = line.IndexOf('|', second + 1);
        if (end < 0) end = line.Length;
        if (end == second + 1) return null;
        for (int i = second + 1; i < end; i++)
        {
            if (line[i] < '0' || line[i] > '9') return null;
        }

        return line.Substring(second + 1, end - second - 1);
    }

    /// <summary>The object ids a line names, after its sequence number: every run of IdDigits digits or more.</summary>
    internal static void Ids(string line, List<string> ids)
    {
        int start = -1;
        int from = line.IndexOf('|') + 1; // the first field is the line's sequence number
        for (int i = from; i <= line.Length; i++)
        {
            bool digit = i < line.Length && line[i] >= '0' && line[i] <= '9';
            if (digit)
            {
                if (start < 0) start = i;
                continue;
            }

            if (start >= 0 && i - start >= IdDigits)
            {
                // A fraction's digits are not an id ("1.192093000011").
                if (start == 0 || line[start - 1] != '.') ids.Add(line.Substring(start, i - start));
            }

            start = -1;
        }
    }
}
