"""Offline operator checks for client2's checkpoint hold."""
import contextlib
import io
import json
import os
import sys
import tempfile
import time
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import Mock, patch
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parent))
import stackctl


class CheckpointGate(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name) / "gate"
        self.directory.mkdir()
        self.held = dict(token=uuid4().hex, playerId=2, pid=os.getpid(), gamePid=os.getpid(),
                         checkpoint="Test.sims3", requestWorldId=str(uuid4()), timeoutSeconds=120,
                         heldAtUtc=datetime.now(timezone.utc).isoformat())
        self.write_hold()
        self.outcome_path = self.directory / "outcome.json"

    def write_hold(self):
        (self.directory / "held.json").write_text(json.dumps(self.held), encoding="utf-8")

    def release(self, token=None):
        argv = ["stackctl.py", "release-client2-checkpoint", "--client2-checkpoint-gate-dir",
                str(self.directory), "--gate-token", token or self.held["token"]]
        with patch.object(sys, "argv", argv), patch.object(stackctl, "sync_ts3_pid_files",
                side_effect=AssertionError("release touched stack state")), contextlib.redirect_stdout(io.StringIO()):
            return stackctl.main()

    def test_marker_is_empty_single_use_and_exactly_correlated(self):
        # System.Text.Json writes DateTimeOffset with up to seven fractional digits.
        self.held["heldAtUtc"] = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f") + "0+00:00"
        self.write_hold()
        for invalid in (uuid4().hex, "../wrong"):
            self.assertEqual(self.release(invalid), 1)
        self.assertEqual(list(self.directory.glob("release-*")), [])
        self.assertEqual(self.release(), 0)
        self.assertEqual((self.directory / ("release-" + self.held["token"])).read_bytes(), b"")
        self.assertEqual(self.release(), 1)

    def test_expired_finished_malformed_or_dead_hold_cannot_release(self):
        original = self.held.copy()
        for change in ({"heldAtUtc": (datetime.now(timezone.utc) - timedelta(hours=1)).isoformat()},
                       {"playerId": 1}, {"timeoutSeconds": 0}, {"requestWorldId": "bad"}):
            with self.subTest(change=change):
                self.held = {**original, **change}
                self.write_hold()
                self.assertEqual(self.release(), 1)
        self.held = original
        self.write_hold()
        with patch.object(stackctl, "_pid_alive", return_value=False):
            self.assertEqual(self.release(), 1)
        with patch.object(stackctl, "_pid_alive", side_effect=[True, False]):
            self.assertEqual(self.release(), 1)
        self.outcome_path.write_text("{}", encoding="utf-8")
        self.assertEqual(self.release(), 1)
        self.assertEqual(list(self.directory.glob("release-*")), [])

    def test_boot_waits_for_matching_released_outcome(self):
        def wait(process):
            with contextlib.redirect_stdout(io.StringIO()):
                return stackctl.wait_client2_checkpoint_release(self.directory, time.monotonic() + 1, process)
        exited = Mock()
        exited.poll.return_value = 1
        self.assertEqual(wait(exited), 2)
        for token, outcome, code in ((uuid4().hex, "released", 2), (self.held["token"], "timed-out", 2),
                                     (self.held["token"], "released", 0)):
            self.outcome_path.write_text(json.dumps(dict(token=token, outcome=outcome)), encoding="utf-8")
            self.assertEqual(wait(None), code)
        self.outcome_path.unlink()
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(stackctl.wait_client2_checkpoint_release(self.directory, time.monotonic(), None), 1)

    def test_only_player_two_receives_the_requested_switches(self):
        args = stackctl.Args()
        args.client2_checkpoint_gate_dir = self.directory
        args.client2_checkpoint_gate_timeout_s = 7
        flag = "--client2-checkpoint-gate-dir"
        with patch.object(stackctl, "slot_binary", return_value=None):
            for player in (1, 3):
                self.assertNotIn(flag, stackctl._build_client_args(args, player))
            cmd = stackctl._build_client_args(args, 2)
            self.assertEqual(cmd[cmd.index(flag):cmd.index(flag) + 4],
                             [flag, str(self.directory), "--client2-checkpoint-gate-timeout-s", "7"])
            args.client2_checkpoint_gate_timeout_s = 120
            self.assertNotIn("--client2-checkpoint-gate-timeout-s", stackctl._build_client_args(args, 2))
            args.client2_checkpoint_gate_dir = None
            self.assertNotIn(flag, stackctl._build_client_args(args, 2))

    def test_actual_slot_or_debug_build_must_support_checkpoint_hold(self):
        slot = self.directory / "slot"
        debug = self.directory / "SimsOnline.Client/bin/Debug/net8.0"
        for parent in (slot, debug):
            parent.mkdir(parents=True)
        for command, folder in (([str(slot / "SimsOnline.Client.exe")], slot), (["dotnet"], debug)):
            with self.subTest(command=command), patch.object(stackctl, "REPO", str(self.directory)):
                dll = folder / "SimsOnline.Client.dll"
                with self.assertRaises(FileNotFoundError):
                    stackctl.require_checkpoint_gate_controller(command)
                dll.write_bytes(b"older assembly")
                with self.assertRaisesRegex(ValueError, "lacks checkpoint hold"):
                    stackctl.require_checkpoint_gate_controller(command)
                dll.write_bytes("checkpoint-join-held".encode("utf-16-le"))
                stackctl.require_checkpoint_gate_controller(command)

    def test_cli_rejects_stale_controller_before_fork_census_or_launch(self):
        fresh = self.directory / "unused"
        argv = ["stackctl.py", "launch-client2", "--client2-checkpoint-gate-dir", str(fresh)]
        with patch.object(sys, "argv", argv), patch.dict(os.environ, {
                "SIMSONLINE_WORLD_FROM_SERVER": "1", "SIMSONLINE_CLIENT_SAVES_DIR": str(self.directory),
                "SIMSONLINE_CLIENT_ATTACH_PID": ""}), patch.object(stackctl, "slot_binary",
                return_value=str(self.directory / "SimsOnline.Client.exe")), patch.object(stackctl,
                "launch_fork_census", side_effect=AssertionError("launch preflight was bypassed")), \
                contextlib.redirect_stderr(io.StringIO()) as errors:
            with self.assertRaises(SystemExit) as ex:
                stackctl.main()
            self.assertEqual(ex.exception.code, 2)
            self.assertIn("SimsOnline.Client.dll", errors.getvalue())
        self.assertFalse(fresh.exists())

    def test_gated_boot_checks_receipt_before_public_readiness(self):
        args = stackctl.Args()
        args.front_door = True
        args.client2_checkpoint_gate_dir = self.directory
        with patch.object(stackctl, "ensure_mod_synced", return_value=True), \
                patch.object(stackctl, "cmd_launch", return_value=0), \
                patch.object(stackctl, "wait_client2_checkpoint_release", return_value=2) as wait, \
                patch.object(stackctl, "_wait_front_door_ready", return_value=0) as readiness:
            self.assertEqual(stackctl.cmd_boot("boot-client2", args, None), 2)
            self.assertEqual(wait.call_args.args[0], self.directory)
            readiness.assert_not_called()
            wait.return_value = 0
            self.assertEqual(stackctl.cmd_boot("boot-client2", args, None), 0)
            readiness.assert_called_once()


if __name__ == "__main__":
    unittest.main()
