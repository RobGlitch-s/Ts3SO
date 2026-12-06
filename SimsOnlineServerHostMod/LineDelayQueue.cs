// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Client side: the order and the due times of stream lines that wait a fixed delay before they are applied
    // (LineDelay.cs has the reason and the game side). No engine types here, so the order rules have unit tests.
    //
    // Rules:
    //   - A batch is due its delay after it arrived, and never before a batch that arrived earlier: when the delay is
    //     turned down while batches wait, the newer ones still follow the older ones.
    //   - A Sim whose walk line (Rs) waits in the queue counts as about to walk, so a transform of it that arrives
    //     meanwhile is not taken for a moving object.
    //   - A batch carries the presentation session it was queued under (PresentationSession). A reset drops every
    //     waiting batch (Drop), and a batch from an older session that is applied anyway is rejected at apply: its ids
    //     resolve then, so it would land on the objects the reset rebuilt.
    internal sealed class LineDelayQueue : ISessionOwned
    {
        internal sealed class Batch
        {
            public string[] Lines;
            public long ArrivedMs;
            public long DueMs;
            public string[] Walkers; // the Sims with a walk line in this batch
            public int Generation; // the presentation session it was queued under
            public VehicleReplayOccupancy RidesAtArrival;
            public bool AfterDirectRideChange;
            public bool BacklogFiltered;
        }

        private readonly List<Batch> mQueue = new List<Batch>();
        private int mHead;
        private long mLastDueMs;
        private readonly Dictionary<string, int> mPendingWalks = new Dictionary<string, int>();
        private int mGeneration;
        private VehicleReplayOccupancy mRides = new VehicleReplayOccupancy();
        private bool mRidesShared, mDirectRideChange;

        // Each line a reset drops, for the caller's skip record; null: only counted.
        internal SessionLineSink Dropped;

        internal int Waiting
        {
            get { return mQueue.Count - mHead; }
        }

        public string Name
        {
            get { return "lineDelay"; }
        }

        // The session new batches are stamped with.
        internal int Generation
        {
            get { return mGeneration; }
        }

        // A new session: every waiting batch goes. Returns the lines dropped.
        public int Drop(int newGeneration)
        {
            mGeneration = newGeneration;
            int lines = 0;
            for (int i = mHead; i < mQueue.Count; i++)
            {
                Batch batch = mQueue[i];
                if (batch == null || batch.Lines == null)
                {
                    continue;
                }

                lines += batch.Lines.Length;
                for (int k = 0; Dropped != null && k < batch.Lines.Length; k++)
                {
                    Dropped(batch.Lines[k]);
                }
            }

            mQueue.Clear();
            mHead = 0;
            mLastDueMs = 0;
            mPendingWalks.Clear();
            mRides = new VehicleReplayOccupancy();
            mRidesShared = false;
            mDirectRideChange = false;
            return lines;
        }

        // True while a walk line of this Sim waits here.
        internal bool WalkPending(string simId)
        {
            return simId != null && mPendingWalks.ContainsKey(simId);
        }

        internal void Add(string[] lines, long nowMs, double delayMs)
        {
            if (lines == null || lines.Length == 0)
            {
                return;
            }

            Batch batch = new Batch();
            batch.Lines = lines;
            batch.RidesAtArrival = mRides;
            mRidesShared = true;
            batch.AfterDirectRideChange = mDirectRideChange;
            mDirectRideChange = false;
            batch.ArrivedMs = nowMs;
            batch.Generation = mGeneration;
            long due = nowMs + (long)Math.Max(0.0, delayMs);
            batch.DueMs = due > mLastDueMs ? due : mLastDueMs;
            mLastDueMs = batch.DueMs;
            List<string> walkers = null;
            for (int i = 0; i < lines.Length; i++)
            {
                ObserveRide(lines[i]);
                if (Field(lines[i], 1) != "Rs")
                {
                    continue;
                }

                string sim = Field(lines[i], 2);
                if (sim == null)
                {
                    continue;
                }

                if (walkers == null)
                {
                    walkers = new List<string>();
                }

                walkers.Add(sim);
                int count;
                mPendingWalks.TryGetValue(sim, out count);
                mPendingWalks[sim] = count + 1;
            }

            batch.Walkers = walkers == null ? null : walkers.ToArray();
            mQueue.Add(batch);
        }

        // Batches queued under the same ride state share it until a boarding or exit changes it.
        private bool ObserveRide(string line)
        {
            if (!mRides.WouldChange(line)) return false;
            if (mRidesShared)
            {
                mRides = mRides.Copy();
                mRidesShared = false;
            }
            mRides.Observe(line);
            return true;
        }

        // A bridge or delay-off frame is applied directly; its ride controls still order later ring frames.
        internal void ObserveDirect(string[] lines)
        {
            for (int i = 0; lines != null && i < lines.Length; i++)
                if (ObserveRide(lines[i]) && Waiting > 0) mDirectRideChange = true;
        }

        internal void CoalesceBacklogLines(Batch first, long now)
        {
            if (first.BacklogFiltered) return;
            List<string> merged = null;
            int nextIndex = mHead;
            while (nextIndex < mQueue.Count && nextIndex - mHead < 31
                && (merged == null ? first.Lines.Length : merged.Count) < 256)
            {
                Batch next = mQueue[nextIndex];
                if (next.DueMs > now || next.Generation != first.Generation || next.AfterDirectRideChange || next.BacklogFiltered) break;
                if (merged == null) merged = new List<string>(first.Lines);
                merged.AddRange(next.Lines);
                nextIndex++;
            }
            if (merged == null) return;

            bool occupied;
            bool[] keep = SelectBacklogRows(merged, first.RidesAtArrival, out occupied);
            int start = 0;
            if (occupied)
            {
                // Keep the source time of each delayed road pose. Assigning the time of the last frame
                // to all of them can turn a complete trajectory into one native placement.
                FilterTimedBatch(first, keep, ref start);
                for (int i = mHead; i < nextIndex; i++) FilterTimedBatch(mQueue[i], keep, ref start);
                return;
            }

            int additional = nextIndex - mHead;
            for (int i = 0; i < additional; i++)
            {
                Batch next = Next(now);
                first.ArrivedMs = Math.Max(first.ArrivedMs, next.ArrivedMs);
                first.DueMs = Math.Min(first.DueMs, next.DueMs);
            }
            first.Lines = CopyKept(merged, keep, 0);
        }

        private static void FilterTimedBatch(Batch batch, bool[] keep, ref int start)
        {
            int length = batch.Lines.Length;
            batch.Lines = CopyKept(batch.Lines, keep, start);
            batch.BacklogFiltered = true;
            start += length;
        }

        // How long one simulator update may spend applying due batches before the rest wait for the next update.
        //
        // The ring task applies the due batches and then reads the ring (ServerHostMain.DrainClientRing), once per
        // update. With no bound, a burst that comes due together is applied in one update: the game shows no frame,
        // answers no bridge command and reads nothing from the ring until it is through. The client controller takes a
        // ring whose read position stands still for 2 s for a dead one (SimLinkClientShadowSession.StuckAfter), takes
        // the unread lines back and sends them over the bridge in one call. Suite 20261205-091419: a rejoin's history
        // took 27.9 s to gather for 20 Sims, the stream held meanwhile came with it (21,430 lines at once), the game
        // read 6 x 64 batches and then stood still past the 2 s; 13,566 lines went into one bridge call that timed out
        // three times, and the ring carried nothing for the rest of the run (33 of 50 scenarios failed their reset).
        //
        // The bound is on time, not on lines: a batch is never split, the first due batch of an update always applies,
        // and batches keep their order. A backlog that waits is merged by CoalesceBacklogLines as before.
        internal const double UpdateApplyMs = 250.0;

        // True when this update has applied its share: spentMs is what the due batches applied so far took.
        internal static bool UpdateFull(double spentMs)
        {
            return spentMs >= UpdateApplyMs;
        }

        // The oldest batch when its time has come, otherwise null, left in the queue (piece 7: the budget prices it
        // before Next takes it).
        internal Batch Peek(long nowMs)
        {
            if (mHead >= mQueue.Count)
            {
                return null;
            }

            Batch batch = mQueue[mHead];
            return batch.DueMs > nowMs ? null : batch;
        }

        // The oldest batch when its time has come, otherwise null. Its walk lines no longer count as waiting.
        internal Batch Next(long nowMs)
        {
            if (mHead >= mQueue.Count)
            {
                return null;
            }

            Batch batch = mQueue[mHead];
            if (batch.DueMs > nowMs)
            {
                return null;
            }

            mQueue[mHead] = null;
            mHead++;
            if (mHead == mQueue.Count)
            {
                mQueue.Clear();
                mHead = 0;
            }
            else if (mHead >= 256)
            {
                mQueue.RemoveRange(0, mHead);
                mHead = 0;
            }

            for (int i = 0; batch.Walkers != null && i < batch.Walkers.Length; i++)
            {
                int count;
                if (mPendingWalks.TryGetValue(batch.Walkers[i], out count))
                {
                    if (count <= 1)
                    {
                        mPendingWalks.Remove(batch.Walkers[i]);
                    }
                    else
                    {
                        mPendingWalks[batch.Walkers[i]] = count - 1;
                    }
                }
            }

            return batch;
        }

        // Field number index (from 0) of a line whose fields are separated by '|', without splitting the line; null
        // when the line has fewer fields.
        internal static string Field(string line, int index)
        {
            if (line == null)
            {
                return null;
            }

            int start = 0;
            for (int i = 0; i < index; i++)
            {
                int bar = line.IndexOf('|', start);
                if (bar < 0)
                {
                    return null;
                }

                start = bar + 1;
            }

            int end = line.IndexOf('|', start);
            return end < 0 ? line.Substring(start) : line.Substring(start, end - start);
        }

        private static bool IsInWorldSetTransform(string matText)
        {
            if (matText == null)
            {
                return false;
            }

            string[] p = matText.Split('~');
            if (p.Length < 15)
            {
                return false;
            }

            float x, y, z;
            CultureInfo c = CultureInfo.InvariantCulture;
            if (!float.TryParse(p[12], NumberStyles.Float, c, out x)
                || !float.TryParse(p[13], NumberStyles.Float, c, out y)
                || !float.TryParse(p[14], NumberStyles.Float, c, out z))
            {
                return false;
            }

            return !VehicleTravel.IsOutOfWorldPosition(x, y, z);
        }

        private static void ClearPoseBarriers(Dictionary<string, bool> seenPose, string id)
        {
            if (id == null || id.Length == 0 || seenPose.Count == 0)
            {
                return;
            }

            seenPose.Remove("Ob|" + id);
            seenPose.Remove("Pz|" + id);
        }

        // Coalesces redundant intermediate pose lines (in-world Ob|SetTransform:m, Pz) and
        // adjacent Ck ticks during backlog drain while preserving every lifecycle, SACS, attachment,
        // posture, route, and out-of-world barrier in exact order.
        internal static string[] CoalesceBacklogLines(IList<string> lines)
        {
            if (lines == null || lines.Count <= 1)
            {
                if (lines == null)
                {
                    return new string[0];
                }

                string[] single = new string[lines.Count];
                for (int i = 0; i < lines.Count; i++)
                {
                    single[i] = lines[i];
                }
                return single;
            }

            bool occupied;
            return CopyKept(lines, SelectBacklogRows(lines, null, out occupied), 0);
        }

        private static bool[] SelectBacklogRows(IList<string> lines, VehicleReplayOccupancy initial, out bool occupied)
        {
            VehicleReplayOccupancy rides = initial != null ? initial.Copy() : new VehicleReplayOccupancy();
            bool[] moving = rides.MovingPoseRows(lines);
            occupied = moving.Length != 0;
            Dictionary<string, bool> seenPose = new Dictionary<string, bool>();
            bool[] keep = new bool[lines.Count];
            bool hasKeptCkSinceContent = false;

            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line == null)
                {
                    continue;
                }

                string kind = Field(line, 1);
                if (kind == "Ck")
                {
                    if (!hasKeptCkSinceContent)
                    {
                        keep[i] = true;
                        hasKeptCkSinceContent = true;
                    }
                    continue;
                }

                string obj = Field(line, 2);
                bool isPose = false;
                if (kind == "Ob" && obj != null && Field(line, 3) == "SetTransform:m"
                    && IsInWorldSetTransform(Field(line, 4)))
                {
                    isPose = true;
                }
                else if (kind == "Pz" && obj != null)
                {
                    isPose = true;
                }

                if (isPose)
                {
                    string key = kind + "|" + obj;
                    if ((moving.Length == 0 || !moving[i]) && seenPose.ContainsKey(key))
                    {
                        continue;
                    }

                    seenPose[key] = true;
                    keep[i] = true;
                    hasKeptCkSinceContent = false;
                    continue;
                }

                keep[i] = true;
                hasKeptCkSinceContent = false;
                ClearPoseBarriers(seenPose, obj);
                if (kind == "T" || kind == "Tx" || kind == "B" || kind == "U" || kind == "Vh")
                {
                    ClearPoseBarriers(seenPose, Field(line, 3));
                }
            }

            return keep;
        }

        private static string[] CopyKept(IList<string> lines, bool[] keep, int start)
        {
            int count = 0;
            for (int i = 0; i < lines.Count; i++) if (keep[start + i]) count++;
            if (count == lines.Count && lines is string[]) return (string[])lines;
            string[] result = new string[count];
            int j = 0;
            for (int i = 0; i < lines.Count; i++) if (keep[start + i]) result[j++] = lines[i];
            return result;
        }
    }
}
