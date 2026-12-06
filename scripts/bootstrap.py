"""Guided prerequisite checker, Python dependency installer, and live-copy setup.

    python scripts/bootstrap.py check [--json]
    python scripts/bootstrap.py install-deps [--docs] [--dry-run]
    python scripts/bootstrap.py live-copy --save <save.sims3> [--dest-save <copy.sims3>]
                                          [--host-profile <dir>] [--client-profile <dir>]
                                          [--box <name>] [--with-sidecar] [--dry-run]

Uses only the Python standard library and stdlib-only helpers in ``scripts/``, so
``check`` and ``install-deps`` run before optional tooling packages are installed.
"""

from __future__ import annotations

import argparse
from dataclasses import asdict, dataclass
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

SCRIPTS_DIR = Path(__file__).resolve().parent
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

import cpu_budget  # noqa: E402
import dev  # noqa: E402
import fork_census  # noqa: E402
import sidecar  # noqa: E402
import ts3_paths  # noqa: E402

ROOT = SCRIPTS_DIR.parent

REFERENCE_DLLS: tuple[str, ...] = (
    "scripts_00.dll",
    "scripts_01.dll",
    "scripts_02.dll",
    "gameplay_00.dll",
    "gameplay_01.dll",
    "gameplay_02.dll",
    "gameplay_03.dll",
    "simcore_00.dll",
    "simcore_01.dll",
    "simcore_02.dll",
)
DEV_MODULES: tuple[str, ...] = ("pefile", "jsonschema", "capstone", "PIL", "pytest", "ruff")
DOCS_MODULES: tuple[str, ...] = ("mkdocs", "material")
S3PE_DLLS: tuple[str, ...] = (
    "s3pi.Settings.dll",
    "s3pi.Interfaces.dll",
    "s3pi.Package.dll",
    "s3pi.ScriptResource.dll",
    "s3pi.NameMapResource.dll",
)
DEFAULT_SANDBOXIE_BOX = "Client2Box"
DEFAULT_SANDBOXIE_START = Path(r"C:\Program Files\Sandboxie-Plus\Start.exe")
ALT_SANDBOXIE_STARTS: tuple[Path, ...] = (
    DEFAULT_SANDBOXIE_START,
    Path(r"C:\Program Files\Sandboxie\Start.exe"),
    Path(r"C:\Program Files (x86)\Sandboxie\Start.exe"),
)
PLACEHOLDER_TS3_PATH = r"C:\Path\To\The Sims 3\Game\Bin\TS3W.exe"
SMOKE_SCENARIO = "phone-standing"


class BootstrapError(RuntimeError):
    """Raised when validation or a guided setup step fails."""


@dataclass(frozen=True)
class CheckItem:
    tier: str
    id: str
    name: str
    status: str  # "ok", "missing", "warn", "na"
    ok: bool
    optional: bool
    detail: str
    remediation: str | None = None


def _cmd_text(argv: list[str]) -> str:
    """Format an argv list as a copy-pasteable single-line command."""
    if sys.platform == "win32":
        return subprocess.list2cmdline(argv)
    import shlex

    return shlex.join(argv)


def _norm_path(path: Path) -> str:
    resolved = str(path.resolve())
    return os.path.normcase(resolved) if sys.platform == "win32" else resolved


def _is_nested(a: Path, b: Path) -> bool:
    ra, rb = a.resolve(), b.resolve()
    return ra == rb or ra.is_relative_to(rb) or rb.is_relative_to(ra)


def _dotnet8_sdk() -> str | None:
    if not shutil.which("dotnet"):
        return None
    try:
        out = subprocess.run(["dotnet", "--list-sdks"], capture_output=True, text=True, timeout=30, check=False)
    except (OSError, subprocess.SubprocessError):
        return None
    if out.returncode != 0:
        return None
    return next((line.split()[0] for line in out.stdout.splitlines() if line.startswith("8.")), None)


def find_csc40(platform: str | None = None) -> str | None:
    """Locate .NET Framework 4.0 csc.exe using the same rules as scripts/find-csc.ps1."""
    plat = platform or sys.platform
    candidates: list[Path] = []
    windir = os.environ.get("WINDIR")
    if windir:
        candidates.append(Path(windir) / "Microsoft.NET/Framework/v4.0.30319/csc.exe")
    if plat != "win32":
        for prefix in (os.environ.get("WINEPREFIX"), str(Path.home() / ".sims3"), str(Path.home() / ".wine")):
            if prefix:
                candidates.append(Path(prefix) / "drive_c/windows/Microsoft.NET/Framework/v4.0.30319/csc.exe")
    return next((str(p) for p in candidates if p.is_file()), None)


