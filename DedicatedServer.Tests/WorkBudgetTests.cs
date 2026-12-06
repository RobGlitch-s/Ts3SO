using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// WorkBudget (piece 7, part 1): an update's deferrable work paid in ms. Due delayed batches in order while the budget
/// lasts (the first always, the late ones forced), announcements by predicted cost, and with the budget off exactly the
/// drain before piece 7. The drain helpers here are the loop shape LineDelay.ApplyDue takes (lane C).
/// </summary>
internal static partial class Program
{
    private const string WbObjA = "150476533089797085601";
    private const string WbObjB = "150476533089783513762";
    private const string WbObjC = "150476533089783513999";
    private const string WbSim = "18031287978496800272";

    // LineDelay.ApplyDue before piece 7: every due batch, the spread's Take when the count is on, then the count share.
    private static List<string> WbDrainToday(LineDelayQueue queue, AnnounceSpread spread, long now, int count, long maxAgeMs)
    {
        List<string> applied = new List<string>();
        for (int n = 0; n < 512; n++)
        {
            LineDelayQueue.Batch batch = queue.Next(now);
            if (batch == null)
            {
                break;
            }

            string[] lines = count > 0 ? spread.Take(batch.Lines, now) : batch.Lines;
            applied.AddRange(lines);
        }

        if (spread.Held > 0)
        {
            applied.AddRange(count > 0 ? spread.Release(count, now, maxAgeMs) : spread.ReleaseAll());
        }

        return applied;
    }

    // The budgeted drain: price the head batch (Peek), ask the budget, take it whole or stop; then the announcements by
    // cost. With the budget off this must equal WbDrainToday line for line.
    private static List<string> WbDrainBudgeted(LineDelayQueue queue, AnnounceSpread spread, WorkBudget budget, FrameLedger costs,
        long now, int count, long maxAgeMs, List<string> forcedBatches)
    {
        List<string> applied = new List<string>();
        budget.Begin();
        for (int n = 0; n < 512; n++)
        {
            LineDelayQueue.Batch head = queue.Peek(now);
            if (head == null)
            {
                break;
            }

            double cost = WorkBudget.PredictMs(head.Lines, costs);
            bool late = now - head.DueMs > budget.LateMs;
            if (!budget.Next(WorkBudget.Due, cost, late))
            {
                break;
            }

            LineDelayQueue.Batch batch = queue.Next(now);
            Assert(ReferenceEquals(batch, head), "Next takes the batch Peek priced.");
            if (late && forcedBatches != null)
            {
                forcedBatches.Add(batch.Lines[0]);
            }

            string[] lines = count > 0 || budget.On ? spread.Take(batch.Lines, now) : batch.Lines;
            applied.AddRange(lines);
            budget.Spent(WorkBudget.Due, cost); // the fake clock: what it cost is what was predicted
        }

        if (spread.Held > 0)
        {
            string[] share = count > 0 || budget.On ? spread.Release(budget, count, now, maxAgeMs, costs) : spread.ReleaseAll();
            budget.Spent(WorkBudget.Announce, WorkBudget.PredictMs(share, costs));
            applied.AddRange(share);
        }

        return applied;
    }

    private static string[] WbZLines(string tag, int count)
    {
        string[] lines = new string[count];
        for (int i = 0; i < count; i++)
        {
            lines[i] = (i + 1) + "|Z|" + tag + "|" + i; // sequenced: not an announcement; 2 ms each by the seed
        }

        return lines;
    }

