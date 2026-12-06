"""teardown is verified before a client can rejoin. No real processes."""

from __future__ import annotations

import contextlib
import ctypes
import io
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import stackctl  # noqa: E402

PID_ALIVE = stackctl._pid_alive


class Cleanup(unittest.TestCase):
    def setUp(self):
        omo = Path(__file__).resolve().parents[1] / ".omo"
        omo.mkdir(exist_ok=True)
        self.tmp = tempfile.TemporaryDirectory(dir=omo)
        self.addCleanup(self.tmp.cleanup)
        self.pid = Path(self.tmp.name) / "client2-ts3.pid"
        self.pid.write_text("103", encoding="utf-8")
        self.args = SimpleNamespace(
            sandboxie_box2="Client3Box",
            sandboxie_start="S:/Start.exe",
            json_mode=False,
            client_wineprefix=None,
            require_client=False,
        )
        self.plat = SimpleNamespace(is_linux=False)
        self.box = [103, 104]  # game and a detached sandbox descendant
        self.calls = []
        self.refuse = False
        self.patches = [
            mock.patch.object(
                stackctl,
                "client_files",
                return_value={"role": "client2", "pid": str(self.pid), "state": str(self.pid) + ".state"},
            ),
            mock.patch.object(stackctl, "get_controller_pids_by_role", return_value=[]),
            mock.patch.object(stackctl, "_pid_alive", side_effect=lambda pid: pid in self.box),
            mock.patch.object(stackctl.subprocess, "run", side_effect=self.fake_run),
            mock.patch.object(stackctl.sys, "platform", "win32"),
            mock.patch.object(stackctl.time, "monotonic", side_effect=range(0, 1000, 20)),
            mock.patch.object(stackctl.time, "sleep", side_effect=AssertionError("no test sleeps")),
        ]
        for patch in self.patches:
            patch.start()
            self.addCleanup(patch.stop)

    def fake_run(self, cmd, **kwargs):
        self.calls.append(cmd)
        if cmd[-1] == "/listpids":
            return SimpleNamespace(returncode=0, stdout="\n".join(map(str, [len(self.box), *self.box])), stderr="")
        if cmd[-1] == "/terminate":
            if not self.refuse:
                self.box.clear()
            return SimpleNamespace(returncode=int(self.refuse), stdout="", stderr="access denied")
        if cmd[0] == "taskkill":
            if not self.refuse:
                self.box[:] = [p for p in self.box if str(p) != cmd[cmd.index("/PID") + 1]]
            return SimpleNamespace(returncode=int(self.refuse), stdout="", stderr="access denied")
        raise AssertionError(f"unexpected real command: {cmd}")

    def test_client2_down_terminates_and_verifies_only_its_box(self):
        with contextlib.redirect_stdout(io.StringIO()):
            result = stackctl.cmd_client_down(self.args, self.plat, 2)
        self.assertEqual(result, 0)
        self.assertEqual(self.box, [])
        self.assertFalse(self.pid.exists())
        self.assertIn(["S:/Start.exe", "/box:Client3Box", "/terminate"], self.calls)
        self.assertEqual(self.calls[-1], ["S:/Start.exe", "/box:Client3Box", "/listpids"])

    def test_refused_cleanup_fails_and_preserves_pid(self):
        self.refuse = True
        with contextlib.redirect_stdout(io.StringIO()):
            result = stackctl.cmd_client_down(self.args, self.plat, 2)
        self.assertEqual(result, 1)
        self.assertTrue(self.pid.exists())
        self.assertEqual(self.box, [103, 104])

    def test_surviving_descendant_fails_even_when_terminate_reports_success(self):
        self.refuse = True
        real_run = self.fake_run

        def lying_terminate(cmd, **kwargs):
            result = real_run(cmd, **kwargs)
            if cmd[-1] == "/terminate":
                result.returncode = 0
            return result

        with mock.patch.object(stackctl.subprocess, "run", side_effect=lying_terminate):
            self.assertFalse(stackctl.stop_client_sandbox(self.args, self.plat, 2))
        self.assertTrue(self.pid.exists())

    def test_bad_enumeration_fails_closed_without_termination(self):
        for stdout in ("", "2\n103", "garbage", "0\n103"):
            with (
                self.subTest(stdout=stdout),
                mock.patch.object(
                    stackctl.subprocess, "run", return_value=SimpleNamespace(returncode=0, stdout=stdout, stderr="")
                ) as run,
            ):
                self.assertFalse(stackctl.stop_client_sandbox(self.args, self.plat, 2))
                self.assertEqual(run.call_count, 1)

    def test_timed_out_enumeration_preserves_partial_output_without_termination(self):
        for stdout, stderr in ((b"0\r\n", b"diagnostic warning"), ("0\r\n", "diagnostic warning")):
            with (
                self.subTest(stdout=stdout),
                mock.patch.object(
                    stackctl.subprocess,
                    "run",
                    side_effect=stackctl.subprocess.TimeoutExpired(
                        ["S:/Start.exe", "/box:Client3Box", "/listpids"],
                        15,
                        output=stdout,
                        stderr=stderr,
                    ),
                ) as run,
                contextlib.redirect_stdout(io.StringIO()) as output,
            ):
                self.assertFalse(stackctl.stop_client_sandbox(self.args, self.plat, 2))
                self.assertIn("stdout='0\\r\\n'", output.getvalue())
                self.assertIn("stderr='diagnostic warning'", output.getvalue())
                self.assertEqual(run.call_count, 1)

    def test_native_game_kill_uses_tree_and_propagates_failure(self):
        self.args.sandboxie_box2 = ""
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(stackctl.cmd_client_down(self.args, self.plat, 2), 0)
        self.assertIn(["taskkill", "/F", "/PID", "103", "/T"], self.calls)
        self.pid.write_text("103", encoding="utf-8")
        self.box.append(103)
        self.refuse = True
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(stackctl.cmd_client_down(self.args, self.plat, 2), 1)
        self.assertTrue(self.pid.exists())

    def test_restart_does_not_launch_after_cleanup_failure(self):
        with (
            mock.patch.object(stackctl, "_stop_client1", return_value=False),
            mock.patch.object(stackctl, "ensure_client_wineprefix"),
            mock.patch.object(stackctl, "launch_client") as launch,
        ):
            self.assertEqual(stackctl.cmd_launch("launch-client-restart", self.args, self.plat), 1)
            launch.assert_not_called()

    def launch_context(self, launch):
        files = {key: str(Path(self.tmp.name) / key) for key in ("state", "log", "snapshot", "bridge_log")}
        files.update(role="client2", pid=str(self.pid), bridgectl="127.0.0.1:34031")
        context = contextlib.ExitStack()
        for patch in (
            mock.patch.object(stackctl, "Platform", return_value=self.plat),
            mock.patch.object(stackctl, "client_files", return_value=files),
            mock.patch.object(stackctl, "client_wineprefix", return_value=None),
            mock.patch.object(stackctl, "stop_zombie_client_controller"),
            mock.patch.object(stackctl, "test_listener", return_value=False),
            mock.patch.object(stackctl, "warn_client_env"),
            mock.patch.object(stackctl, "save_run_logs"),
            mock.patch.object(stackctl, "_build_client_args", return_value=["controller"]),
            mock.patch.object(stackctl, "launch_controller", side_effect=launch),
            mock.patch.dict(stackctl._launch_procs, clear=True),
        ):
            context.enter_context(patch)
        return context

    def test_spawn_cleans_untracked_box_before_launching_controller(self):
        self.pid.unlink()
        identity = Path(str(self.pid) + ".identity.json")
        identity.write_text("old identity", encoding="utf-8")
        self.box[:] = [104]
        launched = []

        def launch(*args):
            self.assertEqual(self.box, [], "An untracked sandbox process must be gone before spawning.")
            self.assertFalse(identity.exists(), "A new launch must discard the old process identity.")
            launched.append(args)

        with self.launch_context(launch), mock.patch.dict(stackctl.os.environ, {}, clear=True):
            stackctl.launch_client(self.args, player_id=2, skip_orphan_kill=True)
        self.assertEqual(len(launched), 1)
        self.assertIn(["S:/Start.exe", "/box:Client3Box", "/terminate"], self.calls)

    def test_spawn_cleanup_failure_preserves_ownership_and_refuses_launch(self):
        self.refuse = True
        launch = mock.Mock()
        with self.launch_context(launch), mock.patch.dict(stackctl.os.environ, {}, clear=True):
            with self.assertRaises(SystemExit) as error:
                stackctl.launch_client(self.args, player_id=2, skip_orphan_kill=True)
        self.assertEqual(error.exception.code, 1)
        launch.assert_not_called()
        self.assertTrue(self.pid.exists())

    def test_warm_attach_does_not_terminate_its_existing_game(self):
        launch = mock.Mock()
        identity = Path(str(self.pid) + ".identity.json")
        identity.write_text("original identity", encoding="utf-8")
        with (
            self.launch_context(launch),
            mock.patch.dict(stackctl.os.environ, {"SIMSONLINE_CLIENT_ATTACH_PID": "103"}, clear=True),
        ):
            stackctl.launch_client(self.args, player_id=2, skip_orphan_kill=True)
        launch.assert_called_once()
        self.assertEqual(self.box, [103, 104])
        self.assertEqual(identity.read_text(encoding="utf-8"), "original identity")
        self.assertNotIn(["S:/Start.exe", "/box:Client3Box", "/terminate"], self.calls)

    def test_boot_propagates_launch_failure_before_readiness(self):
        self.args.skip_mod_sync = True
        with (
            mock.patch.object(stackctl, "ensure_mod_synced", return_value=True),
            mock.patch.object(stackctl, "cmd_launch", return_value=1),
            mock.patch.object(stackctl, "get_readiness_snapshot") as readiness,
        ):
            self.assertEqual(stackctl.cmd_boot("boot-client-restart", self.args, self.plat), 1)
            readiness.assert_not_called()

    def test_process_absence_requires_successful_exact_pid_query(self):
        kernel32 = mock.Mock()
        windll = SimpleNamespace(kernel32=kernel32)

        def set_exit_code(code):
            def _get_exit_code(handle, out_ptr):
                out_ptr._obj.value = code
                return 1
            return _get_exit_code

        with mock.patch.object(ctypes, "windll", windll, create=True):
            kernel32.OpenProcess.return_value = 777
            kernel32.GetExitCodeProcess.side_effect = set_exit_code(0)
            self.assertFalse(PID_ALIVE(103))
            kernel32.OpenProcess.assert_called_with(0x1000, False, 103)
            kernel32.CloseHandle.assert_called_with(777)

            kernel32.CloseHandle.reset_mock()
            kernel32.GetExitCodeProcess.side_effect = set_exit_code(259)
            self.assertTrue(PID_ALIVE(103))
            kernel32.CloseHandle.assert_called_with(777)

            kernel32.OpenProcess.return_value = 0
            kernel32.GetLastError.return_value = 5  # ERROR_ACCESS_DENIED
            self.assertTrue(PID_ALIVE(103))

            kernel32.GetLastError.return_value = 87  # ERROR_INVALID_PARAMETER
            self.assertFalse(PID_ALIVE(103))

            kernel32.GetLastError.return_value = 6  # ERROR_INVALID_HANDLE
            with self.assertRaises(OSError):
                PID_ALIVE(103)

            kernel32.CloseHandle.reset_mock()
            kernel32.OpenProcess.return_value = 888
            kernel32.GetExitCodeProcess.side_effect = lambda h, out_ptr: 0
            kernel32.GetLastError.return_value = 6
            with self.assertRaises(OSError):
                PID_ALIVE(103)
            kernel32.CloseHandle.assert_called_with(888)

            self.assertFalse(PID_ALIVE(0))
            self.assertFalse(PID_ALIVE(-5))

        with (
            mock.patch.object(stackctl.sys, "platform", "linux"),
            mock.patch.object(stackctl.os, "kill") as kill,
        ):
            self.assertTrue(PID_ALIVE(103))
            kill.assert_called_once_with(103, 0)
            kill.side_effect = ProcessLookupError()
            self.assertFalse(PID_ALIVE(103))
            kill.side_effect = PermissionError()
            self.assertFalse(PID_ALIVE(103))

    def test_failed_absence_query_cannot_pass_cleanup(self):
        with mock.patch.object(stackctl, "_pid_alive", side_effect=OSError("query failed")):
            self.assertFalse(stackctl.wait_processes_gone([103]))


