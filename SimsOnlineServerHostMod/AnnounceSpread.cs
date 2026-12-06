// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;

namespace SimsOnlineServerHost
{
    // Client side: spreads the server's object announcements over several simulator updates instead of one.
    //
    // When the streamed Sims come near objects they were not near before (stream.world-radius), the server sends each
    // object's state once, as lines with sequence number 0: its identity (O), a stop of all its animations (Z), its
    // animations (An), its world state (Wd), its placement (Ob) and so on. Driving into the other lot of
    // two-lots-travel-stability, that is 40 to 110 objects and 600 to 1,400 lines inside one second (rig rides 169 to 171,
    // 2026-11-17, the front door's history file). A client applied them in one update: both clients stood still for
    // 150 to 430 ms at the same moment of the ride, and the car's copy then caught up in a jump (ride 166 failed on a
    // 4.86 m slide that way). Timed one kind at a time on a client: the world-state and placement lines cost next to
    // nothing; the stop-all-animations and animation lines cost about 2 to 3 ms each.
    //
    // Rules (unit tests in DedicatedServer.Tests/AnnounceSpreadTests.cs):
    //   - An announcement line (sequence 0, a kind in HeldKinds) of an object that no other line of its batch names is
    //     held, grouped by object, in the order it came. Lines of an object already held join its group.
    //   - Every line that is applied names objects (any run of 15 or more digits). A held object it names is applied
    //     first, so an object is never used before its announcement. The same holds for the lines of a group that is
    //     released: the held objects they name go first.
    //   - Each update releases the oldest groups, up to the budget, and every group held longer than the age limit, so
    //     nothing waits for long.
    //   - Nothing but held announcements changes place: the other lines keep their order, and so does each object's.
    //   - A held group carries the presentation session it was held under (PresentationSession). A reset drops every
    //     held group (Drop): an announcement from before it is never released. A group of an older session that is
    //     still found when it would be released is discarded and counted as stale.
    //   - Piece 7 (internal documentation, part 1 and 3): with WorkBudget on, groups are released by predicted
    //     cost (the sum of their lines' running per-kind costs) while WorkBudget's Announce class lets them, at least one
    //     an update; a group held the age limit is forced. announce-budget stays as an upper count (0: time only). Each
    //     group is released as one BaselineTxn step with a Current dependency (its session), so a stale group ends
    //     Rejected and its lines are counted stale, as before. A line naming a held group still pulls it, in or out of
    //     the budget.
    internal sealed class AnnounceSpread : ISessionOwned
    {
        private sealed class Group
        {
            public string Id;
            public long SinceMs;
            public int Generation;
            public List<string> Lines = new List<string>();
        }

        private readonly Dictionary<string, Group> mHeld = new Dictionary<string, Group>();
        private readonly List<Group> mOrder = new List<Group>();
        private long mHeldLines, mReleasedGroups, mPulledGroups, mAgedGroups, mStaleLines, mCostWaits;
        private int mGeneration;

        // Each line a reset drops, for the caller's skip record; null: only counted.
        internal SessionLineSink Dropped;

        private static readonly string[] HeldKinds = { "O", "Z", "An", "Wd", "Ob", "Wl", "Vx", "Au", "H" };

        internal int Held
        {
            get { return mOrder.Count; }
        }

        public string Name
        {
            get { return "announce"; }
        }

        // Held lines of an older session discarded at release (none while every reset goes through Drop).
        internal long StaleLines
        {
            get { return mStaleLines; }
        }

        // A new session: every held group goes. Returns the lines dropped.
        public int Drop(int newGeneration)
        {
            mGeneration = newGeneration;
            int lines = 0;
            for (int i = 0; i < mOrder.Count; i++)
            {
                lines += mOrder[i].Lines.Count;
                for (int k = 0; Dropped != null && k < mOrder[i].Lines.Count; k++)
                {
                    Dropped(mOrder[i].Lines[k]);
                }
            }

            mHeld.Clear();
            mOrder.Clear();
            return lines;
        }

