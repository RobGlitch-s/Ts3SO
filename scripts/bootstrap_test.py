"""Offline unit tests for scripts/bootstrap.py (zero real TS3 dependency).

    python -m pytest scripts/bootstrap_test.py
    python -m unittest scripts.bootstrap_test
"""

from __future__ import annotations

import contextlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

SCRIPTS_DIR = Path(__file__).resolve().parent
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

import bootstrap  # noqa: E402


def _make_fake_save(folder: Path, files: dict[str, bytes] | None = None) -> Path:
    folder.mkdir(parents=True, exist_ok=True)
    payloads = files or {
        "Sunset Valley_0x0859db3c.nhd": b"nhd-payload-v1",
        "Meta.data": b"meta-payload",
        "TravelDB.package": b"travel-db",
    }
    for rel, data in payloads.items():
        target = folder / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
    return folder


class BootstrapCheckTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name) / "repo"
        (self.root / "refs" / "sims3").mkdir(parents=True)
        (self.root / "requirements-dev.txt").write_text("pytest==9.2.0\n", encoding="utf-8")
        (self.root / "requirements-docs.txt").write_text("mkdocs-material==9.8.0\n", encoding="utf-8")

    def _run_check_with_mocks(
        self,
        *,
        platform: str = "win32",
        dotnet8: str | None = None,
        modules: set[str] | None = None,
        versions: dict[str, str | None] | None = None,
        cmake_path: str | None = None,
        ts3w: Path | None = None,
        ref_count: int = 0,
        csc20: str | None = None,
        csc40: str | None = None,
        s3pe_dir: Path | None = None,
        sandboxie_start: Path | None = None,
        fork_state: str = "stock",
    ) -> dict:
        mods = modules if modules is not None else set()
        vers = versions or {}

        for name in bootstrap.REFERENCE_DLLS[:ref_count]:
            (self.root / "refs" / "sims3" / name).write_bytes(b"stub")

        def fake_version(argv: list[str]) -> str | None:
            return vers.get(argv[0])

        fork_result = {
            "state": fork_state,
            "selectedAttempt": "cold-test-001" if fork_state == "fork" else None,
            "packages": [],
            "mismatches": [],
            "errors": ["unreadable test"] if fork_state == "unreadable" else [],
        }

        with (
            mock.patch.object(bootstrap, "_dotnet8_sdk", return_value=dotnet8),
            mock.patch.object(bootstrap.dev, "module_present", side_effect=lambda name: name in mods),
            mock.patch.object(bootstrap.dev, "version_of", side_effect=fake_version),
            mock.patch.object(bootstrap.sidecar, "find_cmake", return_value=cmake_path),
            mock.patch.object(bootstrap.ts3_paths, "find_ts3w", return_value=ts3w),
            mock.patch.object(bootstrap.dev, "find_csc20", return_value=csc20),
            mock.patch.object(bootstrap, "find_csc40", return_value=csc40),
            mock.patch.object(bootstrap, "find_s3pe_dir", return_value=s3pe_dir),
            mock.patch.object(bootstrap, "find_sandboxie_start", return_value=sandboxie_start),
            mock.patch.object(bootstrap.fork_census, "census", return_value=fork_result),
            mock.patch.object(bootstrap.fork_census, "summary", return_value=f"fork: {fork_state}"),
        ):
            return bootstrap.collect_checks(self.root, platform=platform)

    def test_missing_tools_emit_exact_remediation_commands(self) -> None:
        report = self._run_check_with_mocks(platform="win32")
        self.assertEqual(report["ready"], {"T0": False, "T1": False, "T2": False, "live_copy": False})

        rems = {r["id"]: r["command"] for r in report["remediations"]}
        self.assertIn("winget install --id Microsoft.DotNet.SDK.8 -e", rems["dotnet_8"])
        self.assertIn("pip install -r requirements-dev.txt", rems["requirements_dev"])
        self.assertIn("pip install -r requirements-docs.txt", rems["requirements_docs"])
        self.assertIn("winget install --id Microsoft.PowerShell -e", rems["pwsh"])
        self.assertIn("winget install --id Rustlang.Rustup -e", rems["cargo"])
        self.assertIn("winget install --id Mozilla.sccache -e", rems["sccache"])
        self.assertIn("winget install --id Kitware.CMake -e", rems["cmake"])
        self.assertIn("SIMSONLINE_TS3_PATH", rems["ts3w"])
        self.assertIn("refs/sims3/", rems["refs_sims3"])
        self.assertIn("NetFx3", rems["csc_20"])
        self.assertIn("DeveloperPack_4", rems["csc_40"])
        self.assertIn("sidecar.py build", rems["simlink_asi"])
        self.assertIn("winget install --id Sandboxie.Plus -e", rems["sandboxie_start"])
        self.assertIn("fork_census.py", rems["fork_census"])

        rendered = bootstrap.format_check_report(report)
        self.assertIn("Remediation commands:", rendered)
        self.assertIn("0/10 present", rendered)

    def test_partial_refs_requires_all_ten_dlls(self) -> None:
        report = self._run_check_with_mocks(ref_count=7)
        refs_item = next(c for c in report["checks"] if c["id"] == "refs_sims3")
        self.assertFalse(refs_item["ok"])
        self.assertIn("7/10 present", refs_item["detail"])
        self.assertIn("simcore_00.dll", refs_item["detail"])

    def test_all_ready_windows_and_json_cli(self) -> None:
        game_bin = self.root / "Game" / "Bin"
        game_bin.mkdir(parents=True)
        ts3w = game_bin / "TS3W.exe"
        ts3w.write_bytes(b"ts3w")
        (game_bin / "SimLink.asi").write_bytes(b"asi")
        (game_bin / "wininet.dll").write_bytes(b"loader")
        sb_start = self.root / "Sandboxie-Plus" / "Start.exe"
        sb_start.parent.mkdir(parents=True)
        sb_start.write_bytes(b"sb")
        s3pe = self.root / "s3pe"
        s3pe.mkdir()

        all_mods = set(bootstrap.DEV_MODULES) | set(bootstrap.DOCS_MODULES)
        versions = {
            "pwsh": "7.6.10",
            "cargo": "cargo 1.88.0",
            "sccache": "sccache 0.10.0",
            "cmake": "cmake version 3.31.0",
        }
        report = self._run_check_with_mocks(
            platform="win32",
            dotnet8="8.0.428",
            modules=all_mods,
            versions=versions,
            cmake_path="cmake",
            ts3w=ts3w,
            ref_count=10,
            csc20="csc20.exe",
            csc40="csc40.exe",
            s3pe_dir=s3pe,
            sandboxie_start=sb_start,
            fork_state="fork",
        )
        self.assertEqual(report["ready"], {"T0": True, "T1": True, "T2": True, "live_copy": True})
        self.assertEqual(report["remediations"], [])

        buf = io.StringIO()
        with mock.patch.object(bootstrap, "collect_checks", return_value=report), contextlib.redirect_stdout(buf):
            code = bootstrap.main(["check", "--json"])
        self.assertEqual(code, 0)
        parsed = json.loads(buf.getvalue())
        self.assertTrue(parsed["ready"]["live_copy"])

    def test_linux_platform_marks_sandboxie_na(self) -> None:
        report = self._run_check_with_mocks(platform="linux")
        sb = next(c for c in report["checks"] if c["id"] == "sandboxie_start")
        self.assertEqual(sb["status"], "na")
        self.assertTrue(sb["ok"])
        self.assertTrue(sb["optional"])
        self.assertIsNone(sb["remediation"])

    def test_simlink_states(self) -> None:
        game_bin = self.root / "Game" / "Bin"
        game_bin.mkdir(parents=True)
        ts3w = game_bin / "TS3W.exe"
        ts3w.write_bytes(b"ts3w")
        built = self.root / "SimLink.asi"

        # Built, not installed
        built.write_bytes(b"built-asi")
        item = bootstrap.check_simlink(ts3w, built_path=built)
        self.assertFalse(item.ok)
        self.assertEqual(item.remediation, "python scripts/sidecar.py install")

        # Installed as .off
        (game_bin / "SimLink.asi.off").write_bytes(b"off")
        item = bootstrap.check_simlink(ts3w, built_path=built)
        self.assertFalse(item.ok)
        self.assertEqual(item.remediation, "python scripts/sidecar.py on")

        # Enabled, but wininet.dll missing
        (game_bin / "SimLink.asi.off").rename(game_bin / "SimLink.asi")
        item = bootstrap.check_simlink(ts3w, built_path=built)
        self.assertFalse(item.ok)
        self.assertIn("wininet.dll", item.remediation or "")

    def test_fork_census_mismatch_and_unreadable_block_t2(self) -> None:
        for bad_state in ("mismatch", "unknown", "unreadable"):
            with self.subTest(state=bad_state):
                report = self._run_check_with_mocks(
                    platform="win32",
                    dotnet8="8.0.428",
                    modules=set(bootstrap.DEV_MODULES),
                    versions={"pwsh": "7.6.10"},
                    ts3w=self.root / "TS3W.exe",
                    ref_count=10,
                    csc20="csc20.exe",
                    csc40="csc40.exe",
                    sandboxie_start=self.root / "Start.exe",
                    fork_state=bad_state,
                )
                self.assertFalse(report["ready"]["T2"])
                self.assertFalse(report["ready"]["live_copy"])


class InstallDepsTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        (self.root / "requirements-dev.txt").write_text("pytest==9.2.0\n", encoding="utf-8")
        (self.root / "requirements-docs.txt").write_text("mkdocs-material==9.8.0\n", encoding="utf-8")

    def test_install_deps_dry_run_and_docs_flag(self) -> None:
        with mock.patch.object(bootstrap, "ROOT", self.root), mock.patch.object(bootstrap.subprocess, "run") as run_mock:
            buf = io.StringIO()
            with contextlib.redirect_stdout(buf):
                rc = bootstrap.main(["install-deps", "--dry-run"])
            self.assertEqual(rc, 0)
            out = buf.getvalue()
            self.assertIn("-m pip install -r requirements-dev.txt", out)
            self.assertNotIn("requirements-docs.txt", out)
            run_mock.assert_not_called()

            buf_docs = io.StringIO()
            with contextlib.redirect_stdout(buf_docs):
                rc_docs = bootstrap.main(["install-deps", "--docs", "--dry-run"])
            self.assertEqual(rc_docs, 0)
            out_docs = buf_docs.getvalue()
            self.assertIn("-m pip install -r requirements-dev.txt -r requirements-docs.txt", out_docs)
            run_mock.assert_not_called()

    def test_install_deps_executes_pip_when_not_dry_run(self) -> None:
        done = subprocess.CompletedProcess(["python"], returncode=0)
        with (
            mock.patch.object(bootstrap, "ROOT", self.root),
            mock.patch.object(bootstrap.cpu_budget, "apply", side_effect=lambda argv, kw: (argv, kw)),
            mock.patch.object(bootstrap.subprocess, "run", return_value=done) as run_mock,
            contextlib.redirect_stdout(io.StringIO()),
        ):
            rc = bootstrap.main(["install-deps", "--docs"])
        self.assertEqual(rc, 0)
        run_mock.assert_called_once()
        argv = run_mock.call_args.args[0]
        self.assertEqual(argv[-4:], ["-r", "requirements-dev.txt", "-r", "requirements-docs.txt"])


class LiveCopyAndSaveSafetyTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.host_profile = self.root / "HostDocs" / "Electronic Arts" / "The Sims 3"
        self.client_profile = self.root / "ClientBoxDocs" / "Electronic Arts" / "The Sims 3"
        (self.host_profile / "Saves").mkdir(parents=True)
        (self.client_profile / "Saves").mkdir(parents=True)
        self.source_save = _make_fake_save(self.host_profile / "Saves" / "Sunset Valley.sims3")

    def test_save_validation_refuses_missing_non_sims3_empty_and_same_path(self) -> None:
        # Missing save
        with self.assertRaises(bootstrap.BootstrapError):
            bootstrap.resolve_save_paths("Missing.sims3", self.host_profile)

        # File instead of directory
        bad_file = self.host_profile / "Saves" / "FileSave.sims3"
        bad_file.write_text("not a dir", encoding="utf-8")
        with self.assertRaises(bootstrap.BootstrapError):
            bootstrap.resolve_save_paths(str(bad_file), self.host_profile)

        # Directory without .sims3 suffix
        not_sims3 = self.host_profile / "Saves" / "PlainFolder"
        not_sims3.mkdir()
        (not_sims3 / "a.txt").write_text("x", encoding="utf-8")
        with self.assertRaises(bootstrap.BootstrapError):
            bootstrap.resolve_save_paths(str(not_sims3), self.host_profile)

        # Empty .sims3 directory
        empty_save = self.host_profile / "Saves" / "Empty.sims3"
        empty_save.mkdir()
        with self.assertRaises(bootstrap.BootstrapError):
            bootstrap.resolve_save_paths(str(empty_save), self.host_profile)

        # Same path refused (even without explicit .sims3 on dest_save)
        with self.assertRaises(bootstrap.BootstrapError) as ctx:
            bootstrap.resolve_save_paths("Sunset Valley.sims3", self.host_profile, dest_save="Sunset Valley")
        self.assertIn("same-path", str(ctx.exception))

        # Nested destination inside source refused
        with self.assertRaises(bootstrap.BootstrapError):
            bootstrap.resolve_save_paths(
                str(self.source_save),
                self.host_profile,
                dest_save=str(self.source_save / "Nested.sims3"),
            )

    def test_save_validation_refuses_existing_destination_and_preserves_source(self) -> None:
        src, dst = bootstrap.resolve_save_paths("Sunset Valley.sims3", self.host_profile)
        self.assertEqual(src, self.source_save)
        self.assertEqual(dst, self.host_profile / "Saves" / "Sunset Valley-live-copy.sims3")

        count = bootstrap.copy_disposable_save(src, dst)
        self.assertEqual(count, 3)
        self.assertTrue(dst.is_dir())
        self.assertEqual(
            (dst / "Sunset Valley_0x0859db3c.nhd").read_bytes(),
            b"nhd-payload-v1",
        )

        # Re-running against the existing destination refuses to overwrite
        with self.assertRaises(bootstrap.BootstrapError) as ctx:
            bootstrap.resolve_save_paths("Sunset Valley.sims3", self.host_profile)
        self.assertIn("already exists", str(ctx.exception))

        # Source save remained untouched
        self.assertEqual(
            (self.source_save / "Sunset Valley_0x0859db3c.nhd").read_bytes(),
            b"nhd-payload-v1",
        )

        # Distinct --dest-save succeeds
        src2, dst2 = bootstrap.resolve_save_paths("Sunset Valley.sims3", self.host_profile, dest_save="SmokeCopy.sims3")
        self.assertEqual(src2, self.source_save)
        self.assertEqual(dst2.name, "SmokeCopy.sims3")

    def test_broken_symlink_destination_refused(self) -> None:
        broken = self.host_profile / "Saves" / "Broken-live-copy.sims3"
        try:
            broken.symlink_to(self.root / "nonexistent-target")
            with self.assertRaises(bootstrap.BootstrapError):
                bootstrap.resolve_save_paths("Sunset Valley.sims3", self.host_profile, dest_save=str(broken))
        except (OSError, NotImplementedError):
            with mock.patch.object(Path, "is_symlink", autospec=True, side_effect=lambda p: p.name == broken.name):
                with self.assertRaises(bootstrap.BootstrapError):
                    bootstrap.resolve_save_paths("Sunset Valley.sims3", self.host_profile, dest_save=str(broken))

    def test_live_copy_preflight_requires_save_and_checks_refs(self) -> None:
        with contextlib.redirect_stderr(io.StringIO()) as err:
            rc_no_save = bootstrap.main(
                [
                    "live-copy",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.client_profile),
                ]
            )
        self.assertEqual(rc_no_save, 2)
        self.assertIn("--save <source.sims3> is required", err.getvalue())

        incomplete_report = {
            "checks": [
                {"id": "dotnet_8", "name": ".NET 8 SDK", "ok": True, "detail": "8.0", "remediation": None},
                {"id": "pwsh", "name": "pwsh", "ok": True, "detail": "7.6", "remediation": None},
                {
                    "id": "refs_sims3",
                    "name": "refs/sims3/*.dll (10/10)",
                    "ok": False,
                    "detail": "0/10 present",
                    "remediation": "Supply 10/10 DLLs",
                },
                {"id": "csc_20", "name": ".NET 2.0 csc.exe", "ok": True, "detail": "ok", "remediation": None},
                {"id": "csc_40", "name": ".NET 4.0 csc.exe", "ok": True, "detail": "ok", "remediation": None},
            ]
        }
        with (
            mock.patch.object(bootstrap.sidecar, "running_games", return_value=[]),
            mock.patch.object(bootstrap, "collect_checks", return_value=incomplete_report),
            contextlib.redirect_stderr(io.StringIO()) as err2,
        ):
            rc_refs = bootstrap.main(
                [
                    "live-copy",
                    "--save",
                    "Sunset Valley.sims3",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.client_profile),
                ]
            )
        self.assertEqual(rc_refs, 2)
        self.assertIn("refs/sims3/*.dll", err2.getvalue())

    def test_smoke_command_linux_vs_windows(self) -> None:
        win_cmd = bootstrap.build_smoke_test_command("Copy.sims3", "Client2Box", no_fork_ok=True, platform="win32")
        self.assertIn("--sandboxie-box Client2Box", win_cmd)
        self.assertIn("--no-fork-ok", win_cmd)
        linux_cmd = bootstrap.build_smoke_test_command("Copy.sims3", "", no_fork_ok=False, platform="linux")
        self.assertNotIn("--sandboxie-box", linux_cmd)
        self.assertNotIn("--no-fork-ok", linux_cmd)

    def test_live_copy_dry_run_prints_plan_without_copying_or_running(self) -> None:
        buf = io.StringIO()
        with (
            mock.patch.object(bootstrap, "_fork_state_for_smoke", return_value="stock"),
            mock.patch.object(bootstrap.subprocess, "run") as run_mock,
            contextlib.redirect_stdout(buf),
        ):
            rc = bootstrap.main(
                [
                    "live-copy",
                    "--save",
                    "Sunset Valley.sims3",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.client_profile),
                    "--box",
                    "Client2Box",
                    "--with-sidecar",
                    "--dry-run",
                ]
            )
        self.assertEqual(rc, 0)
        run_mock.assert_not_called()
        out = buf.getvalue()
        self.assertIn("DedicatedServer/SimsOnline.DedicatedServer.csproj", out)
        self.assertIn("SimsOnline.Client/SimsOnline.Client.csproj", out)
        self.assertIn("make-mod.ps1 -SkipInstall", out)
        self.assertIn("sidecar.py build", out)
        self.assertIn("sidecar.py install", out)
        self.assertIn("install-server-host-mod.ps1", out)
        self.assertIn("Sunset Valley-live-copy.sims3", out)
        self.assertIn("Sunset Valley-live-copy-checkpoint.sims3", out)
        self.assertIn("stackctl.py boot-full --skip-mod-sync", out)
        self.assertIn("scenarios.py run phone-standing", out)
        # Dry run must not create the disposable copy on disk
        self.assertFalse((self.host_profile / "Saves" / "Sunset Valley-live-copy.sims3").exists())

    def test_live_copy_rejects_same_or_nested_profiles(self) -> None:
        with contextlib.redirect_stderr(io.StringIO()):
            rc_same = bootstrap.main(
                [
                    "live-copy",
                    "--save",
                    "Sunset Valley.sims3",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.host_profile),
                    "--dry-run",
                ]
            )
            rc_nested = bootstrap.main(
                [
                    "live-copy",
                    "--save",
                    "Sunset Valley.sims3",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.host_profile / "NestedClient"),
                    "--dry-run",
                ]
            )
        self.assertEqual(rc_same, 2)
        self.assertEqual(rc_nested, 2)

    def test_live_copy_refuses_when_ts3w_running(self) -> None:
        with (
            mock.patch.object(bootstrap.sidecar, "running_games", return_value=["1234"]),
            contextlib.redirect_stderr(io.StringIO()) as err,
        ):
            rc = bootstrap.main(
                [
                    "live-copy",
                    "--save",
                    "Sunset Valley.sims3",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.client_profile),
                    "--box",
                    "Client2Box",
                ]
            )
        self.assertEqual(rc, 2)
        self.assertIn("TS3W.exe is running", err.getvalue())

    def test_live_copy_executes_steps_and_copies_save_cleanly(self) -> None:
        ready_report = {
            "checks": [
                {"id": key, "name": key, "ok": True, "detail": "ok", "remediation": None}
                for key in ("dotnet_8", "pwsh", "refs_sims3", "csc_20", "csc_40", "cmake", "ts3w")
            ]
        }
        seen_cmds: list[list[str]] = []

        def fake_run(argv: list[str], **_: object) -> subprocess.CompletedProcess[str]:
            seen_cmds.append(argv)
            return subprocess.CompletedProcess(argv, returncode=0)

        buf = io.StringIO()
        with (
            mock.patch.object(bootstrap.sidecar, "running_games", return_value=[]),
            mock.patch.object(bootstrap, "collect_checks", return_value=ready_report),
            mock.patch.object(bootstrap, "_fork_state_for_smoke", return_value="fork"),
            mock.patch.object(bootstrap.cpu_budget, "apply", side_effect=lambda argv, kw: (argv, kw)),
            mock.patch.object(bootstrap.subprocess, "run", side_effect=fake_run),
            contextlib.redirect_stdout(buf),
        ):
            rc = bootstrap.main(
                [
                    "live-copy",
                    "--save",
                    "Sunset Valley.sims3",
                    "--dest-save",
                    "DisposableTest.sims3",
                    "--host-profile",
                    str(self.host_profile),
                    "--client-profile",
                    str(self.client_profile),
                    "--box",
                    "Client2Box",
                ]
            )
        self.assertEqual(rc, 0)
        self.assertEqual(len(seen_cmds), 5)
        self.assertEqual(seen_cmds[0], ["dotnet", "build", "DedicatedServer/SimsOnline.DedicatedServer.csproj"])
        self.assertEqual(seen_cmds[1], ["dotnet", "build", "SimsOnline.Client/SimsOnline.Client.csproj"])
        self.assertEqual(seen_cmds[2], ["pwsh", "-NoProfile", "-File", "scripts/make-mod.ps1", "-SkipInstall"])
        self.assertIn(str(self.host_profile), seen_cmds[3])
        self.assertIn(str(self.client_profile), seen_cmds[4])
        copied = self.host_profile / "Saves" / "DisposableTest.sims3" / "Meta.data"
        self.assertTrue(copied.is_file())
        self.assertEqual(copied.read_bytes(), b"meta-payload")
        self.assertIn("DisposableTest.sims3", buf.getvalue())
        self.assertIn("stackctl.py boot-full --skip-mod-sync", buf.getvalue())


if __name__ == "__main__":
    unittest.main()