    // Test 4.
    [Test("WorkBudget.DueBatchesApplyInOrderWhileTheBudgetLasts")]
    private static void WorkBudgetDueBatchesApplyInOrderWhileTheBudgetLasts()
    {
        LineDelayQueue queue = new LineDelayQueue();
        AnnounceSpread spread = new AnnounceSpread();
        WorkBudget budget = new WorkBudget();
        budget.On = true;
        budget.AllowanceMs = 10.0;
        queue.Add(WbZLines("b1", 3), 1000, 100); // 6 ms
        queue.Add(WbZLines("b2", 3), 1001, 100); // 6 ms
        queue.Add(WbZLines("b3", 1), 1002, 100); // 2 ms
        queue.Add(WbZLines("b4", 8), 1003, 100); // 16 ms
        Assert(queue.Peek(1099) == null, "Nothing is due before its time.");

        List<string> first = WbDrainBudgeted(queue, spread, budget, null, 1110, 0, 400, null);
        Assert(first.Count == 3 && first[0].Contains("|b1|"), "The first due batch always applies; 6 ms of 10.");
        Assert(queue.Waiting == 3 && budget.Waited(WorkBudget.Due) == 1,
            "b2 (6 ms) does not fit the 4 ms left, and b3 behind it waits too: only the tail waits, in order.");

        List<string> second = WbDrainBudgeted(queue, spread, budget, null, 1140, 0, 400, null);
        Assert(second.Count == 4 && second[0].Contains("|b2|") && second[3].Contains("|b3|"), "Next update: b2, then b3 (2 ms fits).");
        Assert(queue.Waiting == 1, "b4 (16 ms) waits.");

        List<string> third = WbDrainBudgeted(queue, spread, budget, null, 1150, 0, 400, null);
        Assert(third.Count == 8, "Alone at the head, b4 applies whole although it is over the allowance: a batch never splits.");
        Assert(budget.Forced(WorkBudget.Due) == 0, "Nothing was forced yet.");

        // A batch past late-ms applies even with the budget spent.
        queue.Add(WbZLines("c1", 5), 2000, 0); // 10 ms
        queue.Add(WbZLines("c2", 1), 2000, 0); // 2 ms, due 2000
        List<string> forced = new List<string>();
        List<string> late = WbDrainBudgeted(queue, spread, budget, null, 2151, 0, 400, forced);
        Assert(late.Count == 6 && forced.Count == 2, "Both are 151 ms past due: both apply, counted forced.");
        Assert(budget.Forced(WorkBudget.Due) == 2, "Two forced.");

        // The order of batches holds across every update.
        Assert(budget.Report().StartsWith("on:1/ms:10.0/late:150/updates:4/ran:"), budget.Report());
    }

    // Test 5.
    [Test("WorkBudget.AnnouncementsReleaseByCost")]
    private static void WorkBudgetAnnouncementsReleaseByCost()
    {
        WorkBudget budget = new WorkBudget();
        budget.On = true;
        budget.AllowanceMs = 10.0;
        AnnounceSpread spread = new AnnounceSpread();
        // Two 5 ms groups (2 x Z + 10 x Wd) and a 30 ms group (15 x Z), held in that order.
        List<string> batch = new List<string>();
        foreach (string obj in new[] { WbObjA, WbObjB })
        {
            batch.Add("0|Z|" + obj);
            batch.Add("0|Z|" + obj);
            for (int i = 0; i < 10; i++)
            {
                batch.Add("0|Wd|" + obj + "|k" + i + ":f|1");
            }
        }

        for (int i = 0; i < 15; i++)
        {
            batch.Add("0|Z|" + WbObjC);
        }

        spread.Take(batch.ToArray(), 1000);
        Assert(spread.Held == 3 && spread.OldestCostMs(null) == 5.0, "Three groups held; the oldest costs 5 ms.");

        budget.Begin();
        string[] first = spread.Release(budget, 0, 1010, 400, null);
        Assert(first.Length == 24 && spread.Held == 1, "Both 5 ms groups fit the 10 ms; the 30 ms group waits.");
        budget.Spent(WorkBudget.Announce, 10.0);

        budget.Begin();
        string[] second = spread.Release(budget, 0, 1043, 400, null);
        Assert(second.Length == 15 && spread.Held == 0, "Next update it is the first: at least one group goes each update.");
        budget.Spent(WorkBudget.Announce, 30.0);
        Assert(spread.Report().Contains("cost_waits:1"), spread.Report());

        // The age limit forces, budget or not.
        spread.Take(new[] { "0|Z|" + WbObjA }, 2000);
        spread.Take(new[] { "0|Z|" + WbObjB }, 2001);
        budget.Begin();
        Assert(budget.Next(WorkBudget.Announce, 10.0, false), "Something else used the whole allowance.");
        string[] aged = spread.Release(budget, 0, 2400, 400, null);
        Assert(aged.Length == 1 && aged[0] == "0|Z|" + WbObjA && spread.Held == 1, "Held 400 ms: forced; the other still waits.");
        Assert(budget.Forced(WorkBudget.Announce) == 1, "Counted forced.");

        // A line that names a held group pulls it, in or out of the budget.
        string[] now = spread.Take(new[] { "9|Pl|" + WbObjB + "|" + WbSim + "|1|2" }, 2402);
        Assert(now.Length == 2 && now[0] == "0|Z|" + WbObjB && now[1].StartsWith("9|Pl|"), "Pulled ahead of the line that names it.");

        // announce-budget stays an upper count.
        spread.Take(new[] { "0|Wd|" + WbObjA + "|a:f|1", "0|Wd|" + WbObjB + "|a:f|1" }, 3000);
        budget.Begin();
        Assert(spread.Release(budget, 1, 3010, 400, null).Length == 1 && spread.Held == 1, "A count of 1 caps a cheap update.");
    }