        // Lines held so far, groups released by the budget, pulled ahead by a line naming them, and released by age.
        internal string Report()
        {
            return "held:" + mOrder.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "/held_lines:" + mHeldLines.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "/released:" + mReleasedGroups.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "/pulled:" + mPulledGroups.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "/aged:" + mAgedGroups.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "/stale_lines:" + mStaleLines.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "/cost_waits:" + mCostWaits.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // A due batch: the lines to apply now, in order. Announcements of objects nothing else in the batch names wait.
        internal string[] Take(string[] lines, long nowMs)
        {
            if (lines == null || lines.Length == 0)
            {
                return lines;
            }

            // The objects the batch's other lines name: their announcements are needed now.
            Dictionary<string, bool> hot = new Dictionary<string, bool>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (!IsAnnouncement(lines[i]))
                {
                    AddIds(lines[i], hot);
                }
            }

            List<string> now = new List<string>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string obj = IsAnnouncement(line) ? LineDelayQueue.Field(line, 2) : null;
                if (obj != null && obj.Length >= 15 && !hot.ContainsKey(obj))
                {
                    Group group;
                    if (!mHeld.TryGetValue(obj, out group))
                    {
                        group = new Group();
                        group.Id = obj;
                        group.SinceMs = nowMs;
                        group.Generation = mGeneration;
                        mHeld[obj] = group;
                        mOrder.Add(group);
                    }

                    group.Lines.Add(line);
                    mHeldLines++;
                    continue;
                }

                if (mOrder.Count > 0)
                {
                    PullNamed(line, now, true);
                }

                now.Add(line);
            }

            return now.ToArray();
        }

        // The update's share: the oldest groups up to `objects`, and every group held maxAgeMs or longer.
        internal string[] Release(int objects, long nowMs, long maxAgeMs)
        {
            if (mOrder.Count == 0)
            {
                return new string[0];
            }

            List<string> outLines = new List<string>();
            int released = 0;
            while (mOrder.Count > 0)
            {
                Group oldest = mOrder[0];
                bool aged = nowMs - oldest.SinceMs >= maxAgeMs;
                if (released >= objects && !aged)
                {
                    break;
                }

                if (aged && released >= objects)
                {
                    mAgedGroups++;
                }
                else
                {
                    mReleasedGroups++;
                }

                Emit(oldest, outLines);
                released++;
            }

            return outLines.ToArray();
        }

        // Piece 7: the update's share by predicted cost. The oldest groups while WorkBudget's Announce class lets them run
        // (at least one an update), every group held maxAgeMs or longer (forced), and at most maxObjects groups when
        // maxObjects is above 0 (0: time only). costs: the per-kind running costs (null: the seeds). budget null or off:
        // Release(maxObjects, nowMs, maxAgeMs). The caller applies the lines and calls budget.Spent(Announce, ms).
        internal string[] Release(WorkBudget budget, int maxObjects, long nowMs, long maxAgeMs, FrameLedger costs)
        {
            if (budget == null || !budget.On)
            {
                return Release(maxObjects, nowMs, maxAgeMs);
            }

            List<string> outLines = new List<string>();
            int released = 0;
            while (mOrder.Count > 0)
            {
                Group oldest = mOrder[0];
                bool aged = nowMs - oldest.SinceMs >= maxAgeMs;
                if (!aged && maxObjects > 0 && released >= maxObjects)
                {
                    break;
                }

                if (!budget.Next(WorkBudget.Announce, CostMs(oldest, costs), aged))
                {
                    mCostWaits++;
                    break;
                }

                if (aged)
                {
                    mAgedGroups++;
                }
                else
                {
                    mReleasedGroups++;
                }

                Emit(oldest, outLines);
                released++;
            }

            return outLines.ToArray();
        }

        // The oldest held group's predicted cost in ms (0 when none is held).
        internal double OldestCostMs(FrameLedger costs)
        {
            return mOrder.Count == 0 ? 0.0 : CostMs(mOrder[0], costs);
        }

