// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System.Collections.Generic;

namespace SimsOnlineServerHost
{
    // Client side: the shell's half of piece 2 (internal documentation, "bounded native-task recovery"). It owns
    // the one CopyRecovery and applies its answers to the route hold's store (ServerHostMain.sRouteHeldLines), so the
    // decisions can be tested without the game; ServerHostMain and the presentation module (Walks, through
    // PresentationApi) only call it.
    //
    // Why the shell owns it and not the module: CopyRecovery, PresentationSession and the held lines are the shell's
    // (internal types the module cannot name), and a presentation reset reaches the shell's session first. A module
    // reload resets the shell's presentation as well, so the records are retired the same way; it never loses a run,
    // because Attachments.Start refuses a reload while any route task is alive.
    //
    // Counting: a reset counts the live runs of this CopyRecovery into the session's retiredNative, once (a retired
    // record leaves the live list). RouteAttachmentOrder's runs are not counted: its ledger lives in the module and
    // keeps a run across resets, so counting it would count the same task again at every reset.
    // Unit tests: DedicatedServer.Tests/CopyRecoveryHostTests.cs.
    internal sealed class CopyRecoveryHost
    {
        internal const string OwnerName = "copyRecovery";

        private readonly CopyRecovery mRecovery = new CopyRecovery();
        private readonly PresentationSession mSession;
        private readonly SessionLineSink mSuperseded;
        private readonly CopyHoldFence mHoldFence;
        private readonly CopyFenceClockOn mFenceClockOn;
        // The last BeforeHold note's decision per watched Sim: a hold that decides the same again is not noted again.
        private readonly Dictionary<ulong, string> mHoldNoted = new Dictionary<ulong, string>();

        // session: the presentation session to retire with (the client's, or a test's). superseded: where lines the
        // collapse drops go (the skip record, site 7963).
        internal CopyRecoveryHost(PresentationSession session, SessionLineSink superseded)
            : this(session, superseded, null)
        {
        }

        // holdFence: the module's attachment-side hold cause for a copy (PresentationModules.HoldFence): the pending
        // fence's id while the copy's lines wait behind it with no walk run, else null. Null: no fence clock.
        internal CopyRecoveryHost(PresentationSession session, SessionLineSink superseded, CopyHoldFence holdFence)
            : this(session, superseded, holdFence, null)
        {
        }

        // fenceClockOn: the switch, read at every use (the client's: walk.recovery-fence-clock, default off). Off, the
        // fence query is never made and the host is exactly one built without holdFence. Null: on.
        internal CopyRecoveryHost(PresentationSession session, SessionLineSink superseded, CopyHoldFence holdFence, CopyFenceClockOn fenceClockOn)
        {
            mSession = session;
            mSuperseded = superseded;
            mHoldFence = holdFence;
            mFenceClockOn = fenceClockOn;
            if (session != null)
            {
                session.Register(new SessionOwner(OwnerName, new SessionDrop(Drop)));
            }
        }

        internal CopyRecovery Recovery
        {
            get { return mRecovery; }
        }

        // Report-only notes for watched Sims (the motion watch): the fence clock's start, id change, stuck and end, and
        // each BeforeHold decision. Nothing the host or the recovery decides reads them.
        internal void Watch(CopyWatched watched, CopyNote note)
        {
            mRecovery.Watch(watched, note);
        }

        // Whether the fence clock is on now.
        internal bool FenceClockOn
        {
            get
            {
                if (mFenceClockOn == null)
                {
                    return true;
                }

                try
                {
                    return mFenceClockOn();
                }
                catch (System.Exception)
                {
                    return false;
                }
            }
        }

        // A presentation reset: records with runs out retire under the old generation (a late return confirms them and
        // applies nothing), and their runs go into retiredNative. Returns the records the session ended.
        private int Drop(int newGeneration)
        {
            int runs = mRecovery.LiveRuns;
            int records = mRecovery.Drop(newGeneration);
            mHoldNoted.Clear();
            if (mSession != null)
            {
                mSession.NoteRetiredNative(runs);
            }

            return records;
        }

