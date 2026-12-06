"""Measure bounded live script edits against a standalone lab process; never touches TS3."""
from __future__ import annotations

import argparse
import hashlib
import json
import math
from pathlib import Path
import queue
import subprocess
import tempfile
import threading
import time
import observer


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def measure(binary: Path, edits: int, endpoint: str | None = None, min_joined_clients: int = 2) -> dict:
    binary = binary.resolve(strict=True)
    binary_hash = digest(binary.read_bytes())
    rows: queue.Queue = queue.Queue()
    samples = []
    observed = []
    captures = []
    capture_by_hash = {}
    mode = {"override": None, "next": 0.0}
    def source_for(label, helper=False):
        guard = 'if !s.stats_available { return ["input-unavailable", 1]; }' if endpoint else ''
        functions = f'fn helper() {{ "{label}" }}' if helper else ''
        value = 'helper()' if helper else f'"{label}"'
        return f'{functions} fn policy(s) {{ {guard} [{value}, 1] }}'
    base = source_for("baseline")
    with tempfile.TemporaryDirectory(prefix="simsonline-policy-") as directory:
        policy = Path(directory) / "policy.rhai"
        snapshot = Path(directory) / "snapshot.json"
        def refresh():
            if not endpoint or time.perf_counter() < mode["next"]:
                return
            envelope = mode["override"] or observer.capture(endpoint, 2)
            envelope = dict(envelope, captured_unix_ms=time.time_ns() // 1_000_000)
            observer.atomic_write(snapshot, envelope)
            revision = digest(snapshot.read_bytes())
            try:
                expected = observer.validate(envelope)
            except (ValueError, KeyError, TypeError):
                expected = None
            if mode["override"] is None and (expected is None or expected["joined_clients"] < min_joined_clients):
                raise RuntimeError("live capture unavailable or below required joined-client count")
            capture = {"sha256": revision, "envelope": envelope, "expected": expected}
            captures.append(capture)
            capture_by_hash[revision] = capture
            mode["published"] = revision
            mode["next"] = time.perf_counter() + .25
        refresh()
        policy.write_text(base, encoding="utf-8")
        command = [str(binary), str(policy), str(edits * 8 + 200)]
        if endpoint:
            command.append(str(snapshot))
        process = subprocess.Popen(command, stdin=subprocess.DEVNULL,
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")

        def read_output():
            for line in process.stdout:
                rows.put((time.perf_counter(), line.strip()))
            rows.put((time.perf_counter(), None))

        reader = threading.Thread(target=read_output, daemon=True)
        reader.start()

        def until(predicate, timeout=5):
            deadline = time.perf_counter() + timeout
            while True:
                refresh()
                received, line = rows.get(timeout=max(0.001, deadline - time.perf_counter()))
                if line is None:
                    raise RuntimeError(f"lab exited early with {process.poll()}")
                if not line.startswith("pid="):
                    raise RuntimeError(f"unexpected lab output: {line}")
                row = dict(field.split("=", 1) for field in line.split("|"))
                if int(row["pid"]) != process.pid:
                    raise RuntimeError("process identity changed")
                if observed and int(row["tick"]) != int(observed[-1]["tick"]) + 1:
                    raise RuntimeError("tick continuity failed")
                observed.append(row)
                if endpoint and row["stats_available"] == "true":
                    capture = capture_by_hash.get(row["input_revision"])
                    if capture is None or capture["expected"] is None:
                        raise RuntimeError("evaluator accepted an unrecognized or malformed capture")
                    for key, value in capture["expected"].items():
                        if key != "joins_completed" and int(row[key]) != value:
                            raise RuntimeError(f"live input mismatch: {key}")
                if row.get("stats_available") == "false" and row["label"] == "front-door-healthy":
                    raise RuntimeError("unavailable input labeled healthy")
                if predicate(row):
                    return received, row
                if time.perf_counter() >= deadline:
                    raise TimeoutError("candidate did not reach the expected outcome")

        def publish(source):
            staged = policy.with_suffix(".next")
            staged.write_text(source, encoding="utf-8")
            started = time.perf_counter()
            staged.replace(policy)
            return started, digest(source.encode())

        try:
            _, current = until(lambda row: row["label"] == "baseline")
            for index in range(edits):
                # Exercise helper addition and removal as well as changes to function bodies.
                label = f"edit-{index}"
                source = source_for(label, helper=bool(index % 2))
                started, revision = publish(source)
                received, current = until(lambda row: row["revision"] == revision and row["label"] == label)
                samples.append((received - started) * 1000)
            retained_revision = current["revision"]
            malformed_checked = 0
            if endpoint:
                # The host remains in the same PID while its real-input file is replaced
                # by deliberately malformed copies, then restored to fresh live reads.
                latest = captures[-1]["envelope"]
                for bad in ("oops", "-1", "9223372036854775808"):
                    response = dict(latest["FRONT_DOOR_STATE"])
                    actual = observer.validate(latest)["outbound_drops"]
                    response["report"] = response["report"].replace(f"outbound_drops={actual}", f"outbound_drops={bad}")
                    if response["report"] == latest["FRONT_DOOR_STATE"]["report"]:
                        raise RuntimeError("malformed injection did not alter the capture")
                    mode["override"] = {"FRONT_DOOR_STATE": response}
                    mode["next"] = 0
                    refresh()
                    target_revision = mode["published"]
                    mode["next"] = float("inf")
                    until(lambda row: row["input_revision"] == target_revision and row["stats_available"] == "false" and row["label"] == "front-door-unavailable")
                    malformed_checked += 1
                mode["override"] = None
                mode["next"] = 0
                _, current = until(lambda row: row["stats_available"] == "true" and row["revision"] == retained_revision)
            rejected = int(current["rejected"])
            for source in ('fn policy(', 'fn policy(s) { loop {} }', 'fn policy(s) { ["bad", 0] }'):
                publish(source)
                _, current = until(lambda row: int(row["rejected"]) > rejected)
                rejected = int(current["rejected"])
                if current["revision"] != retained_revision:
                    raise RuntimeError("a rejected candidate replaced the active revision")
            fault_tick = int(current["tick"]) + 8
            _, revision = publish(f'fn policy(s) {{ if s.tick >= {fault_tick} {{ throw "fault"; }} ["temporary", 1] }}')
            until(lambda row: row["revision"] == revision)
            _, current = until(lambda row: int(row["rollback"]) == 1)
            if current["revision"] != retained_revision:
                raise RuntimeError("runtime failure did not restore the previous revision")
            if digest(binary.read_bytes()) != binary_hash:
                raise RuntimeError("host binary changed during script edits")
            ordered = sorted(samples)
            return {"verdict": "PASS", "scope": "live read-only inputs, standalone evaluator" if endpoint else "standalone diagnostic policy only", "pid": process.pid,
                    "binarySha256": binary_hash, "edits": edits, "continuousTicks": len(observed),
                    "activationMsP50": ordered[math.ceil(len(ordered) * .5) - 1],
                    "activationMsP95": ordered[math.ceil(len(ordered) * .95) - 1],
                    "activationMsMax": max(ordered), "rejected": rejected, "rolledBack": 1,
                    "malformedLiveCopiesRejected": malformed_checked,
                    "minimumJoinedClientsRequired": min_joined_clients if endpoint else None,
                    "minimumJoinedClientsObserved": min((c["expected"]["joined_clients"] for c in captures if c["expected"] is not None), default=None),
                    "liveCaptures": captures, "observations": observed}
        finally:
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=10)
            reader.join(timeout=1)
            process.stdout.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path)
    parser.add_argument("--edits", type=int, default=100)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--endpoint", help="opt-in live read-only loopback FRONT_DOOR_STATE capture")
    parser.add_argument("--min-joined-clients", type=int, default=2)
    args = parser.parse_args()
    if not 1 <= args.edits <= 1000:
        parser.error("--edits must be in 1..1000")
    if not 0 <= args.min_joined_clients <= 128:
        parser.error("--min-joined-clients must be in 0..128")
    result = measure(args.binary, args.edits, args.endpoint, args.min_joined_clients)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({key: value for key, value in result.items() if key not in ("observations", "liveCaptures")}, indent=2))


if __name__ == "__main__":
    main()
