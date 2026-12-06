using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// BaselineTxn (piece 7, part 3): a baseline as ordered steps that resume next update when the budget is spent, wait
/// on one typed dependency each (faulting at its limit), are rejected when stale, and are dropped by a reset.
/// </summary>
internal static partial class Program
{
    private sealed class TxnFakeHost : ITxnHost
    {
        internal readonly Dictionary<string, bool> Missing = new Dictionary<string, bool>();
        internal readonly List<string> Applied = new List<string>();
        internal string FailLabel;

        internal static string Key(TxnNeeds needs, string key)
        {
            return needs + ":" + key;
        }

        public bool Holds(TxnNeeds needs, string key)
        {
            return !Missing.ContainsKey(Key(needs, key));
        }

        public bool Apply(BaselineTxn txn, TxnStep step, out double ms)
        {
            ms = step.PredictedMs;
            if (step.Label == FailLabel)
            {
                return false;
            }

            Applied.Add(txn.Owner + ":" + step.Label);
            return true;
        }
    }

    private static WorkBudget TxnBudget(double allowanceMs)
    {
        WorkBudget budget = new WorkBudget();
        budget.On = true;
        budget.AllowanceMs = allowanceMs;
        return budget;
    }

    // Test 10.
    [Test("BaselineTxn.StepsRunInOrderWithinTheBudgetAndResumeFromTheCursor")]
    private static void BaselineTxnStepsRunInOrderWithinTheBudgetAndResumeFromTheCursor()
    {
        TxnFakeHost host = new TxnFakeHost();
        BaselineTxnStore store = new BaselineTxnStore();
        BaselineTxn txn = new BaselineTxn("rebuild", 7uL, null)
            .Add("s1", new[] { "1|A|7" }, TxnNeeds.None, null, 4.0)
            .Add("s2", new[] { "2|B|7", "3|C|7" }, TxnNeeds.None, null, 4.0)
            .Add("s3", new[] { "4|D|7" }, TxnNeeds.None, null, 4.0)
            .Add("s4", null, TxnNeeds.None, null, 12.0);
        store.Add(txn);
        WorkBudget budget = TxnBudget(10.0);

        budget.Begin();
        Assert(store.Run(budget, host, 1000) == 2 && txn.Cursor == 2 && txn.State == TxnState.Running,
            "4 + 4 ms of 10: two steps; the third (4 ms) does not fit the 2 left.");
        budget.Begin();
        Assert(store.Run(budget, host, 1033) == 1 && txn.Cursor == 3, "Next update it resumes at the cursor; the 12 ms step waits.");
        Assert(txn.Outcome(1033) == "running.3.4", txn.Outcome(1033));
        budget.Begin();
        Assert(store.Run(budget, host, 1066) == 1 && txn.State == TxnState.Applied, "Alone at the start of an update, the 12 ms step runs whole.");
        Assert(string.Join(",", host.Applied) == "rebuild:s1,rebuild:s2,rebuild:s3,rebuild:s4", "In order, each once.");
        Assert(store.Waiting == 0 && store.Report(1066).StartsWith("waiting:0/applied:1/"), store.Report(1066));

        // A failing step faults the transaction; nothing after it applies.
        TxnFakeHost failing = new TxnFakeHost();
        failing.FailLabel = "b";
        BaselineTxn bad = new BaselineTxn("rebuild", 8uL, null).Add("a", null, TxnNeeds.None, null, 1).Add("b", null, TxnNeeds.None, null, 1)
            .Add("c", null, TxnNeeds.None, null, 1);
        Assert(bad.Step(failing, null, 0) == TxnState.Running && bad.Step(failing, null, 0) == TxnState.Faulted, "a applies, b fails.");
        Assert(bad.Outcome(0) == "faulted.step.b" && bad.Step(failing, null, 0) == TxnState.Faulted && failing.Applied.Count == 1,
            "Faulted stays faulted; c never applies.");
    }

