using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// RingHoldScope: while a lifecycle control waits to be applied over the bridge, only its own object's stream lines
/// wait in the ring hold (and what must follow them). Run 20261205-122043, dj-booth: the spawn of a Sim 140 m away held
/// a walking Sim's lines for a second on every client.
/// </summary>
internal static partial class Program
{
    private const ulong HoldNewSim = 18031288064660375504uL;
    private const ulong HoldNewSimDescription = 11539349196842798640uL;
    private const ulong HoldWalker = 18031287978496800304uL;
    private const ulong HoldOther = 7787005355806545600uL;

    [Test("RingHoldScope.AnObjectsOwnLinesWaitBehindItsControlAndOtherSimsLinesPass")]
    private static void RingHoldScopeOwnLinesWaitOthersPass()
    {
        RingHoldScope scope = new();
        Assert(scope.Empty && !scope.Holds("1|Pz|" + HoldWalker + "|1|2|3|0|0|1"), "Nothing waits: every line passes.");
        Assert(!scope.Concerns(new[] { HoldNewSim, HoldNewSimDescription }), "No held line concerns a Sim not seen yet.");
        scope.Control(new[] { HoldNewSim, HoldNewSimDescription });

        Assert(!scope.Holds("2|Pz|" + HoldWalker + "|1128.4|45.9|988.0|0.34|0|0.94"), "Another Sim's walk passes a waiting spawn.");
        Assert(!scope.Holds("3|Ck|63932032183568|226701"), "The clock line passes.");
        Assert(!scope.Holds("4|Ob|" + HoldOther + "|SetTransform:m|1~0~0~0~1.192093E-07~1~0~0~0~0~1~0~1208.2406~45.88~1099.875"),
            "A transform's numbers are not ids.");
        Assert(scope.Holds("5|Ob|" + HoldNewSim + "|SetPosition:v|1000.47~42.93~1063.0"), "The new Sim's own line waits for its spawn.");
        Assert(scope.Holds("6|Lk|e/872/50/3/" + HoldNewSim + "/0/150"), "An id inside a field is found.");
        Assert(scope.Holds("7|Iv|" + HoldNewSimDescription + "|x"), "The control's description id waits too.");
        Assert(!scope.Holds("8|Pz|" + HoldWalker + "|1128.5|45.9|988.2|0.34|0|0.94"), "The other Sim still passes.");

        scope.Clear();
        Assert(scope.Empty && !scope.Holds("9|Ob|" + HoldNewSim + "|SetPosition:v|1~2~3"), "Once the hold went into the ring nothing waits.");
    }

    [Test("RingHoldScope.WhatFollowsAHeldLineWaitsBehindIt")]
    private static void RingHoldScopeWhatFollowsAHeldLineWaits()
    {
        RingHoldScope scope = new();
        scope.Control(new[] { HoldNewSim });
        // A driver the new Sim shares with the walker: its acquire names both, its later calls carry the handle only.
        Assert(scope.Holds("10|A|41|" + HoldNewSim + "|22|33|" + HoldWalker + "|50000"), "The acquire names the new Sim: it waits.");
        Assert(scope.Holds("11|R|41|9|20|0|11"), "The driver's later call carries its handle only and waits behind the acquire.");
        Assert(scope.Holds("12|Pz|" + HoldWalker + "|1|2|3|0|0|1"), "The walker was named by a held line: its later lines follow it.");
        Assert(!scope.Holds("13|Pz|" + HoldOther + "|1|2|3|0|0|1") && !scope.Holds("14|R|42|9|20|0|11"),
            "A Sim and a driver no held line named still pass.");
        Assert(scope.Concerns(new[] { HoldWalker }) && !scope.Concerns(new[] { HoldOther }),
            "A control for the walker has held lines to go ahead of it; one for an unnamed Sim has none.");

        // A driver acquired before the control: its handle was seen with the Sim, so a despawn holds its later calls.
        RingHoldScope later = new();
        Assert(!later.Holds("20|A|7|" + HoldOther + "|22|33|44|50000") && !later.Holds("21|R|7|9|20|0|11"), "Before any control the driver's lines pass.");
        later.Control(new[] { HoldOther });
        Assert(later.Holds("22|X|7"), "After a despawn is queued, the calls of a driver last seen with that Sim wait behind it.");
        Assert(!later.Holds("23|X|8"), "Another driver's do not.");

        RingHoldScope all = new();
        all.HoldAll();
        Assert(all.Concerns(new[] { HoldOther }) && all.Holds("30|Ck|63932032183568|1") && all.Holds("31|Pz|" + HoldOther + "|1|2|3"),
            "Behind a stream event on the bridge the whole stream waits, as before.");
        all.Clear();
        Assert(all.Empty, "Clear ends that too.");

        List<string> ids = new();
        RingHoldScope.Ids("123456789012345|Ob|" + HoldOther + "|x|1.19209300001234~" + HoldWalker + "~4294967295", ids);
        Assert(ids.SequenceEqual(new[] { HoldOther.ToString(), HoldWalker.ToString() }),
            "Ids are runs of 11 digits or more after the sequence number; a fraction and a 10-digit handle are not: " + string.Join(",", ids));
        Assert(RingHoldScope.Subject("1|R|41|9") == "41" && RingHoldScope.Subject("1|Vp|rt|9") == null && RingHoldScope.Subject("1|Ne") == null,
            "The subject is the third field when it is a number.");
    }

