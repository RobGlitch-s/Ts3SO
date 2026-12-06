import contextlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from typing import Any
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from scripts import bridgectl, presentation_status as status, sim_compare

REAL_REPLAY_APPLY = status.replay_apply


def setUpModule():
    # The CLI's apply summary reads SACS_REPLAY 00 over the bridge; no test may contact a game.
    global REPLAY_PATCH
    REPLAY_PATCH = patch.object(status, "replay_apply", return_value={"applyResults": None})
    REPLAY_PATCH.start()


def tearDownModule():
    REPLAY_PATCH.stop()


def report():
    return ("module=SimsOnlinePresentation_test/loads:2/kinds:12/lastError:-/moodlets:0;positions=applied:1;routes="
            + ",".join(f"{key}:{index}" for index, key in enumerate(status.COUNTERS))
            + ",lastError:InvalidOperationException:a|b,c;clock=ticks:1,utcMs:2")


def some(value: dict[str, Any] | None) -> dict[str, Any]:
    """A reader's answer that the test expects to be there."""
    assert value is not None
    return value


def fields(text=None):
    return {("-", "module"): ["c574e46b-cd6b-4cf1-893a-8b54d91fe46e"], ("-", "role"): ["client"],
            ("-", "observedTicks"): ["100"], ("-", "completedTicks"): ["101"],
            ("-", "reportHex"): [(text if text is not None else report()).encode().hex()]}


