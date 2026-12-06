using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.SimIFace;

namespace SimsOnlineServerHost
{
    // Client side: one delay for every stream line, so everything a client shows runs the same time behind the server.
    //
    // The playout buffer (TransformPlayout) shows a moving object a hold behind its newest pose (playout.hold-ms, 120 ms
    // in the smoothing series). Every other line was applied when it arrived. A client then showed two times at once:
    // the car about 150 ms behind the server, and a Sim stepping into it or out of it about 45 ms behind
    // (two-lots-travel-stability series F, 2026-11-15: the identical 6.87 m boarding step 33 to 62 ms after the
    // server's while the ride ran 150 to 200 ms after it; motion 083932 and 083932-c2). At the get-out the buffer had
    // to bring the car to its newest pose at once so the Sim could be placed, a jump of up to a hold of travel
    // (motion 083709-c2: 10.11 m in one half-second window, 3.2 m of ride and the 6.87 m exit).
    //
    // Here the lines read from the ring wait the same hold before they are applied, in the order they arrived
    // (LineDelayQueue). Transforms of an object in motion still go to the playout buffer when they arrive, because it
    // needs them ahead of time to smooth them, and it shows them a hold later itself. So a pose and a line that
    // arrived together are shown together. A delayed line that has to follow the object (TransformPlayout.Barrier and
    // Defer) follows it up to the poses that had arrived when the line arrived, not to the newest one.
    //
    // playout.line-delay-ms sets the delay on its own; below 0 (the default) it is the playout hold, and 0 turns it
    // off while the hold stays on (the behaviour before this file). A delay shorter than the hold lets a placement
    // line pass a pose that arrived before it.
    //
    // Only the ring path waits here. A SACS_REPLAY sent over the bridge (tools, tests) is applied at once.
    internal static class LineDelay
    {
        private static readonly LineDelayQueue sQueue = new LineDelayQueue();
        // Object announcements spread over updates (AnnounceSpread.cs): playout.announce-budget objects an update, 0 (the
        // default) off; playout.announce-max-ms how long one may wait at most.
        private static readonly AnnounceSpread sSpread = new AnnounceSpread();
        private static readonly Dictionary<string, bool> sWalkersInBatch = new Dictionary<string, bool>();
        // Piece 7 (internal documentation; WorkBudget.cs, BaselineTxn.cs): the update's deferrable work in measured
        // ms, and the baselines that resume in the next update when they do not fit in this one. budget.on 0 (the
        // default): every due batch and announcement applies as before piece 7. budget.client-ms (10) the allowance,
        // budget.late-ms (150) the lateness past which a batch applies anyway (forced). The transactions run here, after
        // the announcements, in the budget's Baseline class; baseline.txn (ServerHostMain) decides whether the resync and
        // the rebuild's baseline are made as transactions at all.
        internal static readonly WorkBudget Budget = new WorkBudget();
        private static readonly BaselineTxnStore sTxns = new BaselineTxnStore();
        private static long sBatches, sLines, sOnArrival, sApplied, sErrors, sLateMaxMs, sStale, sUpdatesFull;
        private static readonly SessionLineSink sStaleSink = new SessionLineSink(ServerHostMain.RecordStaleGenerationLine);

        // Both stores belong to the presentation session (PresentationSession.cs): a reset drops what they hold, each
        // dropped line recorded under the reset-dropped skip site, as ResetPresentation records the walks' held lines.
        static LineDelay()
        {
            sQueue.Dropped = new SessionLineSink(ServerHostMain.RecordResetDroppedLine);
            sSpread.Dropped = new SessionLineSink(ServerHostMain.RecordResetDroppedLine);
            PresentationSession.Current.Register(sQueue);
            PresentationSession.Current.Register(sSpread);
            // Piece 7 part 3: a reset drops every baseline transaction (its lines to the reset-dropped record); a rebind
            // of an id rejects that id's transactions (one more binding hook beside the streamed set's).
            sTxns.Dropped = new SessionLineSink(ServerHostMain.RecordResetDroppedLine);
            sTxns.Session = PresentationSession.Current;
            sTxns.Finished = new TxnFinished(ServerHostMain.BaselineTxnFinished);
            PresentationSession.Current.Register(sTxns);
            PresentationSession.Current.OnRebound(sTxns.Name, new SessionRebound(sTxns.Rebound));
        }

        // The client's baseline transactions (piece 7 part 3), run oldest first each update.
        internal static BaselineTxnStore Baselines
        {
            get { return sTxns; }
        }

        // The budget's tunables, read once an update.
        private static void ReadBudget()
        {
            Budget.On = Tunables.Get("budget.on", 0.0) > 0.0;
            Budget.AllowanceMs = Tunables.Get("budget.client-ms", 10.0);
            Budget.LateMs = Tunables.Get("budget.late-ms", 150.0);
        }

        private static double SinceMs(long beganUs)
        {
            long us = ServerHostMain.LedgerNowUs - beganUs;
            return us > 0L ? us / 1000.0 : 0.0;
        }