class ControllerLaunch(unittest.TestCase):
    def launch(self, platform, current_desktop="Default", env_overrides=None):
        env_patch = env_overrides if env_overrides is not None else {}
        with (
            mock.patch.dict(stackctl.os.environ, env_patch),
            mock.patch.object(stackctl.os, "name", platform),
            mock.patch.object(stackctl.os, "makedirs"),
            mock.patch.object(stackctl, "Path"),
            mock.patch.object(stackctl, "current_windows_desktop", return_value=current_desktop),
            mock.patch.object(stackctl, "launch_fork_census", return_value={"state": "fork"}),
            mock.patch.object(stackctl.fork_census, "write_evidence"),
            mock.patch("builtins.open", mock.mock_open()),
            mock.patch.object(stackctl, "new_role_env", return_value={"SIMSONLINE_ROLE": "client2"}),
            mock.patch.object(stackctl.subprocess, "CREATE_NEW_CONSOLE", 16, create=True),
            mock.patch.object(stackctl.subprocess, "STARTF_USESHOWWINDOW", 1, create=True),
            mock.patch.object(stackctl.subprocess, "SW_HIDE", 0, create=True),
            mock.patch.object(
                stackctl.subprocess,
                "STARTUPINFO",
                side_effect=lambda: SimpleNamespace(dwFlags=0, wShowWindow=None),
                create=True,
            ),
            mock.patch.object(stackctl.subprocess, "Popen") as process,
        ):
            if stackctl.WINDOWS_DESKTOP_ENV not in env_patch:
                stackctl.os.environ.pop(stackctl.WINDOWS_DESKTOP_ENV, None)
            launched = stackctl.launch_controller(
                ["controller"], "client2", "run/client2.log", "repo", {"EXPLICIT": "value"}
            )
        self.assertIs(launched, process.return_value)
        self.assertEqual(process.call_args.kwargs["env"]["SIMSONLINE_ROLE"], "client2")
        self.assertEqual(process.call_args.kwargs["env"]["EXPLICIT"], "value")
        return process.call_args.kwargs

    def test_windows_controller_has_its_own_hidden_console(self):
        kwargs = self.launch("nt")
        self.assertEqual(kwargs.get("creationflags", 0) & 16, 16)
        self.assertEqual(kwargs["startupinfo"].wShowWindow, 0)
        self.assertEqual(kwargs["startupinfo"].dwFlags & 1, 1)
        self.assertFalse(kwargs.get("start_new_session", False))

    def test_posix_controller_keeps_its_independent_session(self):
        kwargs = self.launch("posix")
        self.assertTrue(kwargs.get("start_new_session", False))
        self.assertEqual(kwargs.get("creationflags", 0), 0)

    def test_windows_controller_uses_default_desktop_when_on_virtual_desktop(self):
        with (
            mock.patch.dict(stackctl.os.environ, {}, clear=False),
            mock.patch.object(stackctl.os, "name", "nt"),
            mock.patch.object(stackctl.os, "makedirs"),
            mock.patch.object(stackctl, "Path"),
            mock.patch.object(stackctl, "current_windows_desktop", return_value="exebox-QIOSG6H3XW3ED5ONJOIESGC3KJ"),
            mock.patch.object(stackctl, "launch_fork_census", return_value={"state": "fork"}),
            mock.patch.object(stackctl.fork_census, "write_evidence"),
            mock.patch("builtins.open", mock.mock_open()),
            mock.patch.object(stackctl, "new_role_env", return_value={"SIMSONLINE_ROLE": "server"}),
            mock.patch.object(stackctl.subprocess, "CREATE_NEW_CONSOLE", 16, create=True),
            mock.patch.object(stackctl.subprocess, "STARTF_USESHOWWINDOW", 1, create=True),
            mock.patch.object(stackctl.subprocess, "SW_HIDE", 0, create=True),
            mock.patch.object(
                stackctl.subprocess,
                "STARTUPINFO",
                side_effect=lambda: SimpleNamespace(dwFlags=0, wShowWindow=None),
                create=True,
            ),
            mock.patch.object(stackctl, "spawn_on_windows_desktop") as spawn_desktop,
            mock.patch.object(stackctl.subprocess, "Popen") as popen,
        ):
            stackctl.os.environ.pop(stackctl.WINDOWS_DESKTOP_ENV, None)
            launched = stackctl.launch_controller(["server.exe"], "server", "run/server.log", "repo")
        self.assertIs(launched, spawn_desktop.return_value)
        popen.assert_not_called()
        self.assertEqual(spawn_desktop.call_args.kwargs["desktop"], r"WinSta0\Default")
        self.assertEqual(spawn_desktop.call_args.kwargs["cwd"], "repo")
        self.assertEqual(spawn_desktop.call_args.kwargs["env"]["SIMSONLINE_ROLE"], "server")

    def test_resolve_windows_desktop_and_cli_flag(self):
        with mock.patch.dict(stackctl.os.environ, {}, clear=True):
            self.assertEqual(stackctl.resolve_windows_desktop(None, "exebox-ABC"), r"WinSta0\Default")
            self.assertIsNone(stackctl.resolve_windows_desktop(None, "Default"))
            self.assertIsNone(stackctl.resolve_windows_desktop("inherit", "exebox-ABC"))
            self.assertIsNone(stackctl.resolve_windows_desktop("0", "exebox-ABC"))
            self.assertEqual(stackctl.resolve_windows_desktop("Default", "Default"), r"WinSta0\Default")
            self.assertEqual(stackctl.resolve_windows_desktop(r"WinSta0\Default", "Default"), r"WinSta0\Default")
        with (
            mock.patch.dict(stackctl.os.environ, {}, clear=False),
            mock.patch.object(sys, "argv", ["stackctl.py", "launch-server", "--windows-desktop", r"WinSta0\Default"]),
            mock.patch.object(stackctl, "launch_fork_census", return_value={"state": "fork"}),
            mock.patch.object(stackctl.fork_census, "write_evidence"),
            mock.patch.object(stackctl, "cmd_launch", return_value=0) as cmd_launch,
            mock.patch.object(stackctl, "sync_ts3_pid_files"),
        ):
            stackctl.os.environ.pop(stackctl.WINDOWS_DESKTOP_ENV, None)
            self.assertEqual(stackctl.main(), 0)
            self.assertEqual(cmd_launch.call_args.args[1].windows_desktop, r"WinSta0\Default")
            self.assertEqual(stackctl.os.environ.get(stackctl.WINDOWS_DESKTOP_ENV), r"WinSta0\Default")