class PresentationStatusTests(unittest.TestCase):
    def test_actual_loaded_envelope_renderer_reader_preserves_delimiters_and_counters(self):
        raw = "ok=true\n" + "\n".join(f"{key}|{target}|{rows[0]}" for (target, key), rows in fields().items())
        wrapped = "loaded=SimsOnline.Scratch.PresentationStatusProbe;run=" + raw
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            print("-- DIAG_RUN --")
            bridgectl._print_probe_report(wrapped)
        process = subprocess.CompletedProcess([], 0, output.getvalue(), "")
        with patch.object(sim_compare.subprocess, "run", return_value=process):
            parsed = status.parse(sim_compare.run_side("127.0.0.1:1", sim_compare.PROBE))
        self.assertEqual(parsed["report"], report())
        self.assertEqual(parsed["module"], "SimsOnlinePresentation_test")
        self.assertEqual(parsed["routes"]["exceptions"], 6)
        self.assertEqual(parsed["lastError"], "InvalidOperationException:a|b,c")

    def test_active_stack_survives_full_renderer_path_with_multiline_delimiters(self):
        stack = "at Sim.DoRoute()\n at Walks.RunClientRoutes(): a|b;c"
        f = fields()
        f.update({("-", "activeModule"): ["SimsOnlinePresentation_test"],
                  ("-", "activeModuleMvid"): ["508a0f97-ceb4-46d8-9476-3c08a095e2ed"],
                  ("-", "routeStackHex"): [stack.encode().hex()]})
        raw = "ok=true\n" + "\n".join(f"{key}|{target}|{rows[0]}" for (target, key), rows in f.items())
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            print("-- DIAG_RUN --")
            bridgectl._print_probe_report("loaded=Probe;run=" + raw)
        with patch.object(sim_compare.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, output.getvalue(), "")):
            parsed = status.parse(sim_compare.run_side("127.0.0.1:1", sim_compare.PROBE), route_stack=True)
        self.assertEqual(parsed["routeStack"], stack)
        self.assertEqual(parsed["activeModuleMvid"], "508a0f97-ceb4-46d8-9476-3c08a095e2ed")

    def test_retired_module_missing_or_malformed_stack_identity_refuses(self):
        for change in ("retired", "missing", "badMvid"):
            f = fields()
            f.update({("-", "activeModule"): ["SimsOnlinePresentation_test"],
                      ("-", "activeModuleMvid"): ["508a0f97-ceb4-46d8-9476-3c08a095e2ed"],
                      ("-", "routeStackHex"): [b"stack".hex()]})
            if change == "retired":
                f[("-", "activeModule")] = ["SimsOnlinePresentation_retired"]
            elif change == "missing":
                del f[("-", "routeStackHex")]
            else:
                f[("-", "activeModuleMvid")] = ["not-a-guid"]
            with self.subTest(change=change), self.assertRaises(ValueError):
                status.parse(f, route_stack=True)

    def test_cli_stack_flag_reaches_the_renderer_and_required_parser(self):
        result = {"verdict": "INCOMPLETE", "error": "stack missing"}
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")) as prepare, \
                    patch.object(status, "capture", return_value=result) as capture, contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(status.main(["--route-stack", "--out", str(out)]), 2)
            prepare.assert_called_once_with(True, route_tasks=False)
            self.assertTrue(capture.call_args.kwargs["route_stack"])

    def test_task_census_requires_one_bounded_nonnegative_count(self):
        row = "42|1|SimsOnlinePresentation_old|508a0f97-ceb4-46d8-9476-3c08a095e2ed|1|5|1|0|1|1"
        for value in ("0", "2", "1024"):
            f = fields()
            f[("-", "routeTaskCount")] = [value]
            f[("-", "routeTasksHex")] = [("\n".join([row] * int(value))).encode().hex()]
            self.assertEqual(status.parse(f, route_tasks=True)["routeTaskCount"], int(value))
        for rows in ([], ["-1"], ["01"], ["1000001"], ["0", "0"], ["not-a-count"], ["1000000"]):
            f = fields()
            f[("-", "routeTaskCount")] = rows
            f[("-", "routeTasksHex")] = [""]
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                status.parse(f, route_tasks=True)

    def test_task_probe_uses_shared_reader_and_default_source_stays_identical(self):
        self.assertEqual(status.source(), status.TEMPLATE)
        source = status.source(route_tasks=True)
        self.assertIn("RouteTaskCensus.DetailsLoaded()", source)
        self.assertIn("class RouteTaskCensus", source)
        self.assertIn('.Append(" @ ").Append(frame.Length > 0 ? frame : "-")', status.TEMPLATE,
                      "a statusError names the frame that threw")
        self.assertIn('GetField("mObjHash"', source)
        self.assertEqual(source.count("using System.Collections;"), 1)
        result = {"verdict": "INCOMPLETE"}
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")) as prepare, \
                    patch.object(status, "capture", return_value=result) as capture, contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(status.main(["--route-tasks", "--out", str(out)]), 2)
            prepare.assert_called_once_with(False, route_tasks=True)
            self.assertTrue(capture.call_args.kwargs["route_tasks"])

    def test_task_details_keep_owner_generation_and_loaded_module_identity(self):
        rows = ["42|-1|SimsOnlinePresentation_old|508a0f97-ceb4-46d8-9476-3c08a095e2ed|1|5|1|0|1|1",
                "43|2|SimsOnlinePresentation_retired|75858b2c-9502-4934-a2e7-5a25c212cfdd|0|-1|0|0|0|0"]
        f = fields()
        f[("-", "routeTaskCount")] = ["2"]
        f[("-", "routeTasksHex")] = ["\n".join(rows).encode().hex()]
        raw = "ok=true\n" + "\n".join(f"{key}|{target}|{values[0]}" for (target, key), values in f.items())
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            print("-- DIAG_RUN --")
            bridgectl._print_probe_report("loaded=Probe;run=" + raw)
        with patch.object(sim_compare.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, output.getvalue(), "")):
            parsed = status.parse(sim_compare.run_side("127.0.0.1:1", sim_compare.PROBE), route_tasks=True)
        self.assertEqual(parsed["routeTasks"][0]["owner"], 42)
        self.assertEqual((parsed["routeTasks"][0]["generation"], parsed["routeTasks"][0]["entryGeneration"]), (None, 5))
        self.assertTrue(parsed["routeTasks"][0]["current"])
        self.assertFalse(parsed["routeTasks"][1]["entryKnown"])
        self.assertEqual(parsed["routeTasks"][1]["module"], "SimsOnlinePresentation_retired")

    def test_task_details_missing_mismatched_or_malformed_refuse(self):
        good = "42|1|SimsOnlinePresentation_old|508a0f97-ceb4-46d8-9476-3c08a095e2ed|1|5|1|0|1|1"
        cases = ["", good.replace("42|", "0|", 1), good.replace("42|", "18446744073709551616|", 1),
                 good.replace("|1|SimsOnline", "|-2|SimsOnline", 1), good.replace("|1|5|", "|0|5|", 1),
                 good.replace("|1|5|", "|1|-1|", 1), good.replace("508a0f97-ceb4-46d8-9476-3c08a095e2ed", "bad"),
                 good + "|extra", good.replace("|5|1|", "|5|2|", 1)]
        for row in cases:
            f = fields()
            f[("-", "routeTaskCount")] = ["1"]
            f[("-", "routeTasksHex")] = [row.encode().hex()]
            with self.subTest(row=row), self.assertRaises(ValueError):
                status.parse(f, route_tasks=True)

    def test_scheduler_stack_reader_preserves_lookup_identity_and_no_stack_result(self):
        f = fields()
        mvid = "508a0f97-ceb4-46d8-9476-3c08a095e2ed"
        f[("-", "routeTaskCount")] = ["1"]
        f[("-", "routeTasksHex")] = [f"42|-1|SimsOnlinePresentation_old|{mvid}|0|-1|0|0|0|0".encode().hex()]
        for flags, stack in (("1|1|1|1", "at RunClientRoutes()\n at Door.Wait(): a|b"), ("0|0|0|0", "<no call stack>")):
            f[("-", "routeTaskRuntimeHex")] = [f"99|42|{mvid}|{flags}|{stack.encode().hex()}".encode().hex()]
            runtime = status.parse(f, route_task_stacks=True)["routeTaskRuntime"][0]
            self.assertEqual(runtime["taskId"], 99)
            self.assertEqual(runtime["stack"], stack)
            self.assertEqual(runtime["nativeSame"], flags.startswith("1"))
        f[("-", "routeTaskCount")] = ["0"]
        f[("-", "routeTasksHex")] = [""]
        f[("-", "routeTaskRuntimeHex")] = [""]
        self.assertEqual(status.parse(f, route_task_stacks=True)["routeTaskRuntime"], [])

    def test_scheduler_stack_reader_refuses_mismatched_scope_flags_and_partial_rows(self):
        mvid = "508a0f97-ceb4-46d8-9476-3c08a095e2ed"
        good = f"99|42|{mvid}|1|1|1|1|{'stack'.encode().hex()}"
        for row in ("", good.replace("99|", "0|", 1), good.replace("|42|", "|43|", 1),
                    good.replace("|1|1|1|1|", "|0|1|1|1|", 1), good + "|extra", good[:-2] + "gg"):
            f = fields()
            f[("-", "routeTaskCount")] = ["1"]
            f[("-", "routeTasksHex")] = [f"42|-1|SimsOnlinePresentation_old|{mvid}|0|-1|0|0|0|0".encode().hex()]
            f[("-", "routeTaskRuntimeHex")] = [row.encode().hex()]
            with self.subTest(row=row), self.assertRaises(ValueError):
                status.parse(f, route_task_stacks=True)

    def test_scheduler_stack_cli_is_optional_and_enables_retained_task_metadata(self):
        self.assertEqual(status.source(), status.TEMPLATE)
        source = status.source(route_task_stacks=True)
        self.assertIn("Simulator.GetTask(taskId)", source)
        self.assertIn("Simulator.GetObjectStackTrace(taskId)", source)
        self.assertIn('"Simulator_GetTaskImpl"', source)
        self.assertNotIn("DestroyObject(", source)
        self.assertNotIn("Simulator.Wake(", source)
        result = {"verdict": "INCOMPLETE"}
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")) as prepare, \
                    patch.object(status, "capture", return_value=result) as capture, contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(status.main(["--route-task-stacks", "--out", str(out)]), 2)
            prepare.assert_called_once_with(False, route_tasks=True, route_task_stacks=True)
            self.assertTrue(capture.call_args.kwargs["route_task_stacks"])
        for values in ([], ["00", "00"], ["gg"], ["ff"], ["0"]):
            f = fields()
            f[("-", "routeTaskCount")] = ["0"]
            f[("-", "routeTasksHex")] = values
            with self.subTest(values=values), self.assertRaises((ValueError, UnicodeError)):
                status.parse(f, route_tasks=True)

    def test_missing_and_duplicate_route_counters_fail_closed(self):
        for text in (report().replace("exceptions:6,", ""), report().replace("exceptions:6,", "exceptions:6,exceptions:8,")):
            with self.subTest(text=text), self.assertRaises(ValueError):
                status.parse(fields(text))

    def portal_fields(self, waiters):
        f = fields()
        mvid = "508a0f97-ceb4-46d8-9476-3c08a095e2ed"
        f[("-", "routeTaskCount")] = ["1"]
        f[("-", "routeTasksHex")] = [f"42|-1|SimsOnlinePresentation_old|{mvid}|0|-1|0|0|0|0".encode().hex()]
        f[("-", "routeTaskRuntimeHex")] = [f"99|42|{mvid}|1|1|1|1|{'stairs'.encode().hex()}".encode().hex()]
        f[("-", "routePortalObjects")] = ["2"]
        f[("-", "routePortalComponentsMissing")] = ["0"]
        f[("-", "routePortalWaitersHex")] = [waiters.encode().hex()]
        return f

    def test_portal_waiters_bind_to_actual_owner_task_and_preserve_unmatched_or_missing_entries(self):
        parsed = status.parse(self.portal_fields("7|42|99|1|1\n8|42|100|0|0"), route_task_portals=True)
        self.assertEqual(parsed["routePortalWaiters"], [
            {"portalId": 7, "owner": 42, "taskId": 99, "sleeping": True, "result": True, "trackedTask": True},
            {"portalId": 8, "owner": 42, "taskId": 100, "sleeping": False, "result": False, "trackedTask": False}])
        absent = status.parse(self.portal_fields(""), route_task_portals=True)
        self.assertEqual(absent["routePortalWaiters"], [])
        self.assertEqual(len(absent["routeTaskRuntime"]), 1)
        self.assertTrue(absent["routeTaskRuntime"][0]["nativeSame"])
        self.assertIsNone(absent["routeTasks"][0]["generation"])

    def test_portal_waiters_refuse_ambiguous_scope_bad_ids_flags_counts_and_payloads(self):
        for row in ("7|43|99|1|1", "7|42|0|1|1", "7|42|18446744073709551616|1|1", "7|42|99|2|1",
                    "7|42|99|1|1|extra", "7|42|99|1|1\n7|42|100|1|1"):
            with self.subTest(row=row), self.assertRaises(ValueError):
                status.parse(self.portal_fields(row), route_task_portals=True)

    def test_route_tokens_link_to_the_live_callback_and_survive_without_one(self):
        f = self.portal_fields("")
        self.assertNotIn("routeOrder", status.parse(f, route_task_portals=True))  # archived, no order observation
        f[("-", "routeOrderModule")] = ["508a0f97-ceb4-46d8-9476-3c08a095e2ed"]
        f[("-", "routeOrderHex")] = ["42|0|99|99|333|1|0|0|0\n43|7|77|0|123|0|0|0|0".encode().hex()]
        parsed = status.parse(f, route_task_portals=True)
        self.assertEqual([row["retainedTaskId"] for row in parsed["routeOrder"]], [99, 0])
        f[("-", "routeOrderHex")] = ["43|0|99|99|333|1|0|0|0".encode().hex()]
        with self.assertRaisesRegex(ValueError, "differs from the observed task"):
            status.parse(f, route_task_portals=True)
        for name, value in (("routePortalObjects", "1025"), ("routePortalObjects", "0"),
                            ("routePortalObjects", "02"), ("routePortalComponentsMissing", "3"),
                            ("routePortalComponentsMissing", "2"), ("routePortalWaitersHex", "gg"),
                            ("routePortalWaitersHex", "00" * 32769)):
            f = self.portal_fields("7|42|99|1|1")
            f[("-", name)] = [value]
            with self.subTest(name=name, value=value[:10]), self.assertRaises(ValueError):
                status.parse(f, route_task_portals=True)
        f = self.portal_fields("7|42|99|1|1")
        f[("-", "routePortalWaitersHex")] *= 2
        with self.assertRaises(ValueError):
            status.parse(f, route_task_portals=True)

    def test_portal_waiter_cli_is_optional_and_requires_task_and_scheduler_reads(self):
        self.assertNotIn("mSleepingTasks", status.source(route_task_stacks=True))
        source = status.source(route_task_portals=True)
        self.assertIn("mSleepingTasks", source)
        self.assertIn("Simulator.GetTask(taskId)", source)
        self.assertNotIn("HandleStairsCompleted(", source)
        self.assertNotIn("Simulator.Wake(", source)
        self.assertNotIn("DestroyObject(", source)
        with patch.object(status, "prepare", return_value=Path("probe.cs")) as prepare, \
                contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(status.main(["--route-task-portals", "--render-only"]), 0)
        prepare.assert_called_once_with(False, route_tasks=True, route_task_stacks=True, route_task_portals=True)

    def test_wrong_role_invalid_host_id_and_duplicate_native_rows_refuse(self):
        for name, value in (("role", "server"), ("module", "not-a-guid")):
            f = fields()
            f[("-", name)] = [value]
            with self.subTest(name=name), self.assertRaises(ValueError):
                status.parse(f)
        f = fields()
        f[("-", "module")] *= 2
        with self.assertRaises(ValueError):
            status.parse(f)

    def test_invalid_hex_and_utf8_refuse(self):
        for value in ("0", "gg", "ff", "00" * 131073):
            f = fields()
            f[("-", "reportHex")] = [value]
            with self.subTest(value=value[:10]), self.assertRaises((ValueError, UnicodeError)):
                status.parse(f)

    def test_report_failure_unloaded_module_and_ambiguous_sections_refuse(self):
        for text in (report().replace("SimsOnlinePresentation_test", "-"), report() + "/report-error:Failure",
                     report() + ";routes=exceptions:0", report().replace(",lastError:", ",other:", 1)):
            with self.subTest(text=text), self.assertRaises(ValueError):
                status.parse(fields(text))

    def test_invalid_observation_times_and_overflow_counters_refuse(self):
        for value in ("99", "0", "9223372036854775808", "-1"):
            f = fields()
            f[("-", "completedTicks")] = [value]
            with self.subTest(value=value), self.assertRaises(ValueError):
                status.parse(f)
        with self.assertRaises(ValueError):
            status.parse(fields(report().replace("exceptions:6", "exceptions:9223372036854775808")))

    def test_native_partial_error_never_produces_complete_status(self):
        f = fields()
        f[("-", "statusError")] = ["InvalidOperationException:retained route detail unreadable at entry-flags @ Detail ()"]
        with self.assertRaises(ValueError) as failed:
            status.parse(f)
        self.assertIn("unreadable at entry-flags @ Detail", str(failed.exception), "the reason, not only that it failed")

    def test_capture_retains_raw_failure_and_probe_identity(self):
        with tempfile.TemporaryDirectory() as directory:
            probe = Path(directory) / "Probe.cs"
            probe.write_text("probe", encoding="utf-8")
            with patch.object(sim_compare, "run_side", return_value={("-", "error"): ["probe_timeout_seconds=120"]}):
                result = status.capture("127.0.0.1:1", probe)
        self.assertEqual(result["verdict"], "INCOMPLETE")
        self.assertEqual(result["raw"][0]["values"], ["probe_timeout_seconds=120"])
        self.assertEqual(len(result["probeSha256"]), 64)
        self.assertNotIn("status", result)

    def test_render_only_never_contacts_endpoint(self):
        with patch.object(status, "prepare", return_value=Path("probe.cs")), patch.object(status, "capture") as capture:
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(status.main(["--render-only"]), 0)
        capture.assert_not_called()

    def test_capture_retains_process_start_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            probe = Path(directory) / "Probe.cs"
            probe.write_text("probe", encoding="utf-8")
            with patch.object(sim_compare, "run_side", side_effect=OSError("process unavailable")):
                result = status.capture("127.0.0.1:1", probe)
        self.assertEqual(result["verdict"], "INCOMPLETE")
        self.assertEqual(result["error"], "process unavailable")
        self.assertEqual(result["raw"], [])

    def test_capture_forwards_deadline_to_real_probe_transport_and_keeps_timeout(self):
        probe = Path(__file__).resolve()
        with patch.object(sim_compare.subprocess, "run", side_effect=subprocess.TimeoutExpired("bridgectl", 7)) as run:
            result = status.capture("127.0.0.1:1", probe, timeout=7)
        self.assertEqual(run.call_args.kwargs["timeout"], 7)
        self.assertEqual(result["verdict"], "INCOMPLETE")
        self.assertIn("timed out", result["error"])

    def test_route_order_retains_missing_callbacks_and_unavailable_legacy_ids(self):
        rows = status.route_order_rows("42|2|101|0|333|1|1|1|0\n42|2|-|202|-|0|0|0|0")
        self.assertEqual(rows[0], {"owner": 42, "generation": 2, "registeredTaskId": 101, "retainedTaskId": 0,
                                   "serverRouteHandle": 333, "nativeWork": True, "cancelled": True,
                                   "stopSent": True, "finished": False})
        self.assertEqual((rows[1]["registeredTaskId"], rows[1]["retainedTaskId"], rows[1]["serverRouteHandle"]),
                         (None, 202, None))
        self.assertEqual(status.route_order_rows(""), [])
        for bad in ("42|2|101|-|333|1|1|1|0", "42|2|101|0|333|1|1|1", "0|2|-|0|-|1|1|1|0"):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                status.route_order_rows(bad)

    def test_existing_receipt_refuses_before_any_native_work(self):
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / "receipt.json"
            out.write_text("retain", encoding="utf-8")
            with patch.object(status, "prepare") as prepare, patch.object(status, "capture") as capture:
                with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                    status.main(["--out", str(out)])
            self.assertEqual(out.read_text(encoding="utf-8"), "retain")
        prepare.assert_not_called()
        capture.assert_not_called()

    def test_complete_receipt_contains_raw_report_and_returns_success(self):
        result = {"verdict": "COMPLETE", "status": status.parse(fields()), "raw": []}
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")), patch.object(status, "capture", return_value=result):
                with contextlib.redirect_stdout(io.StringIO()):
                    self.assertEqual(status.main(["--out", str(out)]), 0)
            saved = json.loads(out.read_text(encoding="utf-8"))
        self.assertEqual(saved["status"]["report"], report())


