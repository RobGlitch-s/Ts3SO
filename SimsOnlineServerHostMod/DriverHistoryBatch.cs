// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // SACS_RECORDER snapshot-drivers: the frozen histories of several drivers in one reply.
    //
    // snapshot-driver answers one page of one driver, and a page fits one control slot (1500 chars). A history gather
    // is then one bridge round trip per page and at least one per driver: 183 round trips, 27.9 s, for the 20 Sims in
    // sight of a rejoin (suite 20261205-091419), with the live stream held meanwhile. A bulk slot carries 200,000
    // chars, so the same history fits one or two replies.
    //
    // Request:  "handle:offset,handle:offset,..." in the order the caller wants them.
    // Reply:    "blocks=B" then, per driver, "driver=H;lines=N;next=K;dropped=D;snapshot=T;cursor=C" and its N lines.
    // The reply covers a prefix of the request. Only its last block may stop short (next >= 0); the caller asks again
    // from there. A block always has at least one line when the driver has one left, so every reply makes progress.
    internal static class DriverHistoryBatch
    {
        // New captures per reply. Under DriverHistoryPages.Capacity, so one reply cannot push out the snapshot of the
        // driver it resumes.
        internal const int MaxDrivers = 32;

        internal const string ReplyHead = "blocks=";

        // One page of one driver's frozen history, as SacsRecorder.SnapshotDriverFrozen gives it.
        internal delegate List<string> PageSource(uint handle, int offset, int maxChars, string token, out int next, out long cursor, out int dropped);

        internal static string FormatRequest(IList<uint> handles, IList<int> offsets)
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < handles.Count; i++)
            {
                if (i > 0)
                {
                    text.Append(',');
                }

                text.Append(handles[i].ToString(CultureInfo.InvariantCulture));
                text.Append(':');
                text.Append(offsets[i].ToString(CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        internal static bool TryParseRequest(string text, out uint[] handles, out int[] offsets)
        {
            handles = null;
            offsets = null;
            if (text == null || text.Length == 0)
            {
                return false;
            }

            string[] parts = text.Split(',');
            if (parts.Length > MaxDrivers)
            {
                return false;
            }

            uint[] h = new uint[parts.Length];
            int[] o = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                int colon = parts[i].IndexOf(':');
                if (colon <= 0
                    || !uint.TryParse(parts[i].Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out h[i])
                    || !int.TryParse(parts[i].Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out o[i]))
                {
                    return false;
                }
            }

            handles = h;
            offsets = o;
            return true;
        }

        // The reply for a request, at most about maxChars of history lines.
        internal static string Build(uint[] handles, int[] offsets, int maxChars, string token, PageSource source)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder body = new StringBuilder();
            int blocks = 0;
            int remaining = maxChars;
            for (int i = 0; i < handles.Length; i++)
            {
                if (i > 0 && remaining <= 0)
                {
                    break;
                }

                int next;
                long cursor;
                int dropped;
                List<string> lines = source(handles[i], offsets[i], Math.Max(1, remaining), token, out next, out cursor, out dropped);
                body.Append('\n');
                body.Append("driver=").Append(handles[i].ToString(c));
                body.Append(";lines=").Append(lines.Count.ToString(c));
                body.Append(";next=").Append(next.ToString(c));
                body.Append(";dropped=").Append(dropped.ToString(c));
                body.Append(";snapshot=").Append(token);
                body.Append(";cursor=").Append(cursor.ToString(c));
                remaining -= 96; // about one block header
                for (int k = 0; k < lines.Count; k++)
                {
                    body.Append('\n').Append(lines[k]);
                    remaining -= lines[k].Length + 1;
                }

                blocks++;
                if (next >= 0)
                {
                    break; // the rest of this driver comes first in the next reply
                }
            }

            return ReplyHead + blocks.ToString(c) + body.ToString();
        }
    }
}