        private static double CostMs(Group group, FrameLedger costs)
        {
            return WorkBudget.PredictMs(group.Lines, costs);
        }

        // Everything held, in the order it was held (the switch was turned off).
        internal string[] ReleaseAll()
        {
            List<string> outLines = new List<string>();
            while (mOrder.Count > 0)
            {
                mReleasedGroups++;
                Emit(mOrder[0], outLines);
            }

            return outLines.ToArray();
        }

        // A group's lines into outLines, after the held objects its lines name: one transaction step with a Current
        // dependency (the group's session). A stale group is Rejected and its lines counted.
        private void Emit(Group group, List<string> outLines)
        {
            mHeld.Remove(group.Id);
            mOrder.Remove(group);
            BaselineTxn txn = new BaselineTxn("announce", 0uL, null);
            txn.Add("announce", group.Lines.ToArray(), TxnNeeds.Current, group.Id, 0.0);
            GroupHost host = new GroupHost(this, group, outLines);
            if (txn.Step(host, null, group.SinceMs) != TxnState.Applied)
            {
                mStaleLines += group.Lines.Count;
            }
        }

        // The spread as the group's transaction host: Current is the group's session; Apply emits its lines.
        private sealed class GroupHost : ITxnHost
        {
            private readonly AnnounceSpread mSpread;
            private readonly Group mGroup;
            private readonly List<string> mOut;

            internal GroupHost(AnnounceSpread spread, Group group, List<string> outLines)
            {
                mSpread = spread;
                mGroup = group;
                mOut = outLines;
            }

            public bool Holds(TxnNeeds needs, string key)
            {
                return needs != TxnNeeds.Current || mGroup.Generation == mSpread.mGeneration;
            }

            public bool Apply(BaselineTxn txn, TxnStep step, out double ms)
            {
                ms = 0.0;
                for (int i = 0; i < step.Lines.Length; i++)
                {
                    if (mSpread.mOrder.Count > 0)
                    {
                        mSpread.PullNamed(step.Lines[i], mOut, false);
                    }

                    mOut.Add(step.Lines[i]);
                }

                return true;
            }
        }

        private void PullNamed(string line, List<string> outLines, bool countPull)
        {
            List<string> ids = new List<string>();
            AddIds(line, ids);
            for (int k = 0; k < ids.Count; k++)
            {
                Group named;
                if (mHeld.TryGetValue(ids[k], out named))
                {
                    if (countPull)
                    {
                        mPulledGroups++;
                    }
                    else
                    {
                        mReleasedGroups++;
                    }

                    Emit(named, outLines);
                }
            }
        }

        internal static bool IsAnnouncement(string line)
        {
            if (line == null || line.Length < 3 || line[0] != '0' || line[1] != '|')
            {
                return false;
            }

            string kind = LineDelayQueue.Field(line, 1);
            for (int i = 0; i < HeldKinds.Length; i++)
            {
                if (kind == HeldKinds[i])
                {
                    return true;
                }
            }

            return false;
        }

        // Every run of 15 or more digits in the line, past its sequence field: object ids.
        private static void AddIds(string line, Dictionary<string, bool> ids)
        {
            List<string> found = new List<string>();
            AddIds(line, found);
            for (int i = 0; i < found.Count; i++)
            {
                ids[found[i]] = true;
            }
        }

        private static void AddIds(string line, List<string> ids)
        {
            if (line == null)
            {
                return;
            }

            int start = line.IndexOf('|');
            if (start < 0)
            {
                return;
            }

            int run = -1;
            for (int i = start + 1; i <= line.Length; i++)
            {
                bool digit = i < line.Length && line[i] >= '0' && line[i] <= '9';
                if (digit)
                {
                    if (run < 0)
                    {
                        run = i;
                    }

                    continue;
                }

                if (run >= 0 && i - run >= 15)
                {
                    ids.Add(line.Substring(run, i - run));
                }

                run = -1;
            }
        }
    }
}