        // The copy waits for the stop it was asked for, or for a return that may never come: its held work collapses.
        internal bool Waits(ulong sim)
        {
            // A copy held by an attachment fence never collapses: its clock reports it (Stuck, fence-<id>) and nothing more.
            // Collapsing a stuck fence's backlog dropped the states the car get-out still needed, and the client's game
            // cancelled the copy's walks at the get-out spot in every ride (rides rig-269..276 vs the A/B rides 277..284,
            // 2026-11-18). Collapse stays for walks the recovery asked to stop.
            if (mRecovery.FenceOf(sim) != null)
            {
                return false;
            }

            CopyRecoveryState state = mRecovery.StateOf(sim);
            return state == CopyRecoveryState.StopRequested || state == CopyRecoveryState.Stuck || state == CopyRecoveryState.Faulted;
        }

        // HoldForRoute, before it appends a line: the backlog of a copy that waits is collapsed in place. Collapsing
        // before the append keeps the new line last, which the slot coordinator's admission check reads
        // (RouteSlotReplay.Hold). Returns how many lines the collapse dropped.
        internal int BeforeHold(ulong sim, List<string> held)
        {
            return BeforeHold(sim, held, long.MinValue);
        }

        // The same, and first the hold's cause: a copy with nothing under way whose hold comes from an attachment fence
        // (no walk run) starts its fence clock now (CopyRecovery.NoteFence). nowMs long.MinValue: no fence check.
        internal int BeforeHold(ulong sim, List<string> held, long nowMs)
        {
            if (nowMs != long.MinValue && mRecovery.WantsFence(sim))
            {
                string fence = HoldFence(sim);
                if (fence != null)
                {
                    mRecovery.NoteFence(sim, fence, nowMs);
                }
            }

            if (held == null || held.Count == 0 || !Waits(sim))
            {
                if (mRecovery.Noting(sim))
                {
                    NoteHold(sim, held, 0);
                }

                return 0;
            }

            int dropped = CollapseInPlace(sim, held);
            if (mRecovery.Noting(sim))
            {
                NoteHold(sim, held, dropped);
            }

            return dropped;
        }

