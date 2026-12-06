"""Compile a scratch probe on a Linux test host without PowerShell."""
from __future__ import annotations

import os
import re
import shutil
import sys
from pathlib import Path

import check_mod_runtime


def reference_dir(root: Path) -> Path:
    return Path(os.environ.get("SIMSONLINE_GAME_ASSEMBLIES") or root / "refs" / "sims3").resolve()


def linux_compiler() -> list[str] | None:
    """Keep the configured PowerShell build path. Otherwise use Mono's real C# compiler."""
    if not sys.platform.startswith("linux") or shutil.which("pwsh") or shutil.which("powershell"):
        return None
    if compiler := shutil.which("mcs"):
        return [compiler]
    if wine := shutil.which("wine"):
        prefix = Path(os.environ.get("WINEPREFIX") or Path.home() / ".wine")
        # The Wine Mono .NET 2 csc.exe shim can drop or concatenate its first argument.
        # Use the actual compiler installed in the prefix or the distro's Wine Mono package.
        candidates = [prefix / "drive_c/windows/mono/mono-2.0/lib/mono/4.5/mcs.exe"]
        candidates.extend(sorted(Path("/usr/share/wine/mono").glob("wine-mono-*/lib/mono/4.5/mcs.exe")))
        for candidate in candidates:
            if candidate.is_file():
                return [wine, str(candidate)]
    return None


def compile_args(compiler: list[str], source: Path, stamp: str, root: Path) -> tuple[list[str], str]:
    refs = reference_dir(root)
    missing = [name + ".dll" for name in check_mod_runtime.RUNTIME + check_mod_runtime.ENGINE
               if not (refs / (name + ".dll")).is_file()]
    if missing:
        raise SystemExit(f"Missing Sims 3 reference assemblies in {refs}: {', '.join(missing)}")
    stem = re.sub(r"[^A-Za-z0-9_]", "_", source.stem)
    out = root / ".omo" / "cache" / "probes" / f"{stem}_{stamp}.dll"
    out.parent.mkdir(parents=True, exist_ok=True)
    args = check_mod_runtime.runtime_args(out, compiler=compiler, reference_dir=refs)
    return args + ["/langversion:2", "/optimize+", str(source.resolve())], str(out)
