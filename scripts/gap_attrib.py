"""gap_attrib.py: name one cause for each frame gap of a ride (sync rework piece 7, part 0).

    python -m scripts.gap_attrib .omo/run/motion/230836                    the folder and its -c2 twin
    python -m scripts.gap_attrib FOLDER --stalls %TEMP%/stall_p3h.txt      with a saved stall_report.py text
    python -m scripts.gap_attrib FOLDER --frames client1=diag1.txt --frames client2=diag2.txt --frames server=diag0.txt
    python -m scripts.gap_attrib FOLDER --json

A gap is a stretch with no motion sample on one game (every Sim's samples merged, as void_attrib.py reads them): server
gaps of --server-ms (200, the void rule) or more and client gaps of --client-ms (150) or more. Each gets one class:

  own:<class>   the mod's own work was at least half of the frame (FrameLedger: the motion watch's frame note at that
                time, else a worst frame of the frames= field as long as the gap within FRAME_MATCH_MS)
  tool          one of our bridge commands to that same game ran in it (void_attrib's spans and journal)
  game:routing, game:mono, game:lock, game:gc, game:resource
                a stall record of that game inside the gap, by the stalled thread's innermost named frame
  machine       the ledger saw the frame, the mod's work was under half of it, and no stall record covers it (the two
                clients share one PC)
  unknown       none of the above (no ledger yet, or a stall record whose frames name nothing we class)

Reads saved files only: samples.json, .omo/run/bridge-spans.jsonl and bridge-journal.jsonl, a stall_report.py text, and
DIAG_STATE answers holding frames=. Sample times are ms since 0001-01-01 UTC; the stall report's times are this PC's
local clock (stall_report.render uses time.localtime), so --utc-offset is needed only when the report came from another
zone. A stall record's time is when the watch noticed it, its threshold (the ms= of its game's status line) after the
thread stopped.

The summary per game applies piece 7's decision rule: client parts 1 and 3 only when the mod's own work is at least half
in most client frames of 150 ms or more; a server budget only when the mod's own work is at least a quarter of the time
in server gaps of 200 ms or more (or one class takes 100 ms in one update, which the frames= field's ownMax says).
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import re
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any

if __package__:
    from . import presentation_status, void_attrib
else:  # python scripts/gap_attrib.py
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import presentation_status  # pyright: ignore[reportImplicitRelativeImport]
    import void_attrib  # pyright: ignore[reportImplicitRelativeImport]

SERVER_MS = 200.0
CLIENT_MS = 150.0
OWN_SHARE = 0.5           # own:<class>: the mod's work is at least half of the frame
SERVER_OWN_SHARE = 0.25   # the server rule: a quarter of the time in server gaps
SERVER_CLASS_MS = 100.0   # ... or one class 100 ms in one update
FRAME_MATCH_MS = 20.0     # a ledger worst frame names a gap when their lengths differ by no more (or 10 %)
NOTE_SLACK_MS = 120.0     # a motion watch frame note is written by the next update: up to this long after the gap
STALL_SLACK_MS = 50.0     # a stall record covers a gap it overlaps within this
CAUSE_SLACK_MS = 50.0     # a command sent this long after a gap began and answered only at its end waited on it
DEFAULT_STALL_MS = 300.0  # the stall watch threshold when the status line names none
# The motion watch's note for a long frame (piece 7 part 0): "frame 333 ms: own 290 (drain.lines:Z 180,
# reconcile.repair 90), rest 43, ticks 10".
FRAME_NOTE = re.compile(r"frame (\d+(?:\.\d+)?) ms: own (\d+(?:\.\d+)?) \(([^)]*)\), rest (\d+(?:\.\d+)?), ticks (\d+)(?:, gc (\d+))?")
# The stalled thread's frames, innermost first: the first one that names a class decides. Names come from
# stall_report.py. The interpreter's own functions are mono_* and ves_exec_method*; the unnamed 0x00e5xxxx frames
# beside them are the same interpreter's code (seen on p3h stacks called from ves_exec_method_with_context).
STALL_CLASSES = (
    ("game:gc", re.compile(r"^GC_|GarbageCollect|mono_gc")),
    ("game:mono", re.compile(r"^mono_|^ves_exec|^~?FUN_00e5[0-9a-f]{4}$")),
    ("game:lock", re.compile(r"LockEngineMutex|UnlockEngineMutex|WaitForSingleObject|EnterCriticalSection|SleepConditionVariable")),
    ("game:resource", re.compile(r"ResourceMan|AsyncLoader|ResourceManager|PackageSource|FindDatabase")),
    ("game:routing", re.compile(r"AStar|QuadCell|QuadTree|QuadLeaf|Routing|Routab|RouteSearch|PlanToPoint|LotPlan|"
                                r"Footprint|PathPlan|IsPointRoutable")),
)
SIDE_NAMES = {"server": "server", "client 1": "client1", "client 2": "client2", "client1": "client1",
              "client2": "client2"}


@dataclass
class StallRecord:
    side: str
    seq: int
    thread: str
    clock: str        # HH:MM:SS.mmm, local
    ms: int
    collections: int
    frames: list[str] = field(default_factory=list)  # the stalled thread: where it was, then its return addresses

    def category(self) -> str | None:
        for name in self.frames:
            for cls, pattern in STALL_CLASSES:
                if pattern.search(name):
                    return cls
        return "game:gc" if self.collections else None


@dataclass
class Frame:
    """What the ledger says of one frame: its length, the mod's own work and the class that led it."""
    ms: float
    own: float
    top: str
    source: str  # note (the motion watch's, timed) or worst (the frames= field, matched by length)


