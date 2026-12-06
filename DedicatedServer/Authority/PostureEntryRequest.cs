using System.Globalization;
using SimsOnline.DedicatedServer.HostBridge;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Authority;

internal static class PostureEntryRequest
{
    // The bridge carries ASCII decimal IDs and a 32-character correlation ID.
    internal static IReadOnlyList<string> Encode(IReadOnlyList<string> args, HashSet<ulong> pending, bool compactSupported)
    {
        int target = args[0] == "push-targets" ? 1 : 2;
        if (pending.Count == 0 || args[target] == "-") return args;
        string entering = SimScopeWire.Format(pending.OrderBy(id => id).ToList());
        string marker = "posture-entry=" + entering;
        int length = "SACS_RECORDER|".Length + 32 + args.Sum(word => 1 + word.Length);
        if (length + 1 + marker.Length <= BridgeSharedRegionLayout.SlotPayloadMax)
            return args.Append(marker).ToArray();
        if (!compactSupported) return args;

        // The compact shape fits whenever the original full target list fit. The
        // native recorder validates both lists and samples the same complete scope.
        ulong[] full = SimScopeWire.Parse(args[target])!;
        List<string> compact = args.ToList();
        compact[0] = args[0] switch { "dump" => "d", "push-on" => "p", "push-targets" => "t", _ => throw new ArgumentException("Unexpected recorder verb") };
        compact[target] = SimScopeWire.Format(full.Where(id => !pending.Contains(id)).ToList());
        compact.Insert(target + 1, entering);
        return compact;
    }

    internal static bool ConfirmsPush(string? reply, string targets)
    {
        if (string.IsNullOrEmpty(reply)) return false;
        string[] fields = reply.Split(';', 2)[0].Split(',');
        int expected = targets == "-" ? 0 : 1 + targets.Count(ch => ch == ',');
        return fields.Count(field => field.StartsWith("push=", StringComparison.Ordinal)) == 1 && fields.Contains("push=on")
            && Number(fields, "cursor", out long cursor) && Number(fields, "sequence", out long sequence) && cursor <= sequence
            && Number(fields, "targets", out long count) && count == expected && !HasError(reply);
    }

    internal static bool ConfirmsDump(string? reply, long since)
    {
        if (string.IsNullOrEmpty(reply)) return false;
        string[] lines = reply.Split('\n');
        string[] fields = lines[0].TrimEnd('\r').Split(';');
        if (!Number(fields, "seq", out long seq) || seq < since || !Number(fields, "more", out long more) || more > 1 || HasError(lines[0])) return false;
        return lines.Skip(1).Where(line => line.Length != 0).All(line =>
        {
            int end = line.IndexOf('|');
            return end > 0 && long.TryParse(line.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out long row) && row <= seq;
        });
    }

    private static bool Number(string[] fields, string name, out long number)
    {
        number = -1;
        foreach (string field in fields)
        {
            if (!field.StartsWith(name + "=", StringComparison.Ordinal)) continue;
            if (number >= 0 || !long.TryParse(field.AsSpan(name.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out number)) return false;
        }
        return number >= 0;
    }

    private static bool HasError(string report) => report.Contains("ERROR|", StringComparison.Ordinal)
        || report.Split(';', ',').Any(field => field.StartsWith("error=", StringComparison.Ordinal) && field[6..] is not ("" or "-"));
}