# PresentationSession.Report()'s format (SimsOnlineServerHostMod/PresentationSession.cs): every owner name in both
# count lists, in registration order, then the names only NoteStale saw.
SESSION = ("session:2,resets:2/last:reset,resetDropped:lineDelay=5/announce=0/mirroredQueues=3,"
           "stale:lineDelay=1/announce=0/mirroredQueues=0,rebinds:14,retiredNative:0,dropErrors:0")


class PresentationSessionTests(unittest.TestCase):
    def test_probe_reads_the_session_report_when_the_shell_has_one(self):
        self.assertIn('host.GetMethod("PresentationSessionReport", flags)', status.TEMPLATE)
        self.assertIn("presentationSessionHex|-|", status.source(route_tasks=True))

    def test_session_fields_by_owner(self):
        parsed = status.session_fields(SESSION)
        self.assertEqual(parsed["session"], 2)
        self.assertEqual(parsed["lastReset"], "reset")
        self.assertEqual(parsed["resetDropped"], {"lineDelay": 5, "announce": 0, "mirroredQueues": 3})
        self.assertEqual(parsed["stale"]["lineDelay"], 1)
        self.assertEqual((parsed["rebinds"], parsed["retiredNative"], parsed["dropErrors"]), (14, 0, 0))

    def test_session_with_no_owners_and_no_resets(self):
        parsed = status.session_fields("session:0,resets:0/last:-,resetDropped:-,stale:-,rebinds:0,retiredNative:0,dropErrors:0")
        self.assertEqual((parsed["resetDropped"], parsed["stale"]), ({}, {}))
        self.assertEqual(status.session_line(parsed), "presentationSession: session 0 (resets 0, last -) resetDropped -"
                                                      " stale - rebinds 0 retiredNative 0")

    def test_malformed_session_report_refuses(self):
        for text in ("", "session:x", SESSION.replace("rebinds:14", "rebinds:"), SESSION.replace("lineDelay=5", "lineDelay")):
            with self.assertRaises(ValueError, msg=text):
                status.session_fields(text)

    def test_short_line_leaves_out_owners_that_counted_nothing(self):
        self.assertEqual(status.session_line(status.session_fields(SESSION)),
                         "presentationSession: session 2 (resets 2, last reset) resetDropped lineDelay=5/mirroredQueues=3"
                         " stale lineDelay=1 rebinds 14 retiredNative 0")
        self.assertIn("none", status.session_line(None))

    def test_parse_keeps_the_session_and_an_older_shell_has_none(self):
        f = fields()
        f[("-", "presentationSessionHex")] = [SESSION.encode().hex()]
        self.assertEqual(status.parse(f)["presentationSession"]["resetDropped"]["lineDelay"], 5)
        self.assertNotIn("presentationSession", status.parse(fields()))
        f[("-", "presentationSessionHex")] = ["zz"]
        with self.assertRaises(ValueError):
            status.parse(f)

    def test_replay_report_field_and_its_neighbours(self):
        replay = ("applied=0;skipped=0;drivers=3;presentationSession=" + SESSION
                  + ";presentation=module=SimsOnlinePresentation_test/loads:1/kinds:4/lastError:-/x;routeLines=held:0")
        self.assertEqual(some(status.session_from_replay_report(replay))["stale"]["lineDelay"], 1)
        self.assertIsNone(status.session_from_replay_report("applied=0;skipped=0;presentation=module=x"))

    def test_from_replay_report_prints_the_line_and_contacts_nothing(self):
        with tempfile.TemporaryDirectory() as directory:
            saved = Path(directory) / "replay.txt"
            saved.write_text("applied=1;presentationSession=" + SESSION + ";presentation=-", encoding="utf-8")
            with patch.object(status, "prepare") as prepare, patch.object(status, "capture") as capture, \
                    contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--from-replay-report", str(saved)]), 0)
            saved.write_text("presentationSession=session:1", encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as bad:
                self.assertEqual(status.main(["--from-replay-report", str(saved)]), 2)
        prepare.assert_not_called()
        capture.assert_not_called()
        self.assertIn("resetDropped lineDelay=5/mirroredQueues=3", out.getvalue())
        self.assertIn("unreadable", bad.getvalue())

    def test_complete_receipt_prints_the_session_line(self):
        f = fields()
        f[("-", "presentationSessionHex")] = [SESSION.encode().hex()]
        result = {"verdict": "COMPLETE", "status": status.parse(f), "raw": []}
        with tempfile.TemporaryDirectory() as directory:
            out_path = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")), \
                    patch.object(status, "capture", return_value=result), contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--out", str(out_path)]), 0)
        lines = out.getvalue().splitlines()
        self.assertEqual(json.loads(lines[0])["verdict"], "COMPLETE")
        self.assertTrue(lines[1].startswith("presentationSession: session 2"))


# CopyRecovery.Counts() and FaultedList() (SimsOnlineServerHostMod/CopyRecovery.cs): live records by state, then totals;
# the list is sim@state:ageMs:task[:stairWaiter]:held joined by "+", sorted by Sim, "-" when empty.
COUNTS = "running:2/stopRequested:1/stuck:0/faulted:1/confirmed:3/rebaselines:2/collapsed:948"
FAULTED = "72057594037927937@stopRequested:4200:991:0:12+72057594037927950@faulted:61000:1001:1:3"
MVID = "508a0f97-ceb4-46d8-9476-3c08a095e2ed"


def walk_report(recovery=COUNTS, faulted=FAULTED, sep=":"):
    """The module report with the recovery fields where the walk report puts them, beside ,wedged: and ,stuck:."""
    return report().replace(",lastError:Invalid", f",wedged:1,recovery{sep}{recovery},faulted{sep}{faulted},stuck:2"
                                                  ",lastError:Invalid", 1)


def task_fields(text, stacks):
    f = fields(text)
    f[("-", "routeTaskCount")] = [str(len(stacks))]
    f[("-", "routeTasksHex")] = ["\n".join(f"{owner}|-1|SimsOnlinePresentation_test|{MVID}|0|-1|0|0|0|0"
                                           for owner, _, _ in stacks).encode().hex()]
    f[("-", "routeTaskRuntimeHex")] = ["\n".join(f"{task}|{owner}|{MVID}|1|1|1|1|{stack.encode().hex()}"
                                                 for owner, task, stack in stacks).encode().hex()]
    return f