def find_sandboxie_start() -> Path | None:
    """Locate Sandboxie's Start.exe on Windows."""
    candidates: list[Path] = []
    env_start = os.environ.get("SIMSONLINE_SANDBOXIE_START")
    if env_start:
        candidates.append(Path(env_start))
    candidates.extend(ALT_SANDBOXIE_STARTS)
    which = shutil.which("Start.exe")
    if which and "sandboxie" in which.lower():
        candidates.append(Path(which))
    return next((p for p in candidates if p.is_file()), None)


def find_s3pe_dir(platform: str | None = None) -> Path | None:
    """Locate the directory containing s3pi.*.dll needed to package the mod."""
    plat = platform or sys.platform
    if plat == "win32":
        candidate = Path(r"C:\Program Files\s3pe")
    else:
        prefix = Path(os.environ.get("WINEPREFIX") or (Path.home() / ".wine"))
        candidate = prefix / "drive_c/Program Files/s3pe"
    if all((candidate / name).is_file() for name in S3PE_DLLS):
        return candidate
    return None


def check_simlink(ts3w: Path | None, built_path: Path | None = None) -> CheckItem:
    """Inspect SimLink.asi build and Game\\Bin installation status."""
    built = built_path or sidecar.BUILT
    built_desc = sidecar.describe(built) if built.is_file() else None

    if ts3w is not None:
        game_bin = ts3w.parent
        on = game_bin / "SimLink.asi"
        off = game_bin / "SimLink.asi.off"
        loader = game_bin / "wininet.dll"
        if on.is_file():
            desc = sidecar.describe(on)
            if loader.is_file():
                return CheckItem(
                    tier="T2",
                    id="simlink_asi",
                    name="SimLink.asi",
                    status="ok",
                    ok=True,
                    optional=True,
                    detail=f"installed {desc} at {on}",
                )
            return CheckItem(
                tier="T2",
                id="simlink_asi",
                name="SimLink.asi",
                status="warn",
                ok=False,
                optional=True,
                detail=f"installed {desc} at {on}, but wininet.dll ASI loader is missing",
                remediation=f"Place wininet.dll (ASI loader) in {game_bin}",
            )
        if off.is_file():
            return CheckItem(
                tier="T2",
                id="simlink_asi",
                name="SimLink.asi",
                status="warn",
                ok=False,
                optional=True,
                detail=f"installed as {off.name} (disabled)",
                remediation="python scripts/sidecar.py on",
            )
        if built_desc:
            return CheckItem(
                tier="T2",
                id="simlink_asi",
                name="SimLink.asi",
                status="missing",
                ok=False,
                optional=True,
                detail=f"built ({built_desc}), not installed in {game_bin}",
                remediation="python scripts/sidecar.py install",
            )
        return CheckItem(
            tier="T2",
            id="simlink_asi",
            name="SimLink.asi",
            status="missing",
            ok=False,
            optional=True,
            detail="not built or installed (optional native sidecar)",
            remediation="python scripts/sidecar.py build && python scripts/sidecar.py install",
        )

    if built_desc:
        return CheckItem(
            tier="T2",
            id="simlink_asi",
            name="SimLink.asi",
            status="ok",
            ok=True,
            optional=True,
            detail=f"built ({built_desc}); TS3W.exe needed to install",
        )
    return CheckItem(
        tier="T2",
        id="simlink_asi",
        name="SimLink.asi",
        status="missing",
        ok=False,
        optional=True,
        detail="not built (optional native sidecar)",
        remediation="python scripts/sidecar.py build && python scripts/sidecar.py install",
    )


def _check_fork_census(root: Path) -> CheckItem:
    try:
        checkout = fork_census.receipt_checkout() if root == ROOT else root
        result = fork_census.census(checkout)
        state = result["state"]
        summary_text = fork_census.summary(result)
    except Exception as exc:  # noqa: BLE001 - check reports, never crashes
        return CheckItem(
            tier="T2",
            id="fork_census",
            name="fork_census",
            status="warn",
            ok=False,
            optional=False,
            detail=f"error running census: {type(exc).__name__}: {exc}",
            remediation="python scripts/fork_census.py --json",
        )

    if state == "fork":
        return CheckItem(
            tier="T2",
            id="fork_census",
            name="fork_census",
            status="ok",
            ok=True,
            optional=False,
            detail=summary_text,
        )
    if state == "stock":
        return CheckItem(
            tier="T2",
            id="fork_census",
            name="fork_census",
            status="warn",
            ok=False,
            optional=True,
            detail=f"{summary_text} (stock requires --no-fork-ok or SIMSONLINE_NO_FORK_OK=1)",
            remediation="python scripts/fork_census.py  # or pass --no-fork-ok / set SIMSONLINE_NO_FORK_OK=1 for stock",
        )
    return CheckItem(
        tier="T2",
        id="fork_census",
        name="fork_census",
        status="warn",
        ok=False,
        optional=False,
        detail=summary_text,
        remediation="python scripts/fork_census.py --json",
    )


