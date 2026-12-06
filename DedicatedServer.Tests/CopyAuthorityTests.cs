using System;
using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyAuthority, the count of copy walks laid from the server's path and of those with no route
/// (internal documentation, piece 6; docs/design/client-walks-without-search.md), and the authority= report.
/// </summary>
internal static partial class Program
{
    private const ulong CaSim = 9101uL;

    [Test("CopyAuthority.LaidOrNotLaidPerWalk")]
    private static void CopyAuthorityLaidOrNotLaidPerWalk()
    {
        CopyAuthority a = new CopyAuthority();
        List<string> notes = new List<string>();
        a.Watch(null!, delegate(ulong sim, string what) { notes.Add(what); });
        a.NotLaid(CaSim, "no-path");
        Assert(a.FallbackOf(CaSim) == "not-laid:no-path", a.FallbackOf(CaSim) ?? "null");
        Assert(notes.Contains("authority not-laid:no-path stands"), string.Join(" | ", notes));
        a.Laid(CaSim, true);
        Assert(a.FallbackOf(CaSim) == null, "a laid walk has no fallback");
        a.NotLaid(CaSim, "refused-portal-entry");
        Assert(a.FallbackOf(CaSim) == "not-laid:refused-portal-entry", a.FallbackOf(CaSim) ?? "null");
    }

    [Test("CopyAuthority.TheReportNestsAndNeverMovesBackwards")]
    private static void CopyAuthorityTheReportNestsAndNeverMovesBackwards()
    {
        CopyAuthority a = new CopyAuthority();
        List<string> notes = new List<string>();
        a.Watch(null!, delegate(ulong sim, string what) { notes.Add(what); });
        for (ulong h = 1uL; h <= 7uL; h++)
        {
            a.Laid(CaSim + h, false);
        }

        a.Laid(CaSim + 8uL, true);
        a.Laid(CaSim + 9uL, true);
        a.NotLaid(CaSim, "no-path");
        a.NoteReaction(CaSim);
        Assert(notes.Contains("authority not-laid:no-path stands") && notes.Contains("authority own-reaction"), string.Join(" | ", notes));

        string report = a.Report(0L, 0L, 3L, 4L, "walk-end:2+mirror-pz:1");
        Assert(report.IndexOfAny(new[] { ';', '|', ',', '=' }) < 0, "no separator inside: " + report);
        string[] keys = { "arm", "walks", "laid", "fallback", "searches", "replans", "ownReactions", "tails", "portalSteps", "snaps" };
        string[] parts = report.Split('/');
        Assert(parts.Length == keys.Length, "one token per key: " + report);
        for (int i = 0; i < keys.Length; i++)
        {
            Assert(parts[i].StartsWith(keys[i] + ":", StringComparison.Ordinal), "token " + i + " is " + keys[i] + ": " + parts[i]);
        }

        Assert(report == "arm:1/walks:10/laid:7+typed:2/fallback:not-laid:no-path:1"
            + "/searches:0/replans:0/ownReactions:1/tails:3/portalSteps:4/snaps:walk-end:2+mirror-pz:1", report);

        // A session reset forgets the walks, never the totals.
        Assert(a.Drop(2) == 10 && a.FallbackOf(CaSim) == null, "the reset forgets every walk");
        string after = a.Report(0L, 0L, 3L, 4L, null);
        Assert(after.StartsWith("arm:1/walks:10/laid:7+typed:2/", StringComparison.Ordinal) && after.EndsWith("/snaps:-", StringComparison.Ordinal),
            "the totals stay: " + after);
    }
}
