using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Mirroring;

/// <summary>
/// presentation stream (<c>docs/decision-one-simulator.md</c>,
/// <c>docs/engine/presentation-comparison.md</c>). The server TS3's SacsRecorder records every animation
/// call. The server controller pages the calls of drivers that animate Sims on player-occupied lots
/// (SACS_RECORDER dump) and broadcasts them as <see cref="ServerEvent.SimAnimation"/>. Clients replay them
/// on their own instances of those Sims (SACS_REPLAY), which run no interaction logic.
/// A Sim that becomes a target, and every target when a player joins, first gets a history snapshot
/// (SACS_RECORDER snapshot / snapshot-driver): the driver's own calls, so a late joiner plays the path
/// to the current state (a sleeping Sim lies down instead of standing beside the bed).
/// </summary>
public static class PresentationStream
{
    /// <summary>bounded, opt-in presentation polling A/B experiment.</summary>
    public static readonly TimeSpan PumpInterval = ResolvePumpInterval(
        Environment.GetEnvironmentVariable("SIMSONLINE_PRESENTATION_POLL_MS"));

    public static TimeSpan ResolvePumpInterval(string? setting)
    {
        // Missing/invalid values preserve the existing 250ms production default.
        return int.TryParse(setting, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out int millis) && millis >= 50 && millis <= 1000
            ? TimeSpan.FromMilliseconds(millis)
            : TimeSpan.FromMilliseconds(250);
    }

    /// <summary>Upper bound on dump pages per pump tick (each page is one bridge round trip).</summary>
    public const int MaxDumpPages = 16;

    /// <summary>
    /// Upper bound on pages for a BoundaryState snapshot (1500-char bridge pages up to the 2 MiB capture bound).
    /// </summary>
    public const int MaxBoundaryPages = 1 + 2 * 2_097_152 / 1500;

    /// <summary>The host's first snapshot handle; its pages are scoped by the most recent snapshot target set.</summary>
    public const uint BoundaryStateDriverHandle = 0xFFFFFFF0u;

    /// <summary>Lines per SimAnimation event.</summary>
    public const int MaxLinesPerEvent = 200;

    /// <summary>Hex characters per SACS_REPLAY command (one bridge frame is 4080 bytes).</summary>
    public const int ReplayHexBudget = 3400;

    /// <summary>Asks the recorder for the ring's current end, so a fresh stream starts from now.</summary>
    public const long FromNowCursor = long.MaxValue / 2;

    /// <summary>
    /// Metres around a claimed Sim, or a Sim on an interest lot, within which any other Sim is streamed too. The same
    /// distance as the mod's <c>stream.world-radius</c> default, which scopes the objects near the targets.
    /// </summary>
    public const float SightRadius = 25f;

    /// <summary>
    /// A Sim that is already streamed stays streamed out to this distance (the mod's near-object rule:
    /// <c>max(radius * 1.5, radius + 15)</c>), so one standing at the edge does not join and leave every poll.
    /// </summary>
    public static float SightExitRadius => Math.Max(SightRadius * 1.5f, SightRadius + 15f);

    /// <summary>
    /// The Sims the stream animates: the claimed Sims themselves (with one simulator they are puppets on their
    /// owners' clients too), every Sim standing on a lot a player occupies, and every Sim a player can see from
    /// there: one within <see cref="SightRadius"/> of any of those, or within <see cref="SightExitRadius"/> when
    /// <paramref name="previous"/> already held it. A Sim that steps off the lot to the kerb, or rides away in a
    /// car, is therefore streamed whole until it is out of sight, not cut at the lot line.
    /// </summary>
    public static HashSet<ulong> Targets(
        IReadOnlyDictionary<ulong, int> claims,
        IReadOnlyList<SimSnapshot> sims,
        IReadOnlyCollection<ulong>? previous = null)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(sims);
        HashSet<ulong> targets = new(claims.Keys);
        HashSet<ulong> lots = MirroringInterestScope.ComputeInterestLots(claims, sims);
        lots.Remove(MirroringInterestScope.WorldLotId);
        List<Vector3Dto> anchors = new();
        foreach (SimSnapshot sim in sims)
        {
            if (sim.LotId is ulong lotId && lots.Contains(lotId))
            {
                targets.Add(sim.ObjectId);
            }

            if (targets.Contains(sim.ObjectId))
            {
                anchors.Add(sim.Position);
            }
        }

        if (anchors.Count == 0)
        {
            return targets;
        }

