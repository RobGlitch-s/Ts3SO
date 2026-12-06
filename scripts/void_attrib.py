"""void_attrib.py: name the bridge commands that ran during each frame gap of a ride, so a void can be told apart from a
gap our own tools caused (a status read, a tune, a dump on the game's thread) and from one the game made by itself.

    python scripts/void_attrib.py .omo/run/motion/112240              one capture folder (its -c2 twin is read too)
    python scripts/void_attrib.py .omo/run/motion/112240 --any-ms 500 list smaller gaps as well

A gap is a stretch with no motion sample at all on one game (every Sim's samples merged, so a quiet Sim does not count):
server gaps of --server-ms (200, the void rule) or more, and any game's gaps of --any-ms (1000, the freeze rule) or
more. For each, the commands from .omo/run/bridge-spans.jsonl (bridgectl.roundtrip: sent and answered times) that
overlap it or ended within --lead seconds before it, and the journal's commands sent in that window that have no span
(scripts with their own socket, or ones sent before spans were written). "no command" means none of ours was running:
the gap is the game's own (or a tool that bypasses bridgectl: simctl, stackctl and stall_report open their own
sockets and are not in either file).

Reads saved files only; the scorer (motion_watch.py) and the void rules are unchanged. Sample times are ms since
0001-01-01 UTC (motion_watch); the journal and spans are Unix seconds on this PC. The server's samples are stamped by
the watch on this PC, so both sides share one clock.
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import sys
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parent.parent
RUN = REPO_ROOT / ".omo" / "run"
EPOCH_MS = 62135596800000  # ms from 0001-01-01 to 1970-01-01 (UTC)
ENDPOINT_SIDE = {"127.0.0.1:34029": "server", "127.0.0.1:34030": "client1", "127.0.0.1:34031": "client2"}


def unix(sample_ms: int) -> float:
    return (sample_ms - EPOCH_MS) / 1000.0


def clock(t: float) -> str:
    return dt.datetime.fromtimestamp(t, dt.timezone.utc).astimezone().strftime("%H:%M:%S.%f")[:-3]


def load_samples(folder: Path) -> dict[str, list[float]]:
    """Per side, the sorted Unix times of every sample of every Sim (one game's frames)."""
    data = json.loads((folder / "samples.json").read_text(encoding="utf-8"))["data"]
    out = {}
    for side, sims in data.items():
        times = sorted({unix(row[0]) for rows in sims.values() for row in rows if row})
        out[side] = times
    return out


def gaps(times: list[float], min_ms: float) -> list[tuple[float, float]]:
    """(start, end) of each stretch between consecutive samples of min_ms or more."""
    return [(a, b) for a, b in zip(times, times[1:]) if round((b - a) * 1000) >= min_ms]


def read_jsonl(name: str, run: Path) -> list[dict[str, Any]]:
    rows = []
    for path in (run / (name + ".1"), run / name):
        try:
            text = path.read_text(encoding="utf-8")
        except OSError:
            continue
        for line in text.splitlines():
            try:
                rows.append(json.loads(line))
            except ValueError:
                continue
    return rows


def attribute(start: float, end: float, spans: list[dict[str, Any]], journal: list[dict[str, Any]], lead: float) -> list[str]:
    """The commands that ran in [start - lead, end]: spans that overlap it, then journal sends with no span."""
    lines = []
    covered = set()
    for s in spans:
        t0, t1 = s.get("t0", 0.0), s.get("t1", 0.0)
        if t0 <= end and t1 >= start - lead:
            covered.add((round(t0, 3), s.get("pid"), s.get("cmd")))
            side = ENDPOINT_SIDE.get(s.get("endpoint", ""), s.get("endpoint", "?"))
            lines.append(f"{s.get('caller', '?')} -> {side}: {s.get('cmd', '')[:90]} "
                         f"(sent {(t0 - start) * 1000:+.0f} ms, answered {(t1 - start) * 1000:+.0f} ms, "
                         f"took {(t1 - t0) * 1000:.0f} ms)")
    for j in journal:
        t = j.get("t", 0.0)
        if start - lead - 2.0 <= t <= end and (round(t, 3), j.get("pid"), j.get("cmd")) not in covered:
            # a span's t0 is taken just after the journal's t: match on pid and command within 50 ms
            if any(s.get("pid") == j.get("pid") and s.get("cmd") == j.get("cmd") and abs(s.get("t0", 0) - t) < 0.05
                   for s in spans):
                continue
            side = ENDPOINT_SIDE.get(j.get("endpoint", ""), j.get("endpoint", "?"))
            lines.append(f"{j.get('caller', '?')} -> {side}: {j.get('cmd', '')[:90]} "
                         f"(sent {(t - start) * 1000:+.0f} ms, no answer time)")
    return lines


def report(folder: Path, server_ms: float, any_ms: float, lead: float, run: Path) -> list[str]:
    spans = read_jsonl("bridge-spans.jsonl", run)
    journal = read_jsonl("bridge-journal.jsonl", run)
    out = []
    folders = [folder] + ([folder.with_name(folder.name + "-c2")] if not folder.name.endswith("-c2") else [])
    seen = set()
    for f in folders:
        if not (f / "samples.json").is_file():
            continue
        for side, times in load_samples(f).items():
            if not times:
                continue
            label = f"{f.name} {side}"
            if side == "server" and (side, times[0]) in seen:
                continue  # the -c2 twin's server samples are the same game
            seen.add((side, times[0]))
            limit = min(server_ms, any_ms) if side == "server" else any_ms
            found = gaps(times, limit)
            out.append(f"{label}: {len(times)} frames {clock(times[0])}-{clock(times[-1])}, "
                       f"{len(found)} gap(s) of {limit:.0f} ms or more")
            for a, b in found:
                rule = "VOID (server gap)" if side == "server" and (b - a) * 1000 >= server_ms else ""
                if (b - a) * 1000 >= 1000:
                    rule = "VOID (freeze)"
                lines = attribute(a, b, spans, journal, lead)
                out.append(f"  {(b - a) * 1000:.0f} ms at {clock(a)} {rule}".rstrip())
                out.extend(f"    {line}" for line in lines) if lines else out.append("    no command of ours")
    return out


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("folder", help="a motion capture folder (.omo/run/motion/HHMMSS)")
    parser.add_argument("--server-ms", type=float, default=200.0, help="server gap rule (ms)")
    parser.add_argument("--any-ms", type=float, default=1000.0, help="freeze rule for every game (ms)")
    parser.add_argument("--lead", type=float, default=0.5, help="seconds before a gap a command may have ended")
    parser.add_argument("--run", default=str(RUN), help="where the journal and spans live")
    args = parser.parse_args(argv)
    folder = Path(args.folder)
    if not (folder / "samples.json").is_file():
        print(f"no samples.json in {folder}", file=sys.stderr)
        return 2
    for line in report(folder, args.server_ms, args.any_ms, args.lead, Path(args.run)):
        print(line)
    return 0


if __name__ == "__main__":
    sys.exit(main())