        // Applies lines through apply and returns the measured ms; the ledger charges the lines to workClass.
        private static double ApplyTimed(Converter<string[], string> apply, string[] lines, string workClass)
        {
            long began = ServerHostMain.LedgerNowUs;
            string before = ServerHostMain.LedgerLinesClass;
            ServerHostMain.LedgerLinesClass = workClass;
            try
            {
                apply(lines);
                sApplied += lines.Length;
            }
            catch (Exception)
            {
                sErrors++;
            }
            finally
            {
                ServerHostMain.LedgerLinesClass = before;
            }

            return SinceMs(began);
        }

        internal static double DelayMs
        {
            get
            {
                double own = Tunables.Get("playout.line-delay-ms", -1.0);
                // 200 ms by default since 2026-11-16 (TransformPlayout.HoldMs reads the same; 0 turns both off).
                return own >= 0.0 ? own : LineClock.Hold(Tunables.Get("playout.hold-ms", 200.0));
            }
        }

        private static long NowMs
        {
            get { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; }
        }

        // Lines just read from the ring. Returns them when there is no delay and nothing waits (apply now), otherwise
        // null: they wait. taken receives the lines the playout buffer took on arrival, for the received counts.
        internal static string[] Arrive(string[] lines, Converter<ulong, ObjectGuid> alias, Predicate<ulong> walking, List<string> taken)
        {
            double delay = DelayMs;
            if (lines == null || lines.Length == 0) return lines;
            if (delay <= 0.0 && sQueue.Waiting == 0)
            {
                sQueue.ObserveDirect(lines);
                return lines;
            }

            long now = NowMs;
            // When the batch counts as having arrived: now, or with playout.stamped the server's stamp plus the clocks'
            // offset (LineClock), so a batch that was slow on the way is not shown late.
            long at = LineClock.Effective(now);
            sWalkersInBatch.Clear();
            List<string> keep = new List<string>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                bool took = false;
                try
                {
                    string kind = LineDelayQueue.Field(line, 1);
                    string obj = LineDelayQueue.Field(line, 2);
                    if (kind == "Ck")
                    {
                        // The server's clock line: read here, when it arrives. With the stamps in use the lines before
                        // it are their own batch, due by the stamp they followed.
                        if (LineClock.Stamped && keep.Count > 0)
                        {
                            sQueue.Add(keep.ToArray(), at, delay);
                            sBatches++;
                            sLines += keep.Count;
                            keep.Clear();
                        }

                        LineClock.Arrived(obj, LineDelayQueue.Field(line, 3), now);
                        at = LineClock.Effective(now);
                        took = true;
                    }
                    else if (kind == "Rs" && obj != null)
                    {
                        sWalkersInBatch[obj] = true;
                    }
                    else if (obj != null && PresentationModules.ArrivalHandlerFor(kind) != null)
                    {
                        // A module that plays the kind back itself a hold later (RegisterArrival: the record of a walk).
                        string clean = WireNumbers.Clean(line);
                        took = PresentationModules.ArrivalHandlerFor(kind)(clean.Split('|'), at);
                        if (took)
                        {
                            MotionWatch.NoteApplied(clean);
                        }
                    }
                    else if (obj != null && kind == "Ob" && LineDelayQueue.Field(line, 3) == "SetTransform:m"
                        && !sQueue.WalkPending(obj) && !sWalkersInBatch.ContainsKey(obj))
                    {
                        // A Sim whose walk line still waits is about to walk: its transform is left to the walk.
                        string clean = WireNumbers.Clean(line);
                        took = TransformPlayout.TakeOnArrival(clean.Split('|'), alias, walking);
                        if (took)
                        {
                            MotionWatch.NoteApplied(clean);
                        }
                    }
                }
                catch (Exception)
                {
                    sErrors++;
                    took = false;
                }

                if (took)
                {
                    sOnArrival++;
                    if (taken != null)
                    {
                        taken.Add(line);
                    }
                }
                else
                {
                    keep.Add(line);
                }
            }

            if (keep.Count > 0)
            {
                sQueue.Add(keep.ToArray(), at, delay);
                sBatches++;
                sLines += keep.Count;
            }

            return null;
        }

        internal static void ObserveBridgeFrame(string[] lines)
        {
            sQueue.ObserveDirect(lines);
        }