    // The controller's receive path in small: lines arrive in events, a control every few events takes several
    // arrivals to apply, and the bridge applies one queued line per three arrivals. The Sim a control spawns gets its
    // first lines right behind the control.
    [Test("RingHoldScope.ASpawnDoesNotDelayOtherSimsAndItsOwnLinesFollowIt")]
    private static void RingHoldScopeSpawnDoesNotDelayOthers()
    {
        HashSet<string> bridge = new(ReferenceEqualityComparer.Instance);
        using ClientLifecycleDispatch barrier = new(new object(), line => { bridge.Add(line); return line; });
        RingHoldScope scope = new();
        Queue<string> queue = new();
        List<string> hold = new(), applied = new(), arrived = new();
        Dictionary<string, int> arrivedAt = new(), appliedAt = new();
        int now = 0, bridgeAnimations = 0;
        string empty = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(Array.Empty<string>()));

        void Apply(string line)
        {
            applied.Add(line);
            appliedAt[line] = now;
        }

        string? Take(IReadOnlyList<ulong> ids)
        {
            bool concerned = scope.Concerns(ids);
            scope.Control(ids);
            if (hold.Count == 0 || !concerned) return null;
            string prefix = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(hold.ToArray()));
            hold.Clear();
            bridge.Add(prefix);
            bridgeAnimations++;
            return prefix;
        }

        string Observe(string line, bool pending)
        {
            if (PublicProtocolCodec.DecodeEvent(line) is not ServerEvent.SimAnimation animation) return line;
            if (ClientLifecycleDispatch.HoldsForOrder(false, 0, bridge.Count)) scope.HoldAll();
            else if (!pending && hold.Count == 0) scope.Clear();
            foreach (string l in animation.Lines)
            {
                if (scope.Holds(l)) hold.Add(l);
                else Apply(l); // the game reads the ring at once
            }

            return empty;
        }

        bool Write(string line) { if (!ReferenceEquals(line, empty)) queue.Enqueue(line); return true; }
        void DispatchOne()
        {
            if (queue.Count == 0) return;
            string line = queue.Dequeue();
            if (PublicProtocolCodec.DecodeEvent(line) is ServerEvent.SimAnimation animation) foreach (string l in animation.Lines) Apply(l);
            else Apply(line);
            barrier.DispatchAsync(line, () => Task.FromResult(true)).GetAwaiter().GetResult();
            bridge.Remove(line);
            if (barrier.Pending == 0 && bridge.Count == 0) // FlushRingHold
            {
                scope.Clear();
                foreach (string l in hold) Apply(l);
                hold.Clear();
            }
        }

        List<string> controls = new();
        Dictionary<string, ulong> controlSim = new();
        for (now = 0; now < 600; now++)
        {
            string line;
            if (now % 20 == 10)
            {
                ulong sim = HoldNewSim + (ulong)now;
                line = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimSpawned(sim, 0uL, new Vector3Dto(1f, 2f, 3f)));
                controls.Add(line);
                controlSim[line] = sim;
                arrived.Add(line);
                arrivedAt[line] = now;
            }
            else
            {
                // The walker and another Sim every time; the newest Sim's first lines for a few arrivals after its spawn.
                List<string> lines = new()
                {
                    now + "|Pz|" + HoldWalker + "|" + now + "|0|0",
                    now + "|Ob|" + HoldOther + "|SetPosition:v|" + now + "~0~0",
                };
                if (now % 20 > 10 && now % 20 < 15)
                {
                    lines.Add(now + "|Ob|" + (HoldNewSim + (ulong)(now - now % 20 + 10)) + "|SetPosition:v|" + now + "~0~0");
                }

                foreach (string l in lines)
                {
                    arrived.Add(l);
                    arrivedAt[l] = now;
                }

                line = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(lines));
            }

            Assert(barrier.Enqueue(line, Take, Observe, Write, _ => { }), "Queue remains open.");
            if (now % 3 == 2) DispatchOne();
        }

        while (queue.Count > 0) { now++; DispatchOne(); }
        Assert(applied.Count == arrived.Count && applied.OrderBy(l => l).SequenceEqual(arrived.OrderBy(l => l)), "Every line is applied once.");

        string Object(string line) => RingHoldScope.Subject(line) ?? "";
        foreach (string id in new[] { HoldWalker.ToString(), HoldOther.ToString() })
        {
            Assert(applied.Where(l => Object(l) == id).SequenceEqual(arrived.Where(l => Object(l) == id)), "A Sim's lines are applied in the order they arrived.");
            int late = arrived.Where(l => Object(l) == id).Max(l => appliedAt[l] - arrivedAt[l]);
            Assert(late == 0, "A Sim no control concerns is never delayed by one (worst " + late + " arrivals).");
        }

        foreach (string control in controls)
        {
            string id = controlSim[control].ToString();
            int at = applied.IndexOf(control);
            string[] own = arrived.Where(l => Object(l) == id).ToArray();
            Assert(own.Length == 4 && own.All(l => applied.IndexOf(l) > at), "A new Sim's lines are applied after its spawn.");
            Assert(applied.Where(l => Object(l) == id).SequenceEqual(own), "And in the order they arrived.");
        }

        Assert(bridgeAnimations == 0, "No held line concerned a later control, so none went over the bridge (" + bridgeAnimations + ").");
    }
}
