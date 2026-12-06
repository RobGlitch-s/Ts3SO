using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimsOnline.Client;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static readonly Dictionary<string, (ulong Desc, byte[][] Bytes)> ParticipantWireVectors = new()
    {
        ["raw_non_utf8"] = (ulong.MaxValue - 1, [Convert.FromHexString("007f80ff"), [], Convert.FromHexString("00ff")]),
        ["empty_tables"] = (200, [[0], [], []]),
        ["looks_like_bulk_id"] = (202, [Convert.FromHexString("b123"), [], []]),
        ["max_payload"] = (201, [Enumerable.Range(0, 524288).Select(i => (byte)((i % 4) switch { 0 => 0, 1 => 127, 2 => 128, _ => 255 })).ToArray(), [], []]),
    };

    private static void CheckParticipantEvents(string name, IReadOnlyList<ServerEvent> events)
    {
        var expected = ParticipantWireVectors[name];
        Assert(events.Count == 2, name + ": exactly description and spawn must reach the consumer.");
        Assert(events[0] is ServerEvent.SimDescriptionData, name + ": description must precede spawn.");
        var description = (ServerEvent.SimDescriptionData)events[0];
        Assert(description.SimDescriptionId == expected.Desc, name + ": exact u64 description identity.");
        byte[][] actual = [description.PropertyStream, description.ResKeyTable, description.ObjectIdTable];
        for (int i = 0; i < actual.Length; i++)
            Assert(actual[i].SequenceEqual(expected.Bytes[i]), name + ": raw byte field " + i + " changed.");
        Assert(events[1] is ServerEvent.SimSpawned spawn && spawn.SimObjectId == ulong.MaxValue
            && spawn.SimDescriptionId == expected.Desc && spawn.Position == new Vector3Dto(1.25f, -2.5f, 3.75f),
            name + ": following spawn must retain exact IDs and position.");
    }

    private static void CheckParticipantTranscript(string name, IReadOnlyList<string> lines)
    {
        Assert(lines.Count is > 4 and < 2048, name + ": bounded complete transcript required.");
        Assert(lines.All(line => !line.Contains('\n') && Encoding.UTF8.GetByteCount(line) <= 4_194_304),
            name + ": every supplied line must fit one public frame.");
        PublicLineCodecV1.EventFrame first = PublicLineCodecV1.DecodeEvent(lines[0]);
        Assert(first.Kind == "SimDescriptionData" && first.Seq == 1 && first.Tick == 2 && first.Corr == 0,
            name + ": actual description introducer first.");
        Assert(first.Fields.Count == 4 && first.Fields[0] == ParticipantWireVectors[name].Desc.ToString(CultureInfo.InvariantCulture),
            name + ": description fields and identity.");
        ulong[] ids = first.Fields.Skip(1).Select(field =>
        {
            Assert(field.Length > 1 && field[0] == 'b' && ulong.TryParse(field[1..], out _),
                name + ": canonical raw-byte fields always introduce bulks.");
            return ulong.Parse(field[1..], CultureInfo.InvariantCulture);
        }).ToArray();
        Assert(ids.Length == 3 && ids[0] > 0 && ids[0] < ids[1] && ids[1] < ids[2],
            name + ": three strictly increasing raw-byte bulk IDs.");
        var chunks = lines.Where(line => line.StartsWith("BULK|", StringComparison.Ordinal))
            .Select(PublicLineCodecV1.DecodeBulkChunk).ToArray();
        Assert(chunks.All(chunk => ids.Contains(chunk.BulkId)), name + ": no foreign bulk ID.");
        var expected = ParticipantWireVectors[name];
        for (int i = 0; i < ids.Length; i++)
        {
            var parts = chunks.Where(chunk => chunk.BulkId == ids[i]).ToArray();
            Assert(parts.Length > 0, name + ": even empty raw fields need a complete bulk.");
            if (expected.Bytes[i].Length == 0)
                Assert(parts.Length == 1 && parts[0].Index == 0 && parts[0].Count == 1 && parts[0].Base64 == "",
                    name + ": empty byte array is one empty bulk chunk.");
        }
        var receiver = new PublicLineCodecV1.EventReceiver();
        List<ServerEvent> decoded = new();
        foreach (string line in lines)
        {
            Assert(receiver.TryReceive(line, out var events, out string? error), name + ": actual codec refused: " + error);
            decoded.AddRange(events.Select(envelope => envelope.Value));
        }
        CheckParticipantEvents(name, decoded);

        // Source-link the exact client adapter: passing only the low-level frame parser
        // would miss its bulk recognition, ordered delivery and JSON conversion.
        List<string> errors = new();
        var wire = new PublicWireConnection(errors.Add);
        using StreamReader reader = new(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n")));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        List<ServerEvent> delivered = new();
        for (int i = 0; i < 2; i++)
        {
            string json = wire.ReadJsonAsync(reader, deadline.Token).GetAwaiter().GetResult();
            if (i == 0) Assert(json.Contains("\"$type\":\"sim_description_data\"", StringComparison.Ordinal),
                name + ": Program.LogReceived must see the description JSON discriminator.");
            delivered.Add(PublicProtocolCodec.DecodeEvent(json));
        }
        Assert(errors.Count == 0, name + ": client wire errors: " + string.Join(',', errors));
        CheckParticipantEvents(name, delivered);
    }

    [Test("ParticipantWire.CanonicalBytesReachActualClient")]
    private static void ParticipantWireCanonicalBytes()
    {
        Assert(ParticipantWireVectors["max_payload"].Bytes[0].AsSpan(0, 8).SequenceEqual(Convert.FromHexString("007f80ff007f80ff")),
            "Maximum-size stress input must use the independently specified repeating raw-byte vector.");
        foreach (var entry in ParticipantWireVectors)
        {
            var value = entry.Value;
            ulong bulk = 0;
            var description = new ServerEvent.SimDescriptionData(value.Desc, value.Bytes[0], value.Bytes[1], value.Bytes[2]);
            var lines = PublicLineCodecV1.EncodeEventLines(description, 1, 2, 0, ref bulk).ToList();
            lines.Add(PublicLineCodecV1.EncodeEvent(new ServerEvent.SimSpawned(ulong.MaxValue, value.Desc,
                new Vector3Dto(1.25f, -2.5f, 3.75f)), 2, 2, 0));
            CheckParticipantTranscript(entry.Key, lines);
        }
    }

    [Test("ParticipantWire.OldDecimalListsAreRejectedBeforeClientLogging")]
    private static void ParticipantWireRejectsOldDecimalLists()
    {
        const string malformed = "EV|1|2|0|SimDescriptionData|200|[0;127;128;255]|[]|[0;255]";
        var receiver = new PublicLineCodecV1.EventReceiver();
        Assert(!receiver.TryReceive(malformed, out var events, out string? error) && events.Count == 0 && error == "bad hex",
            "The former Rust list encoding must fail at the actual typed byte-array decoder.");
        string spawn = PublicLineCodecV1.EncodeEvent(new ServerEvent.SimSpawned(ulong.MaxValue, 200,
            new Vector3Dto(1.25f, -2.5f, 3.75f)), 2, 2, 0);
        List<string> errors = new();
        var wire = new PublicWireConnection(errors.Add);
        using StreamReader reader = new(new MemoryStream(Encoding.UTF8.GetBytes(malformed + "\n" + spawn + "\n")));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        string json = wire.ReadJsonAsync(reader, deadline.Token).GetAwaiter().GetResult();
        Assert(PublicProtocolCodec.DecodeEvent(json) is ServerEvent.SimSpawned && errors.SequenceEqual(["bad hex"]),
            "Actual client can log spawn while dropping its malformed description, matching the observed symptom.");
    }

    [Test("ParticipantWire.RustProductionEncoderCorpus")]
    private static void ParticipantWireRustCorpus()
    {
        string? path = Environment.GetEnvironmentVariable("SIMSONLINE_TEST_PARTICIPANT_WIRE_CORPUS");
        if (string.IsNullOrWhiteSpace(path))
            throw Skipped("Set SIMSONLINE_TEST_PARTICIPANT_WIRE_CORPUS to the offline Rust production-encoder example output.");
        var file = new FileInfo(path);
        Assert(file.Exists && file.Length is > 0 and <= 8 * 1024 * 1024, "Bounded Rust corpus required.");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonElement row in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            string name = row.GetProperty("name").GetString()!;
            Assert(ParticipantWireVectors.ContainsKey(name) && seen.Add(name), "Unknown or duplicate corpus case.");
            string[] lines = row.GetProperty("lines").EnumerateArray().Select(line => line.GetString()!).ToArray();
            CheckParticipantTranscript(name, lines);
        }
        Assert(seen.SetEquals(ParticipantWireVectors.Keys), "Every independently specified byte case must be covered.");
        Console.WriteLine("PARTICIPANT_WIRE_CORPUS sha256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()
            + " cases=" + seen.Count.ToString(CultureInfo.InvariantCulture));
    }
}
