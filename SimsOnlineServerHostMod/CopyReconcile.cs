// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // The fields piece 4 compares (internal documentation, piece 4, "Fields, tolerances and persistence windows").
    // The order is the order Next looks for a due rung: the route first, then position, then the rest.
    internal enum ReconcileField
    {
        Route,        // the server walks and the copy does not, or the reverse
        RouteBehind,  // the copy walks and is more than 1 m from the server's Sim at T
        Position,     // both at rest: horizontal distance to the server's Pz at T
        Parent,       // parent and slot, through the aliases
        Posture,      // the server's Po against the copy's posture type
        Facing,       // both at rest: angle between forwards
        Outfit,       // outfit and age revision
        Existence,    // the server binds the id and the copy exists (report-only)
        Description   // description id (report-only)
    }

    // The rung Next asks the caller to run. Reapply, Resync and Rebaseline are the ladder's rungs 1 to 3; FenceRelease and
    // FenceApply are the fence rule's two repairs. None: nothing to run.
    internal enum ReconcileRung
    {
        None = 0,
        Reapply = 1,      // run the newest server line for the field again (Place: see ReconcileStep)
        Resync = 2,       // a local rebuild of this copy alone (drivers, placement at T, posture from the newest Po)
        Rebaseline = 3,   // CopyRecovery.ReconcileStop(sim): piece 2 asks the one stop and rebaselines on the return
        FenceRelease = 4, // the copy's parent and slot already equal the server's: clear the fence, release the held lines
        FenceApply = 5,   // apply only the server's newest T or U through the slot path (older ones are skip 7963), clear
        ParentSettle = 6  // the hold rule (piece 5): a parented copy with no fence, the server's newest T (or U when
                          // Unparent) through RouteSlotCoordinator.SettleParent; nothing is held, so nothing is dropped
    }

    // One step for the caller. Rung None: nothing is due.
    internal struct ReconcileStep
    {
        public ulong Sim;
        public ReconcileField Field;
        public ReconcileRung Rung;
        // Reapply of Route or Position: false = hand the mirror its target without the settle wait (the module places
        // the copy); true = place the copy at the server's place at T. When the caller reports a route reapply could not
        // run (Repaired with done false), the next step is the same rung with Place true (user decision 11-18: "server
        // walks, copy stands").
        public bool Place;
        public string FenceId; // the fence the step settles (FenceRelease, FenceApply, or a Rebaseline for a fence)
        // FenceRelease for a fence whose server parent is absent (piece 5): SettleFence(owner, null, false), and the
        // superseded slot lines are counted as skip 7964 parent-absent. The copy keeps its place from Pz.
        public bool ParentAbsent;
        // ParentSettle: the server's Sim has no parent at T, so its newest U is the line to apply.
        public bool Unparent;

        public bool Any
        {
            get { return Rung != ReconcileRung.None; }
        }
    }

    // The server's state at presentation time T (now minus the hold), from lines the drain has already received. The
    // shell fills it at the point where it settles each line; a class so the caller can keep and refill one.
    internal sealed class ServerView
    {
        public ulong Sim;
        public bool Bound;            // the server id is bound to a local copy
        public ulong DescriptionId;   // 0: unknown, not compared
        public int OutfitRevision = -1; // -1: unknown, not compared
        public int AgeRevision = -1;
        public bool OutfitHeld;       // an outfit line is held behind a walk
        public double X;              // the newest Pz at or before T
        public double Z;
        public double ForwardX;       // facing; a zero vector is not compared
        public double ForwardZ;
        public double Speed;          // m/s at T (the unexplained-move threshold)
        public string Posture;        // the newest Po; null: not compared
        public ulong ParentId;        // the newest T/U: 0 when unparented
        public string Slot;
        public bool ParentBound = true; // the server's parent has a local copy (always true when ParentId is 0)
        public bool ParentAbsent;     // StreamedSet says the server's parent is absent (never bound here, past the settle)
        public bool Walking;          // route state from Rt/Rs/Rte/Rx
        public double BehindM = -1;   // distance along the server's path to its Sim at T; -1: straight distance is used
        public long PzStamp;          // the entity's received Pz stamp (ApplyLedger.Watermark("Pz", sim).Received)
        public long ParentPzStamp;    // the parent's received Pz stamp (a parented Sim's channel is its parent's)
        public long StreamStamp;      // the stream's newest stamp (any entity)
        public string GapWhy;         // the entity's open piece 3 gap on Pz (Watermark.LastWhy); null: none
        public long GapSinceMs = -1;  // Watermark.GapSinceMs
    }

    // The copy's native state read in the same frame by the module probe (plain properties, never RouteTaskCensus).
    internal sealed class CopyView
    {
        public bool Exists;
        public ulong DescriptionId;
        public int OutfitRevision = -1;
        public int AgeRevision = -1;
        public double X;
        public double Z;
        public double ForwardX;
        public double ForwardZ;
        public string Posture;
        public ulong ParentId;        // mapped back to a server id through the aliases; 0 when unparented
        public string Slot;
        public bool ClientWalk;       // its client walk runs
        public bool Routing;          // routing natively
        public bool Seated;           // the fork's seat settle owns facing
        public bool OnObject;         // on an object within mirror.posture-snap
        public bool PostureClip;      // a posture clip is playing (StreamAnimatedUtc within the anim hold)
        public CopyRecoveryState RecoveryState = CopyRecoveryState.Idle; // piece 2's record; Idle when none
        public int RecoveryRuns;      // live runs in that record
        public int RecoveryRepairs;   // piece 2's rebaselines inside its RepairWindowMs (the shared budget)
        public bool AttachmentRuns;   // Attachments.Order.HasRuns for the copy or the fence's object
        public bool StairWaiter;      // a stair waiter holds the copy
        public string FenceId;        // CopyHoldFence: the pending fence its lines wait behind; null: none
        public long FenceSinceMs = -1; // when that fence hold started, when known
        public int Held;              // held lines
        public double PlacedM;        // a client placement this tick moved the copy this far (0: none)
        public string PlaceContext;   // PresentationApi.LocalContext of that placement
        public long PortalLegMs = -1; // ms since a stair or portal leg began on the copy; -1: none
    }

    // Bounds and tolerances, named so the caller can wire tunables to them. The defaults are the spec's.
    internal sealed class ReconcileLimits
    {
        internal int Budget = 8;                    // reconcile.budget: non-player copies read per tick
        internal long HitchMs = 250;                // a probe tick later than this restarts every window
        internal long HitchTicks = 3;               // or a game-tick gap larger than this
        internal long ExistenceWindowMs = 2000;
        internal long DescriptionWindowMs = 0;
        internal long OutfitWindowMs = 3000;
        internal double PositionToleranceM = 0.25;  // mirror.deadband
        internal long PositionWindowMs = 2500;      // the mirror's settle plus 1 s
        internal double RouteBehindToleranceM = 1.0;
        internal long RouteBehindWindowMs = 1000;
        internal double FacingToleranceDeg = 30.0;
        internal long FacingWindowMs = 2500;
        internal long PostureWindowMs = 2000;
        internal long ParentWindowMs = 1000;
        internal long RouteWindowMs = 1000;
        internal long PlayoutGapMs = 1000;
        internal long MirrorSettleGapMs = 2500;
        internal long PostureGapMs = 3000;
        internal long AttachmentGapMs = 5000;       // attachment, and (piece 5) attachment-run and attachment-fault with no record
        internal long ParentedGapMs = 5000;         // piece 5: a parented hold is counted after this; the hold rule at FenceLimitMs
        internal long FenceFlagMs = 5000;           // a fence this old is listed fence-stuck
        internal long FenceLimitMs = 30000;         // reconcile.fence-limit: repaired once, only with no native run
        internal int ReapplyLimit = 2;              // rung 1: per field
        internal long ReapplyWindowMs = 30000;
        internal double MoveMinM = 0.35;            // unexplained-move: max(MoveMinM, speed * dt + MoveSlackM)
        internal double MoveSlackM = 0.2;
        internal double DriftStepM = 0.05;          // a standing copy's tick move above this adds to its drift
        internal long PortalStepMs = 500;           // a portal leg begun this recently makes the move a portal-step
        internal long TailWindowMs = 1000;          // piece 6: a move this soon after the copy's walk ended is its tail
        internal double TailMinM = 0.3;             // the tail's summed native motion (walking=0, no placement) to flag
        internal long DoublePlaceMs = 1000;         // two placements this close, one a reconcile rung's: double-place
        internal double SnapM = 1.0;                // a client placement this long is a snap
        internal long UnboundPersistMs = 10000;     // an id sending lines this long with no binding is unbound-persistent
        internal int UnboundWorst = 5;
        internal int UnboundCap = 512;              // ids tallied at most (the stalest is dropped)
        // Rung 2 shares piece 2's repair budget: RepairLimit rebuilds and rebaselines within RepairWindowMs.
        internal CopyRecoveryLimits Recovery = new CopyRecoveryLimits();
    }

    // The cause a Pz waits on when its root placement is held (piece 5, part 3), for Walks.cs's attachment deferral.
    // Public and engine-free: the module calls it behind its shell guard. Pure.
    public static class AttachmentHold
    {
        // fence: a pending attachment fence (not a fault mark); fault: a fault mark (IsFaulted); runs: a live attachment
        // run (HasRuns); parented: the copy has a slot parent; copyParent: that parent mapped back to a server id through
        // the aliases (0 when unmapped); serverKnown: the shell answered the server's parent and slot at T; serverParent
        // (0: the server's Sim has none) and serverSlot.
        // Returns null when nothing holds the copy (place it), ApplyWhy.Parent when the copy's parent and slot equal the
        // server's (Applied, appliedBy:parent: the place is the parent's own channel), else the Deferred why:
        // attachment (a fence), attachment-fault, attachment-run, or parented, in that order.
        public static string Decide(bool fence, bool fault, bool runs, bool parented, ulong copyParent, string copySlot,
            bool serverKnown, ulong serverParent, string serverSlot)
        {
            if (fence)
            {
                return ApplyWhy.Attachment;
            }

            if (fault)
            {
                return ApplyWhy.AttachmentFault;
            }

            if (runs)
            {
                return ApplyWhy.AttachmentRun;
            }

            if (!parented)
            {
                return null;
            }

            if (serverKnown && copyParent != 0uL && copyParent == serverParent
                && string.Equals(copySlot ?? string.Empty, serverSlot ?? string.Empty, StringComparison.Ordinal))
            {
                return ApplyWhy.Parent;
            }

            return ApplyWhy.Parented;
        }

        // Decide, with the hold rule's verdict (CopyReconcile.ParentAbsent: the server's parent is absent here and the
        // copy's parent differs): such a line can never apply and is Rejected parent-absent, which retires its gap.
        public static string Decide(bool fence, bool fault, bool runs, bool parented, ulong copyParent, string copySlot,
            bool serverKnown, ulong serverParent, string serverSlot, bool parentAbsent)
        {
            string why = Decide(fence, fault, runs, parented, copyParent, copySlot, serverKnown, serverParent, serverSlot);
            return parentAbsent && (object)why == (object)ApplyWhy.Parented ? ApplyWhy.ParentAbsent : why;
        }

        // Decide's answer as the line's result: Applied by parent, Deferred with the cause; null (no hold) is Applied by
        // the caller's own placement, so it is not converted here.
        internal static ApplyResult ToResult(string why)
        {
            if (why == ApplyWhy.Parent)
            {
                return ApplyResult.AppliedBy(ApplyWhy.Parent);
            }

            if (why == ApplyWhy.ParentAbsent)
            {
                return ApplyResult.Rejected(why);
            }

            return ApplyResult.Deferred(why);
        }
    }

    // A rung that left its field inside the tolerance (the climb ended). The caller calls ApplyLedger.AppliedLater for
    // the entity's Pz channel when the field is Position or RouteBehind, and for a fence rung the gap the fence held.
    internal delegate void ReconcileSettled(ulong sim, ReconcileField field, ReconcileRung rung);

    // Client side: one comparator per session, one record per copy (piece 4: per-copy reconciliation). Pure: the caller
    // supplies both views, the clock and the game tick on every Observe, runs what Next returns and reports it through
    // Repaired. This class never wakes, cancels, destroys or completes a native task, never flushes attachment events
    // and never creates a copy.
    //
    // A field mismatches when it is outside its tolerance, and counts only when it stays outside, unexcused, for its
    // whole window. Excuses restart the window instead of counting:
    //   hitch       a probe frame more than HitchMs after the last, or a game-tick gap above HitchTicks (every record);
    //   starved     the server's view is stale: the entity's received Pz stamp (its parent's, when parented) lags the
    //               stream's newest by more than twice its recent cadence, while the server's Sim walks or is parented;
    //   gap:<why>   an open piece 3 gap that covers the field, until its limit (playout 1 s, mirror-settle 2.5 s,
    //               posture 3 s, attachment 5 s; client-walk none: piece 2's hold limit bounds it). Past its limit it is
    //               counted once as gap:<why> and stops excusing. Piece 5: parented 5 s, attachment-run and
    //               attachment-fault 5 s, and those two are recovering (never counted) while piece 2 holds a record;
    //   fence       a pending attachment fence: the fence rule owns the copy's route, place, parent and posture;
    //   parent-absent  the server's parent is absent here (StreamedSet): posture and parent can never match;
    //   hold        a parented hold past its gap limit: the hold rule owns parent and posture (Diverged: still excused);
    //   recovering  piece 2 owns it: Route and Position for a record Running to Confirmed, RouteBehind for one stopped
    //               (StopRequested, Stuck, Confirmed). An ordinary Running walk does not excuse RouteBehind, or ride
    //               223's stall would never count.
    // A Faulted piece 2 record is reported as faultedNative with the outcome "faulted, needs rebuild" (piece 5 rebuilds
    // it as a fresh copy, user decision 11-18) and nothing is compared or repaired.
    //
    // The ladder: a counted field gets rung 1 (Reapply, rung budget ReapplyLimit per field in ReapplyWindowMs), then rung
    // 2 (Resync, sharing piece 2's RepairLimit in RepairWindowMs), each only with no live native run; with a live run,
    // rung 3 (Rebaseline, once). Each rung waits for the field's window again before the next. A field back inside its
    // tolerance ends the climb (repaired:<rung>, Settled). Every rung used or the budget spent: Diverged, report-only and
    // terminal for that field until it is back inside, a reset or a rebind. Existence and Description are report-only:
    // counted, then Diverged.
    //
    // The fence rule (user decision 11-18): flagged at FenceFlagMs (counted gap:attachment, listed fence-stuck); at
    // FenceLimitMs, once per fence: a live native run gives Rebaseline (ReconcileStop, never a fence change); else the
    // parent already right gives FenceRelease, a bound server parent gives FenceApply, an unbound one fence-unbound
    // (piece 5: an absent one gives FenceRelease with ParentAbsent, skip 7964 parent-absent). A fence still pending
    // FenceLimitMs after its step is Diverged with its id.
    //
    // The hold rule (piece 5, a parented copy with no fence): see Hold. Settled once per hold, never every tick.
    //
    // Instant flags (never counted, never repaired): unexplained-move (or portal-step, or starved when the view was
    // stale) and snap; piece 6 adds tail (the copy moves after its walk ended) and double-place. Unbound ids are tallied per entity (NoteUnbound), report-only.
    //
    // No static state: the caller owns the instance. As an ISessionOwned its Drop clears every record and the tally.
    // Unit tests: DedicatedServer.Tests/CopyReconcileTests.cs.
    internal sealed class CopyReconcile : ISessionOwned
    {
        internal const int FieldCount = 9;

        private sealed class FieldState
        {
            internal long OutSinceMs = -1;  // outside, unexcused and comparable since; -1 otherwise
            internal long EpisodeMs = -1;   // when the counted episode's window opened
            internal bool Counted;
            internal ReconcileRung Rung = ReconcileRung.None; // the last rung issued in this climb
            internal long RungAtMs;
            internal bool Due;
            internal ReconcileRung DueRung = ReconcileRung.None;
            internal bool DuePlace;
            internal bool Diverged;
            internal string Excused;        // the excuse seen at the last observation
            internal bool Outside;          // outside the tolerance at the last observation
            internal string Value = "-";    // "server>copy" at the last outside observation
            internal readonly List<long> Reapplies = new List<long>();
        }

        private sealed class Record
        {
            internal readonly ulong Sim;
            internal readonly FieldState[] Fields = new FieldState[FieldCount];
            internal readonly List<long> Resyncs = new List<long>();
            internal bool HasLast;
            internal long LastMs;
            internal long LastTick;
            internal double LastX;
            internal double LastZ;
            internal double DriftM;         // native motion summed while the copy has no walk and no placement
            internal bool DriftFlagged;
            internal int Epoch;
            internal bool Starved;
            internal bool LiveRun;
            internal int RecoveryRepairs;
            internal int Held;
            internal bool Faulted;
            internal long FaultedSinceMs;
            internal long GapCountedSince = long.MinValue;
            internal string GapCountedWhy;
            internal string FenceId;
            internal long FenceSinceMs;
            internal bool FenceFlagged;
            internal bool FenceUnbound;
            internal bool FenceDue;
            internal ReconcileRung FenceDueRung = ReconcileRung.None;
            internal ReconcileRung FenceStep = ReconcileRung.None;
            internal long FenceStepAtMs;
            internal bool FenceDiverged;
            internal long FenceDivergedAtMs;
            internal ulong ServerParent;
            internal ulong CopyParent;
            internal bool FenceParentAbsent;
            internal long HoldSinceMs = -1;  // the parented hold's gap start (server.GapSinceMs); -1: no hold
            internal bool HoldDue;
            internal ReconcileRung HoldDueRung = ReconcileRung.None;
            internal bool HoldUnparent;
            internal ReconcileRung HoldStep = ReconcileRung.None;
            internal long HoldStepAtMs;
            internal bool HoldDiverged;
            internal bool ParentAbsent;      // the hold rule found the server's parent absent: parent-absent
            internal bool LastWalks;         // piece 6: the copy walked at the last observation
            internal long WalkEndMs = -1;    // when its walk ended (the walk flag dropped); -1: no tail window open
            internal double TailM;           // native motion summed since then
            internal bool TailFlagged;
            internal long LastPlaceMs = -1;  // the last client placement and its context (SnapContext)
            internal string LastPlaceContext;
            internal double LastPlaceM;

            internal Record(ulong sim)
            {
                Sim = sim;
                for (int i = 0; i < FieldCount; i++)
                {
                    Fields[i] = new FieldState();
                }
            }
        }

        private sealed class UnboundId
        {
            internal readonly ulong Id;
            internal long FirstMs;
            internal long LastMs;
            internal long Lines;

            internal UnboundId(ulong id)
            {
                Id = id;
            }
        }

        private sealed class Channel
        {
            internal long Stamp = long.MinValue;
            internal long Cadence; // smoothed delta between distinct stamps; 0 until two are seen
        }

        private readonly Dictionary<ulong, Record> mRecords = new Dictionary<ulong, Record>();
        private readonly Dictionary<ulong, UnboundId> mUnbound = new Dictionary<ulong, UnboundId>();
        private readonly Dictionary<ulong, Channel> mChannels = new Dictionary<ulong, Channel>();
        private readonly Dictionary<string, long> mExplained = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mMismatch = new Dictionary<string, long>();
        private readonly Dictionary<string, long> mCounted = new Dictionary<string, long>();
        private ReconcileLimits mLimits = new ReconcileLimits();
        private CopyWatched mWatched;
        private CopyNote mNote;
        private ReconcileSettled mSettled;
        private CopyRebuild mRebuild;
        private bool mFramed;
        private long mFrameMs;
        private long mFrameTick;
        private int mEpoch;
        private bool mHitchFrame;
        private long mStreamStamp = long.MinValue;
        private long mChecked;
        private long mHitches;
        private long mStarved;
        private long mReapplied;
        private long mResynced;
        private long mRebaselined;
        private long mFenceRepaired;
        private long mHoldSettled;
        private long mHoldRepaired;
        private long mParentAbsent;
        private long mMovesUnexplained;
        private long mMovesPortal;
        private long mSnaps;
        private long mTails;
        private long mDoublePlaces;
        private readonly Dictionary<string, long> mSnapsBy = new Dictionary<string, long>();
        private int mGeneration;

        internal ReconcileLimits Limits
        {
            get { return mLimits; }
            set { mLimits = value ?? new ReconcileLimits(); }
        }

        // The motion watch's notes ("reconcile ..."): counted mismatches, rungs and instant flags. Null: none.
        internal void Watch(CopyWatched watched, CopyNote note)
        {
            mWatched = watched;
            mNote = note;
        }

        internal void OnSettled(ReconcileSettled settled)
        {
            mSettled = settled;
        }

        internal int Generation
        {
            get { return mGeneration; }
        }

        internal long Checked
        {
            get { return mChecked; }
        }

        internal long Hitches
        {
            get { return mHitches; }
        }

        internal int Copies
        {
            get { return mRecords.Count; }
        }

        // ---- Observe ---------------------------------------------------------------------------------------------

        // One read of one copy against the server's view of it at T. nowMs is the client clock, tick the game tick; a
        // new tick is a new probe frame (the hitch check). An unbound server id has no record (NoteUnbound tallies it).
        internal void Observe(ServerView server, CopyView copy, long nowMs, long tick)
        {
            if (server == null || copy == null)
            {
                return;
            }

            Frame(nowMs, tick);
            if (server.StreamStamp > mStreamStamp)
            {
                mStreamStamp = server.StreamStamp;
            }

            if (!server.Bound)
            {
                return;
            }

            NoteBound(server.Sim);
            mChecked++;
            Record record;
            if (!mRecords.TryGetValue(server.Sim, out record))
            {
                record = new Record(server.Sim);
                record.Epoch = mEpoch;
                mRecords[server.Sim] = record;
            }

            bool restart = record.Epoch != mEpoch;
            record.Epoch = mEpoch;
            record.Held = copy.Held;
            record.RecoveryRepairs = copy.RecoveryRepairs;
            record.LiveRun = LiveRun(copy);
            record.ServerParent = server.ParentId;
            record.CopyParent = copy.ParentId;
            if (restart)
            {
                Restart(record, nowMs);
            }

            bool wasStarved = record.Starved;
            record.Starved = StarvedNow(server);
            if (record.Starved && !wasStarved)
            {
                mStarved++;
                Say(record.Sim, "reconcile starved channel:" + Id(server.ParentId != 0uL ? server.ParentId : server.Sim));
            }

            if (copy.RecoveryState == CopyRecoveryState.Faulted)
            {
                if (!record.Faulted)
                {
                    record.Faulted = true;
                    record.FaultedSinceMs = nowMs;
                    Say(record.Sim, "reconcile faultedNative needs-rebuild held:" + copy.Held.ToString(CultureInfo.InvariantCulture));
                }

                for (int i = 0; i < FieldCount; i++)
                {
                    record.Fields[i].Due = false;
                }

                record.FenceDue = false;
                record.HoldDue = false;
                Remember(record, copy, nowMs, tick);
                return;
            }

            record.Faulted = false;
            bool measure = !restart && !mHitchFrame;
            if (measure)
            {
                Moves(record, server, copy, nowMs, tick, wasStarved);
            }

            Tail(record, server, copy, nowMs, measure);
            Places(record, copy, nowMs);

            Fence(record, server, copy, nowMs);
            Hold(record, server, copy, nowMs);
            Gap(record, server, copy, nowMs);
            string ended = string.Empty;
            for (int i = 0; i < FieldCount; i++)
            {
                bool wasOutside = record.Fields[i].Outside;
                UpdateField(record, (ReconcileField)i, server, copy, nowMs);
                if (wasOutside && !record.Fields[i].Outside)
                {
                    ended += (ended.Length > 0 ? "+" : string.Empty) + FieldName((ReconcileField)i);
                }
            }

            if (copy.PlacedM >= mLimits.SnapM)
            {
                mSnaps++;
                Bump(mSnapsBy, SnapContext(copy.PlaceContext));
                Say(record.Sim, "reconcile snap " + F2(copy.PlacedM) + "m context:" + Clean(copy.PlaceContext)
                    + " ended:" + (ended.Length > 0 ? ended : "-"));
            }

            Remember(record, copy, nowMs, tick);
        }

        private void Frame(long nowMs, long tick)
        {
            if (mFramed && tick == mFrameTick)
            {
                return;
            }

            mHitchFrame = false;
            if (mFramed && (tick - mFrameTick > mLimits.HitchTicks || nowMs - mFrameMs > mLimits.HitchMs))
            {
                mHitches++;
                mEpoch++;
                mHitchFrame = true;
            }

            mFramed = true;
            mFrameTick = tick;
            mFrameMs = nowMs;
        }

        private static void Remember(Record record, CopyView copy, long nowMs, long tick)
        {
            record.HasLast = true;
            record.LastMs = nowMs;
            record.LastTick = tick;
            record.LastX = copy.X;
            record.LastZ = copy.Z;
        }

        // A hitch restarts every window: an open window starts again from this tick, a climb waits a full window again.
        private static void Restart(Record record, long nowMs)
        {
            for (int i = 0; i < FieldCount; i++)
            {
                FieldState f = record.Fields[i];
                f.OutSinceMs = -1;
                if (f.Rung != ReconcileRung.None)
                {
                    f.RungAtMs = nowMs;
                }
            }
        }

        private static bool LiveRun(CopyView copy)
        {
            return copy.RecoveryRuns > 0 || copy.Routing || copy.AttachmentRuns || copy.StairWaiter
                || (copy.RecoveryState != CopyRecoveryState.Idle && copy.RecoveryState != CopyRecoveryState.Faulted);
        }

        // ---- Starved input -----------------------------------------------------------------------------------------

        private bool StarvedNow(ServerView server)
        {
            Channel own = Track(server.Sim, server.PzStamp);
            Channel parent = server.ParentId != 0uL ? Track(server.ParentId, server.ParentPzStamp) : null;
            if (!server.Walking && server.ParentId == 0uL)
            {
                return false; // a Sim at rest sends no Pz: its last one is still right
            }

            Channel channel = parent ?? own;
            return channel.Cadence > 0L && channel.Stamp != long.MinValue && mStreamStamp - channel.Stamp > 2L * channel.Cadence;
        }

        private Channel Track(ulong entity, long stamp)
        {
            Channel channel;
            if (!mChannels.TryGetValue(entity, out channel))
            {
                channel = new Channel();
                mChannels[entity] = channel;
            }

            if (stamp > channel.Stamp)
            {
                if (channel.Stamp != long.MinValue)
                {
                    long delta = stamp - channel.Stamp;
                    channel.Cadence = channel.Cadence == 0L ? delta : (channel.Cadence * 3L + delta) / 4L;
                }

                channel.Stamp = stamp;
            }

            return channel;
        }

        // ---- Instant flags -----------------------------------------------------------------------------------------

        // A parented copy moves with its parent (a car's playout): its one-tick moves are the parent's channel, never an
        // unexplained move; a jump while that channel starved is noted as starved (meas-3). Native motion of a copy with no
        // walk of its own (walking=0) and no placement is summed tick by tick, whatever the server's Sim does at T (it is
        // a hold behind), so a run of small steps past MoveMinM (rig-332's 0.19 m a tick after its walk end) is flagged
        // once, as a single large step is.
        private void Moves(Record record, ServerView server, CopyView copy, long nowMs, long tick, bool wasStarved)
        {
            if (!record.HasLast || tick - record.LastTick != 1L || !copy.Exists)
            {
                record.DriftM = 0.0;
                record.DriftFlagged = false;
                return;
            }

            double moved = Distance(copy.X, copy.Z, record.LastX, record.LastZ);
            double dt = (nowMs - record.LastMs) / 1000.0;
            double threshold = Math.Max(mLimits.MoveMinM, server.Speed * dt + mLimits.MoveSlackM);
            bool copyWalks = copy.ClientWalk || copy.Routing;
            string walking = copyWalks ? "1" : "0";
            bool parented = copy.ParentId != 0uL || server.ParentId != 0uL;
            if (parented || copy.PlacedM > 0.0)
            {
                record.DriftM = 0.0;
                record.DriftFlagged = false;
                if (parented && moved > threshold && copy.PlacedM <= 0.0 && (wasStarved || record.Starved))
                {
                    Say(record.Sim, "reconcile move starved " + F2(moved) + "m walking=" + walking);
                }

                return;
            }

            bool drifting = !copyWalks && moved > mLimits.DriftStepM;
            if (drifting)
            {
                record.DriftM += moved;
            }
            else
            {
                record.DriftM = 0.0;
                record.DriftFlagged = false;
            }

            bool step = moved > threshold;
            bool drift = drifting && !record.DriftFlagged && record.DriftM > mLimits.MoveMinM;
            if (!step && !drift)
            {
                return;
            }

            if (drifting)
            {
                record.DriftFlagged = true;
            }

            double shown = step ? moved : record.DriftM;
            if (wasStarved || record.Starved)
            {
                Say(record.Sim, "reconcile move starved " + F2(shown) + "m walking=" + walking);
            }
            else if (copy.PortalLegMs >= 0L && copy.PortalLegMs <= mLimits.PortalStepMs)
            {
                mMovesPortal++;
                Say(record.Sim, "reconcile portal-step " + F2(shown) + "m walking=" + walking);
            }
            else
            {
                mMovesUnexplained++;
                Say(record.Sim, "reconcile unexplained-move " + F2(shown) + "m walking=" + walking + (step ? string.Empty : " drift"));
            }
        }

        // Piece 6, the tail (rig-332): the copy's walk flag dropped and, within TailWindowMs, the copy moved more than
        // TailMinM in all with walking=0, no placement and no parent. Flagged once per walk end. A tick with a placement
        // is the placement's move, not the tail's. A tail past MoveMinM is an unexplained move too; this names it.
        private void Tail(Record record, ServerView server, CopyView copy, long nowMs, bool measure)
        {
            bool walks = copy.ClientWalk || copy.Routing;
            bool wasWalking = record.LastWalks;
            record.LastWalks = walks;
            if (walks)
            {
                record.WalkEndMs = -1L;
                return;
            }

            if (wasWalking)
            {
                record.WalkEndMs = nowMs; // this tick's move is the walk's own last step
                record.TailM = 0.0;
                record.TailFlagged = false;
                return;
            }

            if (record.WalkEndMs < 0L || record.TailFlagged)
            {
                return;
            }

            if (nowMs - record.WalkEndMs > mLimits.TailWindowMs)
            {
                record.WalkEndMs = -1L;
                return;
            }

            bool parented = copy.ParentId != 0uL || server.ParentId != 0uL;
            if (!measure || !record.HasLast || !copy.Exists || copy.PlacedM > 0.0 || parented)
            {
                return;
            }

            record.TailM += Distance(copy.X, copy.Z, record.LastX, record.LastZ);
            if (record.TailM > mLimits.TailMinM)
            {
                record.TailFlagged = true;
                mTails++;
                Say(record.Sim, "reconcile tail " + F2(record.TailM) + "m after:" + Num(nowMs - record.WalkEndMs) + "ms walking=0");
            }
        }

        // Piece 6, double-place (meas-p5-1, piece 4's follow-up): two client placements of different contexts within
        // DoublePlaceMs, one of them a reconcile rung's (reconcile place, resync, facing), as the position rung placing
        // against the newest Pz and the walk end snap putting the copy back at the Rx end 0.9 s later.
        private void Places(Record record, CopyView copy, long nowMs)
        {
            if (copy.PlacedM <= 0.0)
            {
                return;
            }

            string context = SnapContext(copy.PlaceContext);
            if (record.LastPlaceMs >= 0L && nowMs - record.LastPlaceMs <= mLimits.DoublePlaceMs
                && !Same(context, record.LastPlaceContext) && (IsRungPlace(context) || IsRungPlace(record.LastPlaceContext)))
            {
                mDoublePlaces++;
                Say(record.Sim, "reconcile double-place " + record.LastPlaceContext + ":" + F2(record.LastPlaceM) + "m then " + context + ":"
                    + F2(copy.PlacedM) + "m in:" + Num(nowMs - record.LastPlaceMs) + "ms");
            }

            record.LastPlaceMs = nowMs;
            record.LastPlaceContext = context;
            record.LastPlaceM = copy.PlacedM;
        }

        private static bool IsRungPlace(string context)
        {
            return context != null && context.StartsWith("reconcile-", StringComparison.Ordinal);
        }

        // ---- The fence rule ----------------------------------------------------------------------------------------

        private void Fence(Record record, ServerView server, CopyView copy, long nowMs)
        {
            if (copy.FenceId == null)
            {
                if (record.FenceId != null && record.FenceStep != ReconcileRung.None)
                {
                    mFenceRepaired++;
                    Say(record.Sim, "reconcile repaired fence-" + Clean(record.FenceId) + " rung:" + RungName(record.FenceStep));
                    if (mSettled != null)
                    {
                        mSettled(record.Sim, ReconcileField.Parent, record.FenceStep);
                    }
                }

                ClearFence(record);
                return;
            }

            if (record.FenceId != copy.FenceId)
            {
                ClearFence(record);
                record.FenceId = copy.FenceId;
                long since = copy.FenceSinceMs >= 0L ? copy.FenceSinceMs : nowMs;
                if (server.GapWhy == ApplyWhy.Attachment && server.GapSinceMs >= 0L && server.GapSinceMs < since)
                {
                    since = server.GapSinceMs;
                }

                record.FenceSinceMs = since;
            }

            long age = nowMs - record.FenceSinceMs;
            if (age >= mLimits.FenceFlagMs && !record.FenceFlagged)
            {
                record.FenceFlagged = true;
                Bump(mCounted, "gap:" + ApplyWhy.Attachment);
                Say(record.Sim, "reconcile fence-stuck fence-" + Clean(record.FenceId) + " ageMs:" + Num(age)
                    + " server:" + Id(server.ParentId) + " copy:" + Id(copy.ParentId));
            }

            if (record.FenceStep != ReconcileRung.None)
            {
                if (!record.FenceDiverged && nowMs - record.FenceStepAtMs >= mLimits.FenceLimitMs)
                {
                    Diverge(record, "fence-" + Clean(record.FenceId), nowMs);
                }

                return;
            }

            if (age < mLimits.FenceLimitMs || (record.FenceUnbound && !server.ParentAbsent) || record.FenceDue || record.FenceDiverged)
            {
                return;
            }

            ReconcileRung rung;
            if (record.LiveRun)
            {
                rung = ReconcileRung.Rebaseline;
            }
            else if (server.ParentId == copy.ParentId && Same(server.Slot, copy.Slot))
            {
                rung = ReconcileRung.FenceRelease;
            }
            else if (server.ParentId == 0uL || server.ParentBound)
            {
                rung = ReconcileRung.FenceApply;
            }
            else if (server.ParentAbsent)
            {
                // Piece 5: the parent is absent, so the fence has no obligation that can ever be met: release it.
                rung = ReconcileRung.FenceRelease;
                record.FenceUnbound = false;
                record.FenceParentAbsent = true;
                mParentAbsent++;
                Say(record.Sim, "reconcile parent-absent fence-" + Clean(record.FenceId) + " server:" + Id(server.ParentId));
            }
            else
            {
                record.FenceUnbound = true;
                Say(record.Sim, "reconcile fence-unbound fence-" + Clean(record.FenceId) + " server:" + Id(server.ParentId));
                return;
            }

            record.FenceDue = true;
            record.FenceDueRung = rung;
        }

        private void Diverge(Record record, string what, long nowMs)
        {
            record.FenceDiverged = true;
            record.FenceDivergedAtMs = nowMs;
            Say(record.Sim, "reconcile diverged parent " + what);
        }

        private static void ClearFence(Record record)
        {
            record.FenceId = null;
            record.FenceSinceMs = 0L;
            record.FenceFlagged = false;
            record.FenceUnbound = false;
            record.FenceDue = false;
            record.FenceDueRung = ReconcileRung.None;
            record.FenceStep = ReconcileRung.None;
            record.FenceStepAtMs = 0L;
            record.FenceDiverged = false;
            record.FenceParentAbsent = false;
        }

        // ---- The hold rule (piece 5) -----------------------------------------------------------------------------------

        // A parented copy with no fence whose Pz waits as Deferred parented: counted at ParentedGapMs (Gap), settled once
        // at FenceLimitMs with no native run: the server's Sim with no parent gives ParentSettle with its newest U, a
        // bound server parent ParentSettle with its newest T, an absent one parent-absent (no step; its lines are
        // Rejected parent-absent and retired). A live native run gives Rebaseline. A hold still open FenceLimitMs after
        // its step is Diverged, once.
        private void Hold(Record record, ServerView server, CopyView copy, long nowMs)
        {
            bool held = copy.FenceId == null && server.GapWhy == ApplyWhy.Parented && server.GapSinceMs >= 0L;
            if (!held)
            {
                if (record.HoldSinceMs >= 0L && record.HoldStep != ReconcileRung.None && server.GapWhy == null)
                {
                    mHoldRepaired++;
                    Say(record.Sim, "reconcile repaired hold rung:" + RungName(record.HoldStep));
                    if (mSettled != null)
                    {
                        mSettled(record.Sim, ReconcileField.Parent, record.HoldStep);
                    }
                }

                ClearHold(record);
                if (server.ParentId == 0uL || !server.ParentAbsent)
                {
                    record.ParentAbsent = false;
                }

                return;
            }

            if (record.HoldSinceMs != server.GapSinceMs)
            {
                ClearHold(record);
                record.HoldSinceMs = server.GapSinceMs;
            }

            if (record.HoldStep != ReconcileRung.None)
            {
                if (!record.HoldDiverged && nowMs - record.HoldStepAtMs >= mLimits.FenceLimitMs)
                {
                    record.HoldDiverged = true;
                    Say(record.Sim, "reconcile diverged parent hold server:" + Id(server.ParentId) + " copy:" + Id(copy.ParentId));
                }

                return;
            }

            if (nowMs - record.HoldSinceMs < mLimits.FenceLimitMs || record.HoldDue || record.HoldDiverged || record.ParentAbsent)
            {
                return;
            }

            if (record.LiveRun)
            {
                record.HoldDueRung = ReconcileRung.Rebaseline;
            }
            else if (server.ParentId == 0uL)
            {
                record.HoldDueRung = ReconcileRung.ParentSettle;
                record.HoldUnparent = true;
            }
            else if (server.ParentBound)
            {
                record.HoldDueRung = ReconcileRung.ParentSettle;
            }
            else if (server.ParentAbsent)
            {
                record.ParentAbsent = true;
                mParentAbsent++;
                Say(record.Sim, "reconcile parent-absent hold server:" + Id(server.ParentId));
                return;
            }
            else
            {
                return; // the server's parent is still awaiting its binding: no obligation is known yet
            }

            record.HoldDue = true;
        }

        private static void ClearHold(Record record)
        {
            record.HoldSinceMs = -1;
            record.HoldDue = false;
            record.HoldDueRung = ReconcileRung.None;
            record.HoldUnparent = false;
            record.HoldStep = ReconcileRung.None;
            record.HoldStepAtMs = 0L;
            record.HoldDiverged = false;
        }

        // ---- Gaps ----------------------------------------------------------------------------------------------------

        // A gap past its limit is counted once as gap:<why> (the attachment gap of a fenced copy is counted by the fence).
        private void Gap(Record record, ServerView server, CopyView copy, long nowMs)
        {
            if (server.GapWhy == null || server.GapSinceMs < 0L)
            {
                return;
            }

            long limit = GapLimit(server.GapWhy);
            if (limit < 0L || nowMs - server.GapSinceMs < limit)
            {
                return;
            }

            if (record.GapCountedSince == server.GapSinceMs && record.GapCountedWhy == server.GapWhy)
            {
                return;
            }

            record.GapCountedSince = server.GapSinceMs;
            record.GapCountedWhy = server.GapWhy;
            if (server.GapWhy == ApplyWhy.Attachment && copy.FenceId != null)
            {
                return;
            }

            if (OwnedByRecovery(server.GapWhy, copy))
            {
                return; // piece 2's record bounds it (recovering)
            }

            Bump(mCounted, "gap:" + Clean(server.GapWhy));
            Say(record.Sim, "reconcile counted gap:" + Clean(server.GapWhy) + " ageMs:" + Num(nowMs - server.GapSinceMs));
        }

        // -1: no limit of its own (client-walk: piece 2's hold limit), or a why piece 4 does not excuse.
        internal long GapLimit(string why)
        {
            if (why == ApplyWhy.Playout) return mLimits.PlayoutGapMs;
            if (why == ApplyWhy.MirrorSettle) return mLimits.MirrorSettleGapMs;
            if (why == ApplyWhy.Posture) return mLimits.PostureGapMs;
            if (why == ApplyWhy.Attachment) return mLimits.AttachmentGapMs;
            if (why == ApplyWhy.AttachmentRun || why == ApplyWhy.AttachmentFault) return mLimits.AttachmentGapMs;
            if (why == ApplyWhy.Parented) return mLimits.ParentedGapMs;
            return -1L;
        }

        // attachment-run and attachment-fault belong to piece 2 while it holds a record for the copy.
        private static bool OwnedByRecovery(string why, CopyView copy)
        {
            return (why == ApplyWhy.AttachmentRun || why == ApplyWhy.AttachmentFault) && copy.RecoveryState != CopyRecoveryState.Idle;
        }

        internal static bool GapCovers(string why, ReconcileField field)
        {
            if (why == ApplyWhy.ClientWalk)
            {
                return field == ReconcileField.Route || field == ReconcileField.RouteBehind || field == ReconcileField.Position
                    || field == ReconcileField.Facing;
            }

            if (why == ApplyWhy.Attachment || why == ApplyWhy.AttachmentRun || why == ApplyWhy.AttachmentFault
                || why == ApplyWhy.Parented)
            {
                return field == ReconcileField.Parent || field == ReconcileField.Position || field == ReconcileField.Facing
                    || field == ReconcileField.Route || field == ReconcileField.RouteBehind || field == ReconcileField.Posture;
            }

            if (why == ApplyWhy.Posture)
            {
                return field == ReconcileField.Posture || field == ReconcileField.Position || field == ReconcileField.Facing;
            }

            if (why == ApplyWhy.MirrorSettle)
            {
                return field == ReconcileField.Position || field == ReconcileField.Facing;
            }

            if (why == ApplyWhy.Playout)
            {
                return field == ReconcileField.Position || field == ReconcileField.RouteBehind || field == ReconcileField.Facing
                    || field == ReconcileField.Route;
            }

            return false;
        }

        // ---- Fields --------------------------------------------------------------------------------------------------

        internal long WindowOf(ReconcileField field)
        {
            switch (field)
            {
                case ReconcileField.Route: return mLimits.RouteWindowMs;
                case ReconcileField.RouteBehind: return mLimits.RouteBehindWindowMs;
                case ReconcileField.Position: return mLimits.PositionWindowMs;
                case ReconcileField.Parent: return mLimits.ParentWindowMs;
                case ReconcileField.Posture: return mLimits.PostureWindowMs;
                case ReconcileField.Facing: return mLimits.FacingWindowMs;
                case ReconcileField.Outfit: return mLimits.OutfitWindowMs;
                case ReconcileField.Existence: return mLimits.ExistenceWindowMs;
                default: return mLimits.DescriptionWindowMs;
            }
        }

        // 0: not compared now; 1: inside the tolerance; 2: outside (value is "server>copy").
        private int Compare(ReconcileField field, ServerView server, CopyView copy, out string value)
        {
            value = "-";
            CultureInfo c = CultureInfo.InvariantCulture;
            bool copyWalks = copy.ClientWalk || copy.Routing;
            bool parented = server.ParentId != 0uL || copy.ParentId != 0uL;
            if (field == ReconcileField.Existence)
            {
                value = "bound>" + (copy.Exists ? "exists" : "missing");
                return copy.Exists ? 1 : 2;
            }

            if (!copy.Exists)
            {
                return 0;
            }

            switch (field)
            {
                case ReconcileField.Description:
                    if (server.DescriptionId == 0uL)
                    {
                        return 0;
                    }

                    value = Id(server.DescriptionId) + ">" + Id(copy.DescriptionId);
                    return server.DescriptionId == copy.DescriptionId ? 1 : 2;
                case ReconcileField.Outfit:
                    if (server.OutfitHeld || (server.OutfitRevision < 0 && server.AgeRevision < 0))
                    {
                        return 0;
                    }

                    value = server.OutfitRevision.ToString(c) + "." + server.AgeRevision.ToString(c) + ">"
                        + copy.OutfitRevision.ToString(c) + "." + copy.AgeRevision.ToString(c);
                    return (server.OutfitRevision < 0 || server.OutfitRevision == copy.OutfitRevision)
                        && (server.AgeRevision < 0 || server.AgeRevision == copy.AgeRevision) ? 1 : 2;
                case ReconcileField.Position:
                    if (server.Walking || copyWalks || parented || copy.OnObject || copy.PostureClip || copy.Seated)
                    {
                        return 0;
                    }

                    double off = Distance(server.X, server.Z, copy.X, copy.Z);
                    value = F2(off);
                    return off <= mLimits.PositionToleranceM ? 1 : 2;
                case ReconcileField.RouteBehind:
                    if (!copyWalks)
                    {
                        return 0; // a standing copy with a walking server is the Route field's
                    }

                    double behind = server.BehindM >= 0.0 ? server.BehindM : Distance(server.X, server.Z, copy.X, copy.Z);
                    value = F2(behind);
                    return behind <= mLimits.RouteBehindToleranceM ? 1 : 2;
                case ReconcileField.Facing:
                    if (server.Walking || copyWalks || parented || copy.Seated || copy.PostureClip)
                    {
                        return 0;
                    }

                    double angle = Angle(server.ForwardX, server.ForwardZ, copy.ForwardX, copy.ForwardZ);
                    if (angle < 0.0)
                    {
                        return 0;
                    }

                    value = angle.ToString("0", c);
                    return angle <= mLimits.FacingToleranceDeg ? 1 : 2;
                case ReconcileField.Posture:
                    if (server.Posture == null || copy.PostureClip)
                    {
                        return 0;
                    }

                    value = Clean(server.Posture) + ">" + Clean(copy.Posture);
                    return Same(server.Posture, copy.Posture) ? 1 : 2;
                case ReconcileField.Parent:
                    value = Id(server.ParentId) + "." + Clean(server.Slot) + ">" + Id(copy.ParentId) + "." + Clean(copy.Slot);
                    return server.ParentId == copy.ParentId && Same(server.Slot, copy.Slot) ? 1 : 2;
                case ReconcileField.Route:
                    value = (server.Walking ? "walk" : "stand") + ">" + (copyWalks ? "walk" : "stand");
                    return server.Walking == copyWalks ? 1 : 2;
            }

            return 0;
        }

        private string Excuse(Record record, ReconcileField field, ServerView server, CopyView copy, long nowMs)
        {
            if (field == ReconcileField.Existence || field == ReconcileField.Description || field == ReconcileField.Outfit)
            {
                return null;
            }

            if (copy.FenceId != null)
            {
                return "fence";
            }

            if ((field == ReconcileField.Posture || field == ReconcileField.Parent)
                && ((server.ParentId != 0uL && server.ParentAbsent) || record.ParentAbsent))
            {
                return ApplyWhy.ParentAbsent; // the server's Sim sits in a parent this client never has
            }

            if (server.GapWhy != null && server.GapSinceMs >= 0L && GapCovers(server.GapWhy, field))
            {
                if (OwnedByRecovery(server.GapWhy, copy))
                {
                    return "recovering";
                }

                if (server.GapWhy == ApplyWhy.Parented && record.HoldSinceMs >= 0L
                    && nowMs - server.GapSinceMs >= GapLimit(server.GapWhy)
                    && (field == ReconcileField.Parent || field == ReconcileField.Posture))
                {
                    return "hold"; // the hold rule owns the parent and posture (a Diverged hold stays excused, as a fence does)
                }
            }

            CopyRecoveryState state = copy.RecoveryState;
            bool owns = state == CopyRecoveryState.Running || state == CopyRecoveryState.StopRequested
                || state == CopyRecoveryState.Stuck || state == CopyRecoveryState.Confirmed;
            bool stopped = state == CopyRecoveryState.StopRequested || state == CopyRecoveryState.Stuck
                || state == CopyRecoveryState.Confirmed;
            if ((owns && (field == ReconcileField.Route || field == ReconcileField.Position))
                || (stopped && field == ReconcileField.RouteBehind))
            {
                return "recovering";
            }

            if (record.Starved && (field == ReconcileField.Route || field == ReconcileField.RouteBehind
                || field == ReconcileField.Position || field == ReconcileField.Facing))
            {
                return "starved";
            }

            if (server.GapWhy != null && server.GapSinceMs >= 0L && GapCovers(server.GapWhy, field))
            {
                long limit = GapLimit(server.GapWhy);
                if (server.GapWhy == ApplyWhy.ClientWalk || (limit >= 0L && nowMs - server.GapSinceMs < limit))
                {
                    return "gap:" + Clean(server.GapWhy);
                }
            }

            return null;
        }

        private void UpdateField(Record record, ReconcileField field, ServerView server, CopyView copy, long nowMs)
        {
            FieldState f = record.Fields[(int)field];
            string value;
            int state = Compare(field, server, copy, out value);
            if (state == 1)
            {
                if (f.Rung != ReconcileRung.None && !f.Diverged)
                {
                    Credit(record, field, f.Rung);
                }

                f.OutSinceMs = -1;
                f.EpisodeMs = -1;
                f.Counted = false;
                f.Rung = ReconcileRung.None;
                f.Due = false;
                f.DuePlace = false;
                f.Diverged = false;
                f.Excused = null;
                f.Outside = false;
                return;
            }

            if (state == 0)
            {
                f.OutSinceMs = -1;
                f.Excused = null;
                f.Outside = false;
                return;
            }

            f.Outside = true;
            f.Value = value;
            string why = Excuse(record, field, server, copy, nowMs);
            if (why != null)
            {
                if (why != f.Excused)
                {
                    Bump(mExplained, why);
                }

                f.Excused = why;
                f.OutSinceMs = -1;
                return;
            }

            f.Excused = null;
            if (f.OutSinceMs < 0L)
            {
                f.OutSinceMs = nowMs;
                Bump(mMismatch, FieldName(field));
            }

            long window = WindowOf(field);
            if (nowMs - f.OutSinceMs < window || f.Diverged || f.Due)
            {
                return;
            }

            if (!f.Counted)
            {
                f.Counted = true;
                f.EpisodeMs = f.OutSinceMs;
                Bump(mCounted, FieldName(field));
                Say(record.Sim, "reconcile counted " + FieldName(field) + " server>copy:" + value);
                Climb(record, field, f, nowMs);
                return;
            }

            if (f.Rung != ReconcileRung.None && nowMs - f.RungAtMs >= window)
            {
                Climb(record, field, f, nowMs);
            }
        }

        private void Climb(Record record, ReconcileField field, FieldState f, long nowMs)
        {
            ReconcileRung next = ReconcileRung.None;
            if (field != ReconcileField.Existence && field != ReconcileField.Description)
            {
                if (record.LiveRun)
                {
                    if (f.Rung < ReconcileRung.Rebaseline)
                    {
                        next = ReconcileRung.Rebaseline;
                    }
                }
                else if (f.Rung < ReconcileRung.Reapply && Within(f.Reapplies, nowMs, mLimits.ReapplyWindowMs) < mLimits.ReapplyLimit)
                {
                    next = ReconcileRung.Reapply;
                }
                else if (f.Rung < ReconcileRung.Resync && ResyncAllowed(record, nowMs))
                {
                    next = ReconcileRung.Resync;
                }
            }

            if (next == ReconcileRung.None)
            {
                f.Diverged = true;
                Say(record.Sim, "reconcile diverged " + FieldName(field) + " server>copy:" + f.Value + " rung:" + RungName(f.Rung));
                return;
            }

            f.Due = true;
            f.DueRung = next;
            f.DuePlace = false;
        }

        private bool ResyncAllowed(Record record, long nowMs)
        {
            CopyRecoveryLimits recovery = mLimits.Recovery ?? new CopyRecoveryLimits();
            return Within(record.Resyncs, nowMs, recovery.RepairWindowMs) + record.RecoveryRepairs < recovery.RepairLimit;
        }

        private static int Within(List<long> times, long nowMs, long windowMs)
        {
            for (int i = times.Count - 1; i >= 0; i--)
            {
                if (nowMs - times[i] >= windowMs)
                {
                    times.RemoveAt(i);
                }
            }

            return times.Count;
        }

        private void Credit(Record record, ReconcileField field, ReconcileRung rung)
        {
            switch (rung)
            {
                case ReconcileRung.Reapply: mReapplied++; break;
                case ReconcileRung.Resync: mResynced++; break;
                case ReconcileRung.Rebaseline: mRebaselined++; break;
            }

            Say(record.Sim, "reconcile repaired " + FieldName(field) + " rung:" + RungName(rung));
            if (mSettled != null)
            {
                mSettled(record.Sim, field, rung);
            }
        }

        // ---- The ladder's API ----------------------------------------------------------------------------------------

        // The rung to run for this copy now, at most one per call: the fence rule first, then the fields in their order.
        // A returned step is issued: it is not returned again, and its rung's budget is spent. None: nothing is due (a
        // Faulted copy never has a step).
        internal ReconcileStep Next(ulong sim)
        {
            ReconcileStep step = new ReconcileStep();
            step.Sim = sim;
            Record record;
            if (!mRecords.TryGetValue(sim, out record) || record.Faulted)
            {
                return step;
            }

            if (record.FenceDue)
            {
                record.FenceDue = false;
                record.FenceStep = record.FenceDueRung;
                record.FenceStepAtMs = record.LastMs;
                step.Field = ReconcileField.Parent;
                step.Rung = record.FenceDueRung;
                step.FenceId = record.FenceId;
                step.ParentAbsent = record.FenceParentAbsent;
                Say(sim, "reconcile rung " + RungName(step.Rung) + " fence-" + Clean(record.FenceId)
                    + (step.ParentAbsent ? " parent-absent" : string.Empty));
                return step;
            }

            if (record.HoldDue)
            {
                record.HoldDue = false;
                record.HoldStep = record.HoldDueRung;
                record.HoldStepAtMs = record.LastMs;
                mHoldSettled++;
                step.Field = ReconcileField.Parent;
                step.Rung = record.HoldDueRung;
                step.Unparent = record.HoldUnparent;
                Say(sim, "reconcile rung " + RungName(step.Rung) + " hold" + (step.Unparent ? " unparent" : string.Empty));
                return step;
            }

            for (int i = 0; i < FieldCount; i++)
            {
                FieldState f = record.Fields[i];
                if (!f.Due)
                {
                    continue;
                }

                f.Due = false;
                if (f.DueRung == ReconcileRung.Reapply && !f.DuePlace)
                {
                    f.Reapplies.Add(record.LastMs);
                }
                else if (f.DueRung == ReconcileRung.Resync)
                {
                    record.Resyncs.Add(record.LastMs);
                }

                f.Rung = f.DueRung;
                f.RungAtMs = record.LastMs;
                step.Field = (ReconcileField)i;
                step.Rung = f.DueRung;
                step.Place = f.DuePlace;
                Say(sim, "reconcile rung " + RungName(step.Rung) + " " + FieldName(step.Field) + (step.Place ? " place" : string.Empty));
                return step;
            }

            return step;
        }

        // The caller ran a step (done) or could not (not done). A route reapply that could not run falls back to a
        // placement at once (the next Next). Any other rung that could not run lets the next rung be chosen at the next
        // observation outside the tolerance. A fence step that could not run makes the fence Diverged. Whether a rung
        // worked is read from the next observations: the field back inside its tolerance ends the climb.
        internal void Repaired(ReconcileStep step, bool done, long nowMs)
        {
            Record record;
            if (!step.Any || !mRecords.TryGetValue(step.Sim, out record))
            {
                return;
            }

            if (step.FenceId != null)
            {
                if (!done && record.FenceId == step.FenceId && !record.FenceDiverged)
                {
                    Diverge(record, "fence-" + Clean(step.FenceId) + ":not-run", nowMs);
                }

                return;
            }

            if (step.Field == ReconcileField.Parent && record.HoldStep == step.Rung && record.HoldSinceMs >= 0L
                && record.Fields[(int)ReconcileField.Parent].Rung != step.Rung)
            {
                if (!done && !record.HoldDiverged)
                {
                    record.HoldDiverged = true;
                    Say(record.Sim, "reconcile diverged parent hold:not-run");
                }

                return;
            }

            FieldState f = record.Fields[(int)step.Field];
            if (done || f.Rung != step.Rung)
            {
                return;
            }

            if (step.Rung == ReconcileRung.Reapply && !step.Place
                && (step.Field == ReconcileField.Route || step.Field == ReconcileField.Position))
            {
                f.Due = true;
                f.DueRung = ReconcileRung.Reapply;
                f.DuePlace = true;
                return;
            }

            f.RungAtMs = nowMs - WindowOf(step.Field);
        }

        // ---- Resets ----------------------------------------------------------------------------------------------------

        // A binding generation bump for this id (piece 1's Rebound): its record is dropped.
        internal bool Rebound(ulong sim)
        {
            mChannels.Remove(sim);
            return mRecords.Remove(sim);
        }

        public string Name
        {
            get { return "copyReconcile"; }
        }

        // ISessionOwned: drops every record, the unbound tally and the channels; returns how many records it held.
        public int Drop(int newGeneration)
        {
            int records = mRecords.Count;
            mRecords.Clear();
            mUnbound.Clear();
            mChannels.Clear();
            mStreamStamp = long.MinValue;
            mGeneration = newGeneration;
            return records;
        }

        // ---- Unbound ids -----------------------------------------------------------------------------------------------

        // A line rejected unbound (ApplyResults' hook): tallied per id, at most UnboundCap ids (the stalest is dropped).
        internal void NoteUnbound(ulong id, long nowMs)
        {
            UnboundId entry;
            if (!mUnbound.TryGetValue(id, out entry))
            {
                if (mUnbound.Count >= mLimits.UnboundCap && mUnbound.Count > 0)
                {
                    UnboundId stalest = null;
                    foreach (UnboundId candidate in mUnbound.Values)
                    {
                        if (stalest == null || candidate.LastMs < stalest.LastMs)
                        {
                            stalest = candidate;
                        }
                    }

                    mUnbound.Remove(stalest.Id);
                }

                entry = new UnboundId(id);
                entry.FirstMs = nowMs;
                mUnbound[id] = entry;
            }

            entry.Lines++;
            entry.LastMs = nowMs;
        }

        internal void NoteBound(ulong id)
        {
            mUnbound.Remove(id);
        }

        // An id that kept sending lines for more than UnboundPersistMs with no binding (existence: report-only, piece 5).
        internal bool UnboundPersistent(ulong id)
        {
            UnboundId entry;
            return mUnbound.TryGetValue(id, out entry) && entry.LastMs - entry.FirstMs > mLimits.UnboundPersistMs;
        }

        // ---- Outcomes --------------------------------------------------------------------------------------------------

        internal bool NeedsRebuild(ulong sim)
        {
            Record record;
            return mRecords.TryGetValue(sim, out record) && record.Faulted;
        }

        // How long the copy has been Faulted (CopyRebuild's rebuild.after); -1 when it is not.
        internal long FaultedAgeMs(ulong sim, long nowMs)
        {
            Record record;
            return mRecords.TryGetValue(sim, out record) && record.Faulted ? nowMs - record.FaultedSinceMs : -1L;
        }

        // The rebuild hand-off (piece 5): reconcileRebuild names each copy's rebuild phase. Null: phase "faulted".
        internal CopyRebuild Rebuild
        {
            get { return mRebuild; }
            set { mRebuild = value; }
        }

        internal bool IsDiverged(ulong sim, ReconcileField field)
        {
            Record record;
            if (!mRecords.TryGetValue(sim, out record))
            {
                return false;
            }

            return record.Fields[(int)field].Diverged || (field == ReconcileField.Parent && (record.FenceDiverged || record.HoldDiverged));
        }

        // The hold rule found the server's parent absent (or a fence was released for it): the copy's slot lines are
        // Rejected parent-absent (AttachmentHold.Decide's parentAbsent) and posture is excused.
        internal bool ParentAbsent(ulong sim)
        {
            Record record;
            return mRecords.TryGetValue(sim, out record) && (record.ParentAbsent || record.FenceParentAbsent);
        }

        internal long HoldsSettled
        {
            get { return mHoldSettled; }
        }

        internal long ParentAbsentTotal
        {
            get { return mParentAbsent; }
        }

        internal bool FenceUnbound(ulong sim)
        {
            Record record;
            return mRecords.TryGetValue(sim, out record) && record.FenceUnbound;
        }

        internal bool FenceStuck(ulong sim)
        {
            Record record;
            return mRecords.TryGetValue(sim, out record) && record.FenceFlagged;
        }

        internal long CountedOf(string field)
        {
            long n;
            return mCounted.TryGetValue(field, out n) ? n : 0L;
        }

        internal long ExplainedOf(string why)
        {
            long n;
            return mExplained.TryGetValue(why, out n) ? n : 0L;
        }

        internal long RepairedOf(ReconcileRung rung)
        {
            switch (rung)
            {
                case ReconcileRung.Reapply: return mReapplied;
                case ReconcileRung.Resync: return mResynced;
                case ReconcileRung.Rebaseline: return mRebaselined;
                case ReconcileRung.FenceRelease:
                case ReconcileRung.FenceApply: return mFenceRepaired;
            }

            return 0L;
        }

        internal long MovesUnexplained
        {
            get { return mMovesUnexplained; }
        }

        internal long MovesPortal
        {
            get { return mMovesPortal; }
        }

        internal long Snaps
        {
            get { return mSnaps; }
        }

        // Piece 6: the copy moved after its walk ended (tail), and two placements of different contexts within a second,
        // one of them a reconcile rung's (double-place, meas-p5-1).
        internal long Tails
        {
            get { return mTails; }
        }

        internal long DoublePlaces
        {
            get { return mDoublePlaces; }
        }

        // The snaps (placements of SnapM or more) by placement context (SnapContext), "+"-joined name:n, "-" when none.
        internal string SnapTally()
        {
            return Tally(mSnapsBy);
        }

        // Piece 6, the portal-step timing: the age the probe passes as CopyView.PortalLegMs, from when the copy's stair or
        // portal leg began (legStartMs) and when its climb began (climbStartMs, the native stair action's start: the entry
        // step comes there), each -1 when unknown. The newer start counts; -1 when neither is known or both are ahead.
        public static long PortalLegAge(long legStartMs, long climbStartMs, long nowMs)
        {
            long start = -1L;
            if (legStartMs >= 0L && legStartMs <= nowMs)
            {
                start = legStartMs;
            }

            if (climbStartMs >= 0L && climbStartMs <= nowMs && climbStartMs > start)
            {
                start = climbStartMs;
            }

            return start < 0L ? -1L : nowMs - start;
        }

        // A placement context (PresentationApi.LocalContext) as the snaps tally names it: walk-end, mirror-pz,
        // posture-snap, rails, reconcile-place, reconcile-resync, reconcile-facing, join-settle, facing-settle; any other
        // context with spaces as '-' and no separator inside; "unknown" when none.
        internal static string SnapContext(string context)
        {
            if (context == null || context.Length == 0)
            {
                return "unknown";
            }

            switch (context)
            {
                case "walk end snap":
                    return "walk-end";
                case "mirror Pz":
                    return "mirror-pz";
                case "mirror posture snap":
                    return "posture-snap";
            }

            string clean = Clean(context).Replace('_', '-');
            return clean.Length > 48 ? clean.Substring(0, 48) : clean;
        }

        internal long StarvedTotal
        {
            get { return mStarved; }
        }

        // The piece a failure kind belongs to (the series notes name it; user decision 11-18: hitch and starved may be
        // marked as such without changing the scorer).
        // Explicit comparisons instead of `switch (kind)` so .NET 2 csc never emits a
        // <PrivateImplementationDetails> Dictionary<string, int> static field inside TS3 Mono.
        internal static string PieceOf(string kind)
        {
            if (kind == "hitch" || kind == "starved")
            {
                return "7";
            }

            if (kind == "portal-step" || kind == "unexplained-move" || kind == "tail"
                || kind == "double-place" || kind == "snap")
            {
                return "6";
            }

            if (kind == "fence-stuck" || kind == "fence-unbound" || kind == "unbound-persistent"
                || kind == "faulted" || kind == "absent" || kind == "lost"
                || kind == "parent-absent" || kind == "parented" || kind == "rebuild")
            {
                return "5";
            }

            return "4";
        }

        // ---- Report ----------------------------------------------------------------------------------------------------

        // The walk report's one field body (no ';', '|', ',' or '='):
        // checked:n/copies:n/hitches:n/starved:n/explained:<why>:n+.../mismatch:<field>:n+.../counted:<field>:n+.../
        // repaired:reapply:n+resync:n+rebaseline:n+fence:n/diverged:n/faultedNative:n/fenceStuck:n/fenceUnbound:n/
        // unboundIds:n/unboundPersistent:n/moves:unexplained:n+portal:n+tail:n/snaps:n/holds:settled:n+repaired:n+parentAbsent:n/
        // doublePlaces:n/snapsBy:<context>:n+.../worst:<sim>@<field>:<value>:<ageMs>
        // (piece 6 added moves' tail, doublePlaces and snapsBy, the snaps by placement context)
        // A list entry is name:n, n the last ':' token (a counted gap is gap:<why>:n); an empty list is "-". The counts
        // through repaired are totals; diverged to unboundPersistent are now.
        internal string Counts(long nowMs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            int diverged = 0;
            int faulted = 0;
            int fenceStuck = 0;
            int fenceUnbound = 0;
            foreach (Record record in mRecords.Values)
            {
                if (record.Faulted)
                {
                    faulted++;
                }

                if (record.FenceFlagged)
                {
                    fenceStuck++;
                }

                if (record.FenceUnbound)
                {
                    fenceUnbound++;
                }

                if (record.FenceDiverged)
                {
                    diverged++;
                }

                if (record.HoldDiverged)
                {
                    diverged++;
                }

                for (int i = 0; i < FieldCount; i++)
                {
                    if (record.Fields[i].Diverged)
                    {
                        diverged++;
                    }
                }
            }

            int persistent = 0;
            foreach (UnboundId entry in mUnbound.Values)
            {
                if (entry.LastMs - entry.FirstMs > mLimits.UnboundPersistMs)
                {
                    persistent++;
                }
            }

            return "checked:" + mChecked.ToString(c) + "/copies:" + mRecords.Count.ToString(c) + "/hitches:" + mHitches.ToString(c)
                + "/starved:" + mStarved.ToString(c) + "/explained:" + Tally(mExplained) + "/mismatch:" + Tally(mMismatch)
                + "/counted:" + Tally(mCounted) + "/repaired:reapply:" + mReapplied.ToString(c) + "+resync:" + mResynced.ToString(c)
                + "+rebaseline:" + mRebaselined.ToString(c) + "+fence:" + mFenceRepaired.ToString(c) + "/diverged:" + diverged.ToString(c)
                + "/faultedNative:" + faulted.ToString(c) + "/fenceStuck:" + fenceStuck.ToString(c) + "/fenceUnbound:" + fenceUnbound.ToString(c)
                + "/unboundIds:" + mUnbound.Count.ToString(c) + "/unboundPersistent:" + persistent.ToString(c)
                + "/moves:unexplained:" + mMovesUnexplained.ToString(c) + "+portal:" + mMovesPortal.ToString(c) + "+tail:" + mTails.ToString(c)
                + "/snaps:" + mSnaps.ToString(c) + "/holds:settled:" + mHoldSettled.ToString(c) + "+repaired:"
                + mHoldRepaired.ToString(c) + "+parentAbsent:" + mParentAbsent.ToString(c) + "/doublePlaces:" + mDoublePlaces.ToString(c)
                + "/snapsBy:" + Tally(mSnapsBy) + "/worst:" + Worst(nowMs);
        }

        // The oldest counted field (or flagged fence) still outside: sim@field:value:ageMs, or "-".
        private string Worst(long nowMs)
        {
            string worst = "-";
            long worstAge = -1L;
            List<ulong> sims = SortedSims();
            for (int s = 0; s < sims.Count; s++)
            {
                Record record = mRecords[sims[s]];
                for (int i = 0; i < FieldCount; i++)
                {
                    FieldState f = record.Fields[i];
                    if (!f.Counted || f.EpisodeMs < 0L || !f.Outside)
                    {
                        continue;
                    }

                    long age = nowMs - f.EpisodeMs;
                    if (age > worstAge)
                    {
                        worstAge = age;
                        worst = Id(record.Sim) + "@" + FieldName((ReconcileField)i) + ":" + Clean(f.Value) + ":" + Num(age);
                    }
                }

                if (record.FenceFlagged && nowMs - record.FenceSinceMs > worstAge)
                {
                    worstAge = nowMs - record.FenceSinceMs;
                    worst = Id(record.Sim) + "@fence:" + Clean(record.FenceId) + ":" + Num(worstAge);
                }
            }

            return worst;
        }

        // Every Diverged field, "+"-joined: sim@field:value:ageMs:rung (rung: the last one issued, none when the climb had
        // nothing to run). A diverged fence is sim@parent:fence-<id>:ageMs:<its step>. "-" when none.
        internal string DivergedList(long nowMs)
        {
            string text = string.Empty;
            List<ulong> sims = SortedSims();
            for (int s = 0; s < sims.Count; s++)
            {
                Record record = mRecords[sims[s]];
                for (int i = 0; i < FieldCount; i++)
                {
                    FieldState f = record.Fields[i];
                    if (!f.Diverged)
                    {
                        continue;
                    }

                    long age = f.EpisodeMs >= 0L ? nowMs - f.EpisodeMs : 0L;
                    text += (text.Length > 0 ? "+" : string.Empty) + Id(record.Sim) + "@" + FieldName((ReconcileField)i) + ":"
                        + Clean(f.Value) + ":" + Num(age) + ":" + RungName(f.Rung);
                }

                if (record.FenceDiverged)
                {
                    text += (text.Length > 0 ? "+" : string.Empty) + Id(record.Sim) + "@parent:fence-" + Clean(record.FenceId) + ":"
                        + Num(nowMs - record.FenceSinceMs) + ":" + RungName(record.FenceStep);
                }
            }

            return text.Length == 0 ? "-" : text;
        }

        // The UnboundWorst ids with the most lines, "+"-joined: id:lines:ageMs (ageMs: since the first line). "-" when none.
        internal string UnboundList(long nowMs)
        {
            List<UnboundId> entries = new List<UnboundId>(mUnbound.Values);
            entries.Sort(delegate(UnboundId a, UnboundId b)
            {
                if (a.Lines != b.Lines)
                {
                    return b.Lines.CompareTo(a.Lines);
                }

                return a.Id.CompareTo(b.Id);
            });
            string text = string.Empty;
            for (int i = 0; i < entries.Count && i < mLimits.UnboundWorst; i++)
            {
                text += (text.Length > 0 ? "+" : string.Empty) + Id(entries[i].Id) + ":" + Num(entries[i].Lines) + ":"
                    + Num(nowMs - entries[i].FirstMs);
            }

            return text.Length == 0 ? "-" : text;
        }

        // Every flagged fence, "+"-joined: sim@fence-<id>:ageMs:serverParent:copyParent:held, then :unbound for a
        // fence-unbound one. "-" when none.
        internal string FenceList(long nowMs)
        {
            string text = string.Empty;
            List<ulong> sims = SortedSims();
            for (int s = 0; s < sims.Count; s++)
            {
                Record record = mRecords[sims[s]];
                if (!record.FenceFlagged)
                {
                    continue;
                }

                text += (text.Length > 0 ? "+" : string.Empty) + Id(record.Sim) + "@fence-" + Clean(record.FenceId) + ":"
                    + Num(nowMs - record.FenceSinceMs) + ":" + Id(record.ServerParent) + ":" + Id(record.CopyParent) + ":"
                    + Num(record.Held) + (record.FenceUnbound ? ":unbound" : string.Empty);
            }

            return text.Length == 0 ? "-" : text;
        }

        // Every Faulted copy and every rebuild in flight, "+"-joined: sim@<phase>:ageMs:held:oldAlive. The phase is
        // CopyRebuild's (make, bind, baseline, retire, a refusal such as budget, cooldown or old-alive) or faulted with no
        // rebuild; ageMs is since the Faulted (0 for a rebuild whose record the Bind's generation bump dropped); oldAlive
        // counts the server id's old instances still alive. Piece 5 rebuilds it as a fresh copy (user decision 11-18).
        // "-" when none.
        internal string RebuildList(long nowMs)
        {
            string text = string.Empty;
            List<ulong> sims = SortedSims();
            Dictionary<ulong, bool> listed = new Dictionary<ulong, bool>();
            for (int s = 0; s < sims.Count; s++)
            {
                Record record = mRecords[sims[s]];
                if (record.Faulted)
                {
                    listed[record.Sim] = true;
                    text += (text.Length > 0 ? "+" : string.Empty) + Id(record.Sim) + "@" + RebuildPhaseOf(record.Sim) + ":"
                        + Num(nowMs - record.FaultedSinceMs) + ":" + Num(record.Held) + ":" + Num(OldAliveOf(record.Sim));
                }
            }

            if (mRebuild != null)
            {
                List<ulong> running = mRebuild.InFlightSims();
                for (int i = 0; i < running.Count; i++)
                {
                    if (!listed.ContainsKey(running[i]))
                    {
                        text += (text.Length > 0 ? "+" : string.Empty) + Id(running[i]) + "@" + RebuildPhaseOf(running[i]) + ":0:0:"
                            + Num(OldAliveOf(running[i]));
                    }
                }
            }

            return text.Length == 0 ? "-" : text;
        }

        private string RebuildPhaseOf(ulong sim)
        {
            return mRebuild == null ? "faulted" : Clean(mRebuild.PhaseOf(sim));
        }

        private int OldAliveOf(ulong sim)
        {
            return mRebuild == null ? 0 : mRebuild.OldAliveOf(sim);
        }

        internal string Report(long nowMs)
        {
            return "reconcile=" + Counts(nowMs) + ";reconcileDiverged=" + DivergedList(nowMs) + ";reconcileUnbound="
                + UnboundList(nowMs) + ";reconcileFence=" + FenceList(nowMs) + ";reconcileRebuild=" + RebuildList(nowMs);
        }

        internal static string FieldName(ReconcileField field)
        {
            switch (field)
            {
                case ReconcileField.Route: return "route";
                case ReconcileField.RouteBehind: return "route-behind";
                case ReconcileField.Position: return "position";
                case ReconcileField.Parent: return "parent";
                case ReconcileField.Posture: return "posture";
                case ReconcileField.Facing: return "facing";
                case ReconcileField.Outfit: return "outfit";
                case ReconcileField.Existence: return "existence";
                default: return "description";
            }
        }

        internal static string RungName(ReconcileRung rung)
        {
            switch (rung)
            {
                case ReconcileRung.Reapply: return "reapply";
                case ReconcileRung.Resync: return "resync";
                case ReconcileRung.Rebaseline: return "rebaseline";
                case ReconcileRung.FenceRelease: return "fence-release";
                case ReconcileRung.FenceApply: return "fence-apply";
                default: return "none";
            }
        }

        // ---- Helpers ---------------------------------------------------------------------------------------------------

        private List<ulong> SortedSims()
        {
            List<ulong> sims = new List<ulong>(mRecords.Keys);
            sims.Sort();
            return sims;
        }

        private static string Tally(Dictionary<string, long> counts)
        {
            List<string> keys = new List<string>(counts.Keys);
            keys.Sort(StringComparer.Ordinal);
            string text = string.Empty;
            for (int i = 0; i < keys.Count; i++)
            {
                text += (text.Length > 0 ? "+" : string.Empty) + keys[i] + ":" + Num(counts[keys[i]]);
            }

            return text.Length == 0 ? "-" : text;
        }

        private static void Bump(Dictionary<string, long> counts, string key)
        {
            long n;
            counts.TryGetValue(key, out n);
            counts[key] = n + 1L;
        }

        private bool Noting(ulong sim)
        {
            return mNote != null && (mWatched == null || mWatched(sim));
        }

        private void Say(ulong sim, string what)
        {
            if (Noting(sim))
            {
                mNote(sim, what);
            }
        }

        private static bool Same(string a, string b)
        {
            return string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);
        }

        private static double Distance(double x1, double z1, double x2, double z2)
        {
            double dx = x1 - x2;
            double dz = z1 - z2;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        // Degrees between two forwards; -1 when either is a zero vector.
        internal static double Angle(double ax, double az, double bx, double bz)
        {
            double la = Math.Sqrt(ax * ax + az * az);
            double lb = Math.Sqrt(bx * bx + bz * bz);
            if (la <= 1e-9 || lb <= 1e-9)
            {
                return -1.0;
            }

            double cross = ax * bz - az * bx;
            double dot = ax * bx + az * bz;
            return Math.Abs(Math.Atan2(cross, dot)) * 180.0 / Math.PI;
        }

        private static string F2(double value)
        {
            return value.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static string Num(long value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static string Id(ulong value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        // A value safe inside one report token: the separators the report and its lists use become '_'.
        internal static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "-";
            }

            char[] chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (ch == ';' || ch == '|' || ch == ',' || ch == '=' || ch == ':' || ch == '/' || ch == '+' || ch == '@'
                    || ch == ' ' || ch == '\t' || ch == '\r' || ch == '\n')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        // A late-joining seated copy already sits at the server slot transform when Ob+Po arrive.
        // Entering the posture history state directly skips the sit-down entry root motion that
        // otherwise slides and turns the copy off its seat until seat settle snaps it back.
        public static bool ShouldEnterSeatedJoinState(bool isHistoryLine, uint bridge, bool serverOnSeat,
            uint postureMachineDriver, uint serverDriver)
        {
            return isHistoryLine && bridge == 0u && serverOnSeat
                && postureMachineDriver != 0u && postureMachineDriver == serverDriver;
        }

        // Extended seated late-join decision: when Po has not yet arrived in the session (snapshot
        // history precedes the live Po ring), a seat posture machine's non-Exit/non-Enter history
        // state still enters directly so sit-down entry root motion does not slide the copy off its seat.
        public static bool ShouldEnterSeatedJoinState(bool isHistoryLine, uint bridge, bool serverOnSeat,
            uint postureMachineDriver, uint serverDriver,
            bool postureKnownForJoin, bool isSeatPostureMachine, bool isExitOrEnterState)
        {
            if (!isHistoryLine || bridge != 0u || serverDriver == 0u)
            {
                return false;
            }

            if (postureKnownForJoin)
            {
                return serverOnSeat && postureMachineDriver != 0u && postureMachineDriver == serverDriver;
            }

            return isSeatPostureMachine && !isExitOrEnterState;
        }
    }

    // Pure presentation settle rules shared across the host shell, presentation module, and unit tests.
    public static class SettlePolicy
    {
        // Advances planar (XZ) facing toward target by at most maxStepDegrees per tick so facing
        // corrections never exceed the single-frame snap-turn threshold. Returns true when target is reached.
        public static bool StepPlanarFacing(
            float curFx, float curFz,
            float targetFx, float targetFz,
            double maxStepDegrees,
            out float outFx, out float outFz)
        {
            if (float.IsNaN(targetFx) || float.IsInfinity(targetFx)
                || float.IsNaN(targetFz) || float.IsInfinity(targetFz))
            {
                outFx = curFx;
                outFz = curFz;
                return true;
            }

            double targetLenSq = (double)targetFx * targetFx + (double)targetFz * targetFz;
            if (targetLenSq <= 1e-6)
            {
                outFx = curFx;
                outFz = curFz;
                return true;
            }

            double targetLen = Math.Sqrt(targetLenSq);
            double tx = targetFx / targetLen;
            double tz = targetFz / targetLen;

            if (float.IsNaN(curFx) || float.IsInfinity(curFx)
                || float.IsNaN(curFz) || float.IsInfinity(curFz))
            {
                outFx = (float)tx;
                outFz = (float)tz;
                return true;
            }

            double curLenSq = (double)curFx * curFx + (double)curFz * curFz;
            if (curLenSq <= 1e-6)
            {
                outFx = (float)tx;
                outFz = (float)tz;
                return true;
            }

            double curLen = Math.Sqrt(curLenSq);
            double cx = curFx / curLen;
            double cz = curFz / curLen;

            double cross = cx * tz - cz * tx;
            double dot = cx * tx + cz * tz;
            double angle = Math.Atan2(cross, dot);
            if (maxStepDegrees <= 0.0 || Math.Abs(angle) <= maxStepDegrees * Math.PI / 180.0)
            {
                outFx = (float)tx;
                outFz = (float)tz;
                return true;
            }

            double maxStepRad = maxStepDegrees * Math.PI / 180.0;
            double step = angle > 0.0 ? maxStepRad : -maxStepRad;
            double cos = Math.Cos(step);
            double sin = Math.Sin(step);
            outFx = (float)(cx * cos - cz * sin);
            outFz = (float)(cx * sin + cz * cos);
            return false;
        }
    }
}