def collect_checks(root: Path = ROOT, platform: str | None = None) -> dict:
    """Inspect T0, T1, and T2/Live-Copy prerequisites and build exact remediation commands."""
    plat = platform or sys.platform
    is_win = plat == "win32"
    checks: list[CheckItem] = []

    # T0: Offline .NET 8 build & tests
    dotnet8 = _dotnet8_sdk()
    checks.append(
        CheckItem(
            tier="T0",
            id="dotnet_8",
            name=".NET 8 SDK",
            status="ok" if dotnet8 else "missing",
            ok=bool(dotnet8),
            optional=False,
            detail=dotnet8 or "not found",
            remediation=None
            if dotnet8
            else (
                "winget install --id Microsoft.DotNet.SDK.8 -e"
                if is_win
                else "Install .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0"
            ),
        )
    )

    # T1: Python, dev/docs deps, PowerShell 7, Cargo/sccache, CMake
    py = sys.version_info
    py_ok = py >= (3, 12)
    py_ver = f"{py.major}.{py.minor}.{py.micro}"
    checks.append(
        CheckItem(
            tier="T1",
            id="python_312",
            name="Python 3.12+",
            status="ok" if py_ok else "missing",
            ok=py_ok,
            optional=False,
            detail=py_ver if py_ok else f"{py_ver} (need 3.12+)",
            remediation=None
            if py_ok
            else (
                "winget install --id Python.Python.3.13 -e"
                if is_win
                else "Install Python 3.12+ (for example via uv, pyenv, or your OS package manager)"
            ),
        )
    )

    missing_dev = [name for name in DEV_MODULES if not dev.module_present(name)]
    checks.append(
        CheckItem(
            tier="T1",
            id="requirements_dev",
            name="requirements-dev.txt",
            status="ok" if not missing_dev else "missing",
            ok=not missing_dev,
            optional=False,
            detail="installed" if not missing_dev else f"missing {', '.join(missing_dev)}",
            remediation=None if not missing_dev else "python -m pip install -r requirements-dev.txt",
        )
    )

    missing_docs = [name for name in DOCS_MODULES if not dev.module_present(name)]
    checks.append(
        CheckItem(
            tier="T1",
            id="requirements_docs",
            name="requirements-docs.txt",
            status="ok" if not missing_docs else "missing",
            ok=not missing_docs,
            optional=True,
            detail="installed" if not missing_docs else f"missing {', '.join(missing_docs)} (docs preview)",
            remediation=None if not missing_docs else "python -m pip install -r requirements-docs.txt",
        )
    )

    pwsh_ver = dev.version_of(["pwsh", "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()"])
    checks.append(
        CheckItem(
            tier="T1",
            id="pwsh",
            name="PowerShell 7 (pwsh)",
            status="ok" if pwsh_ver else "missing",
            ok=bool(pwsh_ver),
            optional=False,
            detail=pwsh_ver or "not found",
            remediation=None
            if pwsh_ver
            else (
                "winget install --id Microsoft.PowerShell -e"
                if is_win
                else "Install PowerShell 7: https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-linux"
            ),
        )
    )

    cargo_ver = dev.version_of(["cargo", "--version"])
    checks.append(
        CheckItem(
            tier="T1",
            id="cargo",
            name="Cargo (Rust)",
            status="ok" if cargo_ver else "missing",
            ok=bool(cargo_ver),
            optional=True,
            detail=cargo_ver or "not found (needed for Rust crates/sidecar)",
            remediation=None
            if cargo_ver
            else (
                "winget install --id Rustlang.Rustup -e"
                if is_win
                else "curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh"
            ),
        )
    )

    sccache_ver = dev.version_of(["sccache", "--version"])
    checks.append(
        CheckItem(
            tier="T1",
            id="sccache",
            name="sccache",
            status="ok" if sccache_ver else "missing",
            ok=bool(sccache_ver),
            optional=True,
            detail=sccache_ver or "not found (optional Rust build cache)",
            remediation=None
            if sccache_ver
            else (
                "winget install --id Mozilla.sccache -e"
                if is_win
                else "cargo install sccache --locked"
            ),
        )
    )

    cmake_bin = sidecar.find_cmake()
    cmake_ver = dev.version_of([cmake_bin, "--version"]) if cmake_bin else None
    checks.append(
        CheckItem(
            tier="T1",
            id="cmake",
            name="CMake",
            status="ok" if cmake_ver else "missing",
            ok=bool(cmake_ver),
            optional=True,
            detail=f"{cmake_ver} ({cmake_bin})" if cmake_ver else "not found (needed for SimLink.asi)",
            remediation=None
            if cmake_ver
            else (
                "winget install --id Kitware.CMake -e"
                if is_win
                else "Install CMake via your OS package manager (e.g. sudo apt-get install cmake)"
            ),
        )
    )

    # T2 & Live-Copy
    try:
        ts3w = ts3_paths.find_ts3w()
    except Exception:  # noqa: BLE001 - check reports, never crashes
        ts3w = None
    env_ts3 = os.environ.get("SIMSONLINE_TS3_PATH")
    ts3_detail = str(ts3w) if ts3w else (
        f"SIMSONLINE_TS3_PATH missing on disk ({env_ts3})" if env_ts3 else "not found"
    )
    checks.append(
        CheckItem(
            tier="T2",
            id="ts3w",
            name="TS3W.exe",
            status="ok" if ts3w else "missing",
            ok=bool(ts3w),
            optional=False,
            detail=ts3_detail,
            remediation=None
            if ts3w
            else (
                f'$env:SIMSONLINE_TS3_PATH = "{PLACEHOLDER_TS3_PATH}"'
                if is_win
                else 'export SIMSONLINE_TS3_PATH="/path/to/The Sims 3/Game/Bin/TS3W.exe"'
            ),
        )
    )

    refs_dir = root / "refs" / "sims3"
    present_refs = [name for name in REFERENCE_DLLS if (refs_dir / name).is_file()]
    missing_refs = [name for name in REFERENCE_DLLS if name not in present_refs]
    refs_ok = len(present_refs) == len(REFERENCE_DLLS)
    checks.append(
        CheckItem(
            tier="T2",
            id="refs_sims3",
            name="refs/sims3/*.dll (10/10)",
            status="ok" if refs_ok else "missing",
            ok=refs_ok,
            optional=False,
            detail=(
                f"{len(present_refs)}/10 present"
                if refs_ok
                else f"{len(present_refs)}/10 present (missing: {', '.join(missing_refs[:4])}"
                + (f", +{len(missing_refs) - 4} more)" if len(missing_refs) > 4 else ")")
            ),
            remediation=None
            if refs_ok
            else "Copy 10/10 legally obtained local reference DLLs into refs/sims3/ (see docs/guides/easy-setup.md)",
        )
    )

    csc20 = dev.find_csc20()
    checks.append(
        CheckItem(
            tier="T2",
            id="csc_20",
            name=".NET 2.0 csc.exe",
            status="ok" if csc20 else "missing",
            ok=bool(csc20),
            optional=False,
            detail=csc20 or "not found",
            remediation=None
            if csc20
            else (
                "dism /online /enable-feature /featurename:NetFx3 /all"
                if is_win
                else "Install Wine and verify ~/.sims3/drive_c/windows/Microsoft.NET/Framework/v2.0.50727/csc.exe"
            ),
        )
    )

    csc40 = find_csc40(plat)
    checks.append(
        CheckItem(
            tier="T2",
            id="csc_40",
            name=".NET 4.0 csc.exe",
            status="ok" if csc40 else "missing",
            ok=bool(csc40),
            optional=False,
            detail=csc40 or "not found",
            remediation=None
            if csc40
            else (
                "winget install --id Microsoft.DotNet.Framework.DeveloperPack_4 -e"
                if is_win
                else "Install Wine and verify ~/.sims3/drive_c/windows/Microsoft.NET/Framework/v4.0.30319/csc.exe"
            ),
        )
    )

    s3pe_dir = find_s3pe_dir(plat)
    checks.append(
        CheckItem(
            tier="T2",
            id="s3pe",
            name="s3pe (s3pi.*.dll)",
            status="ok" if s3pe_dir else "missing",
            ok=bool(s3pe_dir),
            optional=True,
            detail=str(s3pe_dir) if s3pe_dir else "not found (needed by package-server-host-mod.ps1)",
            remediation=None
            if s3pe_dir
            else (
                r"Install s3pe assemblies (s3pi.*.dll) under C:\Program Files\s3pe"
                if is_win
                else "Copy s3pi.*.dll into $WINEPREFIX/drive_c/Program Files/s3pe"
            ),
        )
    )

    checks.append(check_simlink(ts3w, built_path=root / "SimLink" / "build" / "Release" / "SimLink.asi"))

    if is_win:
        sb_start = find_sandboxie_start()
        checks.append(
            CheckItem(
                tier="T2",
                id="sandboxie_start",
                name="Sandboxie Start.exe",
                status="ok" if sb_start else "missing",
                ok=bool(sb_start),
                optional=False,
                detail=str(sb_start) if sb_start else "not found",
                remediation=None if sb_start else "winget install --id Sandboxie.Plus -e",
            )
        )
    else:
        checks.append(
            CheckItem(
                tier="T2",
                id="sandboxie_start",
                name="Sandboxie Start.exe",
                status="na",
                ok=True,
                optional=True,
                detail="Windows-only (Linux uses Wine prefixes via scripts/bootstrap-client-prefix.ps1)",
                remediation=None,
            )
        )

    checks.append(_check_fork_census(root))

    ready: dict[str, bool] = {}
    for tier in ("T0", "T1", "T2"):
        tier_req = [c for c in checks if c.tier == tier and not c.optional]
        ready[tier] = all(c.ok for c in tier_req)
    ready["live_copy"] = ready["T0"] and ready["T1"] and ready["T2"]

    remediations = [
        {
            "tier": c.tier,
            "id": c.id,
            "name": c.name,
            "optional": c.optional,
            "command": c.remediation,
        }
        for c in checks
        if c.remediation and not c.ok
    ]
    return {
        "platform": plat,
        "root": str(root),
        "ready": ready,
        "checks": [asdict(c) for c in checks],
        "remediations": remediations,
    }


