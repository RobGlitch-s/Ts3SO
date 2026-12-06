"""Bounded, read-only FRONT_DOOR_STATE capture with atomic UTF-8 publication."""
from __future__ import annotations
import argparse
import ipaddress
import json
import math
import os
from pathlib import Path
import socket
import tempfile
import time

MAX_BYTES = 262144
MAX_REPORT = 65536
REQUIRED = ("joins_completed", "outbound_drops", "navigate_requests", "plans_served")


def request(endpoint: str, timeout: float) -> str:
    host, port = endpoint.rsplit(":", 1)
    if not ipaddress.ip_address(host).is_loopback:
        raise ValueError("observer requires a numeric loopback address")
    if not math.isfinite(timeout) or not 0 < timeout <= 30:
        raise ValueError("timeout must be in (0, 30]")
    deadline = time.monotonic() + timeout
    with socket.create_connection((host, int(port)), timeout=timeout) as sock:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("admin connection deadline exceeded")
        sock.settimeout(remaining)
        sock.sendall(b"FRONT_DOOR_STATE\n")
        data = bytearray()
        while len(data) <= MAX_BYTES:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("admin response deadline exceeded")
            sock.settimeout(remaining)
            chunk = sock.recv(min(4096, MAX_BYTES + 1 - len(data)))
            if not chunk:
                raise ValueError("admin response ended before newline")
            data.extend(chunk)
            if b"\n" in data:
                line, _, rest = data.partition(b"\n")
                if len(line) > MAX_BYTES or rest.strip():
                    raise ValueError("oversized or multiple admin responses")
                return line.decode("utf-8", "strict").rstrip("\r")
        raise ValueError("admin response exceeds size limit")


def _pairs(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def decode(text: str) -> dict:
    if len(text.encode("utf-8")) > MAX_BYTES:
        raise ValueError("capture exceeds size limit")
    value = json.loads(text, object_pairs_hook=_pairs)
    if not isinstance(value, dict):
        raise ValueError("response must be a JSON object")
    return value


def _row(line: str) -> tuple[str, dict[str, str]]:
    parts = line.split("|")
    values = {}
    for field in parts[2:] if parts[0] == "client" else parts[1:]:
        key, sep, value = field.partition("=")
        if not sep or not key or key in values:
            raise ValueError("malformed or duplicate report field")
        values[key] = value
    if parts[0] == "client":
        if len(parts) < 3 or not parts[1].isascii() or not parts[1].isdecimal():
            raise ValueError("invalid client identity")
        return parts[1], values
    return "", values


def _integer(value: str) -> int:
    if not value or not value.isascii() or not value.isdecimal():
        raise ValueError("counter must be an unsigned decimal integer")
    result = int(value)
    if result > 2**63 - 1:
        raise ValueError("counter exceeds script integer range")
    return result


def fields(report: str) -> dict[str, int]:
    if not isinstance(report, str) or len(report.encode("utf-8")) > MAX_REPORT:
        raise ValueError("report exceeds size limit or is not text")
    totals = None
    clients = set()
    ack = []
    for line in report.splitlines():
        if line.startswith("totals|"):
            if totals is not None:
                raise ValueError("duplicate totals row")
            _, totals = _row(line)
        elif line.startswith("client|"):
            identity, values = _row(line)
            if identity in clients:
                raise ValueError("duplicate client row")
            clients.add(identity)
            ack.append(_integer(values["ack_lag"]))
        else:
            raise ValueError("unknown report row")
    if totals is None:
        raise ValueError("missing totals row")
    result = {key: _integer(totals[key]) for key in REQUIRED}
    # Live Rust omits history fields when both are zero (serve.rs front_door_state).
    result["presentation_history_failures"] = _integer(totals.get("presentation_history_failures", "0"))
    if _integer(totals.get("presentation_history_pending", "0")) not in (0, 1):
        raise ValueError("invalid history pending flag")
    result["joined_clients"] = len(clients)
    result["ack_lag_max"] = max(ack, default=0)
    return result


def validate(envelope: dict) -> dict[str, int]:
    response = envelope["FRONT_DOOR_STATE"]
    if not isinstance(response, dict) or type(response.get("ok")) is not bool or type(response.get("accepted")) is not bool:
        raise ValueError("missing boolean response status")
    if not response["ok"] or not response["accepted"]:
        raise ValueError("admin read was rejected")
    captured = envelope.get("captured_unix_ms")
    now = time.time_ns() // 1_000_000
    if type(captured) is not int or captured > now + 1000 or now - captured > 10000:
        raise ValueError("missing or stale capture timestamp")
    return fields(response["report"])


def capture(endpoint: str, timeout: float) -> dict:
    # Decode TCP JSON once; preserve its real status/report, never fabricate success.
    response = decode(request(endpoint, timeout))
    return {"FRONT_DOOR_STATE": response, "captured_unix_ms": time.time_ns() // 1_000_000}


def atomic_write(path: Path, envelope: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, temporary = tempfile.mkstemp(prefix=path.name + ".", suffix=".next", dir=path.parent)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as stream:
            json.dump(envelope, stream, sort_keys=True, allow_nan=False)
            stream.write("\n")
        deadline = time.monotonic() + .5
        while True:
            try:
                os.replace(temporary, path)
                break
            except PermissionError:
                # Windows readers can briefly deny replacement. Keep the prior
                # complete generation and retry for a bounded interval.
                if time.monotonic() >= deadline:
                    raise
                time.sleep(.005)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--snapshot", type=Path)
    source.add_argument("--endpoint", help="numeric loopback admin endpoint")
    parser.add_argument("--timeout", type=float, default=2)
    parser.add_argument("--output", type=Path, help="atomic UTF-8 capture; no shell redirection encoding")
    parser.add_argument("--count", type=int, default=1)
    parser.add_argument("--interval", type=float, default=0.25)
    args = parser.parse_args()
    if not 1 <= args.count <= 10000 or not math.isfinite(args.interval) or not 0.05 <= args.interval <= 60:
        parser.error("count must be 1..10000 and interval 0.05..60 seconds")
    failed = False
    for index in range(args.count):
        try:
            if args.snapshot:
                with args.snapshot.open("rb") as stream:
                    envelope = decode(stream.read(MAX_BYTES + 1).decode("utf-8", "strict"))
            else:
                envelope = capture(args.endpoint, args.timeout)
            try:
                validate(envelope)
            except (ValueError, KeyError, TypeError) as error:
                failed = True
                envelope["observer_error"] = str(error)
        except (ValueError, KeyError, TypeError, OSError) as error:
            failed = True
            envelope = {"FRONT_DOOR_STATE": {"ok": False, "accepted": False},
                        "captured_unix_ms": time.time_ns() // 1_000_000, "observer_error": str(error)}
        if args.output:
            atomic_write(args.output, envelope)
        else:
            print(json.dumps(envelope, sort_keys=True, allow_nan=False), flush=True)
        if index + 1 < args.count:
            time.sleep(args.interval)
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
