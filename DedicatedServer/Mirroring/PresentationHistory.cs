using System.Globalization;

namespace SimsOnline.DedicatedServer.Mirroring;

/// <summary>A frozen driver history and the live cursor it actually covers.</summary>
internal sealed class PresentationHistory : List<string>
{
    private sealed record Coverage(long Cursor, string[] Acquire);
    private readonly Dictionary<uint, Coverage> _covered = new();
    internal bool HasCoverage => _covered.Count > 0;
    internal long MaxCursor => _covered.Count == 0 ? -1 : _covered.Values.Max(c => c.Cursor);
    internal IReadOnlyCollection<uint> CoveredDrivers => _covered.Keys;

    public void Append(PresentationHistory other)
    {
        AddRange(other);
        foreach (var pair in other._covered) _covered[pair.Key] = pair.Value;
    }

    public void Cover(uint driver, long cursor, IReadOnlyList<string> history)
    {
        string[]? acquire = null;
        bool released = false;
        foreach (string line in history)
        {
            string[] f = line.Split('|');
            if (f.Length < 3 || f[0] != "0"
                || !uint.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out uint handle)
                || handle != driver)
            {
                continue;
            }

            if (f[1] == "A"
                && f.Length >= 8
                && ulong.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && uint.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && uint.TryParse(f[5], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && ulong.TryParse(f[6], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                && int.TryParse(f[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                acquire = f;
                released = false;
            }
            else if (f[1] == "X" && acquire != null)
            {
                released = true;
            }
        }

        if (acquire != null && !released)
        {
            _covered[driver] = new(cursor, acquire);
        }
    }

    /// <summary>Excludes a finished or released driver's history and coverage without affecting other layers.</summary>
    internal void ExcludeDriver(uint driver)
    {
        _covered.Remove(driver);
        RemoveAll(line => TryParseDriverLine(line, out uint handle, out _, out _) && handle == driver);
    }

    /// <summary>Returns a copy containing only non-driver boundary snapshot lines (e.g. Ob, Sl, Po, Au, Wd).</summary>
    internal PresentationHistory BoundarySnapshotOnly()
    {
        PresentationHistory snapshot = new();
        foreach (string line in this)
        {
            if (!TryParseDriverLine(line, out _, out _, out _))
            {
                snapshot.Add(line);
            }
        }
        return snapshot;
    }

    public List<string> FollowedBy(IReadOnlyList<string> held)
    {
        List<string> result = new(this);
        Dictionary<uint, Coverage> active = new(_covered);
        foreach (string line in held)
        {
            if (!TryParseDriverLine(line, out uint driver, out string kind, out long seq)
                || !active.TryGetValue(driver, out Coverage? coverage))
            {
                result.Add(line);
                continue;
            }

            if ((seq > coverage.Cursor && kind == "A")
                || (seq == 0 && kind == "A" && !SameAcquire(coverage.Acquire, line.Split('|'))))
            {
                active.Remove(driver); // A new lifetime is never covered by the earlier snapshot.
                result.Add(line);
            }
            else if (seq > coverage.Cursor)
            {
                result.Add(line);
            }
            // Covered history already supplies seq-zero setup and the calls through its cursor.
        }
        return result;
    }

    private static bool TryParseDriverLine(string line, out uint driver, out string kind, out long seq)
    {
        driver = 0;
        kind = string.Empty;
        seq = 0;
        string[] f = line.Split('|');
        if (f.Length < 3 || !IsDriverKind(f[1]))
        {
            return false;
        }

        kind = f[1];
        return uint.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out driver)
            && long.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out seq);
    }

    private static bool SameAcquire(string[] left, string[] right) =>
        right.Length >= 8 && Enumerable.Range(2, 6).All(i => left[i] == right[i]);

    private static bool IsDriverKind(string kind) => kind is
        "A" or "AS" or "S" or "P" or "Ps" or "Pn" or "Ph" or "E" or "R" or "I" or "Pa" or "Co" or "Se" or "Xe" or "X" or "AW";
}