def format_check_report(report: dict) -> str:
    """Format a human-readable check summary and exact one-line remediations."""
    checks = report["checks"]
    width = max(len(c["name"]) for c in checks)
    badges = {"ok": "ok", "missing": "--", "warn": "!!", "na": "na"}
    lines: list[str] = []
    for c in checks:
        mark = badges.get(c["status"], "--")
        opt = "  (optional)" if c["optional"] and not c["ok"] else ""
        lines.append(f"[{mark}] {c['tier']:<2}  {c['name']:<{width}}  {c['detail']}{opt}")

    ready_tiers = [t for t in ("T0", "T1", "T2") if report["ready"].get(t)]
    lines.append("")
    lines.append(f"Ready for: {', '.join(ready_tiers) or 'nothing yet'}")
    lines.append(f"Live copy ready: {'yes' if report['ready'].get('live_copy') else 'no'}")

    remediations = report["remediations"]
    if remediations:
        lines.append("")
        lines.append("Remediation commands:")
        for r in remediations:
            tag = "optional" if r["optional"] else "required"
            lines.append(f"  - [{r['tier']} {tag}] {r['name']}: {r['command']}")
    return "\n".join(lines)


def cmd_check(args: argparse.Namespace) -> int:
    report = collect_checks(ROOT)
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(format_check_report(report))
    return 0