        // "hold: collapsed N of M" for every collapse; "hold: kept" once per change of (state, waits, fence), so a long
        // hold of the same decision does not fill the watch.
        private void NoteHold(ulong sim, List<string> held, int dropped)
        {
            string fence = mRecovery.FenceOf(sim);
            string decision = mRecovery.StateOf(sim).ToString() + "/waits " + (Waits(sim) ? "1" : "0") + "/fence " + (fence ?? "-");
            string last;
            if (dropped == 0 && mHoldNoted.TryGetValue(sim, out last) && last == decision)
            {
                return;
            }

            mHoldNoted[sim] = decision;
            int count = held == null ? 0 : held.Count;
            mRecovery.Say(sim, "hold " + (dropped > 0 ? "collapsed " + dropped.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of "
                + (count + dropped).ToString(System.Globalization.CultureInfo.InvariantCulture) : "kept " + count.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + " lines: recovery " + decision + ", clock " + (FenceClockOn ? "on" : "off"));
        }

        // HoldForRoute, after it appended (or refused) a line: the held count, for the report.
        internal void AfterHold(ulong sim, int heldCount)
        {
            mRecovery.NoteHeld(sim, heldCount);
        }

        // The same, with the line it appended: a line of a kind the collapse does not know, held while the copy waits,
        // is counted by kind (CopyRecovery.UnknownKinds; it stays kept).
        internal void AfterHold(ulong sim, int heldCount, string line)
        {
            if (line != null && Waits(sim))
            {
                mRecovery.NoteWaitingLine(line);
            }

            mRecovery.NoteHeld(sim, heldCount);
        }

        // Piece 4's rung 3 (CopyRecovery.ReconcileStop): true when the copy's walk stop is asked (or already was).
        internal bool ReconcileStop(ulong sim, long nowMs)
        {
            return mRecovery.ReconcileStop(sim, nowMs);
        }

        // The rebaseline's release: the whole backlog is collapsed first, whatever the state now (lines held while the
        // walk still ran are superseded the same way), then the caller releases what is left in its kept order.
        internal int BeforeRelease(ulong sim, List<string> held)
        {
            if (held == null || held.Count == 0)
            {
                return 0;
            }

            return CollapseInPlace(sim, held);
        }

        // The runner's finally reported its task. lastRun: the module's ledger (RouteAttachmentOrder.Finish) says no
        // other run of this Sim is out, so the walk's held lines go now. True when they go collapsed: the return
        // confirmed a walk that was asked to stop (or faulted), the first step of its rebaseline. It is done here, at
        // the return, so a line that arrives after the walk ended cannot pass the ones held behind it; the placement
        // and RebaselineApplied follow at the next update (Update asks for Rebaseline until then). A retired run
        // (a reset came in between) applies nothing of its old record; lines held since the reset belong to the new
        // session and go as they always did, uncollapsed.
        internal bool ReleaseCollapsed(ulong sim, ulong taskId, bool lastRun, long nowMs)
        {
            CopyRecoveryReturn returned = mRecovery.RunnerReturned(sim, taskId, nowMs);
            return lastRun && returned == CopyRecoveryReturn.Confirmed;
        }

        // A released or dropped backlog holds nothing for this Sim now.
        internal void Released(ulong sim)
        {
            mRecovery.NoteHeld(sim, 0);
        }

        // Piece 5's rebuild: the old instance's held lines are dropped (each to dropped: skip 7964 rebuild; the work
        // was queued for the old binding and is never applied to the new Sim), then its record is retired alone
        // (CopyRecovery.RetireOne). Returns the native runs still out: the old instance stays alive, hidden, until they
        // return. droppedLines: how many held lines went.
        internal int DropHeld(ulong sim, List<string> held, SessionLineSink dropped)
        {
            int n = 0;
            if (held != null)
            {
                for (int i = 0; i < held.Count; i++)
                {
                    if (dropped != null)
                    {
                        dropped(held[i]);
                    }

                    n++;
                }

                held.Clear();
            }

            mRecovery.NoteHeld(sim, 0);
            return n;
        }

        internal int RetireOne(ulong sim)
        {
            mHoldNoted.Remove(sim);
            return mRecovery.RetireOne(sim);
        }

        // Runs of a retired copy still out (0: its task returned; an old instance may be destroyed now).
        internal int RetiredRunsFor(ulong sim)
        {
            return mRecovery.RetiredRunsFor(sim);
        }

        // Once per update for each Sim with a record: a fence-held copy's cause is read again first (null: the fence
        // cleared, or a walk or fault took the hold, and the record is Idle again; the lines release through the
        // coordinator's own path, as always), then the clock moves.
        internal CopyRecoveryAction Update(ulong sim, long nowMs)
        {
            if (mRecovery.FenceOf(sim) != null)
            {
                mRecovery.NoteFence(sim, HoldFence(sim), nowMs);
            }

            return mRecovery.Update(sim, nowMs);
        }

        // "fence" when the copy's hold comes from an attachment fence now (asked of the module), else "".
        internal string HoldCause(ulong sim)
        {
            return HoldFence(sim) != null ? "fence" : string.Empty;
        }

        private string HoldFence(ulong sim)
        {
            if (mHoldFence == null || !FenceClockOn)
            {
                return null;
            }

            try
            {
                return mHoldFence(sim);
            }
            catch (System.Exception)
            {
                return null;
            }
        }

        private int CollapseInPlace(ulong sim, List<string> held)
        {
            int before = held.Count;
            List<string> kept = mRecovery.CollapseHeld(sim, held, mSuperseded);
            if (kept.Count == before)
            {
                return 0;
            }

            held.Clear();
            held.AddRange(kept);
            return before - kept.Count;
        }
    }
}
