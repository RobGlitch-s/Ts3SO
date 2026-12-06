"""Report documentation gaps: tools nobody documented, pages older than their source, drifted counts.

check_docs.py proves that what the docs say still resolves (links, anchors, paths). This asks the opposite question:
what does the repository hold that the docs never mention, and which pages were left behind by the code they name.

  python scripts/doc_gaps.py                      # the whole report
  python scripts/doc_gaps.py --base origin/main   # also: what this branch adds without documenting it
  python scripts/doc_gaps.py --base origin/main --fail-new   # exit 1 when the branch adds an undocumented tool
  python scripts/doc_gaps.py --json               # machine-readable (the command center reads this)

Read-only. Exit 0 unless --fail-new or --strict finds something; 2 on a usage or git error.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
import time
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
DOC_ROOTS = ("docs/", "README.md", "CONTRIBUTING.md")
# A tool the public mirror leaves out (manifest deny_files) is documented by a private page: docs/ is published, and a
# public page naming a file the mirror drops would point readers at nothing.
PRIVATE_PAGES = ("AGENTS.md",)
MANIFEST = ".github/public-mirror-manifest.json"
STALE_DAYS = 14
LIST_LIMIT = 15
FLAG_RE = re.compile(r"""add_argument\(\s*["'](--[a-z0-9][a-z0-9-]*)["']""")
COUNT_RE = re.compile(r"`git ls-files ([\w./-]+)` reports (\d+) tracked files")
TOKEN_RE = re.compile(r"`([^`\s]+)`")


def git(root: Path, *args: str) -> str:
    done = subprocess.run(["git", "-C", str(root), *args], capture_output=True, check=False)
    if done.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)}: {done.stderr.decode('utf-8', 'replace').strip()}")
    return done.stdout.decode("utf-8", "replace")


def is_doc(path: str) -> bool:
    if not path.endswith(".md"):
        return False
    return path.startswith(DOC_ROOTS[0]) or path in DOC_ROOTS or path.endswith("/README.md")


def is_test(path: str) -> bool:
    name = path.rsplit("/", 1)[-1]
    return name.endswith(("_test.py", "_test.ps1")) or name.startswith("test_") or "/tests/" in path \
        or "/fixtures/" in path


def unit_of(path: str, text: str | None) -> str | None:
    """The thing a reader would look up: a script with a command line, or a tools/ package. None for the rest."""
    if is_test(path):
        return None
    name = path.rsplit("/", 1)[-1]
    if path.startswith("tools/"):
        parts = path.split("/")
        if len(parts) >= 3 and path.endswith((".py", ".ps1", ".cs", ".rs", ".js", ".mjs")):
            return "tools/" + parts[1]
        return None
    if not path.startswith("scripts/") or path.count("/") != 1 or name.startswith("_"):
        return None
    if name.endswith(".ps1"):
        return path
    if name.endswith(".py") and text is not None and ("__main__" in text or "argparse" in text):
        return path
    return None


