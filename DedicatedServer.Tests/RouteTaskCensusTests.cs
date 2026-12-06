using System;
using System.Collections;
using System.Collections.Generic;
using SimsOnline.Presentation;

namespace SimsOnline.Presentation
{
    // Only this test fixture is linked, not the engine-coupled Walks module. Use its actual
    // callback type name so a stale task from any loaded module generation is counted.
    internal static class Walks
    {
        private static readonly IDictionary sClientRoutes = new SimsOnline.DedicatedServer.Tests.MissingKeyDictionary();
        internal static IDictionary Entries => sClientRoutes;
        private sealed class ClientRouteRunner
        {
            private readonly ulong mSim;
            internal ClientRouteRunner(ulong sim) { mSim = sim; }
            public void Run() { }
        }

        internal static Action OldRouteCallback(ulong owner = 42) => new ClientRouteRunner(owner).Run;
    }
}

namespace SimsOnline.DedicatedServer.Tests
{
    internal static partial class Program
    {
        private sealed class CensusOneShot
        {
            private readonly Action? mFunction;
            internal CensusOneShot(Action? function) { mFunction = function; }
            internal Action? Function => mFunction;
        }

        private static class CensusRegistry
        {
            private static readonly Dictionary<ulong, object> mObjHash = new();
            internal static Dictionary<ulong, object> Tasks => mObjHash;
        }

        [Test("RouteAttachment.TaskCensusFindsOrphanCallbackWithoutWalkDictionary")]
        private static void RouteAttachmentTaskCensusFindsOrphanCallbackWithoutWalkDictionary()
        {
            CensusRegistry.Tasks.Clear();
            CensusRegistry.Tasks.Add(1, new CensusOneShot(() => { }));
            CensusRegistry.Tasks.Add(2, new object());
            Assert(RouteTaskCensus.Count(typeof(CensusRegistry), typeof(CensusOneShot)) == 0, "Ordinary game tasks are not presentation runners.");
            CensusRegistry.Tasks.Add(3, new CensusOneShot(Walks.OldRouteCallback()));
            CensusRegistry.Tasks.Add(4, new CensusOneShot(Walks.OldRouteCallback()));
            Assert(RouteTaskCensus.Count(typeof(CensusRegistry), typeof(CensusOneShot)) == 2,
                "Every retained callback counts even with no route dictionary or Running flag.");
            CensusRegistry.Tasks.Remove(3);
            Assert(RouteTaskCensus.Count(typeof(CensusRegistry), typeof(CensusOneShot)) == 1, "One completed generation cannot hide another task.");
            CensusRegistry.Tasks.Remove(4);
            Assert(RouteTaskCensus.Count(typeof(CensusRegistry), typeof(CensusOneShot)) == 0, "Only actual registry removal establishes quiescence.");
        }

        [Test("RouteAttachment.TaskCensusMissingOrIncompleteRegistryRefuses")]
        private static void RouteAttachmentTaskCensusMissingOrIncompleteRegistryRefuses()
        {
            CensusRegistry.Tasks.Clear();
            CensusRegistry.Tasks.Add(1, new CensusOneShot(null));
            var refused = false;
            try { _ = RouteTaskCensus.Count(typeof(CensusRegistry), typeof(CensusOneShot)); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused, "Missing function is incomplete, not zero active tasks.");
            refused = false;
            try { _ = RouteTaskCensus.Count(typeof(string), typeof(CensusOneShot)); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused, "Missing registry must refuse.");
            CensusRegistry.Tasks.Clear();
        }

        private sealed class CensusEntry
        {
            public int Generation = 5;
            public bool Running = true;
            public bool Pending = false;
            public bool StopRequested = true;
            public object Current = new();
        }

        [Test("RouteAttachment.TaskDetailReadsServerEndedWithoutANullableUnbox")]
        private static void RouteAttachmentTaskDetailReadsServerEndedWithoutANullableUnbox()
        {
            // `as bool?` threw NullReferenceException (unbox) in the game's Mono at entry-ages.
            Assert(RouteTaskCensus.Flag(true), "a boxed true reads true");
            Assert(!RouteTaskCensus.Flag(false), "a boxed false reads false");
            Assert(!RouteTaskCensus.Flag(null), "an absent field reads false");
            Assert(!RouteTaskCensus.Flag(1), "a field of another type reads false");
        }

        [Test("RouteAttachment.TaskDetailsKeepUnknownLegacyGenerationAndMissingEntry")]
        private static void RouteAttachmentTaskDetailsDistinguishRetiredGenerationAndMissingEntry()
        {
            CensusRegistry.Tasks.Clear();
            Walks.Entries.Clear();
            Walks.Entries.Add(42uL, new CensusEntry());
            CensusRegistry.Tasks.Add(3, new CensusOneShot(Walks.OldRouteCallback(42)));
            CensusRegistry.Tasks.Add(4, new CensusOneShot(Walks.OldRouteCallback(43)));
            var details = RouteTaskCensus.Details(typeof(CensusRegistry), typeof(CensusOneShot)).OrderBy(row => row.Owner).ToArray();
            Assert(details.Length == 2 && details[0].Owner == 42 && details[0].Generation == -1 && details[0].EntryGeneration == 5,
                "Legacy callbacks did not capture a generation; the latest dictionary entry cannot invent it.");
            Assert(details[0].TaskId == 3 && ReferenceEquals(details[0].TaskReference, CensusRegistry.Tasks[3]),
                "Keep the actual registry task id and retained object for a separate native scheduler read.");
            Assert(details[0].Running && details[0].StopRequested && details[0].Current && !details[0].Pending,
                "Managed entry flags are read without invoking the route or native engine.");
            Assert(details[1].Owner == 43 && !details[1].EntryKnown && details[1].EntryGeneration == -1,
                "An orphan callback remains named even after its module dictionary forgot it.");
            Assert(details.All(row => row.ModuleMvid == typeof(Walks).Assembly.ManifestModule.ModuleVersionId.ToString())
                && details.All(row => row.Describe().Split('|').Length == 10), "Each row names the real loaded callback assembly.");
            Assert(RouteTaskCensus.Count(typeof(CensusRegistry), typeof(CensusOneShot)) == 2 && Walks.Entries.Count == 1,
                "The observation neither retires tasks nor changes their dictionary.");
            CensusRegistry.Tasks.Clear();
            Walks.Entries.Clear();
        }