def build_install_deps_commands(docs: bool = False, python_exe: str | None = None, root: Path = ROOT) -> list[list[str]]:
    """Return exact pip command(s) for installing requirements-dev.txt (and optionally requirements-docs.txt)."""
    dev_req = root / "requirements-dev.txt"
    if not dev_req.is_file():
        raise BootstrapError(f"Missing {dev_req}")
    cmd = [python_exe or sys.executable, "-m", "pip", "install", "-r", "requirements-dev.txt"]
    if docs:
        docs_req = root / "requirements-docs.txt"
        if not docs_req.is_file():
            raise BootstrapError(f"Missing {docs_req}")
        cmd.extend(["-r", "requirements-docs.txt"])
    return [cmd]


def cmd_install_deps(args: argparse.Namespace) -> int:
    if sys.version_info < (3, 12):
        print(
            f"Warning: Python {sys.version_info.major}.{sys.version_info.minor} detected; tooling requires Python 3.12+.",
            file=sys.stderr,
        )
    try:
        commands = build_install_deps_commands(docs=args.docs, root=ROOT)
    except BootstrapError as exc:
        print(f"install-deps error: {exc}", file=sys.stderr)
        return 2

    if args.dry_run:
        print("Dry run (no packages installed):")
        for cmd in commands:
            print(f"  {_cmd_text(cmd)}")
        return 0

    for cmd in commands:
        print(f"Running: {_cmd_text(cmd)}", flush=True)
        argv, kwargs = cpu_budget.apply(cmd, {"cwd": ROOT, "check": False})
        rc = subprocess.run(argv, **kwargs).returncode
        if rc != 0:
            print(f"install-deps failed (exit {rc})", file=sys.stderr)
            return rc
    print("Python dependencies installed.")
    return 0


def default_box_name(platform: str | None = None) -> str:
    plat = platform or sys.platform
    if plat != "win32":
        return ""
    env_box = os.environ.get("SIMSONLINE_SANDBOXIE_BOX")
    if env_box is not None:
        return env_box
    return DEFAULT_SANDBOXIE_BOX


def resolve_host_profile(explicit: str | None) -> Path:
    if explicit:
        return Path(explicit).expanduser()
    return fork_census.documents_profile()


def resolve_client_profile(explicit: str | None, box: str, platform: str | None = None) -> Path:
    plat = platform or sys.platform
    if explicit:
        return Path(explicit).expanduser()
    env_saves = os.environ.get("SIMSONLINE_CLIENT_SAVES_DIR")
    if env_saves:
        return Path(env_saves).expanduser().parent
    if plat == "win32":
        chosen_box = box or DEFAULT_SANDBOXIE_BOX
        return fork_census.box_profiles(chosen_box)[0]
    prefix = Path(os.environ.get("SIMSONLINE_CLIENT_WINEPREFIX") or (Path.home() / ".sims3-client"))
    users_dir = prefix / "drive_c" / "users"
    user_name = os.environ.get("SIMSONLINE_WINE_USER") or os.environ.get("USER") or Path.home().name
    if users_dir.is_dir():
        candidates = sorted(p.name for p in users_dir.iterdir() if p.is_dir() and p.name != "Public")
        if candidates:
            user_name = candidates[0]
    return users_dir / user_name / "Documents" / "Electronic Arts" / "The Sims 3"


