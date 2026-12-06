using System;
using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// FollowTrace, the follower trace shared with card 55 (internal documentation, piece 6, part 4): the ring of 64
/// steps, 8 walks per copy, the field hash, the reset and the reader's text. Spec test 9.
/// </summary>
internal static partial class Program
{
    [Test("FollowTrace.TheRingTheHashTheResetAndTheText")]
    private static void FollowTraceTheRingTheHashTheResetAndTheText()
    {
        FollowTrace trace = new FollowTrace();
        const ulong sim = 4242uL;
        Assert(trace.Read(sim, true) == "-", "nothing before a walk");
        trace.Note(sim, 1L, 0.0, 0.0, 0, 0.0, 0.0);
        Assert(trace.WalkCount(sim) == 0, "a step with no walk begun is not noted");

        string field = "3328183143/0/1.00:0.25:2.00/1.00:0.25:2.00,3.00:0.25:2.00;1348865362/abc/3.00:0.25:2.00/3.00:0.25:2.00,4.00:0.25:2.00";
        RouteLeg[] legs = RouteLegs.Parse(field, out _)!;
        trace.Begin(sim, 77uL, field, legs, null);
        for (int i = 0; i < 100; i++)
        {
            trace.Note(sim, 1000L + i, i * 0.1, 2.0, i < 60 ? 0 : 1, i * 0.1 + 0.05, 2.0);
        }

        Assert(trace.StepCount(sim) == FollowTrace.StepsPerWalk, "the ring keeps 64 steps");
        string text = trace.Read(sim, true);
        Assert(text.IndexOfAny(new[] { ';', '|', '=' }) < 0, "no ';', '|' or '=': " + text);
        Assert(text.StartsWith("h:77/hash:" + FollowTrace.Hash(field) + "/legs:3328183143.0.60+1348865362.abc.40/fb:-/steps:100/at:1036:3.60:2.00:0:3.65:2.00+", StringComparison.Ordinal),
            "the oldest kept step first, the leg receipts count every step: " + text.Substring(0, Math.Min(160, text.Length)));
        Assert(text.EndsWith("+1099:9.90:2.00:1:9.95:2.00", StringComparison.Ordinal), "the newest step last");
        string quiet = trace.Read(sim, false);
        Assert(quiet == "h:77/hash:" + FollowTrace.Hash(field) + "/legs:3328183143.0.60+1348865362.abc.40/fb:-/steps:100", "no positions unless asked: " + quiet);

        // The hash: FNV-1a 64, stable for the same text, different for a different one.
        Assert(FollowTrace.Hash("") == "cbf29ce484222325", "the FNV-1a 64 offset basis for empty text");
        Assert(FollowTrace.Hash("a") == "af63dc4c8601ec8c", "FNV-1a 64 of 'a'");
        Assert(FollowTrace.Hash(field) == FollowTrace.Hash(new string(field.ToCharArray())) && FollowTrace.Hash(field) != FollowTrace.Hash(field + "0"),
            "stable for the same field text");

        // Eight walks per copy, newest first.
        for (ulong h = 78uL; h < 88uL; h++)
        {
            trace.Begin(sim, h, "-", null, h == 87uL ? "own-plan-failed:UserCanceled" : "lay-refused");
        }

        Assert(trace.WalkCount(sim) == FollowTrace.WalksPerCopy, "8 walks per copy");
        string walks = trace.Read(sim, false);
        string[] each = walks.Split(',');
        Assert(each.Length == 8 && each[0] == "h:87/hash:-/legs:-/fb:own-plan-failed:UserCanceled/steps:0" && each[7].StartsWith("h:80/", StringComparison.Ordinal),
            "newest first, the oldest two dropped: " + walks);
        Assert(trace.Read(sim, true).Contains("/at:-", StringComparison.Ordinal), "an empty ring reads '-'");

        trace.Begin(sim + 1uL, 5uL, field, legs, null);
        Assert(trace.Drop(3) == 9 && trace.Read(sim, true) == "-" && trace.Read(sim + 1uL, true) == "-", "a reset clears every walk");
    }
}
