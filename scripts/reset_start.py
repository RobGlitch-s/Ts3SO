"""Verify the native poses left by a scenario reset before its motion watch starts."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import math
from pathlib import Path
import subprocess
import time

import compare_client
import probe_source


ROOT = Path(__file__).resolve().parent.parent
START_OFF_M = 0.3
# The least time a later round of native reads starts with. A round started on the deadline's last fraction of a second
# only times out and reports the probe's timeout over what the round before it read (suite 10, two-park-meet: "probe
# process timed out (0.26 s)" in front of the real miss, client 1's Iliana 329 m away). The first round always runs.
MIN_ROUND_S = 1.0


def placement_rows(text):
    """Per-game native identities, target heights and published server sequences from sim_act --place-proof."""
    rows = {}
    for row in text.split("|"):
        try:
            name, local, description, height, sequence = row.split(",")
            entry = int(local), int(description), float(height), int(sequence)
            if (name and 0 < entry[0] < 2**64 and 0 < entry[1] < 2**64 and
                    math.isfinite(entry[2]) and entry[3] >= 0):
                rows[name] = entry
        except ValueError:
            continue
    return rows


def idle_text(field):
    """The server's idle check from ResetStartProbe (flags name, flags value, head interaction), as the reset reports it:
    "idle check Ok", or "idle check TooCloseToObject (16), head RouteAway". Empty for a missing or malformed field."""
    parts = field.split(",") if field else []
    if len(parts) != 3 or not parts[1].lstrip("-").isdigit():
        return ""
    name, value, head = parts
    if value == "-1":
        return "idle check unreadable"
    text = "idle check " + ("Ok" if value == "0" else f"{name} ({value})")
    return text + (f", head {head}" if head != "-" else "")


def native_reader(ids, probe_reply):
    source = (ROOT / "scenarios/probes/ResetStartProbe.cs").read_text(encoding="utf-8")
    source = source.replace("__SERVER_IDS__", ", ".join(f"{i}uL" for i in ids))
    path = probe_source.write(ROOT / ".omo/run/act/ResetStartProbe.cs", source).relative_to(ROOT)

    def read(endpoint, server_ids, timeout):
        fields = probe_reply(endpoint, str(path), timeout=max(1, math.ceil(timeout)), process_limit=timeout)
        if fields.get("ok") != "true":
            raise ValueError("reset probe returned " + (fields.get("err") or "no successful native header"))
        rows = {}
        for actor in server_ids:
            if f"actor{actor}" not in fields:
                rows[actor] = fields.get(f"missing{actor}", "actor omitted from native report")
                continue
            rows[actor] = "malformed native actor row"
            values = fields.get(f"actor{actor}", "").split(",")
            if len(values) not in (10, 14):
                continue
            try:
                pos = tuple(map(float, values[2:5]))
                seq = int(values[5])
                pz = tuple(map(float, values[6:9])) if seq else None
                if all(math.isfinite(v) for v in pos + (pz or ())):
                    row = int(values[0]), int(values[1]), pos, seq, pz, int(values[9])
                    if len(values) == 14:
                        row += (int(values[10]), int(values[11]), values[12], values[13])
                    rows[actor] = row
            except ValueError:
                continue
            idle = idle_text(fields.get(f"idle{actor}", ""))
            if idle:
                rows["idle", actor] = idle
        return rows

    return read


def wait_for_start(targets, placements, endpoints, *, read=None, probe_reply=None, limit=20.0,
                   now=time.monotonic, sleep=time.sleep, attachment_stalls=None):
    if attachment_stalls is not None:
        attachment_stalls.clear()
    if not targets:
        return [], []
    server = endpoints[0]
    expected = {}
    problems = []
    for endpoint in endpoints:
        label = "server" if endpoint == server else compare_client.name(endpoint)
        for name, spot in targets.items():
            owner = placements.get(server, {}).get(name)
            placed = placements.get(endpoint, {}).get(name)
            if not owner or not placed:
                problems.append(f"reset: {label} {name}: placement identity unavailable")
                continue
            if owner[3] <= 0:
                problems.append(f"reset: {label} {name}: authoritative placement sequence unavailable")
                continue
            expected[endpoint, name] = (owner[0], placed[:2], (spot[0], owner[2], spot[1]), owner[3], label)
    if problems:
        return problems, problems.copy()

    ids = tuple(placements[server][name][0] for name in targets)
    first = read is None
    if read is None:
        read = native_reader(ids, probe_reply)
    deadline = now() + limit
    stalled = {}
    previous = {}
    lines = []
    with ThreadPoolExecutor(max_workers=len(endpoints)) as pool:
        while True:
            remaining = deadline - now()
            if remaining <= 0 or (lines and remaining < MIN_ROUND_S):
                break  # too little left for another round: the last full round's reading stands
            rounds = {}
            if first:
                # All roles use the same generated DLL. Let one bridge call compile it before the others reuse it.
                rounds[server] = pool.submit(read, server, ids, remaining)
                try:
                    rounds[server].result()
                except (OSError, ValueError, subprocess.SubprocessError):
                    pass
                first = False
            for endpoint in endpoints:
                if endpoint not in rounds:
                    rounds[endpoint] = pool.submit(read, endpoint, ids, max(0.01, deadline - now()))
            problems = []
            lines = []
            stalled = {}
            for endpoint, future in rounds.items():
                error = ""
                try:
                    rows = future.result()
                except subprocess.TimeoutExpired as exc:
                    rows = {}
                    error = f"probe process timed out ({exc.timeout:.2f} s)"
                except (OSError, ValueError, subprocess.SubprocessError) as exc:
                    rows = {}
                    error = str(exc)[:240]
                for name in targets:
                    key = endpoint, name
                    actor, identity, target, published, label = expected[key]
                    row = rows.get(actor)
                    reason = ""
                    detail = ""
                    if row is None or isinstance(row, str):
                        reason = error or row or "actor omitted from native report"
                        detail = f"native observation unavailable for server actor {actor} ({reason})"
                        reason = "no current sample"
                        if key in previous:
                            observed, reading = previous[key]
                            detail += f"; previous native sample {now()-observed:.2f} s ago: {reading}"
                    else:
                        local, description, pos, seq, pz, applied = row[:6]
                        distance = math.dist(pos, target)
                        detail = f"native {local}/{description} {distance:.3f} m from start"
                        if endpoint == server and rows.get(("idle", actor)):
                            detail += ", " + rows["idle", actor]
                        if (local, description) != identity:
                            reason = f"expected native identity {identity[0]}/{identity[1]}"
                        elif distance > START_OFF_M:
                            reason = "outside start tolerance"
                        if endpoint != server:
                            # Local --place-all can briefly show home while an old park Pz is still in transit.
                            # Check the latest target too: an older applied home line can precede an away/home pair.
                            detail += f", published {published}, latest Pz {seq}, applied {applied}"
                            if seq < published or applied < seq or pz is None or math.dist(pz, target) > START_OFF_M:
                                reason = reason or "awaiting applied start Pz"
                                if len(row) == 10:
                                    received, retired, outcome, why = row[6:]
                                    detail += f", received {received}, retired {retired}, last {outcome}/{why}"
                                    if (attachment_stalls is not None and (local, description) == identity
                                            and published <= seq <= received and applied < seq
                                            and (outcome, why) == ("Deferred", "attachment-run")):
                                        stalled.setdefault(endpoint, []).append({
                                            "name": name, "serverId": actor, "localId": local,
                                            "descriptionId": description, "published": published,
                                            "latest": seq, "received": received, "applied": applied,
                                        })
                        previous[key] = (now(), ", ".join(x for x in (detail, reason) if x))
                    text = f"{label} {name}: " + ", ".join(x for x in (detail, reason) if x)
                    lines.append(text)
                    if reason:
                        problems.append("reset: " + text)
            if not problems and now() <= deadline:
                return [], lines
            remaining = deadline - now()
            if remaining <= 0:
                break
            sleep(min(0.5, remaining))
    problems = problems or ["reset: native start observation timed out"]
    if attachment_stalls is not None:
        attachment_stalls.update(stalled)
    return problems, lines or problems.copy()