def resolve_save_paths(save: str, host_profile: Path, dest_save: str | None = None) -> tuple[Path, Path]:
    """Resolve and validate (source_save, destination_disposable_save) without touching source."""
    save_arg = save.strip()
    if not save_arg:
        raise BootstrapError("--save cannot be empty.")

    raw_src = Path(save_arg).expanduser()
    if raw_src.is_absolute() or len(raw_src.parts) > 1:
        src = raw_src
    else:
        host_saves = host_profile / "Saves"
        direct = host_saves / save_arg
        with_suffix = host_saves / (save_arg if save_arg.lower().endswith(".sims3") else f"{save_arg}.sims3")
        src = direct if direct.exists() else with_suffix

    if not src.exists():
        raise BootstrapError(f"Source save folder does not exist: {src}")
    if not src.is_dir():
        raise BootstrapError(f"Source save must be a .sims3 directory, not a file: {src}")
    if src.suffix.lower() != ".sims3":
        raise BootstrapError(f"Source save folder must end with .sims3: {src}")
    if not any(src.iterdir()):
        raise BootstrapError(f"Source save folder is empty: {src}")

    if dest_save is not None:
        dest_arg = dest_save.strip()
        if not dest_arg:
            raise BootstrapError("--dest-save cannot be empty.")
        if not dest_arg.lower().endswith(".sims3"):
            dest_arg = f"{dest_arg}.sims3"
        raw_dst = Path(dest_arg).expanduser()
        dst = raw_dst if (raw_dst.is_absolute() or len(raw_dst.parts) > 1) else (host_profile / "Saves" / dest_arg)
    else:
        stem = src.name[:-6] if src.name.lower().endswith(".sims3") else src.name
        dst = host_profile / "Saves" / f"{stem}-live-copy.sims3"

    if dst.suffix.lower() != ".sims3":
        raise BootstrapError(f"Disposable destination save must end with .sims3: {dst}")
    if _norm_path(src) == _norm_path(dst):
        raise BootstrapError(
            f"Refusing same-path save copy ({src}); supply a distinct destination via --dest-save."
        )
    if _is_nested(src, dst):
        raise BootstrapError(f"Refusing nested save copy between {src} and {dst}.")
    if dst.exists() or dst.is_symlink():
        raise BootstrapError(
            f"Disposable destination save already exists (refusing to overwrite): {dst}. "
            "Pass a distinct --dest-save name or remove the old disposable copy."
        )
    return src, dst


def _dir_digests(root: Path) -> dict[str, str]:
    digests: dict[str, str] = {}
    for path in sorted(root.rglob("*")):
        if path.is_file():
            with path.open("rb") as handle:
                digests[path.relative_to(root).as_posix()] = hashlib.file_digest(handle, "sha256").hexdigest()
    return digests


def copy_disposable_save(src: Path, dst: Path) -> int:
    """Copy a .sims3 folder cleanly to a distinct destination and verify file hashes without altering src."""
    if _norm_path(src) == _norm_path(dst) or _is_nested(src, dst):
        raise BootstrapError(f"Refusing unsafe copy between {src} and {dst}.")
    if dst.exists() or dst.is_symlink():
        raise BootstrapError(f"Refusing to overwrite existing destination save: {dst}")

    expected = _dir_digests(src)
    if not expected:
        raise BootstrapError(f"Source save folder has no files: {src}")

    dst.parent.mkdir(parents=True, exist_ok=True)
    try:
        shutil.copytree(src, dst)
        actual = _dir_digests(dst)
    except Exception:
        if dst.exists():
            shutil.rmtree(dst, ignore_errors=True)
        raise

    if actual != expected:
        shutil.rmtree(dst, ignore_errors=True)
        raise BootstrapError(f"Copied disposable save failed hash verification; cleaned up {dst}; source {src} untouched.")
    return len(actual)


def _fork_state_for_smoke(root: Path = ROOT) -> str:
    try:
        checkout = fork_census.receipt_checkout() if root == ROOT else root
        return str(fork_census.census(checkout).get("state") or "unknown")
    except Exception:  # noqa: BLE001 - best-effort formatting helper
        return "unknown"


def build_smoke_test_command(
    save_name: str,
    box: str,
    *,
    no_fork_ok: bool = False,
    platform: str | None = None,
) -> str:
    """Return the exact 1-line smoke test command using stackctl.py + scenarios.py."""
    plat = platform or sys.platform
    boot_cmd = ["python", "scripts/stackctl.py", "boot-full", "--skip-mod-sync", "--save", save_name]
    if plat == "win32" and box:
        boot_cmd.extend(["--sandboxie-box", box])
    if no_fork_ok:
        boot_cmd.append("--no-fork-ok")
    scenario_cmd = ["python", "scripts/scenarios.py", "run", SMOKE_SCENARIO]
    return f"{_cmd_text(boot_cmd)} && {_cmd_text(scenario_cmd)}"