    // Test 11.
    [Test("BaselineTxn.EachDependencyDefersWithItsTypeAndAgeAndFaultsAtItsLimit")]
    private static void BaselineTxnEachDependencyDefersWithItsTypeAndAgeAndFaultsAtItsLimit()
    {
        TxnNeeds[] all = { TxnNeeds.ObjectBound, TxnNeeds.DriverAcquired, TxnNeeds.ParentBound, TxnNeeds.NoNativeRun, TxnNeeds.NotRiding };
        long[] limits = { 2500, 5000, 5000, 20000, 20000 };
        for (int i = 0; i < all.Length; i++)
        {
            Assert(BaselineTxn.LimitMs(all[i]) == limits[i], all[i] + " limit.");
            TxnFakeHost host = new TxnFakeHost();
            host.Missing[TxnFakeHost.Key(all[i], "k")] = true;
            BaselineTxn txn = new BaselineTxn("t", 1uL, null).Add("only", null, all[i], "k", 1.0);
            Assert(txn.Step(host, null, 1000) == TxnState.Deferred && txn.WaitingOn == all[i] && txn.WaitingSinceMs == 1000, "Deferred on " + all[i]);
            Assert(txn.Step(host, null, 1000 + limits[i] - 1) == TxnState.Deferred, "Still waiting just under the limit.");
            Assert(txn.Outcome(1000 + limits[i] - 1) == "deferred." + BaselineTxn.NeedsName(all[i]) + "." + (limits[i] - 1),
                "The outcome names the dependency and its age: " + txn.Outcome(1000 + limits[i] - 1));
            Assert(txn.Step(host, null, 1000 + limits[i]) == TxnState.Faulted && txn.Reason == "limit." + BaselineTxn.NeedsName(all[i]),
                "Faulted at the limit.");
        }

        // A Current miss rejects at once.
        TxnFakeHost stale = new TxnFakeHost();
        stale.Missing[TxnFakeHost.Key(TxnNeeds.Current, "g")] = true;
        BaselineTxn group = new BaselineTxn("announce", 0uL, null).Add("g", new[] { "0|Z|1" }, TxnNeeds.Current, "g", 2.0);
        Assert(group.Step(stale, null, 0) == TxnState.Rejected && stale.Applied.Count == 0, "Current: rejected, never applied.");

        // A waiting transaction does not block another; it resumes when its dependency holds.
        TxnFakeHost shared = new TxnFakeHost();
        shared.Missing[TxnFakeHost.Key(TxnNeeds.ObjectBound, "late")] = true;
        BaselineTxnStore store = new BaselineTxnStore();
        List<string> finished = new List<string>();
        store.Finished = delegate(BaselineTxn done) { finished.Add(done.Owner + ":" + done.Outcome(0)); };
        BaselineTxn waits = new BaselineTxn("first", 1uL, null).Add("w", null, TxnNeeds.ObjectBound, "late", 1.0);
        BaselineTxn goes = new BaselineTxn("second", 2uL, null).Add("g", null, TxnNeeds.None, null, 1.0);
        store.Add(waits);
        store.Add(goes);
        WorkBudget budget = TxnBudget(10.0);
        budget.Begin();
        Assert(store.Run(budget, shared, 100) == 1 && waits.State == TxnState.Deferred && goes.State == TxnState.Applied,
            "The second runs while the first waits.");
        Assert(finished.Count == 1 && finished[0] == "second:applied" && store.Waiting == 1, "Only the finished one left the store.");
        shared.Missing.Clear();
        budget.Begin();
        Assert(store.Run(budget, shared, 600) == 1 && waits.State == TxnState.Applied && store.Waiting == 0, "Bound now: it runs.");
        Assert(store.Report(600).Contains("/deferrals:1/"), store.Report(600));
    }

    // Test 12.
    [Test("BaselineTxn.AResetDropsEveryTransactionAndARebindRejectsItsOwn")]
    private static void BaselineTxnAResetDropsEveryTransactionAndARebindRejectsItsOwn()
    {
        PresentationSession session = new PresentationSession();
        BaselineTxnStore store = new BaselineTxnStore();
        store.Session = session;
        List<string> dropped = new List<string>();
        store.Dropped = delegate(string line) { dropped.Add(line); };
        session.Register(store, store.Rebound);
        TxnFakeHost host = new TxnFakeHost();

        store.Add(new BaselineTxn("resync", 77uL, SessionStamp.Bind(session, 77uL)).Add("a", new[] { "1|A|77" }, TxnNeeds.None, null, 1)
            .Add("b", new[] { "2|B|77", "3|C|77" }, TxnNeeds.None, null, 1));
        store.Add(new BaselineTxn("resync", 78uL, SessionStamp.Bind(session, 78uL)).Add("a", new[] { "4|A|78" }, TxnNeeds.None, null, 1));
        Assert(store.Waiting == 2, "Two waiting.");
        session.Begin("reset");
        Assert(store.Waiting == 0 && dropped.Count == 4, "The reset dropped both, and their four lines went to the skip record.");

        // A rebind rejects that id's transactions, and records their remaining lines.
        dropped.Clear();
        BaselineTxn of77 = new BaselineTxn("resync", 77uL, SessionStamp.Bind(session, 77uL)).Add("a", new[] { "5|A|77" }, TxnNeeds.None, null, 1);
        BaselineTxn of78 = new BaselineTxn("resync", 78uL, SessionStamp.Bind(session, 78uL)).Add("a", new[] { "6|A|78" }, TxnNeeds.None, null, 1);
        store.Add(of77);
        store.Add(of78);
        session.Rebound(77);
        Assert(of77.State == TxnState.Rejected && of77.Reason == "rebound" && of78.State == TxnState.Pending, "Only 77's is rejected.");
        Assert(dropped.Count == 1 && dropped[0] == "5|A|77" && store.Waiting == 1, "Its line is recorded; it left the store.");

        // A transaction stamped before a reset that reaches the store anyway never applies a step.
        BaselineTxn old = new BaselineTxn("rebuild", 79uL, SessionStamp.Bind(session, 79uL)).Add("a", new[] { "7|A|79" }, TxnNeeds.None, null, 1);
        session.Begin("reset");
        dropped.Clear();
        store.Add(old);
        WorkBudget budget = TxnBudget(10.0);
        budget.Begin();
        Assert(store.Run(budget, host, 0) == 0 && old.State == TxnState.Rejected && old.Reason == "stale", "Stale: rejected.");
        Assert(host.Applied.Count == 0 && dropped.Count == 1 && dropped[0] == "7|A|79", "Nothing applied; the stale line is recorded.");
    }