        private sealed class CensusModernRunner
        {
            private readonly RouteAttachmentOrder.Run mRun;
            internal CensusModernRunner(RouteAttachmentOrder.Run run) { mRun = run; }
        }

        [Test("RouteAttachment.TaskCensusReportsOrderTokensWithoutInventingTaskCompletion")]
        private static void RouteAttachmentTaskCensusReportsOrderTokensWithoutInventingTaskCompletion()
        {
            var order = new RouteAttachmentOrder();
            var first = order.Begin(42, 3);
            var second = order.Begin(42, 3);
            first.RegisteredTask = 701;
            first.ServerRouteHandle = 630613288;
            first.NativeWork = new object();
            first.Cancelled = true;
            first.StopSent = true;
            second.RegisteredTask = 702;
            var task = new RouteTaskDetail { Owner = 42, Generation = 3, TaskId = 702, RunReference = second };
            string report = RouteTaskCensus.DescribeOrder(order, new[] { task });
            Assert(report == "42|3|701|0|630613288|1|1|1|0\n42|3|702|702|0|0|0|0|0",
                "Only the identical token joins a callback; registration and current native lookup are separate observations.");
            Assert(order.HasRuns(42) && !first.Finished && first.NativeWork != null,
                "Census leaves an unmatched cancelled token and its native work untouched.");
            Assert(!order.Finish(first) && order.Finish(second), "Only explicit completion releases the owner's runs.");
            Assert(RouteTaskCensus.DescribeOrder(order, new[] { task }) == "", "An empty order stays empty even with an observed callback.");
        }

        [Test("RouteAttachment.TaskDetailsReadModernOwnershipGenerationAndRefuseMissingOwner")]
        private static void RouteAttachmentTaskDetailsReadModernOwnershipGenerationAndRefuseMissingOwner()
        {
            var order = new RouteAttachmentOrder();
            Assert(RouteTaskCensus.Generation(new CensusModernRunner(order.Begin(42, 7))) == 7,
                "Modern callbacks derive their generation from the actual retained ownership token.");
            var refused = false;
            try { _ = RouteTaskCensus.Generation(new CensusModernRunner(null)); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused, "A modern callback's missing token is incomplete, not legacy unknown metadata.");
            CensusRegistry.Tasks.Clear();
            CensusRegistry.Tasks.Add(1, new CensusOneShot(Walks.OldRouteCallback(0)));
            refused = false;
            try { _ = RouteTaskCensus.Details(typeof(CensusRegistry), typeof(CensusOneShot)); }
            catch (InvalidOperationException) { refused = true; }
            Assert(refused, "A missing owner is incomplete diagnostic data, not a target for cleanup.");
            CensusRegistry.Tasks.Clear();
        }

        // park-menu-parity 20261206-011727 and three-park-meet x3: the stuck run's census read census-unread:
        // NullReferenceException with no step and no frame, so leak B's parked-or-discarded was never answered.
        [Test("RouteAttachment.CensusUnreadNamesTheStepAndFrame")]
        private static void RouteAttachmentCensusUnreadNamesTheStepAndFrame()
        {
            Exception caught = null!;
            try
            {
                try { string? missing = null; _ = missing!.Length; }
                catch (NullReferenceException ex) { throw new InvalidOperationException("retained route detail unreadable at entry-flags: NullReferenceException", ex); }
            }
            catch (InvalidOperationException ex) { caught = ex; }

            string word = RouteTaskCensus.Unread(caught);
            Assert(word.StartsWith("InvalidOperationException:retained route detail unreadable at entry-flags", StringComparison.Ordinal),
                "the type and the step: " + word);
            Assert(word.Contains("@") && word.Contains("RouteAttachmentCensusUnreadNamesTheStepAndFrame"), "and the frame that threw: " + word);
            Assert(word.IndexOfAny(new[] { '+', ',', ';', '=', '|', '\r', '\n' }) < 0 && word.Length <= 240,
                "one report word: none of the status separators");
            Assert(RouteTaskCensus.Unread(new NullReferenceException()).StartsWith("NullReferenceException:", StringComparison.Ordinal)
                && RouteTaskCensus.Unread(new NullReferenceException()).EndsWith("@-", StringComparison.Ordinal), "never thrown: no frame");

            string census = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "RouteTaskCensus.cs"));
            Assert(census.Contains("RouteTaskDetail detail = Detailed(calls[i], owner);"), "the census reads each runner through the step wrapper");
            string attachments = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Attachments.cs"));
            Assert(attachments.Contains("unread = \"census-unread:\" + RouteTaskCensus.Unread(ex);"), "stuckRuns= carries it");
        }
    }
}