        // Distances are measured to the anchors only, never to a Sim that is itself in by sight: the scope does not
        // chain outward from Sim to Sim.
        float enter = SightRadius * SightRadius;
        float exit = SightExitRadius * SightExitRadius;
        HashSet<ulong> inSight = new();
        foreach (SimSnapshot sim in sims)
        {
            if (targets.Contains(sim.ObjectId))
            {
                continue;
            }

            float nearest = float.PositiveInfinity;
            foreach (Vector3Dto anchor in anchors)
            {
                float dx = sim.Position.X - anchor.X;
                float dy = sim.Position.Y - anchor.Y;
                float dz = sim.Position.Z - anchor.Z;
                nearest = Math.Min(nearest, dx * dx + dy * dy + dz * dz);
            }

            if (nearest <= enter || (nearest <= exit && previous != null && previous.Contains(sim.ObjectId)))
            {
                inSight.Add(sim.ObjectId);
            }
        }

        targets.UnionWith(inSight);
        return targets;
    }

    /// <summary>
    /// optional diagnostic-only first/last source event timestamps, recorded
    /// inside TS3 at a measured ~1ms precision. The dump remains wire compatible:
    /// metadata is on the header line; gameplay replay lines are unchanged.
    /// </summary>
    public static bool TryParseSourceClockSamples(string? report,
        out long firstSeq, out long firstUtcTicks,
        out long lastSeq, out long lastUtcTicks)
    {
        firstSeq = firstUtcTicks = lastSeq = lastUtcTicks = 0L;
        if (string.IsNullOrEmpty(report))
        {
            return false;
        }
        string header = report.Split('\n', 2)[0];
        Match m = Regex.Match(header,
            @"source_first_seq=(\d+);source_first_utc_ticks=(\d+);" +
            @"source_last_seq=(\d+);source_last_utc_ticks=(\d+)");
        return m.Success
            && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out firstSeq)
            && long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out firstUtcTicks)
            && long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out lastSeq)
            && long.TryParse(m.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out lastUtcTicks)
            && firstSeq > 0 && lastSeq >= firstSeq && firstUtcTicks > 0 && lastUtcTicks > 0;
    }

    /// <summary>
    /// only these diagnostic samples originate in intercepted
    /// ISacsProxy methods, rather than polling-created RingLine records.
    /// At most four samples per page are carried in the response header.
    /// </summary>
    public static IReadOnlyList<(long Sequence, long UtcTicks)> ParseSacsOriginSamples(string? report)
    {
        List<(long Sequence, long UtcTicks)> samples = new();
        if (string.IsNullOrEmpty(report))
        {
            return samples;
        }
        string header = report.Split('\n', 2)[0];
        Match m = Regex.Match(header, @"(?:^|;)sacs_sources=([0-9@,]+)");
        if (!m.Success)
        {
            return samples;
        }
        foreach (string part in m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('@', 2);
            if (pair.Length == 2
                && long.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out long seq)
                && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out long utc)
                && seq > 0 && utc > 0)
            {
                samples.Add((seq, utc));
            }
        }
        return samples;
    }

    /// <summary>"seq=N;more=0|1" then one ring line per row (SACS_RECORDER dump).</summary>
    public static List<string> ParseDump(string? report, out long seq, out bool more)
    {
        seq = -1;
        more = false;
        List<string> lines = new();
        if (string.IsNullOrEmpty(report))
        {
            return lines;
        }

        string[] rows = report.Split('\n');
        Match match = Regex.Match(rows[0], @"seq=(\d+)");
        if (match.Success)
        {
            seq = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        more = rows[0].Contains("more=1", StringComparison.Ordinal);
        for (int i = 1; i < rows.Length; i++)
        {
            if (rows[i].Length > 0)
            {
                lines.Add(rows[i]);
            }
        }

        return lines;
    }

    /// <summary>"drivers=h1,h2|-" (SACS_RECORDER snapshot).</summary>
    public static List<uint> ParseSnapshotDrivers(string? report)
    {
        List<uint> handles = new();
        Match match = Regex.Match(report ?? string.Empty, @"drivers=([\d,]+)");
        if (!match.Success)
        {
            return handles;
        }

        foreach (string part in match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out uint handle))
            {
                handles.Add(handle);
            }
        }

        return handles;
    }

    /// <summary>
    /// The history chars asked for in one bulk reply (snapshot-drivers, and snapshot-driver "page:" for the boundary
    /// state). The mod bounds it to what a bulk slot holds and answers control-slot pages when no slot is free.
    /// </summary>
    public const int HistoryBulkChars = 200_000;

    /// <summary>The control-slot page a driver's history was always read in; MaxDumpPages counts these.</summary>
    public const int HistoryPageChars = 1500;

    /// <summary>One driver's part of a snapshot-drivers reply.</summary>
    internal sealed record DriverHistoryBlock(uint Handle, List<string> Lines, int Next, long Cursor);

    /// <summary>
    /// "blocks=B" then, per driver, "driver=H;lines=N;next=K;dropped=D;snapshot=T;cursor=C" and its N lines
    /// (SACS_RECORDER snapshot-drivers; SimsOnlineServerHost.DriverHistoryBatch builds it). Null when the reply is not
    /// one (a host without the verb); a malformed one throws.
    /// </summary>
    internal static List<DriverHistoryBlock>? ParseDriverBlocks(string? report, string token)
    {
        if (report == null || !report.StartsWith(SimsOnlineServerHost.DriverHistoryBatch.ReplyHead, StringComparison.Ordinal))
        {
            return null;
        }

        string[] rows = report.Split('\n');
        if (!int.TryParse(rows[0].AsSpan(SimsOnlineServerHost.DriverHistoryBatch.ReplyHead.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out int count))
        {
            throw new InvalidDataException("Invalid driver history batch head.");
        }

        List<DriverHistoryBlock> blocks = new();
        int row = 1;
        for (int i = 0; i < count; i++)
        {
            if (row >= rows.Length) throw new InvalidDataException("Driver history batch is short of blocks.");
            Dictionary<string, string> fields = rows[row].Split(';').Select(part => part.Split('=', 2))
                .Where(pair => pair.Length == 2).ToDictionary(pair => pair[0], pair => pair[1]);
            if (!fields.TryGetValue("driver", out string? driverText)
                || !uint.TryParse(driverText, NumberStyles.None, CultureInfo.InvariantCulture, out uint handle)
                || !fields.TryGetValue("lines", out string? linesText)
                || !int.TryParse(linesText, NumberStyles.None, CultureInfo.InvariantCulture, out int lineCount)
                || !fields.TryGetValue("next", out string? nextText)
                || !int.TryParse(nextText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int next))
            {
                throw new InvalidDataException("Invalid driver history block head.");
            }

            if (!TrySnapshotCursor(rows[row], token, out long cursor))
            {
                throw new InvalidDataException("Driver history block has no frozen cursor.");
            }

            row++;
            if (row + lineCount > rows.Length) throw new InvalidDataException("Driver history block is short of lines.");
            List<string> lines = new(lineCount);
            for (int k = 0; k < lineCount; k++)
            {
                lines.Add(rows[row + k]);
            }

            row += lineCount;
            blocks.Add(new DriverHistoryBlock(handle, lines, next, cursor));
        }

        if (row != rows.Length) throw new InvalidDataException("Driver history batch has rows after its blocks.");
        return blocks;
    }

    /// <summary>
    /// The control-slot pages these lines take, as the mod pages them (a page ends once it holds pageChars); an empty
    /// history is one page. Keeps the per-driver bound of MaxDumpPages the same whatever size the reply came in.
    /// </summary>
    internal static int HistoryPages(IReadOnlyList<string> lines, int pageChars = HistoryPageChars)
    {
        int pages = 1;
        int chars = 0;
        foreach (string line in lines)
        {
            if (chars >= pageChars)
            {
                pages++;
                chars = 0;
            }

            chars += line.Length + 1;
        }

        return pages;
    }

    /// <summary>"lines=N;next=K" then rows (SACS_RECORDER snapshot-driver); next is -1 at the end.</summary>
    public static List<string> ParseSnapshotDriver(string? report, out int next)
    {
        next = -1;
        List<string> lines = new();
        if (string.IsNullOrEmpty(report))
        {
            return lines;
        }

        string[] rows = report.Split('\n');
        Match match = Regex.Match(rows[0], @"next=(-?\d+)");
        if (match.Success)
        {
            next = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        for (int i = 1; i < rows.Length; i++)
        {
            if (rows[i].Length > 0)
            {
                lines.Add(rows[i]);
            }
        }

        return lines;
    }

    /// <summary>
    /// Filters BoundaryState lines for a fresh-target gather in an already-established session:
    /// drops late-join resets (0|Z|), global environment/lot lines (En/Wl), inventories (Iv),
    /// and unrelated prop lines while preserving fresh-target transforms, state, and vehicle/audio announcements.
    /// </summary>
    public static List<string> FilterFreshTargetBoundaryLines(
        IReadOnlyList<string> lines,
        IReadOnlyCollection<ulong> freshTargets)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(freshTargets);

        HashSet<ulong> targetSet = freshTargets as HashSet<ulong> ?? new HashSet<ulong>(freshTargets);
        List<string> filtered = new(lines.Count);
        Dictionary<ulong, List<string>> pendingAnnouncements = new();

        void FlushAnnouncement(ulong objectId)
        {
            if (objectId != 0uL && pendingAnnouncements.Remove(objectId, out List<string>? queued))
            {
                filtered.AddRange(queued);
            }
        }

        foreach (string line in lines)
        {
            string[] f = line.Split('|');
            if (f.Length < 3 || f[0] != "0")
            {
                filtered.Add(line);
                continue;
            }

            string kind = f[1];
            if (kind is "Z" or "En" or "Wl" or "Iv")
            {
                continue;
            }

            if (kind == "O")
            {
                if (ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong annId))
                {
                    if (targetSet.Contains(annId))
                    {
                        filtered.Add(line);
                    }
                    else
                    {
                        if (!pendingAnnouncements.TryGetValue(annId, out List<string>? queued))
                        {
                            queued = new List<string>(1);
                            pendingAnnouncements[annId] = queued;
                        }
                        queued.Add(line);
                    }
                }
                continue;
            }

            if (kind == "Vh")
            {
                if (ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong simId)
                    && targetSet.Contains(simId))
                {
                    if (f.Length > 3 && ulong.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out ulong vehId))
                    {
                        FlushAnnouncement(vehId);
                    }
                    filtered.Add(line);
                }
                continue;
            }

            if (kind is "Vp" or "Vs")
            {
                if (ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong vehId))
                {
                    FlushAnnouncement(vehId);
                    filtered.Add(line);
                }
                continue;
            }

            if (kind == "Au")
            {
                if (!ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong objId))
                {
                    continue;
                }

                bool relevant = targetSet.Contains(objId);
                List<ulong>? arrayChildren = null;
                if (f.Length > 4 && (f[3] == "a" || f[3] == "A"))
                {
                    string childrenField = f[3] == "a" && f.Length > 6 ? f[6] : (f[3] == "A" && f.Length > 5 ? f[5] : string.Empty);
                    foreach (string entry in childrenField.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int tilde = entry.IndexOf('~');
                        string idPart = tilde >= 0 ? entry[..tilde] : entry;
                        if (ulong.TryParse(idPart, NumberStyles.None, CultureInfo.InvariantCulture, out ulong childId))
                        {
                            arrayChildren ??= new List<ulong>();
                            arrayChildren.Add(childId);
                            if (targetSet.Contains(childId))
                            {
                                relevant = true;
                            }
                        }
                    }
                }

                if (relevant)
                {
                    FlushAnnouncement(objId);
                    if (arrayChildren != null)
                    {
                        foreach (ulong childId in arrayChildren)
                        {
                            FlushAnnouncement(childId);
                        }
                    }
                    filtered.Add(line);
                }
                continue;
            }

            if (ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && targetSet.Contains(id))
            {
                filtered.Add(line);
            }
        }

        return filtered;
    }

    internal static bool TrySnapshotCursor(string? report, string token, out long cursor)
    {
        cursor = -1;
        string header = (report ?? "").Split('\n', 2)[0];
        Dictionary<string, string> fields = header.Split(';').Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2).ToDictionary(pair => pair[0], pair => pair[1]);
        if (!fields.ContainsKey("snapshot") && !fields.ContainsKey("cursor")) return false;
        if (!fields.TryGetValue("snapshot", out string? found) || found != token
            || !fields.TryGetValue("cursor", out string? value)
            || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out cursor))
            throw new InvalidDataException("Invalid frozen history cursor or token.");
        return true;
    }

    /// <summary>
    /// boundaries of actual recorder events in a batch. Synthetic
    /// history/acquire lines have sequence zero and do not identify a new
    /// event; exclude them. This is debug metadata, not gameplay state.
    /// </summary>
    public static (long First, long Last) EventSequenceBounds(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        long first = long.MaxValue;
        long last = -1;
        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }
            int split = line.IndexOf('|');
            if (split <= 0 ||
                !long.TryParse(line.AsSpan(0, split), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long seq) || seq <= 0)
            {
                continue;
            }
            first = Math.Min(first, seq);
            last = Math.Max(last, seq);
        }
        return first == long.MaxValue ? (-1, -1) : (first, last);
    }

    /// <summary>The hex payload of one SACS_REPLAY command (UTF-8, as the mod's DecodeText reads it).</summary>
    public static string EncodeReplay(IReadOnlyList<string> lines) =>
        Convert.ToHexString(Encoding.UTF8.GetBytes(string.Join("\n", lines)));

    /// <summary>Splits lines into SACS_REPLAY batches that each fit <paramref name="hexBudget"/>.</summary>
    public static List<IReadOnlyList<string>> ReplayBatches(IReadOnlyList<string> lines, int hexBudget = ReplayHexBudget)
    {
        List<IReadOnlyList<string>> batches = new();
        List<string> current = new();
        int bytes = 0;
        foreach (string line in lines)
        {
            int lineBytes = Encoding.UTF8.GetByteCount(line) + 1;
            if (current.Count > 0 && (bytes + lineBytes) * 2 > hexBudget)
            {
                batches.Add(current);
                current = new List<string>();
                bytes = 0;
            }

            current.Add(line);
            bytes += lineBytes;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }
}
