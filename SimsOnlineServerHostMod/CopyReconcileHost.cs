// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Client side: the shell's half of piece 4 (internal documentation, "per-copy reconciliation"). It owns the one
    // CopyReconcile and the ServerView of every server Sim, filled from the lines the drain settles (NoteLine, called by
    // ServerHostMain.ApplyReplayBatch for each line it takes, so the view is the server's state at presentation time T:
    // the drain applies a line only after the hold). The module's probe (Presentation/Reconcile.cs, through
    // PresentationApi) supplies the CopyView and runs the rungs; this class decides nothing the comparator does not.
    //
    // Keys are server ids, as the ledger's and the comparator's are. A binding generation change for an id (piece 1's
    // Rebound) drops that id's record at its next observation; a presentation reset drops everything (both the
    // comparator and this host are session owners).
    // Unit tests: DedicatedServer.Tests/CopyReconcileHostTests.cs.
    internal sealed class CopyReconcileHost
    {
        internal const string OwnerName = "copyReconcileViews";

        private sealed class Entry
        {
            internal readonly ServerView View = new ServerView();
            internal bool HasPosition;
            internal long PzMs = -1;
            internal string[] Posture; // the newest Po line
            internal string[] Outfit;  // the newest Ou line
            internal string[] Slot;    // the newest T, Tx, B or U line
            internal string[] Position; // the newest Pz line (piece 5's rebuild baseline)
            internal long SlotMs = -1;  // when the newest slot line was taken (piece 5: an unresolved parent's settle)
            internal int Binding = -1; // the binding generation the record was built under
            // The newest stamp taken per field: a held line released after a newer one was taken (a walk's backlog, a
            // resync's queued posture) does not move the view back. A stamp of 0 (the late-join history) always moves it.
            internal long PzSeq;
            internal long PoSeq;
            internal long OuSeq;
            internal long SlotSeq;
            internal long RouteSeq;
        }

        private readonly CopyReconcile mReconcile = new CopyReconcile();
        // Piece 5 part 2: the rebuild's bounds and phases (pure), and the Faulted copies the probe saw this session,
        // for the shell's executor (ServerHostMain.RebuildTick). The rebuild keeps its overrides across a reset.
        private readonly CopyRebuild mRebuild = new CopyRebuild();
        private readonly Dictionary<ulong, bool> mRebuildDue = new Dictionary<ulong, bool>();
        private readonly ApplyLedger mLedger;
        private readonly Dictionary<ulong, Entry> mEntries = new Dictionary<ulong, Entry>();
        private readonly Dictionary<ulong, ReconcileStep> mPending = new Dictionary<ulong, ReconcileStep>();
        private long mStreamStamp;
        private long mSteps;
        private long mNotRun;
        // The probe frame (live p4a series, 2026-11-18): the module probes once per replay batch, about 7 times a second
        // on a loaded client, so the game tick moves 4 or more between probes and the comparator's game-tick hitch rule
        // (HitchTicks 3) restarted every window about 40% of frames: nothing was ever counted, repaired or diverged. The
        // comparator is given this host's probe frame instead (one more for each new game tick seen), so its tick rule
        // means "consecutive probes" and a real freeze is caught by HitchMs alone. The game-tick and ms gaps between
        // frames are kept for the report.
        private bool mFramed;
        private long mGameTick;
        private long mFrame;
        private long mFrameMs;
        private long mTickGapMax;
        private long mMsGapMax;

        // ledger: the drain's ApplyLedger (watermarks, gaps, and the unbound hook). session: the presentation session to
        // reset with (the client's, or a test's); null: none.
        internal CopyReconcileHost(ApplyLedger ledger, PresentationSession session)
        {
            mLedger = ledger;
            if (session != null)
            {
                session.Register(mReconcile);
                session.Register(mRebuild);
                session.Register(new SessionOwner(OwnerName, new SessionDrop(Drop)));
            }

            if (ledger != null)
            {
                ledger.OnUnbound = new ApplyUnboundNote(NoteUnbound);
            }

            mReconcile.OnSettled(new ReconcileSettled(Settled));
            mReconcile.Rebuild = mRebuild;
        }

        internal CopyReconcile Reconcile
        {
            get { return mReconcile; }
        }

        internal CopyRebuild Rebuild
        {
            get { return mRebuild; }
        }

        // The server ids the executor should ask CopyRebuild.Next about now: every Faulted copy the probe saw that still
        // needs a rebuild, and every rebuild in flight (its Faulted record is dropped by the Bind's generation bump).
        internal List<ulong> RebuildCandidates()
        {
            List<ulong> sims = new List<ulong>();
            List<ulong> done = null;
            foreach (ulong sim in mRebuildDue.Keys)
            {
                if (mReconcile.NeedsRebuild(sim))
                {
                    sims.Add(sim);
                }
                else
                {
                    if (done == null)
                    {
                        done = new List<ulong>();
                    }

                    done.Add(sim);
                }
            }

            if (done != null)
            {
                for (int i = 0; i < done.Count; i++)
                {
                    mRebuildDue.Remove(done[i]);
                }
            }

            List<ulong> running = mRebuild.InFlightSims();
            for (int i = 0; i < running.Count; i++)
            {
                if (!mRebuildDue.ContainsKey(running[i]))
                {
                    sims.Add(running[i]);
                }
            }

            sims.Sort();
            return sims;
        }

        // ms since the server id's newest Pz was taken; -1 when none this session.
        internal long PzAgeMs(ulong serverId, long nowMs)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) && e.PzMs >= 0 ? nowMs - e.PzMs : -1L;
        }

        // ms since the server id's newest slot line was taken; -1 when none.
        internal long SlotAgeMs(ulong serverId, long nowMs)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) && e.SlotMs >= 0 ? nowMs - e.SlotMs : -1L;
        }

        // The newest Pz line for this Sim, as the drain took it; null when none.
        internal string[] NewestPosition(ulong serverId)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) ? e.Position : null;
        }

        // Steps handed out, and steps the caller could not run.
        internal long Steps
        {
            get { return mSteps; }
        }

        internal long NotRun
        {
            get { return mNotRun; }
        }

        private int Drop(int newGeneration)
        {
            int entries = mEntries.Count;
            mEntries.Clear();
            mPending.Clear();
            mRebuildDue.Clear();
            mStreamStamp = 0L;
            return entries;
        }

        private void NoteUnbound(ulong entity, long nowMs)
        {
            mReconcile.NoteUnbound(entity, nowMs);
        }

        // A field the reconciler settled: a position, a route-behind or a fence repair landed, so the entity's Pz gap the
        // mismatch had open closes now (the newest received stamp, AppliedLater clamps it).
        private void Settled(ulong sim, ReconcileField field, ReconcileRung rung)
        {
            if (mLedger == null)
            {
                return;
            }

            bool position = field == ReconcileField.Position || field == ReconcileField.RouteBehind
                || rung == ReconcileRung.FenceRelease || rung == ReconcileRung.FenceApply;
            if (!position)
            {
                return;
            }

            ApplyWatermark mark = mLedger.Watermark("Pz", sim);
            if (mark.HasGap)
            {
                mLedger.AppliedLater("Pz", sim, mark.Received);
            }
        }

        // One stream line the drain takes (seq|kind|serverId|...): the server's view of that Sim moves. Lines with no
        // server id (or that this view does not read) only move the stream's newest stamp.
        internal void NoteLine(string[] f, long nowMs)
        {
            if (f == null || f.Length < 3)
            {
                return;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            long stamp;
            if (!long.TryParse(f[0], NumberStyles.Integer, c, out stamp))
            {
                stamp = 0L;
            }

            if (stamp > mStreamStamp)
            {
                mStreamStamp = stamp;
            }

            string kind = f[1];
            if (kind != "Pz" && kind != "Po" && kind != "Ou" && kind != "T" && kind != "Tx" && kind != "B" && kind != "U"
                && kind != "Rt" && kind != "Rs" && kind != "Rte" && kind != "Rx")
            {
                return;
            }

            ulong id;
            if (!ulong.TryParse(f[2], NumberStyles.Integer, c, out id) || id == 0uL)
            {
                return;
            }

            Entry e = EntryOf(id);
            ServerView v = e.View;
            if (!Newer(e, kind, stamp))
            {
                return;
            }

            if (kind == "Pz")
            {
                double x;
                double z;
                if (f.Length < 6 || !TryNumber(f[3], out x) || !TryNumber(f[5], out z))
                {
                    return;
                }

                if (e.HasPosition && e.PzMs >= 0 && nowMs > e.PzMs)
                {
                    double dx = x - v.X;
                    double dz = z - v.Z;
                    v.Speed = Math.Sqrt(dx * dx + dz * dz) * 1000.0 / (nowMs - e.PzMs);
                }

                v.X = x;
                v.Z = z;
                double fx;
                double fz;
                if (f.Length > 8 && TryNumber(f[6], out fx) && TryNumber(f[8], out fz) && fx * fx + fz * fz > 0.01)
                {
                    v.ForwardX = fx;
                    v.ForwardZ = fz;
                }

                e.HasPosition = true;
                e.PzMs = nowMs;
                e.Position = f;
            }
            else if (kind == "Po")
            {
                if (f.Length > 3)
                {
                    v.Posture = f[3] == "-" || f[3].Length == 0 ? null : f[3]; // "-": the server's Sim has none
                    e.Posture = f;
                }
            }
            else if (kind == "Ou")
            {
                if (f.Length > 4)
                {
                    v.OutfitRevision = OutfitKey(f[3], f[4]);
                    e.Outfit = f;
                }
            }
            else if (kind == "U")
            {
                v.ParentId = 0uL;
                v.Slot = null;
                e.Slot = f;
                e.SlotMs = nowMs;
            }
            else if (kind == "T" || kind == "Tx" || kind == "B")
            {
                ulong parent;
                if (f.Length > 4 && ulong.TryParse(f[3], NumberStyles.Integer, c, out parent))
                {
                    v.ParentId = parent;
                    v.Slot = f[4];
                    e.Slot = f;
                    e.SlotMs = nowMs;
                }
            }
            else if (kind == "Rt" || kind == "Rs")
            {
                v.Walking = true;
            }
            else
            {
                v.Walking = false; // Rte, Rx: the server's walk ended
            }
        }

        private static bool Newer(Entry e, string kind, long stamp)
        {
            if (kind == "Pz") return Newer(ref e.PzSeq, stamp);
            if (kind == "Po") return Newer(ref e.PoSeq, stamp);
            if (kind == "Ou") return Newer(ref e.OuSeq, stamp);
            if (kind == "Rt" || kind == "Rs" || kind == "Rte" || kind == "Rx") return Newer(ref e.RouteSeq, stamp);
            return Newer(ref e.SlotSeq, stamp);
        }

        private static bool Newer(ref long last, long stamp)
        {
            if (stamp <= 0L)
            {
                return true;
            }

            if (stamp < last)
            {
                return false;
            }

            last = stamp;
            return true;
        }

        // The outfit key both sides compare: category and index.
        internal static int OutfitKey(string category, string index)
        {
            uint cat;
            int idx;
            if (!uint.TryParse(category, NumberStyles.Integer, CultureInfo.InvariantCulture, out cat)
                || !int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx))
            {
                return -1;
            }

            return OutfitKey(cat, idx);
        }

        internal static int OutfitKey(uint category, int index)
        {
            return (int)((category & 0x7FFFFFu) * 64u) + (index & 63);
        }

        // One probe read of a copy (the module's CopyView) against the server's view of it; returns the step to run
        // now (Rung None: nothing). bound: the server id has a local copy; parentBound: the server's parent has one.
        // binding: the id's binding generation (PresentationSession.BindingGeneration); a change drops the record first.
        // A Sim this view has no place for yet is not compared.
        internal ReconcileStep Observe(ulong serverId, CopyView copy, long nowMs, long tick, bool bound, bool parentBound, int binding)
        {
            return Observe(serverId, copy, nowMs, tick, bound, parentBound, false, binding);
        }

        // parentAbsent (piece 5): the streamed set says the server's parent can never bind here (ServerView.ParentAbsent:
        // a fence-unbound fence on it has no obligation left).
        internal ReconcileStep Observe(ulong serverId, CopyView copy, long nowMs, long tick, bool bound, bool parentBound, bool parentAbsent,
            int binding)
        {
            ReconcileStep none = new ReconcileStep();
            none.Sim = serverId;
            Entry e;
            if (copy == null || !mEntries.TryGetValue(serverId, out e) || !e.HasPosition)
            {
                return none;
            }

            if (e.Binding != binding)
            {
                if (e.Binding >= 0)
                {
                    mReconcile.Rebound(serverId);
                    mPending.Remove(serverId);
                }

                e.Binding = binding;
            }

            ServerView v = e.View;
            v.Sim = serverId;
            v.Bound = bound;
            v.ParentBound = v.ParentId == 0uL || parentBound;
            v.ParentAbsent = v.ParentId != 0uL && !v.ParentBound && parentAbsent;
            v.StreamStamp = mStreamStamp;
            v.GapWhy = null;
            v.GapSinceMs = -1;
            v.PzStamp = 0L;
            v.ParentPzStamp = 0L;
            if (mLedger != null)
            {
                ApplyWatermark mark = mLedger.Watermark("Pz", serverId);
                v.PzStamp = mark.Received;
                if (mark.HasGap)
                {
                    v.GapWhy = mark.LastWhy;
                    v.GapSinceMs = mark.GapSinceMs;
                }

                if (v.ParentId != 0uL)
                {
                    v.ParentPzStamp = mLedger.Watermark("Pz", v.ParentId).Received;
                }
            }

            mReconcile.Observe(v, copy, nowMs, Frame(nowMs, tick));
            if (mReconcile.NeedsRebuild(serverId))
            {
                mRebuildDue[serverId] = true; // the executor's candidate (piece 5 part 2)
            }

            ReconcileStep step = mReconcile.Next(serverId);
            if (step.Any)
            {
                mPending[serverId] = step;
                mSteps++;
            }

            return step;
        }

        // The probe frame for this game tick (see mFrame): a new game tick is the next frame.
        private long Frame(long nowMs, long tick)
        {
            if (mFramed && tick == mGameTick)
            {
                return mFrame;
            }

            if (mFramed)
            {
                if (tick - mGameTick > mTickGapMax)
                {
                    mTickGapMax = tick - mGameTick;
                }

                if (nowMs - mFrameMs > mMsGapMax)
                {
                    mMsGapMax = nowMs - mFrameMs;
                }
            }

            mFramed = true;
            mGameTick = tick;
            mFrameMs = nowMs;
            mFrame++;
            return mFrame;
        }

        internal long Frames
        {
            get { return mFrame; }
        }

        // The step handed out last for this Sim and not yet reported.
        internal bool Pending(ulong serverId, out ReconcileStep step)
        {
            return mPending.TryGetValue(serverId, out step);
        }

        // The caller ran the pending step (done) or could not (not done; a route reapply that could not run makes the
        // next step a placement). False when nothing was pending.
        internal bool Repaired(ulong serverId, bool done, long nowMs)
        {
            ReconcileStep step;
            if (!mPending.TryGetValue(serverId, out step))
            {
                return false;
            }

            mPending.Remove(serverId);
            if (!done)
            {
                mNotRun++;
            }

            mReconcile.Repaired(step, done, nowMs);
            return true;
        }

        // The server's place and facing at T for this Sim (the rung's target). False when the view has none.
        internal bool Target(ulong serverId, out double x, out double z, out double forwardX, out double forwardZ)
        {
            x = 0.0;
            z = 0.0;
            forwardX = 0.0;
            forwardZ = 0.0;
            Entry e;
            if (!mEntries.TryGetValue(serverId, out e) || !e.HasPosition)
            {
                return false;
            }

            x = e.View.X;
            z = e.View.Z;
            forwardX = e.View.ForwardX;
            forwardZ = e.View.ForwardZ;
            return true;
        }

        internal bool ServerWalking(ulong serverId)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) && e.View.Walking;
        }

        // The newest Po, Ou, and slot (T, Tx, B, U) line for this Sim, as the drain took it; null when none.
        internal string[] NewestPosture(ulong serverId)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) ? e.Posture : null;
        }

        internal string[] NewestOutfit(ulong serverId)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) ? e.Outfit : null;
        }

        internal string[] NewestSlot(ulong serverId)
        {
            Entry e;
            return mEntries.TryGetValue(serverId, out e) ? e.Slot : null;
        }

        // The server's parent at T and its slot, for the fence rule's "already right" check.
        internal ulong ServerParent(ulong serverId, out string slot)
        {
            Entry e;
            if (!mEntries.TryGetValue(serverId, out e))
            {
                slot = null;
                return 0uL;
            }

            slot = e.View.Slot;
            return e.View.ParentId;
        }

        // The walk report's reconcile sections (CopyReconcile.Report) and this host's step counts, each a ";"-separated
        // section: reconcile=...;reconcileDiverged=...;reconcileUnbound=...;reconcileFence=...;reconcileRebuild=...;
        // rebuilds=... (CopyRebuild.Report); reconcileSteps=issued:n/notRun:n.
        internal string Report(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return mReconcile.Report(nowMs) + ";rebuilds=" + mRebuild.Report(nowMs) + ";reconcileSteps=issued:" + mSteps.ToString(c) + "/notRun:" + mNotRun.ToString(c)
                + "/frames:" + mFrame.ToString(c) + "/tickGapMax:" + mTickGapMax.ToString(c) + "/msGapMax:" + mMsGapMax.ToString(c);
        }

        private Entry EntryOf(ulong id)
        {
            Entry e;
            if (!mEntries.TryGetValue(id, out e))
            {
                e = new Entry();
                e.View.Sim = id;
                mEntries[id] = e;
            }

            return e;
        }

        private static bool TryNumber(string text, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
