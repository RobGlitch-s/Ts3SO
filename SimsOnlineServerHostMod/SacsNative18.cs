using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // Native version 18's three parts (SimLink/src). Each is opt-in by a variable in the game's environment, set when
    // the game starts; the mod only reports them, and stamps the stall watch's beat.

    // The inactive-window idle (SimLink/src/no_idle.cpp, SIMLINK_NOIDLE=1): the game's main loop no longer sleeps 10 ms
    // a pass while another process owns the foreground window (no_idle_logic.h).
    //
    // Status field (SACS_RECORDER status): noIdle=on|off,installed=N,site=N,sites=N. installed is SimLink's install
    // state (1 installed; 0 not attempted: no SIMLINK_NOIDLE=1; 2 kill switch, 3 another build, 4 a byte mismatch at
    // row `site`, 5 a page that could not be made writable, 6 exception); sites is the rows written: 1 when on.
    internal static class SacsNoIdle
    {
        internal static string Describe()
        {
            if (!SimLinkShadow.Native18Ready)
            {
                return "noIdle=off,ready=0";
            }

            try
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                int state = SimLinkShadow.NoIdle(0);
                int installed = state & 0xFF;
                return "noIdle=" + (installed == 1 ? "on" : "off") + ",installed=" + installed.ToString(c)
                    + ",site=" + (state >> 8).ToString(c) + ",sites=" + SimLinkShadow.NoIdle(1).ToString(c);
            }
            catch (Exception ex)
            {
                return "noIdle=error:" + ex.GetType().Name;
            }
        }
    }

    // The initobj size (SimLink/src/initobj_fix.cpp, SIMLINK_INITOBJFIX=1 to fix, =w to count only): the interpreter's
    // `initobj` of a long, ulong or double (and enums over them) zeroes 12 bytes into an 8-byte slot, which in a stack
    // chunk's last frame is the chunk's GC descriptor.
    //
    // Status field: initobjFix=fix|watch|off,installed=N,site=N,calls=N,overwide=N,types=<name>:<EA size>><slot>x<sites>/...
    // calls is the `initobj` sites the game's transform sized so far (one a method that has one, the first time it
    // runs); overwide those whose EA size is larger than the slot (written smaller when fixing, counted when
    // watching); types the first 12 distinct classes among them.
    internal static class SacsInitobj
    {
        private const int TypeWordBase = 16;
        private const int TypeWords = 8;

        internal static string Describe()
        {
            if (!SimLinkShadow.Native18Ready)
            {
                return "initobjFix=off,ready=0";
            }

            try
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                int state = SimLinkShadow.Initobj(0);
                int installed = state & 0xFF;
                int mode = SimLinkShadow.Initobj(1);
                StringBuilder types = new StringBuilder();
                int count = SimLinkShadow.Initobj(4);
                for (int i = 0; i < count; i++)
                {
                    int at = TypeWordBase + i * TypeWords;
                    if (i > 0)
                    {
                        types.Append('/');
                    }

                    types.Append(SacsStallWatch.Text(new int[] { SimLinkShadow.Initobj(at + 4), SimLinkShadow.Initobj(at + 5),
                        SimLinkShadow.Initobj(at + 6), SimLinkShadow.Initobj(at + 7) }));
                    types.Append(':').Append(SimLinkShadow.Initobj(at + 1).ToString(c)).Append('>').Append(SimLinkShadow.Initobj(at + 2).ToString(c))
                        .Append('x').Append(SimLinkShadow.Initobj(at + 3).ToString(c));
                }

                return "initobjFix=" + (installed != 1 ? "off" : mode == 1 ? "fix" : "watch") + ",installed=" + installed.ToString(c)
                    + ",site=" + (state >> 8).ToString(c) + ",calls=" + SimLinkShadow.Initobj(2).ToString(c)
                    + ",overwide=" + SimLinkShadow.Initobj(3).ToString(c) + ",types=" + types.ToString();
            }
            catch (Exception ex)
            {
                return "initobjFix=error:" + ex.GetType().Name;
            }
        }
    }

    // The stall watch (SimLink/src/stall_watch.cpp, SIMLINK_STALLWATCH=<ms>): which of the game's two threads stopped
    // for that long, and inside what (stall_watch_logic.h). The mod's pump tick stamps the sim thread's beat; the main
    // thread is watched by its window's answer. Nothing of the game is changed.
    //
    // Status field: stallWatch=on|off,state=N,ms=N,beats=N,records=N,sim=N,main=N,simMaxMs=N,mainMaxMs=N,beatAgeMs=N,
    // mainLatencyMaxMs=N,window=0|1,sampleFailures=N,watcherLate=N. The records: SACS_RECORDER stalls [fromSeq]
    // (scripts/stall_report.py reads them and names the addresses).
    internal static class SacsStallWatch
    {
        private const int WordCount = 61;
        private const int WordSim = 7;
        private const int WordMain = 28;
        private const int WordSecondEip = 49;
        private const int WordBusyMs = 59;
        private const int Frames = 16;
        private const int SecondFrames = 8;
        private const int Kept = 64;
        private static bool sBeatOff;

        // Once a pump tick, on the sim thread. Nothing before native version 18 or when the watch is not running.
        internal static void Beat()
        {
            if (sBeatOff || !SimLinkShadow.Native18Ready)
            {
                return;
            }

            try
            {
                if (SimLinkShadow.StallBeat() != 1)
                {
                    sBeatOff = true; // not running in this game (its state is set when the game starts)
                }
            }
            catch (Exception)
            {
                sBeatOff = true;
            }
        }

        internal static string Describe()
        {
            if (!SimLinkShadow.Native18Ready)
            {
                return "stallWatch=off,ready=0";
            }

            try
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                int state = SimLinkShadow.StallCounter(0);
                return "stallWatch=" + (state == 1 ? "on" : "off") + ",state=" + state.ToString(c)
                    + ",ms=" + SimLinkShadow.StallCounter(1).ToString(c) + ",beats=" + SimLinkShadow.StallCounter(2).ToString(c)
                    + ",records=" + SimLinkShadow.StallCounter(3).ToString(c) + ",sim=" + SimLinkShadow.StallCounter(4).ToString(c)
                    + ",main=" + SimLinkShadow.StallCounter(5).ToString(c) + ",simMaxMs=" + SimLinkShadow.StallCounter(6).ToString(c)
                    + ",mainMaxMs=" + SimLinkShadow.StallCounter(7).ToString(c) + ",beatAgeMs=" + SimLinkShadow.StallCounter(8).ToString(c)
                    + ",mainLatencyMaxMs=" + SimLinkShadow.StallCounter(9).ToString(c) + ",window=" + SimLinkShadow.StallCounter(15).ToString(c)
                    + ",sampleFailures=" + SimLinkShadow.StallCounter(12).ToString(c) + ",watcherLate=" + SimLinkShadow.StallCounter(13).ToString(c);
            }
            catch (Exception ex)
            {
                return "stallWatch=error:" + ex.GetType().Name;
            }
        }

        // Words of 4 characters each, as SimLink packs a name; stops at the first zero byte.
        internal static string Text(int[] words)
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < words.Length; i++)
            {
                for (int b = 0; b < 4; b++)
                {
                    int ch = (words[i] >> (8 * b)) & 0xFF;
                    if (ch == 0)
                    {
                        return text.ToString();
                    }

                    text.Append(ch >= 32 && ch < 127 && ch != ',' && ch != ';' && ch != '|' && ch != '/' ? (char)ch : '?');
                }
            }

            return text.ToString();
        }

        private static string Hex(int value)
        {
            return ((uint)value).ToString("x8", CultureInfo.InvariantCulture);
        }

        private static void AppendSample(StringBuilder row, int seq, int block)
        {
            row.Append('|').Append(Hex(SimLinkShadow.StallWord(seq, block)));
            row.Append('|').Append(Text(new int[] { SimLinkShadow.StallWord(seq, block + 2), SimLinkShadow.StallWord(seq, block + 3) }));
            row.Append('+').Append(Hex(SimLinkShadow.StallWord(seq, block + 1)));
            row.Append('|');
            int frames = Math.Min(Frames, SimLinkShadow.StallWord(seq, block + 4));
            for (int i = 0; i < frames; i++)
            {
                if (i > 0)
                {
                    row.Append(',');
                }

                row.Append(Hex(SimLinkShadow.StallWord(seq, block + 5 + i)));
            }
        }

        // The records from `from` on, oldest first, within one bridge frame (replies over a few KB time out). First
        // line: records=<so far>;first=<oldest kept>;next=<the record to ask for next>. Then one line a record:
        // seq|kind|unixMs|ms|flags|gcBefore|gcAfter|sim eip|module+rva|frames|main eip|module+rva|frames|second eip|
        // second frames|busyMs (kind 1 sim, 2 main; flags and words: stall_watch_logic.h).
        internal static string Rows(int from)
        {
            if (!SimLinkShadow.Native18Ready)
            {
                return "records=0;first=0;next=0;ready=0";
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            int records = SimLinkShadow.StallCounter(3);
            int first = Math.Max(0, records - Kept);
            int seq = Math.Max(from, first);
            List<string> rows = new List<string>();
            int chars = 0;
            while (seq < records && chars < 1200)
            {
                if (SimLinkShadow.StallWord(seq, WordCount - 1) != seq + 1)
                {
                    break; // not whole yet (or replaced while read): ask again
                }

                StringBuilder row = new StringBuilder();
                long unixMs = (long)(uint)SimLinkShadow.StallWord(seq, 1) * 1000L + SimLinkShadow.StallWord(seq, 2);
                row.Append(seq.ToString(c)).Append('|').Append(SimLinkShadow.StallWord(seq, 0).ToString(c))
                    .Append('|').Append(unixMs.ToString(c)).Append('|').Append(SimLinkShadow.StallWord(seq, 3).ToString(c))
                    .Append('|').Append(SimLinkShadow.StallWord(seq, 4).ToString(c))
                    .Append('|').Append(SimLinkShadow.StallWord(seq, 5).ToString(c)).Append('|').Append(SimLinkShadow.StallWord(seq, 6).ToString(c));
                AppendSample(row, seq, WordSim);
                AppendSample(row, seq, WordMain);
                row.Append('|').Append(Hex(SimLinkShadow.StallWord(seq, WordSecondEip))).Append('|');
                int second = Math.Min(SecondFrames, SimLinkShadow.StallWord(seq, WordSecondEip + 1));
                for (int i = 0; i < second; i++)
                {
                    if (i > 0)
                    {
                        row.Append(',');
                    }

                    row.Append(Hex(SimLinkShadow.StallWord(seq, WordSecondEip + 2 + i)));
                }

                row.Append('|').Append(SimLinkShadow.StallWord(seq, WordBusyMs).ToString(c));
                rows.Add(row.ToString());
                chars += row.Length + 1;
                seq++;
            }

            return "records=" + records.ToString(c) + ";first=" + first.ToString(c) + ";next=" + seq.ToString(c)
                + (rows.Count > 0 ? "\n" + string.Join("\n", rows.ToArray()) : "");
        }
    }
}