def build_live_copy_plan(
    host_profile: Path,
    client_profile: Path,
    *,
    with_sidecar: bool = False,
    python_exe: str | None = None,
) -> dict[str, list[list[str]]]:
    """Construct the ordered command steps for live-copy."""
    py = python_exe or sys.executable
    build_cmds: list[list[str]] = [
        ["dotnet", "build", "DedicatedServer/SimsOnline.DedicatedServer.csproj"],
        ["dotnet", "build", "SimsOnline.Client/SimsOnline.Client.csproj"],
        ["pwsh", "-NoProfile", "-File", "scripts/make-mod.ps1", "-SkipInstall"],
    ]
    if with_sidecar:
        build_cmds.extend(
            [
                [py, "scripts/sidecar.py", "build"],
                [py, "scripts/sidecar.py", "install"],
            ]
        )
    install_cmds: list[list[str]] = [
        [
            "pwsh",
            "-NoProfile",
            "-File",
            "SimsOnlineServerHostMod/install-server-host-mod.ps1",
            "-Sims3UserFolder",
            str(host_profile),
        ],
        [
            "pwsh",
            "-NoProfile",
            "-File",
            "SimsOnlineServerHostMod/install-server-host-mod.ps1",
            "-Sims3UserFolder",
            str(client_profile),
        ],
    ]
    return {"build": build_cmds, "install": install_cmds}


def _discover_saves(host_profile: Path) -> list[str]:
    saves_dir = host_profile / "Saves"
    if not saves_dir.is_dir():
        return []
    return sorted(p.name for p in saves_dir.iterdir() if p.is_dir() and p.suffix.lower() == ".sims3")


def _run_checked(cmd: list[str], label: str) -> None:
    print(f"==> {label}: {_cmd_text(cmd)}", flush=True)
    argv, kwargs = cpu_budget.apply(cmd, {"cwd": ROOT, "check": False})
    rc = subprocess.run(argv, **kwargs).returncode
    if rc != 0:
        raise BootstrapError(f"{label} failed with exit code {rc}.")