class RecoveryTests(unittest.TestCase):
    def test_counts_and_faulted_list_from_the_walk_report(self):
        for sep in (":", "="):
            parsed = status.parse(fields(walk_report(sep=sep)))
            self.assertEqual(parsed["routes"]["exceptions"], 6, "the route counters still read")
            recovery = parsed["recovery"]
            self.assertEqual(recovery["counts"]["collapsed"], 948)
            self.assertEqual(recovery["counts"]["faulted"], 1, "/faulted: in the counts is not the faulted list")
            self.assertEqual(recovery["faulted"][0], {"sim": 72057594037927937, "state": "stopRequested", "ageMs": 4200,
                                                      "task": 991, "stairWaiter": "0", "held": 12})
            self.assertEqual(recovery["faulted"][1]["stairWaiter"], "1")

    def test_list_without_stair_flag_and_empty_list(self):
        parsed = some(status.recovery_fields(walk_report(faulted="5@stuck:10000:77:4", recovery=COUNTS.replace(
            "stopRequested:1/stuck:0/faulted:1", "stopRequested:0/stuck:1/faulted:0"))))
        self.assertEqual(parsed["faulted"], [{"sim": 5, "state": "stuck", "ageMs": 10000, "task": 77, "stairWaiter": None,
                                              "held": 4}])
        idle = COUNTS.replace("stopRequested:1/stuck:0/faulted:1", "stopRequested:0/stuck:0/faulted:0")
        self.assertEqual(some(status.recovery_fields(walk_report(recovery=idle, faulted="-")))["faulted"], [])
        self.assertEqual(status.recovery_lines(status.recovery_fields(walk_report(recovery=idle, faulted="-"))),
                         ["recovery: running 2 stopRequested 0 stuck 0 faulted 0 confirmed 3 rebaselines 2 collapsed 948",
                          "faulted: none"])

    def test_a_fence_held_copy_names_its_fence_instead_of_a_task(self):
        counts = COUNTS.replace("stopRequested:1/stuck:0/faulted:1", "stopRequested:0/stuck:1/faulted:0")
        parsed = some(status.recovery_fields(walk_report(faulted="5@stuck:30000:fence-4097:?:217", recovery=counts)))
        self.assertEqual(parsed["faulted"], [{"sim": 5, "state": "stuck", "ageMs": 30000, "task": 0, "stairWaiter": "?",
                                              "held": 217, "fence": "4097"}])
        lines = status.recovery_lines(parsed, [])
        self.assertEqual(lines[1], "faulted: sim 5 stuck for 30000 ms, fence 4097 (no walk run) stairWaiter unknown, held 217")
        self.assertEqual(len(lines), 2, "a fence hold has no task stack to look up")
        with self.assertRaises(ValueError):
            status.recovery_fields(walk_report(faulted="5@stuck:30000:fence-x:217", recovery=counts))

    def test_a_module_from_before_copy_recovery_has_none(self):
        self.assertNotIn("recovery", status.parse(fields()))
        self.assertIsNone(status.recovery_fields(report()))
        self.assertIn("none", status.recovery_lines(None)[0])

    def test_malformed_ambiguous_or_inconsistent_recovery_refuses(self):
        bad = (walk_report(recovery=COUNTS.replace("/collapsed:948", "")),
               walk_report(faulted=FAULTED.replace("@faulted", "@running")),
               walk_report(faulted=FAULTED.replace(":1001:", ":x:")),
               walk_report(faulted=FAULTED.replace("72057594037927950@", "72057594037927937@")),
               walk_report(faulted="-"),
               walk_report() + ",recovery:" + COUNTS,
               report().replace(",lastError:Invalid", ",recovery:" + COUNTS + ",lastError:Invalid"))
        for text in bad:
            with self.subTest(text=text[-160:]), self.assertRaises(ValueError):
                status.parse(fields(text))

    def test_replay_report_carries_the_module_report(self):
        replay = ("applied=0;presentationSession=" + SESSION + ";presentation=" + walk_report() + "/start:x;routeLines=held:0")
        self.assertEqual(some(status.recovery_fields(replay))["counts"]["rebaselines"], 2)

    def test_lines_name_each_copy_and_its_task(self):
        lines = status.recovery_lines(status.recovery_fields(walk_report()))
        self.assertEqual(lines[0], "recovery: running 2 stopRequested 1 stuck 0 faulted 1 confirmed 3 rebaselines 2"
                                   " collapsed 948")
        self.assertEqual(lines[1], "faulted: sim 72057594037927937 stopRequested for 4200 ms, task 991 stairWaiter no, held 12")
        self.assertEqual(lines[2], "faulted: sim 72057594037927950 faulted for 61000 ms, task 1001 stairWaiter yes, held 3")
        self.assertEqual(len(lines), 3, "no stacks without --route-task-stacks")

    def test_route_task_stacks_print_each_faulted_task_stack_by_task_id(self):
        stack = "at Stairs.WaitForTurn()\n at Walks.RunClientRoutes()"
        parsed = status.parse(task_fields(walk_report(), [(72057594037927950, 1001, stack), (9, 500, "other")]),
                              route_task_stacks=True)
        lines = status.recovery_lines(parsed["recovery"], parsed["routeTaskRuntime"])
        text = "\n".join(lines)
        self.assertIn("  task 1001 stack (native same):\n    at Stairs.WaitForTurn()\n     at Walks.RunClientRoutes()", text)
        self.assertIn("  task 991: not among the retained callbacks read (not evidence that it returned)", text)
        self.assertNotIn("other", text, "a stack whose task is not faulted is not printed")

    def test_cli_prints_recovery_and_stacks_after_a_complete_read(self):
        parsed = status.parse(task_fields(walk_report(), [(72057594037927950, 1001, "at Stairs.Wait()")]),
                              route_task_stacks=True)
        result = {"verdict": "COMPLETE", "status": parsed, "raw": []}
        with tempfile.TemporaryDirectory() as directory:
            out_path = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")), \
                    patch.object(status, "capture", return_value=result), contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--route-task-stacks", "--out", str(out_path)]), 0)
        self.assertIn("recovery: running 2", out.getvalue())
        self.assertIn("    at Stairs.Wait()", out.getvalue())

    def test_from_walk_report_reads_text_or_a_receipt_and_contacts_nothing(self):
        parsed = status.parse(task_fields(walk_report(), [(72057594037927950, 1001, "at Stairs.Wait()")]),
                              route_task_stacks=True)
        with tempfile.TemporaryDirectory() as directory:
            text_file = Path(directory) / "walk.txt"
            text_file.write_text(walk_report(), encoding="utf-8")
            receipt = Path(directory) / "receipt.json"
            receipt.write_text(json.dumps({"verdict": "COMPLETE", "status": parsed}), encoding="utf-8")
            bad = Path(directory) / "bad.txt"
            bad.write_text(walk_report(faulted="-"), encoding="utf-8")
            with patch.object(status, "prepare") as prepare, patch.object(status, "capture") as capture:
                runs = {}
                for name, argv in (("text", ["--from-walk-report", str(text_file)]),
                                   ("receipt", ["--from-walk-report", str(receipt), "--route-task-stacks"]),
                                   ("bad", ["--from-walk-report", str(bad)]),
                                   ("replay", ["--from-replay-report", str(text_file)])):
                    with contextlib.redirect_stdout(io.StringIO()) as out:
                        runs[name] = (status.main(argv), out.getvalue())
        prepare.assert_not_called()
        capture.assert_not_called()
        self.assertEqual(runs["text"][0], 0)
        self.assertIn("task 1001 stairWaiter yes", runs["text"][1])
        self.assertNotIn("stack", runs["text"][1])
        self.assertEqual(runs["receipt"][0], 0)
        self.assertIn("  task 1001 stack (native same):\n    at Stairs.Wait()", runs["receipt"][1])
        self.assertEqual(runs["bad"], (2, runs["bad"][1]))
        self.assertIn("recovery: unreadable", runs["bad"][1])
        self.assertIn("recovery: running 2", runs["replay"][1])


# ApplyLedger.Report (SimsOnlineServerHostMod/ApplyResults.cs). MOD_APPLY is the report DedicatedServer.Tests'
# ApplyResults.ReportNestsAsOneField builds (applied, deferred by a client walk, faulted with a cleaned reason, one legacy
# claim); RIDE_APPLY has the shape a two-lots ride gives: Pz deferred by client walks, the mirror and the playout.
MOD_APPLY = ("applied:1/deferred:1/rejected:0/faulted:1/legacy:1+0/late:0/clamped:0/deferredBy:client-walk:1"
             "/rejectedBy:-/faultedBy:Bad__one_two_three_x:1/gaps:1/tracked:1/gapMaxMs:1000"
             "/gapWorst:Pz#77@Faulted:Bad__one_two_three_x/resetDropped:0")
RIDE_APPLY = ("applied:1830/deferred:412/rejected:3/faulted:0/legacy:5210+14/late:7/clamped:2"
              "/deferredBy:client-walk:288+mirror-settle:97+playout:27/rejectedBy:unbound:3/faultedBy:-"
              "/gaps:2/tracked:9/gapMaxMs:4200/gapWorst:Pz#72057594037927950@Deferred:client-walk/resetDropped:4")
QUIET_APPLY = ("applied:0/deferred:0/rejected:0/faulted:0/legacy:0+0/late:0/clamped:0/deferredBy:-/rejectedBy:-"
               "/faultedBy:-/gaps:0/tracked:0/gapMaxMs:0/gapWorst:-/resetDropped:0")


def replay_report(apply=RIDE_APPLY):
    return ("applied=12;skipped=1;drivers=3;presentationSession=" + SESSION + ";applyResults=" + apply
            + ";presentation=module=SimsOnlinePresentation_test/loads:1/kinds:4/lastError:-/x;totalApplied=99")