    // Test 13.
    [Test("BaselineTxn.TheResyncOfACopyRidingABufferedCarWaitsForTheGetOut")]
    private static void BaselineTxnTheResyncOfACopyRidingABufferedCarWaitsForTheGetOut()
    {
        // rig-360: piece 4's resync of Pablo, in the taxi, queued 27 lines 261 ms before a paired client frame stall.
        const string pablo = "18031287978496800272";
        TxnFakeHost host = new TxnFakeHost();
        host.Missing[TxnFakeHost.Key(TxnNeeds.NotRiding, pablo)] = true;
        BaselineTxnStore store = new BaselineTxnStore();
        int repairsCharged = 0;
        store.Finished = delegate(BaselineTxn done)
        {
            if (done.Owner == "resync" && done.State == TxnState.Applied)
            {
                repairsCharged++; // piece 4's shared repair budget, charged when the resync applies
            }
        };
        BaselineTxn resync = new BaselineTxn("resync", 18031287978496800272uL, null)
            .Add("acquire", new[] { "1|Da|" + pablo }, TxnNeeds.NotRiding, pablo, 3.0)
            .Add("settings", new[] { "2|Ds|" + pablo }, TxnNeeds.DriverAcquired, "driver", 2.0)
            .Add("state", new[] { "3|E|" + pablo + "|Interrupted" }, TxnNeeds.None, null, 3.0);
        store.Add(resync);
        WorkBudget budget = TxnBudget(10.0);
        long now = 0;
        for (int i = 0; i < 30; i++) // a 1 s ride at 33 ms
        {
            budget.Begin();
            store.Run(budget, host, now);
            now += 33;
        }

        Assert(resync.State == TxnState.Deferred && resync.WaitingOn == TxnNeeds.NotRiding && host.Applied.Count == 0,
            "While the car's track has poses waiting, nothing of the resync applies.");
        Assert(repairsCharged == 0, "The repair budget is not charged while it waits.");

        host.Missing.Clear(); // the get-out: the carrier's track is dry
        budget.Begin();
        store.Run(budget, host, now);
        Assert(resync.State == TxnState.Applied && string.Join(",", host.Applied) == "resync:acquire,resync:settings,resync:state",
            "After the get-out the resync runs whole, in order.");
        Assert(repairsCharged == 1, "Charged once, when it applied.");
        budget.Begin();
        store.Run(budget, host, now + 33);
        Assert(repairsCharged == 1 && host.Applied.Count == 3, "Never twice.");

        // Past 20 s riding it faults (the ladder hears Faulted).
        BaselineTxn longRide = new BaselineTxn("resync", 1uL, null).Add("acquire", null, TxnNeeds.NotRiding, "x", 1.0);
        TxnFakeHost riding = new TxnFakeHost();
        riding.Missing[TxnFakeHost.Key(TxnNeeds.NotRiding, "x")] = true;
        longRide.Step(riding, null, 0);
        Assert(longRide.Step(riding, null, 19999) == TxnState.Deferred && longRide.Step(riding, null, 20000) == TxnState.Faulted,
            "NotRiding's limit is 20 s.");
    }
}