def private_units(root: Path) -> set[str]:
    """Files the public mirror denies by name; their pages may be private."""
    try:
        manifest = json.loads((root / MANIFEST).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return set()
    return set(manifest.get("deny_files") or []) if isinstance(manifest, dict) else set()


def mentioned(unit: str, doc_text: str) -> bool:
    """A script counts by its file name; a tools/ package only by its path (its bare name is too common a word)."""
    if unit.startswith("tools/"):
        return unit in doc_text
    return unit in doc_text or unit.rsplit("/", 1)[-1] in doc_text


def read(root: Path, path: str) -> str | None:
    try:
        return (root / path).read_text(encoding="utf-8", errors="replace")
    except OSError:
        return None


def last_commit_times(root: Path) -> dict[str, int]:
    """Newest commit time of every path, from one log walk."""
    times: dict[str, int] = {}
    stamp = 0
    for line in git(root, "log", "--format=@%ct", "--name-only", "--no-renames").splitlines():
        if line.startswith("@"):
            stamp = int(line[1:])
        elif line and line not in times:
            times[line] = stamp
    return times


def stale_pages(docs: dict[str, str], tracked: set[str], times: dict[str, int], days: int) -> list[dict[str, Any]]:
    by_name: dict[str, str] = {}
    for path in tracked:
        if path.startswith("scripts/") and path.count("/") == 1:
            by_name[path.rsplit("/", 1)[-1]] = path
    rows = []
    for page, text in docs.items():
        page_time = times.get(page)
        if page_time is None:
            continue
        newest: tuple[int, str] | None = None
        for token in set(TOKEN_RE.findall(text)):
            source = token if token in tracked else by_name.get(token)
            if source is None or is_doc(source) or source not in times:
                continue
            if newest is None or times[source] > newest[0]:
                newest = (times[source], source)
        if newest and newest[0] - page_time > days * 86400:
            rows.append({"page": page, "source": newest[1], "days_behind": (newest[0] - page_time) // 86400})
    return sorted(rows, key=lambda row: -row["days_behind"])


def count_drift(docs: dict[str, str], tracked: set[str]) -> list[dict[str, Any]]:
    rows = []
    for page, text in docs.items():
        for prefix, said in COUNT_RE.findall(text):
            base = prefix.rstrip("/")
            actual = sum(1 for path in tracked if path == base or path.startswith(base + "/"))
            if actual != int(said):
                rows.append({"page": page, "path": prefix, "says": int(said), "actual": actual})
    return rows


def branch_gaps(root: Path, base: str, units: dict[str, str], doc_text: str, docs: dict[str, str],
                private: tuple[set[str], str] = (set(), "")) -> dict[str, Any]:
    """What base...HEAD adds that no page mentions: new tools, and new command-line flags of documented ones."""
    try:
        status = git(root, "diff", "--name-status", "--no-renames", f"{base}...HEAD")
        patch = git(root, "diff", "-U0", "--no-renames", f"{base}...HEAD", "--", "scripts", "tools")
    except RuntimeError as exc:
        return {"skipped": str(exc)}
    added, changed = set(), set()
    for line in status.splitlines():
        code, _, path = line.partition("\t")
        changed.add(path)
        if code == "A":
            added.add(path)
    private_set, private_text = private
    new_units = sorted({units[path] for path in added if path in units and not mentioned(units[path], doc_text)
                        and not (units[path] in private_set and mentioned(units[path], private_text))
                        and f"{units[path]}/README.md" not in added})
    new_flags: list[dict[str, Any]] = []
    current = ""
    removed: set[tuple[str, str]] = set()
    plus: list[tuple[str, str]] = []
    for line in patch.splitlines():
        if line.startswith("+++ b/"):
            current = line[6:]
        elif line.startswith("-") and not line.startswith("---"):
            removed.update((current, flag) for flag in FLAG_RE.findall(line))
        elif line.startswith("+"):
            plus.extend((current, flag) for flag in FLAG_RE.findall(line))
    for path, flag in plus:
        if (path, flag) in removed or path not in units or path in added:  # a new tool needs a page, not each flag
            continue
        name = path.rsplit("/", 1)[-1]
        pages = [text for text in docs.values() if name in text]
        if pages and not any(flag in text for text in pages):
            new_flags.append({"script": path, "flag": flag})
    return {
        "base": base,
        "new_undocumented": new_units,
        "new_flags_undocumented": new_flags,
        "docs_changed": sorted(path for path in changed if is_doc(path)),
        "source_changed": sum(1 for path in changed if path in units),
    }


def collect(root: Path, base: str | None = None, days: int = STALE_DAYS) -> dict[str, Any]:
    tracked = set(git(root, "ls-files").splitlines())
    docs = {path: read(root, path) or "" for path in sorted(tracked) if is_doc(path)}
    doc_text = "\n".join(docs.values())
    private_set = private_units(root)
    private_text = "\n".join(read(root, path) or "" for path in sorted(tracked)
                             if path.endswith(".md") and path.startswith(PRIVATE_PAGES))
    units: dict[str, str] = {}
    for path in sorted(tracked):
        if path.startswith(("scripts/", "tools/")):
            needs_text = path.startswith("scripts/") and path.endswith(".py") and path.count("/") == 1
            unit = unit_of(path, read(root, path) if needs_text else None)
            if unit:
                units[path] = unit
    all_units = sorted(set(units.values()))
    # A package with its own README is documented by it.
    undocumented = [unit for unit in all_units
                    if not mentioned(unit, doc_text) and f"{unit}/README.md" not in tracked
                    and not (unit in private_set and mentioned(unit, private_text))]
    shallow = git(root, "rev-parse", "--is-shallow-repository").strip() == "true"
    report = {
        "generated": int(time.time()),
        "doc_pages": len(docs),
        "units": len(all_units),
        "undocumented": undocumented,
        "stale": None if shallow else stale_pages(docs, tracked, last_commit_times(root), days),
        "stale_days": days,
        "count_drift": count_drift(docs, tracked),
        "branch": branch_gaps(root, base, units, doc_text, docs, (private_set, private_text)) if base else None,
    }
    report["totals"] = {
        "undocumented": len(undocumented),
        "stale": len(report["stale"] or []),
        "count_drift": len(report["count_drift"]),
        "new_undocumented": len((report["branch"] or {}).get("new_undocumented", [])),
        "new_flags_undocumented": len((report["branch"] or {}).get("new_flags_undocumented", [])),
    }
    return report


def render(report: dict[str, Any], limit: int) -> str:
    totals = report["totals"]
    out = [f"doc gaps: {report['doc_pages']} pages, {report['units']} scripts and tools; "
           f"{totals['undocumented']} undocumented, {totals['stale']} stale pages, "
           f"{totals['count_drift']} wrong counts"]

    def section(title: str, rows: list[str]) -> None:
        if rows:
            out.append(f"\n{title} ({len(rows)})")
            out.extend("  " + row for row in rows[:limit])
            if len(rows) > limit:
                out.append(f"  ... {len(rows) - limit} more (--limit 0 for all)")

    branch = report["branch"]
    if branch and "skipped" in branch:
        out.append(f"\nbranch check skipped: {branch['skipped']}")
    elif branch:
        section(f"added since {branch['base']} with no page naming it", branch["new_undocumented"])
        section(f"new flags since {branch['base']} that the pages naming the script do not mention",
                [f"{row['script']} {row['flag']}" for row in branch["new_flags_undocumented"]])
        if branch["source_changed"] and not branch["docs_changed"]:
            out.append(f"\nnote: {branch['source_changed']} scripts or tools changed since {branch['base']} "
                       "and no documentation file did")
    section("no page names it", report["undocumented"])
    if report["stale"] is None:
        out.append("\nstale pages: skipped (shallow clone has no history)")
    else:
        section(f"page older than a source it names by more than {report['stale_days']} days",
                [f"{row['page']}: {row['days_behind']} d behind {row['source']}" for row in report["stale"]])
    section("count in the page differs from git",
            [f"{row['page']}: says {row['says']} under {row['path']}, git has {row['actual']}"
             for row in report["count_drift"]])
    return "\n".join(out)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="repository to read (default: this one)")
    parser.add_argument("--base", help="also report what BASE...HEAD adds without documenting it")
    parser.add_argument("--stale-days", type=int, default=STALE_DAYS)
    parser.add_argument("--limit", type=int, default=LIST_LIMIT, help="rows per section, 0 for all")
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--summary", action="store_true", help="with --json: totals and the first rows only")
    parser.add_argument("--fail-new", action="store_true", help="exit 1 when the branch adds an undocumented tool")
    parser.add_argument("--strict", action="store_true", help="exit 1 on any gap")
    args = parser.parse_args(argv)
    try:
        report = collect(args.root, args.base, args.stale_days)
    except RuntimeError as exc:
        print(f"doc_gaps: {exc}", file=sys.stderr)
        return 2
    limit = args.limit or 10**9
    if args.json:
        if args.summary:
            report["undocumented"] = report["undocumented"][:limit]
            report["stale"] = None if report["stale"] is None else report["stale"][:limit]
        print(json.dumps(report, indent=2))
    else:
        print(render(report, limit))
    totals = report["totals"]
    if args.strict and any(totals.values()):
        return 1
    if args.fail_new and totals["new_undocumented"]:
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