@dataclass
class Gap:
    folder: str
    side: str
    start: float  # Unix seconds
    end: float
    cls: str = "unknown"
    detail: str = ""
    frame: dict[str, Any] | None = None
    stall: dict[str, Any] | None = None
    commands: list[str] = field(default_factory=list)

    @property
    def ms(self) -> float:
        return round((self.end - self.start) * 1000)


# ------------------------------------------------------------------ inputs

STALL_HEAD = re.compile(r"^(server|client \d)\s*:\s*(.*)$")
STALL_ROW = re.compile(r"^\s+#(\d+) (sim|main) thread, (\d\d:\d\d:\d\d\.\d{3}), (\d+) ms(.*)$")
STALL_AT = re.compile(r"^\s+(sim |main) at (\S+?)(?:\+[0-9a-f]+)?( <- stalled)?\s*$")
STALL_FRAME = re.compile(r"^\s+[0-9a-f]{8} (\S+?)(?:\+[0-9a-f]+)?\s*$")


def parse_stalls(text: str) -> tuple[list[StallRecord], dict[str, float]]:
    """stall_report.py's printed text: every record with its stalled thread's frames, and each game's threshold."""
    records: list[StallRecord] = []
    thresholds: dict[str, float] = {}
    side = None
    current: StallRecord | None = None
    collecting = False
    for line in text.splitlines():
        head = STALL_HEAD.match(line)
        if head and not line.startswith(" "):
            side = SIDE_NAMES[head[1]]
            m = re.search(r"(?<![A-Za-z])ms=(\d+)", head[2])
            thresholds[side] = float(m[1]) if m else DEFAULT_STALL_MS
            current, collecting = None, False
            continue
        row = STALL_ROW.match(line)
        if row and side is not None:
            gc = re.search(r"(\d+) collection\(s\) during it", row[5])
            current = StallRecord(side, int(row[1]), row[2], row[3], int(row[4]), int(gc[1]) if gc else 0)
            records.append(current)
            collecting = False
            continue
        if current is None:
            continue
        at = STALL_AT.match(line)
        if at:
            collecting = bool(at[3])
            if collecting:
                current.frames.append(at[2])
            continue
        if line.strip().startswith(("second sample", "where the time went")):
            collecting = False
            continue
        frame = STALL_FRAME.match(line)
        if frame and collecting:
            current.frames.append(frame[1])
    return records, thresholds


def stall_window(record: StallRecord, threshold: float, day_of: float, utc_offset: float | None) -> tuple[float, float]:
    """(start, end) Unix seconds of a record, on the local day of the Unix time day_of."""
    if utc_offset is None:
        zone = dt.datetime.fromtimestamp(day_of, dt.timezone.utc).astimezone().tzinfo
    else:
        zone = dt.timezone(dt.timedelta(minutes=utc_offset))
    day = dt.datetime.fromtimestamp(day_of, zone).date()
    hh, mm, rest = record.clock.split(":")
    noticed = dt.datetime(day.year, day.month, day.day, int(hh), int(mm), 0, tzinfo=zone).timestamp() + float(rest)
    start = noticed - threshold / 1000.0
    return start, start + record.ms / 1000.0