def cmd_live_copy(args: argparse.Namespace) -> int:
    host_profile = resolve_host_profile(args.host_profile)
    box = args.box if args.box is not None else default_box_name()
    client_profile = resolve_client_profile(args.client_profile, box)

    if _norm_path(host_profile) == _norm_path(client_profile) or _is_nested(host_profile, client_profile):
        print(
            f"live-copy error: --host-profile and --client-profile must be distinct non-nested directories "
            f"({host_profile} vs {client_profile}).",
            file=sys.stderr,
        )
        return 2

    src_save: Path | None = None
    dst_save: Path | None = None
    if args.save:
        try:
            src_save, dst_save = resolve_save_paths(args.save, host_profile, args.dest_save)
        except BootstrapError as exc:
            print(f"live-copy error: {exc}", file=sys.stderr)
            return 2
    elif not args.dry_run:
        available = _discover_saves(host_profile)
        hint = f" Available in {host_profile / 'Saves'}: {', '.join(available)}" if available else ""
        print(f"live-copy error: --save <source.sims3> is required.{hint}", file=sys.stderr)
        return 2

    save_name_for_smoke = dst_save.name if dst_save is not None else "<disposable-save.sims3>"
    checkpoint_name = (
        f"{dst_save.stem}-checkpoint.sims3" if dst_save is not None else "<disposable-save>-checkpoint.sims3"
    )
    fork_state = _fork_state_for_smoke(ROOT)
    smoke_cmd = build_smoke_test_command(
        save_name_for_smoke,
        box,
        no_fork_ok=bool(args.no_fork_ok or fork_state == "stock"),
    )
    plan = build_live_copy_plan(
        host_profile,
        client_profile,
        with_sidecar=args.with_sidecar,
        python_exe=sys.executable,
    )

    if args.dry_run:
        print("Dry run (no files modified, no commands executed):")
        print(f"  Host profile:   {host_profile}" + ("" if host_profile.is_dir() else " (missing on disk)"))
        print(f"  Client profile: {client_profile}" + ("" if client_profile.is_dir() else " (missing on disk)"))
        if box:
            print(f"  Sandboxie box:  {box}")
        if src_save is not None and dst_save is not None:
            print(f"  Save copy:      {src_save} -> {dst_save} (source left untouched)")
        else:
            print("  Save copy:      <source.sims3> -> <host-profile>/Saves/<name>-live-copy.sims3 (pass --save)")
        print("  Steps:")
        step = 1
        for cmd in plan["build"]:
            print(f"    {step}. {_cmd_text(cmd)}")
            step += 1
        if src_save is not None and dst_save is not None:
            print(f"    {step}. copy disposable save: {src_save} -> {dst_save}")
        else:
            print(f"    {step}. copy disposable save into {host_profile / 'Saves'}")
        step += 1
        for cmd in plan["install"]:
            print(f"    {step}. {_cmd_text(cmd)}")
            step += 1
        print("")
        print("Recommended shell environment:")
        print(f'  $env:SIMSONLINE_CHECKPOINT_SAVE = "{checkpoint_name}"')
        print('  $env:SIMSONLINE_WORLD_FROM_SERVER = "1"')
        print("")
        print("Smoke test (1 line):")
        print(f"  {smoke_cmd}")
        return 0

    # Real execution preflight
    assert src_save is not None and dst_save is not None
    if not host_profile.is_dir():
        print(f"live-copy error: host profile directory does not exist: {host_profile}", file=sys.stderr)
        return 2
    if not client_profile.is_dir():
        print(
            f"live-copy error: isolated client profile does not exist: {client_profile}. "
            "Prepare the isolated Sandboxie box or Wine prefix first (see docs/guides/easy-setup.md).",
            file=sys.stderr,
        )
        return 2

    running = sidecar.running_games()
    if running:
        print(
            f"live-copy error: TS3W.exe is running (pid {', '.join(running)}). "
            "Stop the stack first: python scripts/stackctl.py down",
            file=sys.stderr,
        )
        return 2

    report = collect_checks(ROOT)
    required_ids = {"dotnet_8", "pwsh", "refs_sims3", "csc_20", "csc_40"}
    if args.with_sidecar:
        required_ids.update({"cmake", "ts3w"})
    failing = [c for c in report["checks"] if c["id"] in required_ids and not c["ok"]]
    if failing:
        print("live-copy preflight failed:", file=sys.stderr)
        for item in failing:
            rem = f" -> {item['remediation']}" if item["remediation"] else ""
            print(f"  - {item['name']}: {item['detail']}{rem}", file=sys.stderr)
        return 2

    try:
        for cmd in plan["build"]:
            _run_checked(cmd, "build")
        print(f"==> copy disposable save: {src_save} -> {dst_save}", flush=True)
        copied_count = copy_disposable_save(src_save, dst_save)
        print(f"    verified {copied_count} file(s); source untouched", flush=True)
        for cmd in plan["install"]:
            _run_checked(cmd, "install mod")
    except (BootstrapError, OSError) as exc:
        print(f"live-copy error: {exc}", file=sys.stderr)
        return 1

    print("")
    print(f"Live copy ready: {dst_save}")
    print("Recommended shell environment:")
    print(f'  $env:SIMSONLINE_CHECKPOINT_SAVE = "{checkpoint_name}"')
    print('  $env:SIMSONLINE_WORLD_FROM_SERVER = "1"')
    print("")
    print("Smoke test (1 line):")
    print(f"  {smoke_cmd}")
    print("Stop afterwards:")
    print("  python scripts/stackctl.py down")
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    sub = parser.add_subparsers(dest="command", required=True)

    p_check = sub.add_parser("check", help="check T0/T1/T2 prerequisites and print remediation commands")
    p_check.add_argument("--json", action="store_true", help="emit machine-readable JSON")
    p_check.set_defaults(func=cmd_check)

    p_deps = sub.add_parser("install-deps", help="install Python dev (and optional docs) dependencies")
    p_deps.add_argument("--docs", action="store_true", help="also install requirements-docs.txt")
    p_deps.add_argument("--dry-run", action="store_true", help="print exact pip command without running")
    p_deps.set_defaults(func=cmd_install_deps)

    p_live = sub.add_parser(
        "live-copy",
        help="build controllers/mod (+ optional sidecar), copy a disposable save, and install mod into host/client profiles",
    )
    p_live.add_argument("--save", help="source .sims3 save folder name (in host Saves) or path")
    p_live.add_argument("--dest-save", help="disposable destination .sims3 save name or path (must be distinct)")
    p_live.add_argument("--host-profile", help="host Sims 3 user folder (contains Saves and Mods)")
    p_live.add_argument("--client-profile", help="isolated client Sims 3 user folder (contains Saves and Mods)")
    p_live.add_argument("--box", help="Sandboxie box name on Windows (default: SIMSONLINE_SANDBOXIE_BOX or Client2Box)")
    p_live.add_argument("--with-sidecar", action="store_true", help="also build and install SimLink.asi")
    p_live.add_argument("--no-fork-ok", action="store_true", help="include --no-fork-ok in the printed smoke test")
    p_live.add_argument("--dry-run", action="store_true", help="validate inputs and print commands without changing files")
    p_live.set_defaults(func=cmd_live_copy)

    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    return int(args.func(args))


if __name__ == "__main__":
    raise SystemExit(main())
