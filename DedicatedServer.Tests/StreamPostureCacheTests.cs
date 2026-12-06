using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private const ulong PostureActorA = 9007199254740993;
    private const ulong PostureActorB = 9007199254741009;
    private const string EntrySeat = "FixtureSeated|801|6|2|1|9|Machine|53656174|0|0|0|2";
    private const string EntryStand = "StandingPosture|0|0|0|0|0|-|5374616E64696E67|1|0|0|1";

    private static Dictionary<ulong, bool> PostureTargets(params ulong[] ids) =>
        ids.ToDictionary(id => id, _ => true);

    // A successful native RingLine advances the ring sequence and acknowledges the
    // cache. Keep that production order while substituting only the observed tuple.
    private sealed class PostureSampleRing
    {
        internal readonly StreamPostureCache Cache = new();
        internal long Sequence { get; private set; } = 10;

        internal bool Observe(ulong actor, ulong description, string? posture, bool pulse)
        {
            if (!Cache.ShouldPublish(actor, description, posture!, pulse, Sequence, 4096)) return false;
            Cache.PublishedAt(actor, ++Sequence);
            return true;
        }

        internal void SetTargets(Dictionary<ulong, bool>? targets) => Cache.SetTargets(targets!, Sequence);
        internal void MarkDump(string targets, string marker) => Cache.MarkDump(targets, marker, Sequence);
    }

    [Test("TargetPosture.UnchangedReentryEmitsOnceAndSteadyPeerStaysQuiet")]
    private static void TargetPostureUnchangedReentry()
    {
        PostureSampleRing ring = new();
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "First A sample.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "First B sample.");

        ring.SetTargets(PostureTargets(PostureActorB));
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "Removing A must preserve B's state.");
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false),
            "A's unchanged current posture must emit on re-entry before the global resend pulse.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "A's re-entry does not re-emit B.");
        ring.SetTargets(PostureTargets(PostureActorB, PostureActorA));
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false), "The same target set in a new order is steady.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "Repeated scope membership is steady for B.");
    }

    [Test("TargetPosture.PeriodicAndChangedPostureStillPublish")]
    private static void TargetPosturePulseAndFields()
    {
        PostureSampleRing ring = new();
        ring.SetTargets(PostureTargets(PostureActorA));
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Initial complete native observation.");
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, true), "Retain the existing periodic resend.");
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false), "A pulse does not cause another resend.");
        const string movedSeat = "FixtureSeated|802|6|2|1|9|Machine|53656174|0|0|0|2";
        Assert(ring.Observe(PostureActorA, 17, movedSeat, false),
            "A different native container changes the full tuple even with the same posture type.");
        Assert(!ring.Observe(PostureActorA, 17, movedSeat, false), "The changed tuple is now current.");
    }

    [Test("TargetPosture.ExplicitFreshSelectionRearmsOnlyNamedActorUntilSuccessfulRead")]
    private static void TargetPostureFreshSelection()
    {
        PostureSampleRing ring = new();
        // A filtered recorder dump can legitimately serve a subset. The native cache learns a
        // fresh-target transition on the ordinary dump that actually observes the actor.
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Initial dump observation of A.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "Initial dump observation of B.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "A subset read leaves steady B quiet.");
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false),
            "Omitting A from a preceding filtered dump is insufficient evidence of an exit.");
        ring.MarkDump(PostureActorA.ToString(), "posture-entry=" + PostureActorA);
        ring.MarkDump(PostureActorA.ToString(), "posture-entry=" + PostureActorA);
        Assert(!ring.Observe(PostureActorA, 17, null!, false), "Unreadable A cannot consume fresh entry.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "Fresh A does not solicit B.");
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Fresh A emits its unchanged complete sample.");
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false),
            "Repeated markers before a successful observation yield only one fresh emission.");
        ring.MarkDump(PostureActorA.ToString(), "posture-entry=" + PostureActorA);
        Assert(ring.Observe(PostureActorA, 17, EntryStand, false),
            "A separate later entry with a changed posture publishes that current observation.");
        Assert(!ring.Observe(PostureActorA, 17, EntryStand, false),
            "The natural change and entry marker in one observation cannot generate a second row.");
    }

    [Test("TargetPosture.MarkerRequiresCanonicalMembersOfTheActualSelection")]
    private static void TargetPostureStrictSelection()
    {
        PostureSampleRing ring = new();
        string a = PostureActorA.ToString(), b = PostureActorB.ToString(), pair = a + "," + b;
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Seed A.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "Seed B.");
        foreach ((string targets, string marker) in new[]
        {
            (pair, ""), (pair, "posture-entry"), (pair, "posture-entry="), (pair, "other"),
            ("-", "posture-entry=" + a), ("", "posture-entry=" + a), ("0," + b, "posture-entry=" + b),
            ("0" + a, "posture-entry=" + a), (a + "," + a, "posture-entry=" + a),
            (pair, "posture-entry=" + a + "," + a), (pair, "posture-entry=3"),
            (pair, "posture-entry=3," + a), (pair, "posture-entry=0" + a)
        })
        {
            ring.MarkDump(targets, marker);
            Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false)
                && !ring.Observe(PostureActorB, 71, EntryStand, false),
                $"Invalid marker '{marker}' for '{targets}' must not rearm any actor.");
        }
        ring.MarkDump(pair, "posture-entry=" + b);
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false), "A selection can contain steady A.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "Only its explicitly named subset is fresh.");
    }

    [Test("TargetPosture.LostReplyReusesOnlyRetainedEquivalentActorRow")]
    private static void TargetPostureLostReply()
    {
        const int capacity = 8;
        const long since = 10, firstSequence = 11;
        string a = PostureActorA.ToString(), marker = "posture-entry=" + a;

        StreamPostureCache FirstAttempt()
        {
            StreamPostureCache cache = new();
            cache.MarkDump(a, marker, since);
            Assert(cache.ShouldPublish(PostureActorA, 17, EntrySeat, false, since, capacity), "First marked attempt produces a row.");
            cache.PublishedAt(PostureActorA, firstSequence);
            return cache;
        }

        var retry = FirstAttempt();
        retry.MarkDump(a, marker, since);
        Assert(!retry.ShouldPublish(PostureActorA, 17, EntrySeat, false, firstSequence, capacity),
            "A lost reply retries from the old cursor; the identical current row remains available.");
        Assert(retry.ShouldPublish(PostureActorA, 17, EntryStand, false, firstSequence, capacity),
            "A retained row cannot represent a subsequently changed observation.");

        var reused = FirstAttempt();
        reused.MarkDump(a, marker, since);
        Assert(reused.ShouldPublish(PostureActorA, 18, EntrySeat, false, firstSequence, capacity),
            "A retained row for a replaced SimDescription cannot initialize the new actor.");

        var advanced = FirstAttempt();
        advanced.MarkDump(a, marker, firstSequence);
        Assert(advanced.ShouldPublish(PostureActorA, 17, EntrySeat, false, firstSequence, capacity),
            "A new requester cursor at the last sample excludes its row.");

        var overwritten = FirstAttempt();
        overwritten.MarkDump(a, marker, since);
        Assert(!overwritten.ShouldPublish(PostureActorA, 17, null!, false, firstSequence, capacity),
            "A transient native read failure cannot acknowledge the requested posture.");
        Assert(overwritten.ShouldPublish(PostureActorA, 17, EntrySeat, false, firstSequence + capacity, capacity),
            "When the current tuple finally becomes readable, a full ring turnover invalidates its older row.");

        var reset = FirstAttempt();
        reset.MarkDump(a, marker, 0);
        Assert(reset.ShouldPublish(PostureActorA, 17, EntrySeat, false, 0, capacity),
            "A ring sequence reset cannot reuse a previous ring's later sequence.");
    }

    [Test("TargetPosture.CompactFilterFitsTheLegacySlotAndPreservesAllArguments")]
    private static void TargetPostureCompactFrames()
    {
        const int maxBytes = 4080;
        const ulong first = 18031287978496800000UL;
        string corr = new('a', 32);
        foreach (var (compact, normal, trace) in new[] { ("d", "dump", false), ("d", "dump", true),
            ("p", "push-on", false), ("t", "push-targets", false) })
        {
            string head = "SACS_RECORDER|" + corr + "|";
            string cursor = compact == "t" ? "" : "|23";
            string suffix = trace ? "|trace" : "";
            var ids = new List<string>();
            for (ulong id = first; ; id++)
            {
                string value = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if ((head + normal + cursor + "|" + string.Join(",", ids.Append(value)) + suffix).Length > maxBytes) break;
                ids.Add(value);
            }
            string full = string.Join(",", ids);
            string legacy = head + normal + cursor + "|" + full + suffix;
            Assert(legacy.Length <= maxBytes && legacy.Length > maxBytes - 21, "Legacy frame occupies the last ID's worth of space.");
            foreach (bool allEntering in new[] { false, true })
            {
                string steady = allEntering ? "-" : string.Join(",", ids.Where((_, index) => index % 2 == 0));
                string fresh = string.Join(",", ids.Where((_, index) => allEntering || index % 2 == 1));
                string ordinary = legacy + "|posture-entry=" + fresh;
                string compressed = head + compact + cursor + "|" + steady + "|" + fresh + suffix;
                Assert(ordinary.Length > maxBytes && compressed.Length <= legacy.Length, "The compact request fits within the original valid control frame.");
                var expanded = StreamPostureCache.ExpandCompact(compressed.Split('|'));
                Assert(expanded != null && expanded.SequenceEqual(ordinary.Split('|')), "Same native cursor, complete sorted scope, trace and entry subset.");
            }
        }
    }

    [Test("TargetPosture.InvalidCompactFiltersCannotBecomeRecorderCommands")]
    private static void TargetPostureInvalidCompactFrames()
    {
        foreach (string arguments in new[] {
            "d|1|2,1|3", "d|1|1,2|3,2", "d|1|1,2|2,3", "d|1|1,1|2", "d|1|-|1,1",
            "d|01|1|2", "d|-1|1|2", "d|1||2", "d|1|-|-", "d|1|0|1", "t|01|2",
            "t|-|0", "p|1|-|18446744073709551616", "p|1|-|1|trace", "d|1|-|1|extra",
            "t|-|1|extra", "d|1|-|1|trace|extra", "p|0|-", "t|-", "x|-|1"
        })
        {
            Assert(StreamPostureCache.ExpandCompact(("SACS_RECORDER|corr|" + arguments).Split('|')) == null,
                "Invalid compact arguments must not produce any expanded command: " + arguments);
        }
    }

    [Test("TargetPosture.UnknownReadOrUnknownScopeDoesNotConsumeRecovery")]
    private static void TargetPostureUnreadable()
    {
        PostureSampleRing ring = new();
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Initial A.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "Initial B.");
        ring.SetTargets(null!);
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "Unknown scope cannot evict B.");
        ring.SetTargets(PostureTargets());
        ring.SetTargets(PostureTargets(PostureActorA));
        Assert(!ring.Observe(PostureActorA, 17, null!, false), "An unreadable entrant must not emit.");
        Assert(!ring.Observe(PostureActorA, 17, null!, true), "An unreadable actor has no periodic sample.");
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "The next valid sample must still initialize A.");
        Assert(!ring.Observe(PostureActorA, 17, null!, false), "A transient failure produces no posture.");
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false), "A failed read cannot replace a known tuple.");
    }

    [Test("TargetPosture.PushAndFilteredDumpCoalesceWithoutDirtyingOnFallback")]
    private static void TargetPosturePushAndFilteredDump()
    {
        PostureSampleRing ring = new();
        long startCursor = ring.Sequence;
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        string a = PostureActorA.ToString();
        ring.MarkDump(a, "posture-entry=" + a);
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Initial push plus dump entry emits once.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "Initial B.");
        ring.Cache.MarkDump(a, "posture-entry=" + a, startCursor);
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false),
            "A late retry at the original cursor can reuse the retained push sample.");
        ring.Cache.EndPush();
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false),
            "Switching to fallback dumps does not change B's native posture.");
        ring.MarkDump(a, "posture-entry=" + a);
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "Fallback's explicit new membership rearms A.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "A fallback entry never rearms steady B.");
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        Assert(!ring.Observe(PostureActorA, 17, EntrySeat, false), "Starting push preserves A after its successful dump.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "Starting push preserves continuous B.");
        ring.Cache.EndPush();
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        ring.MarkDump(a + "," + PostureActorB, "posture-entry=" + a);
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "An explicit cross-mode entry still repairs A.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "A cross-mode marker cannot broaden its scope.");
    }

    [Test("TargetPosture.ObjectReuseExplicitRemovalAndWorldChange")]
    private static void TargetPostureActorLifetimes()
    {
        PostureSampleRing ring = new();
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        Assert(ring.Observe(PostureActorA, 17, EntrySeat, false), "First native object lifetime.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "First B.");
        Assert(ring.Observe(PostureActorA, 18, EntrySeat, false),
            "Reusing the object ID for another SimDescription requires an initial sample even with identical posture.");
        Assert(!ring.Observe(PostureActorA, 18, EntrySeat, false), "The replacement initializes exactly once.");
        ring.Cache.Forget(PostureActorA);
        Assert(ring.Observe(PostureActorA, 18, EntrySeat, false), "Explicit removal ends A's cached lifetime.");
        Assert(!ring.Observe(PostureActorB, 71, EntryStand, false), "A's removal cannot invalidate B.");
        ring.Cache.Clear();
        ring.SetTargets(PostureTargets(PostureActorA, PostureActorB));
        Assert(ring.Observe(PostureActorA, 18, EntrySeat, false), "New world with matching IDs still initializes A.");
        Assert(ring.Observe(PostureActorB, 71, EntryStand, false), "New world also initializes B.");
    }
}