def frame_notes(folder: Path) -> list[tuple[float, Frame]]:
    """The motion watch's frame notes of a folder's client (Unix time of the note, the frame)."""
    try:
        saved = json.loads((folder / "samples.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return []
    out = []
    for side, sims in (saved.get("events") or {}).items():
        if side == "server":
            continue
        for rows in sims.values():
            for ms, text in rows:
                m = FRAME_NOTE.search(text or "")
                if m:
                    top = m[3].split(",")[0].strip().split(" ")[0].split(":")[0] or "-"
                    out.append((void_attrib.unix(ms), Frame(float(m[1]), float(m[2]), top, "note")))
    return sorted(out, key=lambda item: item[0])


def ledger_frames(text: str) -> tuple[list[Frame], dict[str, float]]:
    """The frames= field's worst frames and its ownMax (the most one class took in one update)."""
    frames = presentation_status.frames_fields(text)
    if frames is None:
        return [], {}
    return ([Frame(float(f["ms"]), float(f["own"]), f["top"], "worst") for f in frames["worst"]],
            {k: float(v) for k, v in frames["ownMax"].items()})


# ------------------------------------------------------------------ attribution

def side_commands(gap: Gap, spans: list[dict[str, Any]], lead: float) -> list[str]:
    """Our bridge commands to the gap's own game that ran in it (a command to another game costs this one nothing)."""
    endpoint = {v: k for k, v in void_attrib.ENDPOINT_SIDE.items()}.get(gap.side)
    out = []
    for s in spans:
        if s.get("endpoint") != endpoint:
            continue
        t0, t1 = s.get("t0", 0.0), s.get("t1", 0.0)
        if t0 <= gap.end and t1 >= gap.start - lead:
            slack = CAUSE_SLACK_MS / 1000.0
            if t0 > gap.start + slack and t1 >= gap.end - slack:
                continue  # sent into a freeze already under way and answered when it ended: it waited, not caused
            out.append(f"{s.get('caller', '?')}: {str(s.get('cmd', ''))[:80]} (sent {(t0 - gap.start) * 1000:+.0f} ms,"
                       f" took {(t1 - t0) * 1000:.0f} ms)")
    return out


def journal_commands(gap: Gap, journal: list[dict[str, Any]], spans: list[dict[str, Any]], lead: float) -> list[str]:
    """Journal sends to the gap's game in it that have no span (void_attrib's rule)."""
    endpoint = {v: k for k, v in void_attrib.ENDPOINT_SIDE.items()}.get(gap.side)
    out = []
    for j in journal:
        t = j.get("t", 0.0)
        if j.get("endpoint") != endpoint or not gap.start - lead <= t <= gap.end:
            continue
        if any(s.get("pid") == j.get("pid") and s.get("cmd") == j.get("cmd") and abs(s.get("t0", 0) - t) < 0.05
               for s in spans):
            continue
        out.append(f"{j.get('caller', '?')}: {str(j.get('cmd', ''))[:80]} (sent {(t - gap.start) * 1000:+.0f} ms, no answer)")
    return out


def matching_frame(gap: Gap, notes: list[tuple[float, Frame]], worst: list[Frame], used: set[int]) -> Frame | None:
    """The ledger's view of the gap's frame: a timed note just after it first, else an unused worst frame as long."""
    for t, frame in notes:
        if gap.end - 0.001 <= t <= gap.end + NOTE_SLACK_MS / 1000.0:
            return frame
    best = None
    for i, frame in enumerate(worst):
        if i in used:
            continue
        diff = abs(frame.ms - gap.ms)
        if diff <= max(FRAME_MATCH_MS, 0.1 * gap.ms) and (best is None or diff < abs(worst[best].ms - gap.ms)):
            best = i
    if best is None:
        return None
    used.add(best)
    return worst[best]


def classify(gap: Gap, frame: Frame | None, commands: list[str], stalls: list[tuple[StallRecord, float, float]]) -> None:
    """One class for the gap, in the order of the module's docstring."""
    gap.commands = commands
    if frame is not None:
        gap.frame = asdict(frame)
    covering = [(r, a, b) for r, a, b in stalls if r.side == gap.side
                and a <= gap.end + STALL_SLACK_MS / 1000.0 and b >= gap.start - STALL_SLACK_MS / 1000.0]
    covering.sort(key=lambda item: (item[0].thread != "sim", -item[0].ms))  # the sim thread's record first
    if frame is not None and frame.ms > 0 and frame.own >= OWN_SHARE * frame.ms:
        gap.cls = "own:" + frame.top
        gap.detail = f"own {frame.own:.0f} of {frame.ms:.0f} ms ({frame.source})"
        return
    if commands:
        gap.cls = "tool"
        gap.detail = commands[0] + (f" and {len(commands) - 1} more" if len(commands) > 1 else "")
        return
    if covering:
        record = covering[0][0]
        gap.stall = {"seq": record.seq, "thread": record.thread, "ms": record.ms, "at": record.frames[:1]}
        category = record.category()
        if category is not None:
            gap.cls = category
            gap.detail = f"stall #{record.seq}, {record.thread} thread, {record.ms} ms" + (
                f", at {record.frames[0]}" if record.frames else "")
            return
        gap.detail = f"stall #{record.seq} names no class" + (f" (at {record.frames[0]})" if record.frames else "")
        return
    if frame is not None:
        gap.cls = "machine"
        gap.detail = f"own {frame.own:.0f} of {frame.ms:.0f} ms ({frame.source}), no stall record"
        return
    gap.detail = "no ledger frame, no command, no stall record"


def sides_of(folder: Path) -> list[tuple[Path, str, list[float]]]:
    """(folder, game, sample times) for the folder and its -c2 twin; the twin's server is the same game."""
    folders = [folder] + ([folder.with_name(folder.name + "-c2")] if not folder.name.endswith("-c2") else [])
    out = []
    for i, f in enumerate(folders):
        if not (f / "samples.json").is_file():
            continue
        for side, times in void_attrib.load_samples(f).items():
            if not times:
                continue
            if side == "server":
                if i > 0:
                    continue
                game = "server"
            else:
                game = "client2" if f.name.endswith("-c2") else "client1"
            out.append((f, game, times))
    return out


def attribute(folder: Path, *, stall_text: str = "", frames: dict[str, str] | None = None, run: Path | None = None,
              server_ms: float = SERVER_MS, client_ms: float = CLIENT_MS, lead: float = 0.5,
              utc_offset: float | None = None) -> tuple[list[Gap], dict[str, dict[str, float]]]:
    """Every gap of the folder (and its twin) with its class; and each game's ownMax from its frames= field."""
    run = run if run is not None else void_attrib.RUN
    spans = void_attrib.read_jsonl("bridge-spans.jsonl", run)
    journal = void_attrib.read_jsonl("bridge-journal.jsonl", run)
    records, thresholds = parse_stalls(stall_text) if stall_text else ([], {})
    worst: dict[str, list[Frame]] = {}
    own_max: dict[str, dict[str, float]] = {}
    for game, text in (frames or {}).items():
        worst[game], own_max[game] = ledger_frames(text)
    out: list[Gap] = []
    for f, game, times in sides_of(folder):
        notes = frame_notes(f) if game != "server" else []
        windows = [(r, *stall_window(r, thresholds.get(r.side, DEFAULT_STALL_MS), times[0], utc_offset))
                   for r in records if r.side == game]
        used: set[int] = set()
        limit = server_ms if game == "server" else client_ms
        for a, b in void_attrib.gaps(times, limit):
            gap = Gap(f.name, game, a, b)
            commands = side_commands(gap, spans, lead) + journal_commands(gap, journal, spans, lead)
            classify(gap, matching_frame(gap, notes, worst.get(game, []), used), commands, windows)
            out.append(gap)
    return out, own_max


def decision_lines(gaps: list[Gap], own_max: dict[str, dict[str, float]]) -> list[str]:
    """Piece 7's decision rule over these gaps (written before the data; the series notes apply it over the series)."""
    lines = []
    client = [g for g in gaps if g.side != "server" and g.ms >= CLIENT_MS]
    seen = [g for g in client if g.frame is not None]
    heavy = [g for g in seen if g.cls.startswith("own:")]
    lines.append(f"client rule: own work at least half in {len(heavy)} of {len(client)} client frames of"
                 f" {CLIENT_MS:.0f} ms or more ({len(seen)} seen by the ledger)"
                 + ("; most: parts 1 and 3 may switch on" if client and len(heavy) * 2 > len(client) else ""))
    server = [g for g in gaps if g.side == "server" and g.ms >= SERVER_MS]
    total = sum(g.ms for g in server)
    own = sum(g.frame["own"] for g in server if g.frame is not None)
    biggest = max(own_max.get("server", {}).items(), key=lambda kv: kv[1], default=None)
    fires = (total > 0 and own >= SERVER_OWN_SHARE * total) or (biggest is not None and biggest[1] >= SERVER_CLASS_MS)
    lines.append(f"server rule: own work {own:.0f} of {total:.0f} ms in {len(server)} server gaps of {SERVER_MS:.0f} ms"
                 " or more" + (f"; most in one update {biggest[0]} {biggest[1]:.0f} ms" if biggest else "")
                 + ("; fires: a server budget may be built" if fires else "; does not fire"))
    return lines


def report_lines(gaps: list[Gap], own_max: dict[str, dict[str, float]]) -> list[str]:
    out = []
    for g in gaps:
        out.append(f"{g.folder} {g.side}: {g.ms:.0f} ms at {void_attrib.clock(g.start)} -> {g.cls}"
                   + (f" ({g.detail})" if g.detail else ""))
    tally: dict[str, dict[str, int]] = {}
    for g in gaps:
        tally.setdefault(g.side, {}).setdefault(g.cls, 0)
        tally[g.side][g.cls] += 1
    for side in sorted(tally):
        out.append(f"{side}: " + ", ".join(f"{cls} {n}" for cls, n in sorted(tally[side].items(), key=lambda kv: -kv[1])))
    return out + decision_lines(gaps, own_max)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("folder", type=Path, help="a motion capture folder (.omo/run/motion/HHMMSS)")
    parser.add_argument("--stalls", type=Path, action="append", default=[], help="a saved stall_report.py text")
    parser.add_argument("--frames", action="append", default=[], metavar="GAME=FILE",
                        help="a saved DIAG_STATE answer holding frames= (GAME: server, client1 or client2)")
    parser.add_argument("--run", type=Path, default=void_attrib.RUN, help="where the bridge journal and spans live")
    parser.add_argument("--server-ms", type=float, default=SERVER_MS)
    parser.add_argument("--client-ms", type=float, default=CLIENT_MS)
    parser.add_argument("--lead", type=float, default=0.5, help="seconds before a gap a command may have ended")
    parser.add_argument("--utc-offset", type=float, help="minutes east of UTC of the stall report's clock")
    parser.add_argument("--json", action="store_true")
    args = parser.parse_args(argv)
    if not (args.folder / "samples.json").is_file():
        print(f"no samples.json in {args.folder}", file=sys.stderr)
        return 2
    try:
        stall_text = "\n".join(p.read_text(encoding="utf-8", errors="replace") for p in args.stalls)
        frames = {}
        for item in args.frames:
            game, sep, path = item.partition("=")
            if not sep or SIDE_NAMES.get(game) is None:
                parser.error(f"--frames wants GAME=FILE, got {item}")
            frames[SIDE_NAMES[game]] = Path(path).read_text(encoding="utf-8-sig", errors="replace")
        gaps, own_max = attribute(args.folder, stall_text=stall_text, frames=frames, run=args.run,
                                  server_ms=args.server_ms, client_ms=args.client_ms, lead=args.lead,
                                  utc_offset=args.utc_offset)
    except (OSError, ValueError) as error:
        print(f"gap_attrib: {error}", file=sys.stderr)
        return 2
    if args.json:
        print(json.dumps({"gaps": [dict(asdict(g), ms=g.ms) for g in gaps], "decision": decision_lines(gaps, own_max)},
                         indent=2))
    else:
        print("\n".join(report_lines(gaps, own_max)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