        // Applies every batch whose time has come, oldest first. With budget.on (piece 7 part 1) the head batch is priced
        // (Peek) and taken whole only while the update's allowance lasts: the first always, one past budget.late-ms
        // forced; the tail waits, so batches keep their order. Then the announcements by predicted cost, then the
        // baseline transactions' next steps. With it off, every due batch and the count share as before piece 7.
        // Either way one update applies due batches for LineDelayQueue.UpdateApplyMs at most (updates_full in the report
        // counts the updates that left a tail): the ring is read and the bridge answered between two shares of a backlog.
        internal static void ApplyDue(Converter<string[], string> apply)
        {
            // Sim aliases a reset removed and the rest of the table did not bring back within the settle time
            // (PresentationSession.AliasSettleMs): their bindings move now. Here because this runs every drain.
            if (PresentationSession.Current.Suspended > 0)
            {
                PresentationSession.Current.Settle(ServerHostMain.AliasClockMs);
            }

            ReadBudget();
            Budget.Begin();
            if (apply == null)
            {
                return;
            }

            long now = NowMs;
            if (sQueue.Waiting == 0 && sSpread.Held == 0)
            {
                RunBaselines(now);
                return;
            }

            bool on = Budget.On;
            FrameLedger costs = ServerHostMain.Ledger;
            int budget = (int)Tunables.Get("playout.announce-budget", 0.0);
            double spent = 0.0;
            for (int n = 0; n < 512; n++)
            {
                // One update's share of a backlog (LineDelayQueue.UpdateFull): the rest waits, in order.
                if (LineDelayQueue.UpdateFull(spent) && sQueue.Peek(now) != null)
                {
                    sUpdatesFull++;
                    break;
                }

                double predicted = 0.0;
                if (on)
                {
                    LineDelayQueue.Batch head = sQueue.Peek(now);
                    if (head == null)
                    {
                        break;
                    }

                    predicted = WorkBudget.PredictMs(head.Lines, costs);
                    if (!Budget.Next(WorkBudget.Due, predicted, now - head.DueMs > Budget.LateMs))
                    {
                        break; // the tail waits for the next update
                    }
                }

                LineDelayQueue.Batch batch = sQueue.Next(now);
                if (batch == null)
                {
                    break;
                }

                // A batch queued before the last presentation reset never applies: its ids resolve now, so it would
                // land on the aliases and drivers the reset rebuilt. Checked before the spread, so none of its
                // announcements is held into the new session either.
                if (!PresentationSession.Current.Admit(sQueue.Name, batch.Generation, batch.Lines, sStaleSink))
                {
                    sStale += batch.Lines == null ? 0 : batch.Lines.Length;
                    if (on)
                    {
                        Budget.Spent(WorkBudget.Due, 0.0);
                    }

                    continue;
                }

                if (!on && (sQueue.Waiting >= 16 || now - batch.DueMs > 500L))
                {
                    sQueue.CoalesceBacklogLines(batch, now);
                }

                // With the budget on the spread holds announcements even when announce-budget is 0 (time only).
                if (budget > 0 || on)
                {
                    batch.Lines = sSpread.Take(batch.Lines, now);
                }
                else if (sSpread.Held > 0)
                {
                    string[] held = sSpread.ReleaseAll();
                    string[] both = new string[held.Length + batch.Lines.Length];
                    held.CopyTo(both, 0);
                    batch.Lines.CopyTo(both, held.Length);
                    batch.Lines = both;
                }

                if (batch.Lines.Length == 0)
                {
                    if (on)
                    {
                        Budget.Spent(WorkBudget.Due, 0.0);
                    }

                    continue;
                }

                if (now - batch.DueMs > sLateMaxMs)
                {
                    sLateMaxMs = now - batch.DueMs;
                }

                TransformPlayout.BeginDelayed(batch.ArrivedMs);
                double ms;
                try
                {
                    ms = ApplyTimed(apply, batch.Lines, FrameLedger.DrainLines);
                }
                finally
                {
                    TransformPlayout.EndDelayed();
                }

                spent += ms;
                if (on)
                {
                    Budget.Spent(WorkBudget.Due, ms);
                }
            }

            if (sSpread.Held > 0)
            {
                long maxAge = (long)Tunables.Get("playout.announce-max-ms", 400.0);
                string[] share = on
                    ? sSpread.Release(Budget, budget, now, maxAge, costs)
                    : budget > 0 ? sSpread.Release(budget, now, maxAge) : sSpread.ReleaseAll();
                if (share.Length > 0)
                {
                    double ms = ApplyTimed(apply, share, FrameLedger.Announce);
                    if (on)
                    {
                        Budget.Spent(WorkBudget.Announce, ms);
                    }
                }
            }

            RunBaselines(now);
        }

        // The baseline transactions' share of this update (WorkBudget's Baseline class; all of it with the budget off).
        private static void RunBaselines(long now)
        {
            if (sTxns.Waiting == 0)
            {
                return;
            }

            try
            {
                sTxns.Run(Budget.On ? Budget : null, ServerHostMain.TxnHost, now);
            }
            catch (Exception)
            {
                sErrors++;
            }
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "line_delay_ms:" + DelayMs.ToString("F0", c) + "/waiting:" + sQueue.Waiting.ToString(c) + "/batches:" + sBatches.ToString(c)
                + "/lines:" + sLines.ToString(c) + "/on_arrival:" + sOnArrival.ToString(c) + "/applied:" + sApplied.ToString(c)
                + "/late_max_ms:" + sLateMaxMs.ToString(c) + "/errors:" + sErrors.ToString(c) + "/stale:" + sStale.ToString(c) + "/updates_full:" + sUpdatesFull.ToString(c) + "/announce:" + sSpread.Report()
                + "/" + LineClock.Report();
        }
    }
}