class DesktopSpawn(unittest.TestCase):
    @unittest.skipUnless(os.name == "nt", "Windows desktop spawn requires Windows")
    def test_capture_output_caller_returns_immediately_while_detached_child_stays_alive(self):
        scripts_dir = str(Path(__file__).resolve().parent)
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        out_path = Path(tmp.name) / "child.out"
        err_path = Path(tmp.name) / "child.err"
        helper = (
            "import os, subprocess, sys; "
            f"sys.path.insert(0, {scripts_dir!r}); "
            "import stackctl; "
            f"out_f = open({str(out_path)!r}, 'w'); "
            f"err_f = open({str(err_path)!r}, 'w'); "
            "si = subprocess.STARTUPINFO(); "
            "si.dwFlags |= subprocess.STARTF_USESHOWWINDOW; "
            "si.wShowWindow = subprocess.SW_HIDE; "
            "desktop = stackctl.current_windows_desktop() or r'WinSta0\\Default'; "
            "proc = stackctl.spawn_on_windows_desktop("
            "[sys.executable, '-c', 'import time; time.sleep(30)'], "
            "stdout=out_f, stderr=err_f, cwd=os.getcwd(), env=os.environ.copy(), "
            "creationflags=subprocess.CREATE_NEW_CONSOLE, startupinfo=si, desktop=desktop); "
            "out_f.close(); err_f.close(); "
            "print(proc.pid)"
        )
        result = subprocess.run(
            [sys.executable, "-c", helper],
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        child_pid = int(result.stdout.strip())

        def _kill_child():
            handle = ctypes.windll.kernel32.OpenProcess(0x0001 | 0x00100000, False, child_pid)
            if handle:
                try:
                    ctypes.windll.kernel32.TerminateProcess(handle, 1)
                    ctypes.windll.kernel32.WaitForSingleObject(handle, 5000)
                finally:
                    ctypes.windll.kernel32.CloseHandle(handle)

        self.addCleanup(_kill_child)
        self.assertTrue(PID_ALIVE(child_pid), "Detached desktop child must remain alive after caller exits")

    def _run_mocked_spawn(self, stdout, stderr, create_ok=1):
        kernel32 = mock.Mock()
        attr_calls = {"init": 0, "update": [], "delete": 0, "create": []}

        def init_attr(lp_list, count, flags, size_ptr):
            attr_calls["init"] += 1
            if lp_list is None:
                size_ptr._obj.value = 48
                return 0
            return 1

        def update_attr(lp_list, flags, attr, value, size, prev, ret_size):
            count = size // ctypes.sizeof(ctypes.c_void_p)
            ptr = ctypes.cast(value, ctypes.POINTER(ctypes.c_void_p))
            handles = [int(ptr[i] or 0) for i in range(count)]
            attr_calls["update"].append((int(attr), handles))
            return 1

        def delete_attr(lp_list):
            attr_calls["delete"] += 1

        def create_proc(app, cmdline, pa, ta, inherit, flags, env_buf, cwd, si_ptr, pi_ptr):
            si_ex = si_ptr._obj
            attr_calls["create"].append({
                "inherit": bool(inherit),
                "flags": int(flags),
                "dwFlags": int(si_ex.StartupInfo.dwFlags),
                "lpDesktop": si_ex.StartupInfo.lpDesktop,
                "hStdInput": si_ex.StartupInfo.hStdInput,
                "hStdOutput": si_ex.StartupInfo.hStdOutput,
                "hStdError": si_ex.StartupInfo.hStdError,
                "has_attr_list": bool(si_ex.lpAttributeList),
            })
            pi_ptr._obj.dwProcessId = 4321
            pi_ptr._obj.hProcess = 999
            pi_ptr._obj.hThread = 888
            return create_ok

        kernel32.InitializeProcThreadAttributeList.side_effect = init_attr
        kernel32.UpdateProcThreadAttribute.side_effect = update_attr
        kernel32.DeleteProcThreadAttributeList.side_effect = delete_attr
        kernel32.CreateProcessW.side_effect = create_proc

        last_err = mock.Mock(side_effect=[122] if create_ok else [122, 5])
        win_err = mock.Mock(side_effect=lambda code: OSError(f"WinError {code}"))
        with (
            mock.patch.object(ctypes, "WinDLL", return_value=kernel32, create=True),
            mock.patch.object(ctypes, "get_last_error", last_err, create=True),
            mock.patch.object(ctypes, "WinError", win_err, create=True),
            mock.patch.dict(sys.modules, {"msvcrt": SimpleNamespace(get_osfhandle=lambda fd: 1000 + fd)}),
            mock.patch.object(stackctl.os, "get_handle_inheritable", return_value=False, create=True),
            mock.patch.object(stackctl.os, "set_handle_inheritable", create=True) as set_inh,
        ):
            si = SimpleNamespace(dwFlags=1, wShowWindow=0)
            if create_ok:
                proc = stackctl.spawn_on_windows_desktop(
                    ["app.exe"], stdout=stdout, stderr=stderr, cwd=".", env={"A": "1"},
                    creationflags=16, startupinfo=si, desktop=r"WinSta0\Default",
                )
                return proc, attr_calls, set_inh, kernel32
            with self.assertRaises(OSError):
                stackctl.spawn_on_windows_desktop(
                    ["app.exe"], stdout=stdout, stderr=stderr, cwd=".", env={"A": "1"},
                    creationflags=16, startupinfo=si, desktop=r"WinSta0\Default",
                )
            return None, attr_calls, set_inh, kernel32

    def test_spawn_on_windows_desktop_disables_inheritance_when_unredirected(self):
        proc, calls, set_inh, _ = self._run_mocked_spawn(stdout=None, stderr=None)
        self.assertEqual(proc.pid, 4321)
        self.assertEqual(calls["init"], 0)
        self.assertEqual(calls["update"], [])
        self.assertEqual(calls["delete"], 0)
        created = calls["create"][0]
        self.assertFalse(created["inherit"])
        self.assertTrue(created["flags"] & 0x00080000)  # EXTENDED_STARTUPINFO_PRESENT
        self.assertFalse(created["dwFlags"] & 0x00000100)  # no STARTF_USESTDHANDLES
        self.assertFalse(created["has_attr_list"])
        set_inh.assert_not_called()

    def test_spawn_on_windows_desktop_dedups_handles_and_cleans_up_on_failure(self):
        shared = SimpleNamespace(fileno=lambda: 7)
        _, calls, set_inh, _ = self._run_mocked_spawn(stdout=shared, stderr=shared, create_ok=0)
        self.assertEqual(calls["init"], 2)
        self.assertEqual(calls["update"], [(0x00020002, [1007])])
        self.assertEqual(calls["delete"], 1)
        created = calls["create"][0]
        self.assertTrue(created["inherit"])
        self.assertTrue(created["flags"] & 0x00080000)
        self.assertTrue(created["dwFlags"] & 0x00000100)
        self.assertIsNone(created["hStdInput"])
        self.assertTrue(created["has_attr_list"])
        self.assertEqual(set_inh.call_args_list, [mock.call(1007, True), mock.call(1007, False)])


GAME_STYLE = "[options]\r\nedgescrolling = 0\r\n\r\nsimquality = 3\r\n\r\ntexturequality = 2\r\n\r\ntreequality = 3\r\n\r\n"


class PinOptions(unittest.TestCase):
    def test_sets_both_keys_and_keeps_the_rest(self):
        text, changed = stackctl.pin_options(GAME_STYLE)
        self.assertEqual(changed, ["simquality", "texturequality"])
        self.assertEqual(text, GAME_STYLE.replace("simquality = 3", "simquality = 1")
                         .replace("texturequality = 2", "texturequality = 1"))

    def test_already_pinned_is_unchanged(self):
        pinned, _ = stackctl.pin_options(GAME_STYLE)
        again, changed = stackctl.pin_options(pinned)
        self.assertEqual(changed, [])
        self.assertIs(again, pinned)

    def test_missing_key_is_added_in_the_file_style(self):
        text, changed = stackctl.pin_options("[options]\r\nsimquality = 1\r\n\r\n")
        self.assertEqual(changed, ["texturequality"])
        self.assertEqual(text, "[options]\r\nsimquality = 1\r\n\r\ntexturequality = 1\r\n\r\n")

    def test_lf_file_and_odd_spacing(self):
        text, changed = stackctl.pin_options("[options]\nSimQuality=2\ntexturequality   =  1\n")
        self.assertEqual(changed, ["simquality"])
        self.assertEqual(text, "[options]\nsimquality = 1\ntexturequality   =  1\n")


class PinServerQuality(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.profile = Path(self.tmp.name) / "Documents" / "Electronic Arts" / "The Sims 3"
        self.profile.mkdir(parents=True)
        self.ini = self.profile / "Options.ini"
        env = mock.patch.dict(os.environ, {"SIMSONLINE_REAL_PROFILE": ""})
        env.start()
        self.addCleanup(env.stop)
        self.plat = SimpleNamespace(home_dir=self.tmp.name)

    def test_profile_is_documents_under_home(self):
        self.assertEqual(stackctl.server_options_ini(self.plat), str(self.ini))

    def test_profile_override(self):
        with mock.patch.dict(os.environ, {"SIMSONLINE_REAL_PROFILE": "X:/p"}):
            self.assertEqual(stackctl.server_options_ini(self.plat), os.path.join("X:/p", "Options.ini"))

    def test_rewrites_the_file(self):
        self.ini.write_bytes(GAME_STYLE.encode())
        status = stackctl.pin_server_quality(SimpleNamespace(keep_server_quality=False), self.plat)
        self.assertIn("set simquality=1, texturequality=1", status)
        data = self.ini.read_bytes().decode()
        self.assertIn("\r\nsimquality = 1\r\n", data)
        self.assertIn("\r\ntexturequality = 1\r\n", data)
        self.assertIn("treequality = 3", data)
        self.assertFalse((self.profile / "Options.ini.stackctl-tmp").exists())

    def test_flag_leaves_the_file(self):
        self.ini.write_bytes(GAME_STYLE.encode())
        status = stackctl.pin_server_quality(SimpleNamespace(keep_server_quality=True), self.plat)
        self.assertIn("--keep-server-quality", status)
        self.assertEqual(self.ini.read_bytes(), GAME_STYLE.encode())

    def test_missing_file_is_not_created(self):
        status = stackctl.pin_server_quality(SimpleNamespace(keep_server_quality=False), self.plat)
        self.assertIn("no Options.ini", status)
        self.assertFalse(self.ini.exists())

    def test_flag_parses_and_defaults_off(self):
        self.assertFalse(stackctl.Args.keep_server_quality)

    def test_launch_server_pins_before_the_controller_starts(self):
        order = []
        args = SimpleNamespace(json_mode=False, endpoint="127.0.0.1:1")
        with (
            mock.patch.object(stackctl, "_front_door_enabled", return_value=False),
            mock.patch.object(stackctl, "_server_controller_pids", return_value=[]),
            mock.patch.object(stackctl, "save_run_logs"),
            mock.patch.object(stackctl, "_build_server_args", return_value=["x"]),
            mock.patch.object(stackctl, "pin_server_quality", side_effect=lambda *a: order.append("pin") or "ok"),
            mock.patch.object(stackctl, "launch_controller", side_effect=lambda *a: order.append("launch")),
            mock.patch.object(stackctl, "cprint"),
            mock.patch.object(stackctl.os.path, "exists", return_value=False),
        ):
            stackctl.launch_server(args)
        self.assertEqual(order, ["pin", "launch"])


if __name__ == "__main__":
    unittest.main()