class ApplyResultsTests(unittest.TestCase):
    def test_the_mod_test_report_parses(self):
        apply = status.apply_results_fields(MOD_APPLY)
        self.assertEqual([apply[k] for k in status.APPLY_OUTCOMES], [1, 1, 0, 1])
        self.assertEqual((apply["legacyClaims"], apply["legacyRefusals"]), (1, 0))
        self.assertEqual(apply["deferredBy"], {"client-walk": 1})
        self.assertEqual(apply["faultedBy"], {"Bad__one_two_three_x": 1})
        self.assertEqual(apply["worst"], {"channel": "Pz", "entity": 77, "outcome": "Faulted",
                                          "why": "Bad__one_two_three_x", "ageMs": 1000})

    def test_a_ride_report_totals_by_dependency_and_names_the_worst_gap(self):
        lines = status.apply_results_lines(status.apply_results_fields(RIDE_APPLY))
        self.assertEqual(lines, [
            "applyResults: applied 1830, deferred 412 (client-walk 288, mirror-settle 97, playout 27), rejected 3"
            " (unbound 3), faulted 0; legacy 5210+14 late 7 clamped 2 resetDropped 4",
            "applyGaps: 2 open of 9 tracked, worst Pz#72057594037927950 4200 ms Deferred:client-walk"])

    def test_no_gap_has_no_worst(self):
        apply = status.apply_results_fields(QUIET_APPLY)
        self.assertIsNone(apply["worst"])
        self.assertEqual(status.apply_results_lines(apply)[1], "applyGaps: 0 open of 0 tracked")

    def test_an_older_build_prints_a_dash(self):
        self.assertIsNone(status.apply_results_from_replay_report("applied=0;skipped=0;presentation=module=x"))
        self.assertEqual(status.apply_results_lines(None), ["applyResults: -", "applyGaps: -"])
        self.assertNotIn("applyResults", status.parse(fields()))

    def test_a_later_build_s_extra_keys_are_ignored(self):
        apply = status.apply_results_fields(QUIET_APPLY + "/newKey:5")
        self.assertEqual(apply["gaps"], 0)
        self.assertNotIn("newKey", apply)

    def test_malformed_or_inconsistent_reports_refuse(self):
        for bad in ("", "applied:1", MOD_APPLY.replace("applied:1/", "applied:x/"),
                    MOD_APPLY.replace("legacy:1+0", "legacy:1"), MOD_APPLY.replace("gapWorst:Pz#77@", "gapWorst:Pz77@"),
                    MOD_APPLY.replace("gaps:1/", "gaps:0/"), QUIET_APPLY.replace("gaps:0/", "gaps:1/"),
                    MOD_APPLY + "/applied:2", MOD_APPLY.replace("deferredBy:client-walk:1", "deferredBy:client-walk")):
            with self.subTest(bad=bad[:60]), self.assertRaises(ValueError):
                status.apply_results_fields(bad)

    def test_replay_report_field_among_its_neighbours(self):
        self.assertEqual(some(status.apply_results_from_replay_report(replay_report()))["deferredBy"]["playout"], 27)
        with self.assertRaises(ValueError):
            status.apply_results_from_replay_report(replay_report() + ";applyResults=" + QUIET_APPLY)
        self.assertEqual(status.apply_results_report_lines(replay_report("applied:1")),
                         ["applyResults: unreadable (apply results without deferred,rejected,faulted,gaps,tracked,"
                          "gapMaxMs,gapWorst)"])

    def test_probe_reads_the_ledger_when_the_shell_has_one(self):
        self.assertIn('host.GetField("sApplyLedger", flags)', status.TEMPLATE)
        self.assertIn('applyResultsHex|-|', status.TEMPLATE)

    def test_parse_keeps_the_apply_results_and_a_malformed_one_is_an_error_not_a_failure(self):
        f = fields()
        f[("-", "applyResultsHex")] = [RIDE_APPLY.encode().hex()]
        self.assertEqual(status.parse(f)["applyResults"]["gaps"], 2)
        f[("-", "applyResultsHex")] = ["applied:1".encode().hex()]
        parsed = status.parse(f)
        self.assertNotIn("applyResults", parsed)
        self.assertIn("without", parsed["applyResultsError"])

    def test_from_replay_report_prints_the_apply_lines(self):
        with tempfile.TemporaryDirectory() as directory:
            saved = Path(directory) / "replay.txt"
            saved.write_text(replay_report(), encoding="utf-8")
            with patch.object(status, "capture") as capture, contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--from-replay-report", str(saved)]), 0)
        capture.assert_not_called()
        lines = out.getvalue().splitlines()
        self.assertTrue(lines[-6].startswith("applyResults: applied 1830, deferred 412 (client-walk 288"), lines[-6])
        self.assertEqual(lines[-5], "applyGaps: 2 open of 9 tracked, worst Pz#72057594037927950 4200 ms Deferred:client-walk")
        self.assertEqual(lines[-4], "reconcile: none (a module from before CopyReconcile)")
        self.assertEqual(lines[-3:], ["streamed: - (a build from before StreamedSet)",
                                      "rebuilds: - (a build from before CopyRebuild)",
                                      "authority: - (a build from before CopyAuthority)"])


# Live SACS_REPLAY 00 answers, 2026-11-18, from clients 34030 and 34031 of the counted series stack (read-only reads).
LIVE_APPLY_34030 = ("applied:932/deferred:3739/rejected:1086/faulted:0/legacy:7523+277/late:22/clamped:0"
                    "/deferredBy:attachment:3209+mirror-settle:227+playout:263+posture:40/rejectedBy:unbound:1086"
                    "/faultedBy:-/gaps:43/tracked:51/gapMaxMs:2338261/gapWorst:Pz#18031288061671317008@Deferred:attachment"
                    "/resetDropped:0")
LIVE_APPLY_34031 = ("applied:992/deferred:4105/rejected:1134/faulted:0/legacy:7289+283/late:53/clamped:0"
                    "/deferredBy:attachment:2887+mirror-settle:286+playout:894+posture:38/rejectedBy:unbound:1134"
                    "/faultedBy:-/gaps:42/tracked:51/gapMaxMs:2338655/gapWorst:Pz#18031288061671317008@Deferred:attachment"
                    "/resetDropped:0")
LIVE_SESSION = ("session:1,resets:1/last:reset,resetDropped:applyWatermarks=0/pendingPositions=0/standUpTasks=0"
                "/mirroredQueues=0/copyRecovery=0/lineDelay=0/announce=0/climb=0/playout=0,stale:applyWatermarks=0"
                "/pendingPositions=0/standUpTasks=0/mirroredQueues=0/copyRecovery=0/lineDelay=0/announce=0/climb=0"
                "/playout=2,rebinds:489/suspended:0,retiredNative:0,dropErrors:0")


def live_replay(apply, session=LIVE_SESSION):
    return ("accepted=True\napplied=0;skipped=0;drivers=29;presentationSession=" + session + ";applyResults=" + apply
            + ";presentation=module=SimsOnlinePresentation/loads:1/kinds:9/lastError:-;totalApplied=8341")