    // Test 6.
    [Test("WorkBudget.OffEqualsTheDrainBeforePieceSeven")]
    private static void WorkBudgetOffEqualsTheDrainBeforePieceSeven()
    {
        // A recorded-shaped sequence: announcements, a line that pulls one, transforms, an Rs, a late arrival.
        string[][] batches =
        {
            new[] { "0|O|" + WbObjA + "|Sims3.Gameplay.Objects.Lamp|1|2|3", "0|Z|" + WbObjA, "0|An|" + WbObjA + "|p|1|2|3|1", "0|Z|" + WbObjB },
            new[] { "12|Rs|" + WbSim + "|1|2|3", "13|Pz|" + WbSim + "|1.5|2.5" },
            new[] { "14|Pl|" + WbObjA + "|" + WbSim + "|1|2", "0|Wd|" + WbObjC + "|ObjectSetOpacity:f|1" },
            WbZLines("bulk", 12),
            new[] { "0|Ob|" + WbObjC + "|SetParent:" + WbObjB, "15|Pz|" + WbSim + "|2|3" },
        };
        long[] arrivals = { 1000, 1010, 1040, 1041, 1300 };
        long[] updates = { 1100, 1133, 1166, 1200, 1233, 1400, 1450, 1800 };
        foreach (int count in new[] { 0, 2 })
        {
            LineDelayQueue todayQueue = new LineDelayQueue();
            LineDelayQueue budgetQueue = new LineDelayQueue();
            AnnounceSpread todaySpread = new AnnounceSpread();
            AnnounceSpread budgetSpread = new AnnounceSpread();
            WorkBudget off = new WorkBudget();
            off.AllowanceMs = 0.001; // off: the allowance must not matter
            List<string> today = new List<string>();
            List<string> budgeted = new List<string>();
            int next = 0;
            for (int u = 0; u < updates.Length; u++)
            {
                while (next < batches.Length && arrivals[next] <= updates[u])
                {
                    todayQueue.Add(batches[next], arrivals[next], 100);
                    budgetQueue.Add(batches[next], arrivals[next], 100);
                    next++;
                }

                today.AddRange(WbDrainToday(todayQueue, todaySpread, updates[u], count, 400));
                budgeted.AddRange(WbDrainBudgeted(budgetQueue, budgetSpread, off, null, updates[u], count, 400, null));
            }

            Assert(today.Count > 0 && today.Count == budgeted.Count, "Same number of lines with count " + count + ".");
            for (int i = 0; i < today.Count; i++)
            {
                Assert(today[i] == budgeted[i], "Line " + i + " equals today's with count " + count + ": " + today[i] + " / " + budgeted[i]);
            }

            Assert(off.Waited(WorkBudget.Due) == 0 && off.Forced(WorkBudget.Due) == 0, "Off: nothing waits, nothing is forced.");
        }
    }
}
