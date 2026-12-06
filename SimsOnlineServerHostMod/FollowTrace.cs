// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types, NO System.IO.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SimsOnlineServerHost
{
    // The follower trace (internal documentation, piece 6, part 4; shared with card 55's E3 and E4): one record
    // per copy walk, the walk's server handle, an FNV-1a hash of the laid path field as received, the legs laid with
    // their types and objects, the fallback, and a ring of per-step samples. Memory only: nothing here writes a file,
    // and Read prints positions only when asked. Pure: the caller supplies the tick and both positions.
    // As an ISessionOwned its Drop clears every record. Unit tests: DedicatedServer.Tests/FollowTraceTests.cs.
    public sealed class FollowTrace : ISessionOwned
    {
        public const int StepsPerWalk = 64;
        public const int WalksPerCopy = 8;

        private sealed class Step
        {
            internal long Tick;
            internal double X;
            internal double Z;
            internal int Leg;
            internal double ServerX;
            internal double ServerZ;
        }

        private sealed class Walk
        {
            internal ulong Handle;
            internal string Hash;
            internal uint[] LegTypes;
            internal ulong[] LegObjects;
            internal int[] LegSteps;      // steps sampled on each leg (the leg receipt)
            internal string Fallback;
            internal readonly Step[] Ring = new Step[StepsPerWalk];
            internal int Next;            // the ring slot the next step goes in
            internal long Steps;          // every step noted, kept or not
        }

        // Per copy, its walks oldest first (at most WalksPerCopy).
        private readonly Dictionary<ulong, List<Walk>> mWalks = new Dictionary<ulong, List<Walk>>();
        private int mGeneration;

        internal int Generation
        {
            get { return mGeneration; }
        }

        // A new walk on copy sim: handle (Rs field 16), the laid path field as received (field 9 or 17), the legs laid
        // (null: none) and the fallback (null: none). The copy's oldest walk is dropped past WalksPerCopy.
        public void Begin(ulong sim, ulong handle, string field, IList<RouteLeg> legs, string fallback)
        {
            List<Walk> walks;
            if (!mWalks.TryGetValue(sim, out walks))
            {
                walks = new List<Walk>();
                mWalks[sim] = walks;
            }

            Walk walk = new Walk();
            walk.Handle = handle;
            walk.Hash = field == null || field.Length == 0 || field == RouteLegs.None ? "-" : Hash(field);
            int count = legs == null ? 0 : legs.Count;
            walk.LegTypes = new uint[count];
            walk.LegObjects = new ulong[count];
            walk.LegSteps = new int[count];
            for (int i = 0; i < count; i++)
            {
                RouteLeg leg = legs[i];
                walk.LegTypes[i] = leg == null ? 0u : leg.Type;
                walk.LegObjects[i] = leg == null ? 0uL : leg.Object;
            }

            walk.Fallback = fallback;
            walks.Add(walk);
            while (walks.Count > WalksPerCopy)
            {
                walks.RemoveAt(0);
            }
        }

        // One step of the copy's current walk: the game tick, the copy's position, the leg it is on, and the server's
        // position at T. The ring keeps the newest StepsPerWalk; a copy with no walk begun is not noted.
        public void Note(ulong sim, long tick, double x, double z, int leg, double serverX, double serverZ)
        {
            Walk walk = Current(sim);
            if (walk == null)
            {
                return;
            }

            Step step = walk.Ring[walk.Next];
            if (step == null)
            {
                step = new Step();
                walk.Ring[walk.Next] = step;
            }

            step.Tick = tick;
            step.X = x;
            step.Z = z;
            step.Leg = leg;
            step.ServerX = serverX;
            step.ServerZ = serverZ;
            walk.Next = (walk.Next + 1) % StepsPerWalk;
            walk.Steps++;
            if (leg >= 0 && leg < walk.LegSteps.Length)
            {
                walk.LegSteps[leg]++;
            }
        }

        // Walks recorded for the copy (0 to WalksPerCopy) and steps kept in its current walk.
        public int WalkCount(ulong sim)
        {
            List<Walk> walks;
            return mWalks.TryGetValue(sim, out walks) ? walks.Count : 0;
        }

        public int StepCount(ulong sim)
        {
            Walk walk = Current(sim);
            return walk == null ? 0 : (int)Math.Min(walk.Steps, (long)StepsPerWalk);
        }

        // The copy's walks, newest first, ',' between walks, "-" when none; no ';', '|' or '=' inside. One walk:
        // h:<handle>/hash:<16 hex or ->/legs:<type>.<objectHex>.<steps>+...|-/fb:<kind or ->/steps:n
        // and, with positions, /at:<tick>:<x>:<z>:<leg>:<serverX>:<serverZ>+... (oldest kept step first).
        public string Read(ulong sim, bool positions)
        {
            List<Walk> walks;
            if (!mWalks.TryGetValue(sim, out walks) || walks.Count == 0)
            {
                return "-";
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            StringBuilder text = new StringBuilder();
            for (int w = walks.Count - 1; w >= 0; w--)
            {
                Walk walk = walks[w];
                if (text.Length > 0)
                {
                    text.Append(',');
                }

                text.Append("h:").Append(walk.Handle.ToString(c)).Append("/hash:").Append(walk.Hash).Append("/legs:");
                if (walk.LegTypes.Length == 0)
                {
                    text.Append('-');
                }

                for (int i = 0; i < walk.LegTypes.Length; i++)
                {
                    if (i > 0)
                    {
                        text.Append('+');
                    }

                    text.Append(walk.LegTypes[i].ToString(c)).Append('.').Append(walk.LegObjects[i].ToString("x", c)).Append('.')
                        .Append(walk.LegSteps[i].ToString(c));
                }

                text.Append("/fb:").Append(Clean(walk.Fallback)).Append("/steps:").Append(walk.Steps.ToString(c));
                if (positions)
                {
                    text.Append("/at:");
                    int kept = (int)Math.Min(walk.Steps, (long)StepsPerWalk);
                    if (kept == 0)
                    {
                        text.Append('-');
                    }

                    int first = walk.Steps > StepsPerWalk ? walk.Next : 0;
                    for (int i = 0; i < kept; i++)
                    {
                        Step step = walk.Ring[(first + i) % StepsPerWalk];
                        if (i > 0)
                        {
                            text.Append('+');
                        }

                        text.Append(step.Tick.ToString(c)).Append(':').Append(F2(step.X)).Append(':').Append(F2(step.Z)).Append(':')
                            .Append(step.Leg.ToString(c)).Append(':').Append(F2(step.ServerX)).Append(':').Append(F2(step.ServerZ));
                    }
                }
            }

            return text.ToString();
        }

        // FNV-1a 64 over the field's text (each char's low byte, then its high byte when not zero), 16 hex digits.
        public static string Hash(string field)
        {
            ulong hash = 14695981039346656037uL;
            const ulong prime = 1099511628211uL;
            string text = field ?? string.Empty;
            for (int i = 0; i < text.Length; i++)
            {
                int ch = text[i];
                hash ^= (ulong)(ch & 0xFF);
                hash *= prime;
                if ((ch >> 8) != 0)
                {
                    hash ^= (ulong)((ch >> 8) & 0xFF);
                    hash *= prime;
                }
            }

            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }

        public string Name
        {
            get { return "followTrace"; }
        }

        // ISessionOwned: clears every copy's walks; returns how many walks it held.
        public int Drop(int newGeneration)
        {
            int count = 0;
            foreach (List<Walk> walks in mWalks.Values)
            {
                count += walks.Count;
            }

            mWalks.Clear();
            mGeneration = newGeneration;
            return count;
        }

        private Walk Current(ulong sim)
        {
            List<Walk> walks;
            return mWalks.TryGetValue(sim, out walks) && walks.Count > 0 ? walks[walks.Count - 1] : null;
        }

        private static string Clean(string value)
        {
            if (value == null || value.Length == 0)
            {
                return "-";
            }

            char[] chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (ch == ';' || ch == '|' || ch == ',' || ch == '=' || ch == '/' || ch == '+' || ch == ' ')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        private static string F2(double value)
        {
            return value.ToString("0.00", CultureInfo.InvariantCulture);
        }
    }
}