class LiveApplyResultsTests(unittest.TestCase):
    def test_both_live_clients_parse(self):
        for text, gaps, playout in ((LIVE_APPLY_34030, 43, 263), (LIVE_APPLY_34031, 42, 894)):
            with self.subTest(gaps=gaps):
                apply = status.apply_results_fields(text)
                self.assertEqual(apply["gaps"], gaps)
                self.assertEqual(apply["tracked"], 51)
                self.assertEqual(apply["deferredBy"]["playout"], playout)
                self.assertEqual(apply["rejectedBy"], {"unbound": apply["rejected"]})
                self.assertEqual((apply["worst"]["entity"], apply["worst"]["outcome"], apply["worst"]["why"]),
                                 (18031288061671317008, "Deferred", "attachment"))
        self.assertEqual(status.apply_results_lines(status.apply_results_fields(LIVE_APPLY_34030)), [
            "applyResults: applied 932, deferred 3739 (attachment 3209, mirror-settle 227, playout 263, posture 40),"
            " rejected 1086 (unbound 1086), faulted 0; legacy 7523+277 late 22 clamped 0 resetDropped 0",
            "applyGaps: 43 open of 51 tracked, worst Pz#18031288061671317008 2338261 ms Deferred:attachment"])

    def test_the_live_session_with_suspended_rebinds_parses(self):
        session = status.session_fields(LIVE_SESSION)
        self.assertEqual((session["rebinds"], session["stale"]["playout"], session["dropErrors"]), (489, 2, 0))

    def test_replay_apply_reads_the_bridge_answer(self):
        answer = subprocess.CompletedProcess([], 0, live_replay(LIVE_APPLY_34031), "")
        with patch.object(subprocess, "run", return_value=answer) as run:
            got = REAL_REPLAY_APPLY("127.0.0.1:34031")
        self.assertEqual(run.call_args[0][0][-4:], ["--endpoint", "127.0.0.1:34031", "SACS_REPLAY", "00"])
        self.assertEqual(got["applyResults"]["gaps"], 42)
        with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 1, "ERROR: no reply", "")):
            self.assertIn("exit 1", REAL_REPLAY_APPLY("127.0.0.1:34031")["error"])
        with patch.object(subprocess, "run", side_effect=subprocess.TimeoutExpired("x", 1)):
            self.assertIn("TimeoutExpired", REAL_REPLAY_APPLY("127.0.0.1:34031")["error"])
        with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, "accepted=True\napplied=0", "")):
            self.assertEqual(REAL_REPLAY_APPLY("127.0.0.1:34031"), {"applyResults": None})

    def test_apply_lines_print_when_the_native_probe_fails(self):
        failed = {"verdict": "INCOMPLETE", "raw": [], "error": "native presentation status failed"}
        replay = {"applyResults": status.apply_results_fields(LIVE_APPLY_34031)}
        with tempfile.TemporaryDirectory() as directory:
            out_path = Path(directory) / "receipt.json"
            with patch.object(status, "prepare", return_value=Path("probe.cs")), \
                    patch.object(status, "capture", return_value=failed), \
                    patch.object(status, "replay_apply", return_value=replay), \
                    contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--endpoint", "127.0.0.1:34031", "--out", str(out_path)]), 2)
            saved = json.loads(out_path.read_text(encoding="utf-8"))
        lines = out.getvalue().splitlines()
        self.assertEqual(json.loads(lines[0])["verdict"], "INCOMPLETE")
        self.assertTrue(lines[1].startswith("applyResults: applied 992, deferred 4105"), lines)
        self.assertEqual(lines[2], "applyGaps: 42 open of 51 tracked, worst Pz#18031288061671317008 2338655 ms"
                                   " Deferred:attachment")
        self.assertEqual(saved["applyResultsReplay"]["applyResults"]["gaps"], 42)

    def test_a_failed_bridge_read_falls_back_to_the_probe_or_says_why(self):
        complete = {"verdict": "COMPLETE", "raw": [], "status": {"applyResults": status.apply_results_fields(MOD_APPLY)}}
        for result, expected in ((complete, "applyGaps: 1 open of 1 tracked"),
                                 ({"verdict": "INCOMPLETE", "raw": []}, "applyResults: unreadable (SACS_REPLAY 00 exit 1")):
            with self.subTest(expected=expected), tempfile.TemporaryDirectory() as directory:
                with patch.object(status, "prepare", return_value=Path("probe.cs")), \
                        patch.object(status, "capture", return_value=result), \
                        patch.object(status, "replay_apply", return_value={"error": "SACS_REPLAY 00 exit 1: no reply"}), \
                        contextlib.redirect_stdout(io.StringIO()) as out:
                    status.main(["--out", str(Path(directory) / "r.json")])
                self.assertTrue(any(line.startswith(expected) for line in out.getvalue().splitlines()), out.getvalue())

    def test_from_replay_report_prints_apply_lines_even_when_the_session_is_unreadable(self):
        with tempfile.TemporaryDirectory() as directory:
            saved = Path(directory) / "replay.txt"
            saved.write_text(live_replay(LIVE_APPLY_34030, session="session:x"), encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--from-replay-report", str(saved)]), 2)
            saved.write_text(live_replay(LIVE_APPLY_34030), encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as good:
                self.assertEqual(status.main(["--from-replay-report", str(saved)]), 0)
        self.assertIn("presentationSession: unreadable", out.getvalue())
        self.assertIn("applyGaps: 43 open of 51 tracked", out.getvalue())
        self.assertIn("rebinds 489", good.getvalue())


# CopyReconcile.Report (sync rework piece 4, SimsOnlineServerHostMod/CopyReconcile.cs). RIDE_RECONCILE has the shape the
# design expects of a two-lots ride: hitches and a starved car leg excused, rig-336's route mismatch counted and
# repaired by re-apply, the 20:20 fence named, the faulted town Sim reported, and the unbound ids behind the rejects.
RIDE_RECONCILE = ("checked:5412/copies:4/hitches:3/starved:1/explained:gap:attachment:12+recovering:40"
                  "/mismatch:position:6+route:2/counted:gap:attachment:1+route:1"
                  "/repaired:reapply:1+resync:0+rebaseline:0+fence:1/diverged:1/faultedNative:1/fenceStuck:1"
                  "/fenceUnbound:0/unboundIds:7/unboundPersistent:2/moves:unexplained:1+portal:3/snaps:2"
                  "/worst:18031288061671317008@fence:4097:2338261")
QUIET_RECONCILE = ("checked:900/copies:2/hitches:0/starved:0/explained:-/mismatch:-/counted:-"
                   "/repaired:reapply:0+resync:0+rebaseline:0+fence:0/diverged:0/faultedNative:0/fenceStuck:0"
                   "/fenceUnbound:0/unboundIds:0/unboundPersistent:0/moves:unexplained:0+portal:0/snaps:0/worst:-")
RIDE_DIVERGED = "18031288061671317008@parent:fence-4097:31000:rebaseline"
RIDE_UNBOUND = "18031288061648153200:344:600000+18031288061648386320:120:42000"
RIDE_FENCE = "18031288061671317008@fence-4097:2338261:15047653309056706272:0:217"
RIDE_REBUILD = "18031288061648153201@faulted:61000:12:rebuild"


def reconcile_report(reconcile=RIDE_RECONCILE, diverged=RIDE_DIVERGED, unbound=RIDE_UNBOUND, fence=RIDE_FENCE,
                     rebuild=RIDE_REBUILD, sep="="):
    """CopyReconcile.Report's text."""
    return (f"reconcile{sep}{reconcile};reconcileDiverged{sep}{diverged};reconcileUnbound{sep}{unbound}"
            f";reconcileFence{sep}{fence};reconcileRebuild{sep}{rebuild}")


def reconcile_walk_report(sep="=", **parts):
    """The module report with the recovery fields in its routes= section and the reconcile report as its own sections
    after it: Report joins its five parts with ';', so it cannot sit inside routes=, whose fields end at the first ';'."""
    return walk_report().replace(";clock=", ";" + reconcile_report(sep=sep, **parts) + ";clock=", 1)


class ReconcileTests(unittest.TestCase):
    def test_the_report_parses_from_the_walk_report(self):
        for sep in ("=", ":"):
            parsed = status.parse(fields(reconcile_walk_report(sep=sep)))
            self.assertEqual(parsed["recovery"]["counts"]["collapsed"], 948, "the recovery field still reads")
            rec = parsed["reconcile"]
            self.assertEqual((rec["checked"], rec["copies"], rec["hitches"], rec["starved"]), (5412, 4, 3, 1))
            self.assertEqual(rec["explained"], {"gap:attachment": 12, "recovering": 40})
            self.assertEqual(rec["counted"], {"gap:attachment": 1, "route": 1})
            self.assertEqual(rec["repaired"], {"reapply": 1, "resync": 0, "rebaseline": 0, "fence": 1})
            self.assertEqual(rec["moves"], {"unexplained": 1, "portal": 3})
            self.assertEqual((rec["fenceUnbound"], rec["unboundPersistent"]), (0, 2))
            self.assertEqual(rec["worst"], {"sim": 18031288061671317008, "field": "fence", "value": "4097",
                                            "ageMs": 2338261})
            self.assertEqual(rec["divergedList"], [{"sim": 18031288061671317008, "field": "parent", "value": "fence-4097",
                                                    "ageMs": 31000, "rung": "rebaseline"}])
            self.assertEqual([u["id"] for u in rec["unboundList"]], [18031288061648153200, 18031288061648386320])
            self.assertEqual(rec["fenceList"], [{"sim": 18031288061671317008, "fence": "4097", "ageMs": 2338261,
                                                 "serverParent": 15047653309056706272, "copyParent": 0, "held": 217,
                                                 "unbound": False}])
            self.assertEqual(rec["rebuildList"], [{"sim": 18031288061648153201, "phase": "faulted", "ageMs": 61000,
                                                   "held": 12, "oldAlive": None}])

    def test_lines_name_the_counts_and_the_piece_each_cause_goes_to(self):
        lines = status.reconcile_lines(status.reconcile_fields(reconcile_walk_report()))
        self.assertEqual(lines[0],
                         "reconcile: checked 5412 over 4 copies; hitches 3 (piece 7), starved 1 (piece 7);"
                         " explained gap:attachment 12, recovering 40; mismatch position 6, route 2;"
                         " counted gap:attachment 1, route 1; repaired reapply 1, resync 0, rebaseline 0, fence 1;"
                         " diverged 1, faultedNative 1 (piece 5), fenceStuck 1 (piece 5), fenceUnbound 0, unboundIds 7,"
                         " unboundPersistent 2 (piece 5); moves unexplained 1 (piece 6) portal 3 (piece 6);"
                         " snaps 2 (piece 6); worst sim 18031288061671317008 fence 4097 for 2338261 ms")
        self.assertEqual(lines[1:], [
            "diverged: sim 18031288061671317008 parent fence-4097 for 31000 ms after rung rebaseline",
            "unbound: id 18031288061648153200 sent 344 lines, the first 600000 ms ago, no copy (piece 5)",
            "unbound: id 18031288061648386320 sent 120 lines, the first 42000 ms ago, no copy (piece 5)",
            "fence: sim 18031288061671317008 behind fence 4097 for 2338261 ms, server parent 15047653309056706272,"
            " copy parent 0, held 217",
            "rebuild: sim 18031288061648153201 faulted for 61000 ms, held 12: needs rebuild (piece 5)"])

    def test_an_unbound_fence_names_piece_5(self):
        rec = some(status.reconcile_fields(reconcile_walk_report(fence=RIDE_FENCE + ":unbound")))
        self.assertTrue(rec["fenceList"][0]["unbound"])
        self.assertIn("server parent unbound (piece 5)", status.reconcile_lines(rec)[4])

    def test_a_quiet_ride_prints_none_lists_and_no_piece_tags(self):
        lines = status.reconcile_lines(status.reconcile_fields(reconcile_walk_report(
            reconcile=QUIET_RECONCILE, diverged="-", unbound="-", fence="-", rebuild="-")))
        self.assertNotIn("piece", lines[0])
        self.assertNotIn("worst", lines[0])
        self.assertEqual(lines[1:], ["diverged: none", "unbound: none"])
        alone = walk_report().replace(";clock=", ";reconcile=" + QUIET_RECONCILE + ";clock=", 1)
        self.assertEqual(some(status.reconcile_fields(alone))["divergedList"], [], "the lists may be left out")

    def test_a_module_from_before_copy_reconcile_has_none(self):
        self.assertNotIn("reconcile", status.parse(fields(walk_report())))
        self.assertIsNone(status.reconcile_fields(walk_report()))
        self.assertEqual(status.reconcile_report_lines(walk_report()),
                         ["reconcile: none (a module from before CopyReconcile)"])

    def test_apply_results_unbound_reason_is_not_the_unbound_list(self):
        text = replay_report(RIDE_APPLY).replace(";presentation=", ";presentation=" + reconcile_walk_report(
            unbound="-") + "/", 1)
        self.assertEqual(some(status.reconcile_fields(text))["unboundList"], [])

    def test_malformed_or_ambiguous_reconcile_is_an_error_that_leaves_the_status_readable(self):
        bad = (reconcile_walk_report(reconcile=RIDE_RECONCILE.replace("/snaps:2", "")),
               reconcile_walk_report(reconcile=RIDE_RECONCILE.replace("checked:5412", "checked:x")),
               reconcile_walk_report(reconcile=RIDE_RECONCILE.replace("/worst:18031288061671317008@", "/worst:sim@")),
               reconcile_walk_report(diverged=RIDE_DIVERGED + "+" + RIDE_DIVERGED),
               reconcile_walk_report(unbound="1:2"),
               reconcile_walk_report(fence="5@fence-1:2:3"),
               reconcile_walk_report(rebuild=RIDE_REBUILD + "+" + RIDE_REBUILD),
               reconcile_walk_report() + ",reconcile=" + QUIET_RECONCILE)
        for text in bad:
            with self.subTest(text=text[-120:]):
                with self.assertRaises(ValueError):
                    status.reconcile_fields(text)
                parsed = status.parse(fields(text))
                self.assertIn("reconcileError", parsed)
                self.assertEqual(parsed["recovery"]["counts"]["running"], 2)
                self.assertTrue(status.reconcile_report_lines(text)[0].startswith("reconcile: unreadable"))

    def test_from_walk_report_and_from_replay_report_print_the_reconcile_lines(self):
        with tempfile.TemporaryDirectory() as directory:
            walk = Path(directory) / "walk.txt"
            walk.write_text(reconcile_walk_report(), encoding="utf-8")
            replay = Path(directory) / "replay.txt"
            replay.write_text(replay_report().replace(";presentation=", ";presentation=" + reconcile_walk_report()
                                                      + "/", 1), encoding="utf-8")
            with patch.object(status, "capture") as capture:
                runs = {}
                for name, argv in (("walk", ["--from-walk-report", str(walk)]),
                                   ("replay", ["--from-replay-report", str(replay)])):
                    with contextlib.redirect_stdout(io.StringIO()) as out:
                        runs[name] = (status.main(argv), out.getvalue().splitlines())
        capture.assert_not_called()
        for name, (code, lines) in runs.items():
            self.assertEqual(code, 0, name)
            self.assertTrue(lines[-9].startswith("reconcile: checked 5412 over 4 copies"), (name, lines[-9]))
            self.assertTrue(lines[-4].startswith("rebuild: sim 18031288061648153201"), name)
            self.assertEqual(lines[-3:], ["streamed: - (a build from before StreamedSet)",
                                          "rebuilds: - (a build from before CopyRebuild)",
                                          "authority: - (a build from before CopyAuthority)"], name)


# Piece 5 (sync rework): the retiring ledger, the attachment split, StreamedSet and CopyRebuild. The
# streamed= format is lane A's StreamedSet.Report; retired:, the split and rebuilds= are the design's.
TAXI_APPLY = ("applied:932/deferred:3739/rejected:1141/faulted:0/legacy:7523+277/late:22/clamped:0"
              "/deferredBy:attachment:3209+attachment-fault:12+attachment-run:400+parented:2500+mirror-settle:227"
              "/rejectedBy:absent:55+unbound:1086/faultedBy:-/retired:absent:55+unbound:1086/appliedBy:parent:310"
              "/gaps:2/tracked:51/gapMaxMs:31000/gapWorst:Pz#18031288061671317008@Deferred:parented/resetDropped:0")
TAXI_STREAMED = ("ids:4/bound:2/awaiting:0/absent:1/lost:1/absentBy:Po:15+Pz:40/lostBy:Pz:3/expired:6/capped:0"
                 "/rebounds:2/resetDropped:0/worst:15047653309237013968:absent:55:9000+18031288061648153200:lost:3:2600:b4")
TAXI_REBUILDS = "made:1/failed:make:1+baseline:0/dropped:12/oldAlive:1/budget:0"


class Piece5Tests(unittest.TestCase):
    def test_retired_and_applied_by_parent_read_and_print(self):
        apply = status.apply_results_fields(TAXI_APPLY)
        self.assertEqual(apply["retired"], {"absent": 55, "unbound": 1086})
        self.assertEqual(apply["appliedBy"], {"parent": 310})
        lines = status.apply_results_lines(apply)
        self.assertIn(", retired 1141 (absent 55, unbound 1086)", lines[0])
        self.assertTrue(lines[0].startswith("applyResults: applied 932 (parent 310), deferred 3739"), lines[0])
        self.assertEqual(lines[2], "attachments: total 3209 = fence 297 + fault 12 + run 400 + parented 2500;"
                                   " applied by parent 310")

    def test_a_ledger_before_piece_5_prints_no_split_and_no_retired(self):
        lines = status.apply_results_lines(status.apply_results_fields(LIVE_APPLY_34030))
        self.assertEqual(len(lines), 2)
        self.assertNotIn("retired", lines[0])

    def test_a_rejected_worst_on_a_retiring_ledger_is_named_a_defect(self):
        text = TAXI_APPLY.replace("Pz#18031288061671317008@Deferred:parented", "Pz#15047653309237013968@Rejected:absent")
        self.assertIn("a defect, piece 5", status.apply_results_lines(status.apply_results_fields(text))[1])

    def test_a_split_larger_than_the_total_is_reported_not_guessed(self):
        text = TAXI_APPLY.replace("attachment:3209+", "attachment:5+")
        line = status.apply_results_lines(status.apply_results_fields(text))[2]
        self.assertIn("does not keep attachment as the total", line)

    def test_streamed_reads_counts_kinds_and_the_worst_ids(self):
        streamed = some(status.streamed_fields("x=1;streamed=" + TAXI_STREAMED + ";y=2"))
        self.assertEqual((streamed["ids"], streamed["absent"], streamed["lost"]), (4, 1, 1))
        self.assertEqual(streamed["absentBy"], {"Po": 15, "Pz": 40})
        self.assertEqual(streamed["worst"][1], {"id": 18031288061648153200, "class": "lost", "lines": 3, "ageMs": 2600,
                                                "binding": 4})
        lines = status.streamed_lines(streamed)
        self.assertEqual(lines[0], "streamed: 4 ids: bound 2, awaiting 0, absent 1 (Po 15, Pz 40), lost 1 (Pz 3);"
                                   " expired 6 capped 0 rebounds 2 resetDropped 0")
        self.assertEqual(lines[1], "streamed: id 15047653309237013968 absent, 55 lines, the first 9000 ms ago")
        self.assertTrue(lines[2].endswith("last bound in binding 4"))

    def test_streamed_refuses_bad_counts_and_entries(self):
        for bad in (TAXI_STREAMED.replace("ids:4", "ids:5"), TAXI_STREAMED.replace("/lostBy:Pz:3", ""),
                    TAXI_STREAMED.replace(":lost:3:2600:b4", ":lost:3:2600"),
                    TAXI_STREAMED.replace("absentBy:Po:15+Pz:40", "absentBy:7"),
                    TAXI_STREAMED + ";streamed=" + TAXI_STREAMED):
            with self.assertRaises(ValueError, msg=bad[:60]):
                status.streamed_fields("streamed=" + bad)
        self.assertIsNone(status.streamed_fields("applyResults=" + QUIET_APPLY))

    def test_rebuilds_read_and_print(self):
        rebuilds = some(status.rebuilds_fields("rebuilds:" + TAXI_REBUILDS))
        self.assertEqual(rebuilds["failed"], {"make": 1, "baseline": 0})
        self.assertEqual(status.rebuilds_lines(rebuilds), [
            "rebuilds: made 1, failed 1 (make 1, baseline 0), dropped 12, old instances alive 1, refused for budget 0"])
        with self.assertRaises(ValueError):
            status.rebuilds_fields("rebuilds=made:1/failed:-")
        self.assertEqual(status.rebuilds_lines(None, "x"), ["rebuilds: unreadable (x)"])

    def test_the_piece_5_rebuild_list_names_phase_and_old_instances(self):
        text = reconcile_walk_report(rebuild="18031288061648153201@bind:6000:0:1+18031288061648153202@cooldown:9000:4:0")
        rec = some(status.reconcile_fields(text))
        self.assertEqual([(e["phase"], e["oldAlive"]) for e in rec["rebuildList"]], [("bind", 1), ("cooldown", 0)])
        lines = status.reconcile_lines(rec)
        self.assertIn("rebuild: sim 18031288061648153201 bind for 6000 ms, held 0, old instances alive 1", lines)

    def test_from_replay_report_prints_streamed_and_rebuilds(self):
        report = replay_report(TAXI_APPLY) + ";streamed=" + TAXI_STREAMED + ";rebuilds=" + TAXI_REBUILDS
        with tempfile.TemporaryDirectory() as directory:
            saved = Path(directory) / "replay.txt"
            saved.write_text(report, encoding="utf-8")
            with contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--from-replay-report", str(saved)]), 0)
        lines = out.getvalue().splitlines()
        self.assertTrue(any(line.startswith("attachments: total 3209") for line in lines), lines)
        self.assertTrue(lines[-5].startswith("streamed: 4 ids"), lines[-5])
        self.assertTrue(lines[-2].startswith("rebuilds: made 1"), lines[-2])

    def test_a_malformed_piece_5_field_does_not_hide_the_rest(self):
        lines = status.piece5_report_lines("streamed=ids:x;rebuilds=" + TAXI_REBUILDS)
        self.assertTrue(lines[0].startswith("streamed: unreadable"), lines[0])
        self.assertTrue(lines[1].startswith("rebuilds: made 1"), lines[1])


# Piece 6 (sync rework part 3): CopyAuthority.Report's authority= field, as the design writes it.
ARM_AUTHORITY = ("arm:1/walks:40/laid:20+typed:10+straight:2/rails:3/fallback:typed:stairs:2+lay-refused:1+"
                 "no-path:legs:many:2/searches:4/replans:1/ownReactions:0/tails:2/portalSteps:5"
                 "/snaps:walk-end:4+rails:2/worst:Pablo_Lopez@rails:12.09")


class AuthorityTests(unittest.TestCase):
    def test_the_arm_report_reads_and_prints(self):
        auth = some(status.authority_fields("x=1;authority=" + ARM_AUTHORITY + ";y=2"))
        self.assertTrue(auth["arm"])
        self.assertEqual(auth["plans"], {"laid": 20, "typed": 10, "straight": 2})
        self.assertEqual(auth["fallback"], {"typed:stairs": 2, "lay-refused": 1, "no-path:legs:many": 2})
        self.assertEqual(auth["snaps"], {"walk-end": 4, "rails": 2})
        self.assertEqual(auth["worst"], [{"sim": "Pablo_Lopez", "kind": "rails", "m": 12.09}])
        self.assertEqual(status.authority_lines(auth), [
            "authority: arm on, 40 walks: laid 20, typed 10, straight 2 (laid+typed 75%, the bar 80%); rails 3;"
            " fallbacks 5 (typed:stairs 2, lay-refused 1, no-path:legs:many 2); searches 4, replans 1, own reactions 0,"
            " tails 2, portal steps 5; snaps 6 (walk-end 4, rails 2); worst Pablo_Lopez@rails 12.09 m",
            "authority: the arm made 4 searches (each slot walk keeps one counted search; any other is the arm's defect)"])

    def test_an_arm_off_report_and_a_short_one_read(self):
        off = ARM_AUTHORITY.replace("arm:1", "arm:0").replace("/worst:Pablo_Lopez@rails:12.09", "/worst:-")
        lines = status.authority_lines(status.authority_fields("authority=" + off))
        self.assertEqual(len(lines), 1)  # searches are today's order with the arm off: no note
        self.assertTrue(lines[0].startswith("authority: arm off, 40 walks: laid 20, typed 10, straight 2 (laid+typed 75%);"),
                        lines[0])
        self.assertEqual(status.authority_lines(status.authority_fields("authority=arm:0")), ["authority: arm off"])
        later = status.authority_fields("authority=arm:0/walks:2/budget:3")
        self.assertEqual(status.authority_lines(later), ["authority: arm off, 2 walks; budget 3"])

    def test_refuses_a_malformed_field_and_reads_none_from_an_older_build(self):
        for bad in ("walks:4", "arm:2", "arm:1/walks:x", "arm:1/walks:1/walks:2", "arm:1/snaps:4",
                    "arm:1/laid:1+bogus:2", "arm:1/worst:Pablo", "arm:1/fallback:lay-refused"):
            with self.assertRaises(ValueError, msg=bad):
                status.authority_fields("authority=" + bad)
        with self.assertRaises(ValueError):
            status.authority_fields("authority=arm:0;authority=arm:1")
        self.assertIsNone(status.authority_fields("rebuilds=" + TAXI_REBUILDS))
        self.assertEqual(status.authority_lines(None, "x"), ["authority: unreadable (x)"])
        self.assertTrue(status.authority_report_lines("authority=arm:9")[0].startswith("authority: unreadable"))

    def test_from_walk_report_prints_the_authority_line_last_and_contacts_nothing(self):
        with tempfile.TemporaryDirectory() as directory:
            walk = Path(directory) / "walk.txt"
            walk.write_text(reconcile_walk_report() + ";authority=" + ARM_AUTHORITY, encoding="utf-8")
            with patch.object(status, "capture") as capture, contextlib.redirect_stdout(io.StringIO()) as out:
                self.assertEqual(status.main(["--from-walk-report", str(walk)]), 0)
        capture.assert_not_called()
        lines = out.getvalue().splitlines()
        self.assertTrue(lines[-2].startswith("authority: arm on, 40 walks"), lines[-2])
        self.assertTrue(lines[-1].startswith("authority: the arm made 4 searches"), lines[-1])

    def test_the_native_status_keeps_the_authority_field(self):
        parsed = status.parse(fields(reconcile_walk_report() + ";authority=" + ARM_AUTHORITY))
        self.assertEqual(parsed["authority"]["walks"], 40)
        parsed = status.parse(fields(reconcile_walk_report() + ";authority=arm:7"))
        self.assertIn("authorityError", parsed)
        self.assertIn("reconcile", parsed)


# ---- piece 7 (lane B): frames=, budget=, playout= and baselineTxn= of a saved DIAG_STATE answer.
P7_DIAG = ("ok=1;slowSteps=2;slowMax=Z:120;frames=n:1371/hist:1200.120.46.4.1/own:drain.lines:512.5+playout:80"
           "/ownMax:drain.lines:290+reconcile.repair:90/worst:333:290:43:10:drain.lines+212:20:192:7:playout"
           "+160:100:60:5:announce/kindUs:Z:2000+An:1800;budget=on:1/ms:10/ran:40.12.3/waited:5.2.1/forced:1.0.0"
           "/overMax:4.5;playout=hold_ms:200/tracks:1/taken:900/direct:3/played:880/updates:1400/barriers:0"
           "/deferred:0/catchups:0/dry:2/stalled:0/stallCaught:2/resumed:1/dropped:0/errors:0/lag_ms:210/speed:1.00"
           "/interval_ms:33.0/limited:40/limit_jumps:0/stale_tracks:0/arrivalGapMaxMs:412/stampGapMs:35"
           "/line_delay_ms:200/waiting:0/batches:10/lines:50/on_arrival:900/applied:10/late_max_ms:310/errors:0"
           "/stale:0/announce:held:0;baselineTxn=waiting:1/applied:4/deferred:2/rejected:0/faulted:0/steps:9"
           "/dropped:0/oldest:deferred.NotRiding")


class Piece7Tests(unittest.TestCase):
    def test_frames_read_and_print_with_the_decision_share(self):
        frames = status.frames_fields(P7_DIAG)
        self.assertEqual(frames["n"], 1371)
        self.assertEqual(frames["hist"], [1200, 120, 46, 4, 1])
        self.assertEqual(frames["own"], {"drain.lines": 512.5, "playout": 80})
        self.assertEqual(frames["worst"][0], {"ms": 333, "own": 290, "rest": 43, "ticks": 10, "top": "drain.lines"})
        lines = status.frames_lines(frames)
        self.assertTrue(lines[0].startswith("frames: 1371 updates; under 50 ms 1200, 50-100 120"), lines[0])
        self.assertIn("per line Z 2000 us, An 1800 us", lines[0])
        self.assertEqual(lines[1], "frames: own work at least half in 2 of 3 kept frames of 150 ms or more"
                                   " (piece 7 rule: most of them switches parts 1 and 3 on)")
        self.assertEqual(lines[2], "frame: 333 ms, own 290 (top drain.lines), rest 43, ticks 10  <- own at least half")
        self.assertNotIn("<-", lines[3])

    def test_budget_playout_and_baselines_read_and_print(self):
        self.assertEqual(status.budget_lines(status.budget_fields(P7_DIAG)),
                         ["budget: on, 10 ms an update; ran due 40, announce 12, baseline 3; waited due 5, announce 2,"
                          " baseline 1; forced due 1, announce 0, baseline 0; over the allowance at most 4.5 ms"])
        playout = status.playout_fields(P7_DIAG)
        self.assertEqual(playout["errors"], 0, "the line delay's repeated key keeps the playout's own value")
        self.assertEqual(status.playout_lines(playout),
                         ["playout: stalled 0, stallCaught 2, resumed 1, direct 3, catchups 0, limited 40,"
                          " limit_jumps 0, dry 2; arrival against stamp: arrivalGapMaxMs 412, stampGapMs 35;"
                          " hold_ms 200, lag_ms 210, line_delay_ms 200, late_max_ms 310"])
        self.assertEqual(status.baseline_lines(status.baseline_fields(P7_DIAG)),
                         ["baselineTxn: waiting 1, applied 4, deferred 2, rejected 0, faulted 0, steps 9, dropped 0,"
                          " oldest deferred.NotRiding"])

    def test_a_build_before_piece_7_and_a_malformed_field(self):
        self.assertEqual(status.piece7_report_lines("ok=1;slowSteps=0"),
                         ["frames: - (a build from before FrameLedger)", "budget: - (a build from before WorkBudget)",
                          "playout: - (no playout field)", "baselineTxn: - (a build from before BaselineTxn)"])
        bad = status.piece7_report_lines("frames=n:3/hist:1.2;budget=ms:10;baselineTxn=waiting:0/waiting:1")
        self.assertEqual(bad[0], "frames: unreadable (invalid frames hist 1.2)")
        self.assertEqual(bad[1], "budget: unreadable (budget without on)")
        self.assertEqual(bad[3], "baselineTxn: unreadable (repeated baselineTxn item waiting)")
        with self.assertRaises(ValueError):
            status.frames_fields("frames=n:1;frames=n:2")

    def test_the_cli_prints_a_saved_diag_answer(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "diag.txt"
            path.write_text(P7_DIAG, encoding="utf-8")
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                self.assertEqual(status.main(["--from-diag", str(path)]), 0)
            printed = out.getvalue().splitlines()
            self.assertTrue(printed[0].startswith("frames: 1371 updates"))
            self.assertTrue(any(line.startswith("playout: stalled 0, stallCaught 2") for line in printed))
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(status.main(["--from-diag", str(Path(tmp) / "missing.txt")]), 2)
# ---- end of piece 7's tests


if __name__ == "__main__":
    unittest.main()
