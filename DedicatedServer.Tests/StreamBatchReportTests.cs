using System.Text.RegularExpressions;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    // B, suite 5: the client's ring drain built the whole SACS_REPLAY report (dozens of whole-set reads) after every
    // batch and threw it away; it ran in the span drain.batch-end.handover. Only the bridge replies read the report, so
    // every path that discards it applies through ApplyStreamBatch, which returns before building it.
    [Test("StreamBatch.OnlyBridgeRepliesBuildTheReport")]
    private static void StreamBatchOnlyBridgeRepliesBuildTheReport()
    {
        string hostMain = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));

        // A call whose report is dropped: a bare statement, or a converter handed to the line delay or the playout.
        string[] discarding = Regex.Matches(hostMain, @"(?m)^\s*ApplyReplayBatch\([^;]*\);|Converter<string\[\], string>\(ApplyReplayBatch\)")
            .Select(match => match.Value.Trim())
            .ToArray();
        Assert(discarding.Length == 0, "Every path that drops the report uses ApplyStreamBatch. Found: " + string.Join(" / ", discarding));
        foreach (string streamPath in new[]
        {
            "ApplyStreamBatch(step.Lines);",
            "LineDelay.ApplyDue(new Converter<string[], string>(ApplyStreamBatch));",
            "ApplyStreamBatch(lines);",
            "new Converter<string[], string>(ApplyStreamBatch)))",
        })
        {
            Assert(hostMain.Contains(streamPath, StringComparison.Ordinal), "stream path: " + streamPath);
        }

        Assert(hostMain.Contains("return ApplyReplayBatch(batchLines);", StringComparison.Ordinal),
            "The bridge reply (SACS_REPLAY, a bulk replay group) still carries the report.");

        int body = hostMain.IndexOf("private static string ApplyReplayBatchBody(string[] batchLines, bool report)", StringComparison.Ordinal);
        int skip = hostMain.IndexOf("if (!report)", body, StringComparison.Ordinal);
        int build = hostMain.IndexOf("\"applied=\" + applied.ToString(c)", body, StringComparison.Ordinal);
        Assert(body >= 0 && skip > body && build > skip,
            "The body returns before the report is built when nobody reads it.");
    }
}
