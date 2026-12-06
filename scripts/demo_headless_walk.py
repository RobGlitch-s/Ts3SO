"""One-command zero-TS3W static-bootstrap headless walk demo and LAN host runner."""

from __future__ import annotations

import argparse
import base64
from dataclasses import dataclass
import json
import math
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CARGO_MANIFEST = REPO_ROOT / "rust" / "simlink_headless_server" / "Cargo.toml"
DEFAULT_PUBLIC_PORT = 34019
DEFAULT_ADMIN_ENDPOINT = ("127.0.0.1", 34029)
DEFAULT_ACTOR_ALICE = 1001
DEFAULT_ACTOR_BOB = 1002
DEFAULT_UNCLAIMED_CHARLIE = 1003
DOOR_PATH_TYPE = "2147483648"


class CliInputError(ValueError):
    """Invalid CLI option combination or endpoint format."""


def _parse_int_or_raw(value: str) -> int | str:
    return int(value) if value.isdigit() else value


def _hex_encode(text: str) -> str:
    return text.encode("utf-8").hex()


def _hex_decode(field: str) -> str:
    return bytes.fromhex(field).decode("utf-8")


def _split_top_level(inner: str, sep: str) -> list[str]:
    if not inner:
        return []
    parts: list[str] = []
    depth = 0
    start = 0
    for idx, ch in enumerate(inner):
        if ch in "([":
            depth += 1
        elif ch in ")]":
            depth = max(0, depth - 1)
        elif ch == sep and depth == 0:
            parts.append(inner[start:idx])
            start = idx + 1
    parts.append(inner[start:])
    return parts


def parse_snapshot_postures(snap_body: str) -> dict[str, object]:
    """Parse FullSnapshot/SnapshotDelta wire body for visible Sim + posture telemetry."""
    if not (snap_body.startswith("(") and snap_body.endswith(")")):
        raise ValueError(f"malformed snapshot record: {snap_body!r}")
    top = _split_top_level(snap_body[1:-1], ";")
    if len(top) < 6:
        raise ValueError(f"expected >= 6 snapshot fields, got {len(top)}")
    sims_field = top[4]
    if not (sims_field.startswith("[") and sims_field.endswith("]")):
        raise ValueError(f"malformed snapshot sims list: {sims_field!r}")
    sims_raw = _split_top_level(sims_field[1:-1], ",")
    unclaimed = 0
    postured = 0
    posture_types: set[str] = set()
    for raw_sim in sims_raw:
        if not (raw_sim.startswith("(") and raw_sim.endswith(")")):
            raise ValueError(f"malformed snapshot sim record: {raw_sim!r}")
        fields = _split_top_level(raw_sim[1:-1], ";")
        if len(fields) < 12:
            raise ValueError(f"expected 12 snapshot sim fields, got {len(fields)}")
        owner = fields[5]
        posture_container = fields[9]
        posture_type_hex = fields[10]
        if owner == "~":
            unclaimed += 1
        if posture_container != "~" and posture_type_hex != "~":
            postured += 1
            posture_types.add(_hex_decode(posture_type_hex))
    return {
        "snapshot_sims": len(sims_raw),
        "unclaimed_snapshot_sims": unclaimed,
        "posture_sims": postured,
        "posture_types": sorted(posture_types),
    }


def parse_sim_state_changed(fields: list[str]) -> dict[str, object]:
    """Parse a 3-field SimStateChanged event into validated Sim ID, motives, and buffs."""
    if len(fields) != 3:
        raise ValueError(f"expected 3 SimStateChanged fields, got {len(fields)}: {fields!r}")
    sim_id = int(fields[0])
    raw_motives, raw_buffs = fields[1], fields[2]
    if not (raw_motives.startswith("[") and raw_motives.endswith("]")):
        raise ValueError(f"malformed SimStateChanged motives: {raw_motives!r}")
    motives = [float(v) for v in raw_motives[1:-1].split(",") if v]
    if len(motives) != 6 or any(not math.isfinite(v) for v in motives):
        raise ValueError(f"expected 6 finite motives, got {motives!r}")
    if not (raw_buffs.startswith("[") and raw_buffs.endswith("]")):
        raise ValueError(f"malformed SimStateChanged buffs: {raw_buffs!r}")
    buffs: list[list[int]] = []
    inner_buffs = raw_buffs[1:-1]
    if inner_buffs:
        for item in _split_top_level(inner_buffs, ","):
            if not (item.startswith("(") and item.endswith(")")):
                raise ValueError(f"malformed SimStateChanged buff record: {item!r}")
            g_s, o_s = item[1:-1].split(";", 1)
            buffs.append([int(g_s), int(o_s)])
    return {"sim_id": sim_id, "motives": motives, "buffs": buffs}


def parse_door_state_changed(fields: list[str]) -> dict[str, object]:
    """Parse a 5-field DoorStateChanged event."""
    if len(fields) != 5:
        raise ValueError(f"expected 5 DoorStateChanged fields, got {len(fields)}: {fields!r}")
    return {
        "door_id": int(fields[0]),
        "lot_id": int(fields[1]),
        "state": fields[2],
        "locked": fields[3] == "1",
        "actor_sim_id": int(fields[4]),
    }


def parse_sim_posture_changed(fields: list[str]) -> dict[str, object]:
    """Parse a 5-field SimPostureChanged event."""
    if len(fields) != 5:
        raise ValueError(f"expected 5 SimPostureChanged fields, got {len(fields)}: {fields!r}")
    return {
        "sim_id": int(fields[0]),
        "posture_type": _hex_decode(fields[1]),
        "container_id": int(fields[2]),
        "lot_id": int(fields[3]),
        "interaction_key": _hex_decode(fields[4]),
    }


def parse_door_states_ack(ack_line: str) -> list[dict[str, object]]:
    """Parse `ACK|<corr>|QueryDoorState|<id:lot:state:locked:traversals>|...`."""
    parts = ack_line.split("|")
    if len(parts) < 3 or parts[0] != "ACK" or parts[2] != "QueryDoorState":
        raise ValueError(f"unexpected QueryDoorState ACK: {ack_line!r}")
    doors: list[dict[str, object]] = []
    for token in parts[3:]:
        if not token:
            continue
        door_s, lot_s, state_s, locked_s, trav_s = token.split(":")
        doors.append(
            {
                "door_id": int(door_s),
                "lot_id": int(lot_s),
                "state": state_s,
                "locked": locked_s == "1",
                "traversals": int(trav_s),
            }
        )
    return doors


def parse_lot_objects_ack(ack_line: str) -> list[dict[str, object]]:
    """Parse `ACK|<corr>|QueryLotObjects|<id:lot:kind:x,y,z:occupant>|...`."""
    parts = ack_line.split("|")
    if len(parts) < 3 or parts[0] != "ACK" or parts[2] != "QueryLotObjects":
        raise ValueError(f"unexpected QueryLotObjects ACK: {ack_line!r}")
    objs: list[dict[str, object]] = []
    for token in parts[3:]:
        if not token:
            continue
        obj_s, lot_s, kind_s, pos_s, occ_s = token.split(":")
        x_s, y_s, z_s = pos_s.split(",")
        objs.append(
            {
                "object_id": int(obj_s),
                "lot_id": int(lot_s),
                "kind": kind_s,
                "position_mm": [int(x_s), int(y_s), int(z_s)],
                "occupant": int(occ_s),
            }
        )
    return objs


def parse_sim_animation(fields: list[str]) -> list[str]:
    """Decode a SimAnimation EV's bracketed hex list into inner presentation lines."""
    raw = fields[0]
    if not (raw.startswith("[") and raw.endswith("]")):
        raise ValueError(f"malformed SimAnimation list: {raw!r}")
    inner = raw[1:-1]
    if not inner:
        return []
    return [_hex_decode(item) for item in inner.split(",")]


def parse_nav_legs(ack_line: str) -> int:
    """Extract `legs=<N>` from an `ACK|<corr>|NavigateAStar|legs=<N>|...` reply."""
    for token in ack_line.split("|")[3:]:
        if token.startswith("legs="):
            return int(token.split("=", 1)[1])
    raise ValueError(f"missing legs= field in NavigateAStar ACK: {ack_line!r}")


def collect_walk_animation(peer: LineClient, expected_legs: int, deadline: float) -> list[str]:
    """Assemble one complete walk's `Rt` + `Vp|rt` lines across MAX_LINES-chunked SimAnimation events."""
    lines: list[str] = []
    expected_total = expected_legs + 1
    while len(lines) < expected_total:
        fields, _ = peer.next_event("SimAnimation", deadline)
        chunk = parse_sim_animation(fields)
        if not chunk:
            continue
        lines.extend(chunk)
    if len(lines) != expected_total:
        raise AssertionError(
            f"expected {expected_total} SimAnimation lines for {expected_legs} legs, got {len(lines)}"
        )
    return lines


def parse_vp_rt(line: str) -> dict[str, object]:
    """Parse one `0|Vp|rt|...` or `Vp|rt|...` line and validate its 9-field layout."""
    trimmed = line.removeprefix("0|")
    parts = trimmed.split("|")
    if len(parts) != 9 or parts[0] != "Vp" or parts[1] != "rt":
        raise ValueError(f"expected 9-field Vp|rt frame, got {line!r}")
    return {
        "corr": int(parts[2]),
        "actor": int(parts[3]),
        "leg_index": int(parts[4]),
        "path_type": parts[5],
        "x_cm": int(parts[6]),
        "y_cm": int(parts[7]),
        "z_cm": int(parts[8]),
    }


def parse_world_meta(world_meta: str) -> dict[str, str]:
    """Parse semicolon-delimited key=value pairs from RequestWorld bootstrap.meta."""
    meta: dict[str, str] = {}
    for token in world_meta.strip().split(";"):
        if "=" in token:
            k, v = token.split("=", 1)
            meta[k.strip()] = v.strip()
    return meta


def parse_nav_targets(raw: str) -> list[dict[str, int]]:
    """Parse `<lot>@<cell>:<x>,<y>,<z>,<room>,<level>|...` targets from bootstrap.meta."""
    targets: list[dict[str, int]] = []
    for item in raw.split("|"):
        if not item:
            continue
        lot_part, rest = item.split("@", 1)
        cell_part, coords_part = rest.split(":", 1)
        x_s, y_s, z_s, room_s, level_s = coords_part.split(",")
        targets.append(
            {
                "lot_id": int(lot_part),
                "cell_id": int(cell_part),
                "x_mm": int(x_s),
                "y_mm": int(y_s),
                "z_mm": int(z_s),
                "room_id": int(room_s),
                "level": int(level_s),
            }
        )
    return targets


def parse_admin_metrics(report: str) -> dict[str, str]:
    """Extract key=value tokens from a FRONT_DOOR_STATE admin report."""
    metrics: dict[str, str] = {}
    for line in report.splitlines():
        for token in line.split("|"):
            if "=" in token:
                key, val = token.split("=", 1)
                metrics[key] = val
    return metrics


def parse_front_door_report(report: str) -> dict[str, object]:
    """Parse client rows and aggregate metrics from FRONT_DOOR_STATE."""
    clients: list[dict[str, str]] = []
    for line in report.splitlines():
        parts = line.split("|")
        if len(parts) >= 2 and parts[0] == "client":
            entry: dict[str, str] = {"player_id": parts[1]}
            for token in parts[2:]:
                if "=" in token:
                    k, v = token.split("=", 1)
                    entry[k] = v
            clients.append(entry)
    return {"clients": clients, "metrics": parse_admin_metrics(report)}


def parse_host_port(endpoint: str, *, allow_zero_port: bool = True) -> tuple[str, int]:
    """Parse `<host>:<port>` (including bracketed IPv6) with explicit validation."""
    text = endpoint.strip()
    if not text:
        raise ValueError("endpoint cannot be empty")
    if ":" not in text:
        raise ValueError(f"endpoint {endpoint!r} must be in <host>:<port> form")
    host, port_s = text.rsplit(":", 1)
    host = host.strip("[]")
    if not host:
        raise ValueError(f"endpoint {endpoint!r} is missing a host")
    try:
        port = int(port_s)
    except ValueError as err:
        raise ValueError(f"endpoint {endpoint!r} has non-numeric port") from err
    min_port = 0 if allow_zero_port else 1
    if not (min_port <= port <= 65535):
        raise ValueError(f"endpoint port {port} out of range {min_port}..65535")
    return host, port


def parse_connect_target(value: str) -> tuple[str, int | None]:
    """Parse `--connect-host` as `<host>` or `<host>:<port>`."""
    text = value.strip()
    if not text:
        raise ValueError("--connect-host cannot be empty")
    if text.startswith("["):
        if "]:" in text:
            host, port = parse_host_port(text, allow_zero_port=False)
            return host, port
        return text.strip("[]"), None
    if text.count(":") == 1:
        host, port = parse_host_port(text, allow_zero_port=False)
        return host, port
    return text, None


def is_loopback_host(host: str) -> bool:
    return host in ("127.0.0.1", "localhost", "::1")


def detect_lan_ipv4() -> str:
    """Best-effort local LAN IPv4 discovery without sending packets."""
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            sock.connect(("10.255.255.255", 1))
            addr = sock.getsockname()[0]
            if addr and not addr.startswith("127."):
                return addr
    except OSError:
        pass
    return "127.0.0.1"


def resolve_connect_endpoint(
    public_ep: tuple[str, int],
    connect_host: str | None = None,
) -> tuple[str, int]:
    """Choose the reachable `(host, port)` clients should dial."""
    if connect_host:
        host, port = parse_connect_target(connect_host)
        return (host, port if port is not None else public_ep[1])
    if public_ep[0] in ("0.0.0.0", "::", "*"):
        return (detect_lan_ipv4(), public_ep[1])
    return public_ep


def format_lan_join_hints(connect_ep: tuple[str, int]) -> dict[str, str]:
    """Build exact LAN connect commands for Windows TS3W.exe / SimsOnline.Client."""
    endpoint = f"{connect_ep[0]}:{connect_ep[1]}"
    return {
        "endpoint": endpoint,
        "tester_kit_join": f'.\\join.ps1 -Server "{endpoint}" -Wire line -Player 2 -Sim "{DEFAULT_ACTOR_BOB}"',
        "dotnet_client": (
            f"dotnet run --project SimsOnline.Client -- --endpoint {endpoint} "
            "--player 2 --display LanTester --wire line"
        ),
    }


@dataclass
class LineClient:
    """Minimal line-protocol TCP peer for static-bootstrap verification."""

    sock: socket.socket
    buf: bytearray
    pending: list[str]

    @classmethod
    def connect(cls, host: str, port: int, timeout: float = 10.0) -> LineClient:
        sock = socket.create_connection((host, port), timeout=timeout)
        sock.settimeout(timeout)
        client = cls(sock=sock, buf=bytearray(), pending=[])
        welcome = client.exchange("HELLO|1|ring=1,wfs=1,role=client")
        if not welcome.startswith("WELCOME|1|"):
            raise RuntimeError(f"unexpected welcome: {welcome!r}")
        return client

    def close(self) -> None:
        self.sock.close()

    def read_line(self) -> str:
        while True:
            idx = self.buf.find(b"\n")
            if idx != -1:
                raw = bytes(self.buf[:idx]).rstrip(b"\r")
                del self.buf[: idx + 1]
                return raw.decode("utf-8")
            chunk = self.sock.recv(8192)
            if not chunk:
                raise EOFError("server closed connection")
            self.buf.extend(chunk)

    def send_line(self, line: str) -> None:
        self.sock.sendall((line + "\n").encode("utf-8"))

    def exchange(self, line: str) -> str:
        corr: str | None = None
        if line.startswith("CMD|"):
            corr = line.split("|", 2)[1]
        self.send_line(line)
        for i, queued in enumerate(self.pending):
            if _matches_reply(queued, line, corr):
                return self.pending.pop(i)
        while True:
            reply = self.read_line()
            if _matches_reply(reply, line, corr):
                return reply
            self.pending.append(reply)

    def next_event(self, kind: str, deadline: float) -> tuple[list[str], str]:
        for i, queued in enumerate(self.pending):
            parsed = _parse_event(queued)
            if parsed is not None and parsed[0] == kind:
                self.pending.pop(i)
                return parsed[1], queued
        while time.monotonic() < deadline:
            line = self.read_line()
            parsed = _parse_event(line)
            if parsed is not None and parsed[0] == kind:
                return parsed[1], line
            self.pending.append(line)
        raise TimeoutError(f"timed out waiting for event {kind}")

    def drain_events(self, kind: str) -> list[list[str]]:
        """Pop all already-buffered events of `kind` from `self.pending`."""
        matched: list[list[str]] = []
        remaining: list[str] = []
        for queued in self.pending:
            parsed = _parse_event(queued)
            if parsed is not None and parsed[0] == kind:
                matched.append(parsed[1])
            else:
                remaining.append(queued)
        self.pending = remaining
        return matched

    def read_bulk_bytes(self, bulk_ref: str, deadline: float) -> bytes:
        if not bulk_ref.startswith("b") or not bulk_ref[1:].isdigit():
            raise ValueError(f"invalid bulk ref: {bulk_ref!r}")
        bulk_id = bulk_ref[1:]
        chunks: dict[int, str] = {}
        total: int | None = None

        def _consume_line(line: str) -> bool:
            nonlocal total
            parts = line.split("|", 4)
            if len(parts) == 5 and parts[0] == "BULK" and parts[1] == bulk_id:
                idx = int(parts[2])
                cnt = int(parts[3])
                total = cnt
                chunks[idx] = parts[4]
                return True
            return False

        remaining: list[str] = []
        for queued in self.pending:
            if not _consume_line(queued):
                remaining.append(queued)
        self.pending = remaining

        while (total is None or len(chunks) < total) and time.monotonic() < deadline:
            line = self.read_line()
            if not _consume_line(line):
                self.pending.append(line)
        if total is None or len(chunks) < total:
            raise TimeoutError(f"timed out waiting for BULK {bulk_id}")
        raw = bytearray()
        for i in range(total):
            raw.extend(base64.b64decode(chunks[i]))
        return bytes(raw)


def _matches_reply(reply: str, request: str, corr: str | None) -> bool:
    if request.startswith("HELLO|"):
        return reply.startswith("WELCOME|") or reply.startswith("ERR|0|")
    if corr is None:
        return False
    parts = reply.split("|", 3)
    return len(parts) >= 2 and parts[0] in ("ACK", "ERR") and parts[1] == corr


def _parse_event(line: str) -> tuple[str, list[str]] | None:
    parts = line.split("|")
    if len(parts) >= 5 and parts[0] == "EV":
        return parts[4], parts[5:]
    return None


def find_or_build_binary(explicit: Path | None) -> Path:
    """Locate an already-built binary or build simlink_headless_server without TS3W/bridge."""
    if explicit is not None:
        if not explicit.is_file():
            raise FileNotFoundError(f"binary not found: {explicit}")
        return explicit

    exe_name = "simlink_headless_server.exe" if os.name == "nt" else "simlink_headless_server"
    candidates = []
    if env_target := os.environ.get("CARGO_TARGET_DIR"):
        candidates.append(Path(env_target) / "debug" / exe_name)
    candidates.append(REPO_ROOT / "rust" / "simlink_headless_server" / "target" / "debug" / exe_name)
    for candidate in candidates:
        if candidate.is_file():
            return candidate

    subprocess.run(
        [
            "cargo",
            "build",
            "--manifest-path",
            str(DEFAULT_CARGO_MANIFEST),
            "--locked",
            "--no-default-features",
            "--bin",
            "simlink_headless_server",
        ],
        cwd=REPO_ROOT,
        check=True,
    )
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    raise FileNotFoundError("built binary not found in expected target directory")


def query_admin(host: str, port: int, cmd: str, timeout: float = 5.0) -> dict[str, object]:
    with socket.create_connection((host, port), timeout=timeout) as sock:
        sock.settimeout(timeout)
        sock.sendall((cmd + "\n").encode("utf-8"))
        buf = bytearray()
        while True:
            idx = buf.find(b"\n")
            if idx != -1:
                line = bytes(buf[:idx]).rstrip(b"\r").decode("utf-8")
                return json.loads(line)
            chunk = sock.recv(4096)
            if not chunk:
                raise EOFError("admin socket closed before reply")
            buf.extend(chunk)


def query_status(admin_host: str, admin_port: int, timeout: float = 5.0) -> dict[str, object]:
    """Query a running simlink_headless_server's loopback admin socket."""
    try:
        front_door = query_admin(admin_host, admin_port, "FRONT_DOOR_STATE", timeout=timeout)
        presentation = query_admin(admin_host, admin_port, "PRESENTATION_SENT", timeout=timeout)
    except OSError as err:
        return {
            "passed": False,
            "reachable": False,
            "admin_endpoint": f"{admin_host}:{admin_port}",
            "error": str(err),
        }
    report_text = str(front_door.get("report", ""))
    parsed = parse_front_door_report(report_text)
    return {
        "passed": front_door.get("accepted") is True,
        "reachable": True,
        "admin_endpoint": f"{admin_host}:{admin_port}",
        "clients": parsed["clients"],
        "metrics": parsed["metrics"],
        "presentation": presentation.get("report"),
        "front_door_raw": report_text,
    }


def _exercise_postures_and_doors(
    peer: LineClient,
    start_corr: int,
    deadline: float,
) -> dict[str, object]:
    """Verify door open/close/lock transitions, 5 posture families, lot objects, and ApplySimState."""
    corr = start_corr
    door_events = [parse_door_state_changed(f) for f in peer.drain_events("DoorStateChanged")]
    if not any(ev["state"] == "Open" for ev in door_events) or not any(
        ev["state"] == "Closed" for ev in door_events
    ):
        raise AssertionError(f"expected Open and Closed DoorStateChanged during walk: {door_events!r}")

    doors_ack = peer.exchange(f"CMD|{corr}|QueryDoorState|{corr}|1|~")
    doors = parse_door_states_ack(doors_ack)
    if not doors or not any(int(d["traversals"]) >= 1 for d in doors):
        raise AssertionError(f"expected traversed doors from QueryDoorState: {doors!r}")
    corr += 1

    objs_ack = peer.exchange(f"CMD|{corr}|QueryLotObjects|{corr}|1|~")
    lot_objects = parse_lot_objects_ack(objs_ack)
    kinds = {str(obj["kind"]) for obj in lot_objects}
    for required_kind in ("Chair", "Bed", "RabbitHole", "ActivityObject"):
        if required_kind not in kinds:
            raise AssertionError(f"missing {required_kind} in QueryLotObjects: {lot_objects!r}")
    corr += 1

    postures_verified: list[str] = []
    for req_kind, expected_posture in (
        ("Seated", "SittingPosture"),
        ("RestingBed", "SleepingPosture"),
        ("RabbitHole", "InRabbitHolePosture"),
        ("ObjectUse", "ObjectUsePosture"),
        ("Standing", "StandingPosture"),
    ):
        ack = peer.exchange(f"CMD|{corr}|SetSimPosture|{corr}|1|{DEFAULT_ACTOR_ALICE}|{req_kind}|~")
        if not ack.startswith(f"ACK|{corr}|SetSimPosture|{DEFAULT_ACTOR_ALICE}|{expected_posture}|"):
            raise AssertionError(f"unexpected SetSimPosture ACK for {req_kind}: {ack!r}")
        ev_fields, _ = peer.next_event("SimPostureChanged", deadline)
        parsed_posture = parse_sim_posture_changed(ev_fields)
        if parsed_posture["posture_type"] != expected_posture:
            raise AssertionError(f"unexpected SimPostureChanged: {parsed_posture!r}")
        postures_verified.append(str(parsed_posture["posture_type"]))
        corr += 1

    apply_entry = f"{DEFAULT_UNCLAIMED_CHARLIE}:92.5,84.0,75.5,66.0,57.5,48.0:24577/{DEFAULT_UNCLAIMED_CHARLIE}"
    apply_ack = peer.exchange(f"CMD|{corr}|ApplySimState|{corr}|1|{apply_entry}")
    if apply_ack != f"ACK|{corr}|ApplySimState|{DEFAULT_UNCLAIMED_CHARLIE}":
        raise AssertionError(f"unexpected ApplySimState ACK: {apply_ack!r}")
    corr += 1

    applied_state: dict[str, object] | None = None
    while time.monotonic() < deadline:
        sf, _ = peer.next_event("SimStateChanged", deadline)
        parsed_state = parse_sim_state_changed(sf)
        if parsed_state["sim_id"] == DEFAULT_UNCLAIMED_CHARLIE and [24577, DEFAULT_UNCLAIMED_CHARLIE] in parsed_state["buffs"]:
            applied_state = parsed_state
            break
    if applied_state is None:
        raise AssertionError("timed out waiting for ApplySimState SimStateChanged")

    first_door_id = int(doors[0]["door_id"])
    lock_ack = peer.exchange(f"CMD|{corr}|SetDoorState|{corr}|1|{first_door_id}|locked|77")
    if lock_ack != f"ACK|{corr}|SetDoorState|{first_door_id}|Locked|locked=1":
        raise AssertionError(f"unexpected SetDoorState lock ACK: {lock_ack!r}")
    corr += 1
    locked_refusal = peer.exchange(f"CMD|{corr}|SetDoorState|{corr}|1|{first_door_id}|open")
    if locked_refusal != f"ERR|{corr}|RouteFailed|SetDoorState|":
        raise AssertionError(f"expected RouteFailed opening locked door, got {locked_refusal!r}")
    corr += 1
    unlock_ack = peer.exchange(f"CMD|{corr}|SetDoorState|{corr}|1|{first_door_id}|unlocked")
    if unlock_ack != f"ACK|{corr}|SetDoorState|{first_door_id}|Closed|locked=0":
        raise AssertionError(f"unexpected SetDoorState unlock ACK: {unlock_ack!r}")

    return {
        "door_state_events": len(door_events),
        "door_traversals_total": sum(int(d["traversals"]) for d in doors),
        "lot_objects_count": len(lot_objects),
        "postures_verified": postures_verified,
        "apply_sim_state_verified": True,
        "apply_sim_state_motives": applied_state["motives"],
        "locked_door_refusal": locked_refusal,
    }


def _verify_client_sessions(
    connect_ep: tuple[str, int],
    client_count: int,
    timeout: float,
) -> dict[str, object]:
    if client_count < 1:
        raise ValueError("--clients must be >= 1 for verification")
    peers = [LineClient.connect(*connect_ep, timeout=timeout) for _ in range(client_count)]
    try:
        c1 = peers[0]
        assert c1.exchange("CMD|1|RequestWorld|1|1") == "ACK|1|RequestWorld"
        world_fields, _ = c1.next_event("WorldFile", time.monotonic() + timeout)
        world_meta = c1.read_bulk_bytes(world_fields[5], time.monotonic() + timeout).decode("utf-8")
        if "mode=static-bootstrap" not in world_meta:
            raise AssertionError(f"unexpected world meta: {world_meta!r}")
        meta = parse_world_meta(world_meta)

        for idx, peer in enumerate(peers):
            player_id = idx + 1
            corr = 2 if idx == 0 else 1
            name = "AlicePlayer" if idx == 0 else f"LanPeer{player_id}"
            ack = peer.exchange(f"CMD|{corr}|JoinSession|{corr}|{player_id}|{_hex_encode(name)}|~")
            if not ack.startswith(f"ACK|{corr}|JoinSession|"):
                raise AssertionError(f"join failed for player {player_id}: {ack!r}")
            role = "Server" if idx == 0 else "Client"
            assert peer.exchange(f"CMD|{corr + 1}|SetClientRole|{corr + 1}|{player_id}|{role}") == f"ACK|{corr + 1}|SetClientRole"

        snap_fields, _ = c1.next_event("FullSnapshot", time.monotonic() + timeout)
        snap_body = c1.read_bulk_bytes(snap_fields[0], time.monotonic() + timeout).decode("utf-8")
        posture_telemetry = parse_snapshot_postures(snap_body)
        if int(posture_telemetry["unclaimed_snapshot_sims"]) < 1 or int(posture_telemetry["posture_sims"]) < 1:
            raise AssertionError(f"expected unclaimed visible Sim posture in FullSnapshot: {posture_telemetry!r}")

        assert c1.exchange(f"CMD|4|ClaimSim|4|1|{DEFAULT_ACTOR_ALICE}") == f"ACK|4|ClaimSim|{DEFAULT_ACTOR_ALICE}"
        claimed_ids = {DEFAULT_ACTOR_ALICE}
        if client_count >= 2:
            assert peers[1].exchange(f"CMD|3|ClaimSim|3|2|{DEFAULT_ACTOR_BOB}") == f"ACK|3|ClaimSim|{DEFAULT_ACTOR_BOB}"
            claimed_ids.add(DEFAULT_ACTOR_BOB)

        if "nhd_lots" in meta and "nav_targets" in meta:
            targets = parse_nav_targets(meta["nav_targets"])
            if not targets:
                raise AssertionError(f"DBPF bootstrap.meta had empty nav_targets: {world_meta!r}")
            start_target = targets[0]
            if len(targets) >= 2:
                goal_target = targets[-1]
                goal_cell = goal_target["cell_id"]
            else:
                goal_target = start_target
                goal_cell = 1 if int(meta.get("cells", "1")) >= 2 else start_target["cell_id"]

            walk1_ack = c1.exchange(f"CMD|5|NavigateAStar|5|1|{DEFAULT_ACTOR_ALICE}|{goal_cell}|0")
            if not walk1_ack.startswith("ACK|5|NavigateAStar|legs="):
                raise AssertionError(f"unexpected DBPF walk1 ACK: {walk1_ack!r}")
            walk1_expected_legs = parse_nav_legs(walk1_ack)
            anim1_list = [
                collect_walk_animation(p, walk1_expected_legs, time.monotonic() + timeout)
                for p in peers
            ]
            lines1_c1 = anim1_list[0]
            for other_lines in anim1_list[1:]:
                if other_lines != lines1_c1:
                    raise AssertionError("broadcast mismatch between clients on DBPF walk 1")
            waypoints1 = [parse_vp_rt(line) for line in lines1_c1[1:]]
            door_legs = sum(1 for wp in waypoints1 if wp["path_type"] == DOOR_PATH_TYPE)
            if not waypoints1:
                raise AssertionError("expected at least 1 waypoint on DBPF walk 1")

            sx, sy, sz = start_target["x_mm"], start_target["y_mm"], start_target["z_mm"]
            walk2_ack = c1.exchange(f"CMD|6|NavigateAStar|6|1|{DEFAULT_ACTOR_ALICE}|{sx}|{sy}|{sz}|0")
            if not walk2_ack.startswith("ACK|6|NavigateAStar|legs="):
                raise AssertionError(f"unexpected DBPF walk2 ACK: {walk2_ack!r}")
            walk2_expected_legs = parse_nav_legs(walk2_ack)
            anim2_list = [
                collect_walk_animation(p, walk2_expected_legs, time.monotonic() + timeout)
                for p in peers
            ]
            lines2_c1 = anim2_list[0]
            for other_lines in anim2_list[1:]:
                if other_lines != lines2_c1:
                    raise AssertionError("broadcast mismatch between clients on DBPF walk 2")
            waypoints2 = [parse_vp_rt(line) for line in lines2_c1[1:]]
            expected_last_cm = (sx // 10, sy // 10, sz // 10)
            if (waypoints2[-1]["x_cm"], waypoints2[-1]["y_cm"], waypoints2[-1]["z_cm"]) != expected_last_cm:
                raise AssertionError(f"DBPF walk 2 did not reach start {expected_last_cm}: {waypoints2[-1]}")

            pose_ack = c1.exchange(f"CMD|7|QuerySimPose|7|1|{DEFAULT_ACTOR_ALICE}")
            expected_pose = (
                f"ACK|7|QuerySimPose|{DEFAULT_ACTOR_ALICE}|{sx}|{sy}|{sz}|"
                f"{start_target['lot_id']}|{start_target['room_id']}|{start_target['level']}|active=0"
            )
            if pose_ack != expected_pose:
                raise AssertionError(f"unexpected QuerySimPose after DBPF walk 2: {pose_ack!r} != {expected_pose!r}")

            refused = c1.exchange("CMD|8|QueueInteraction|8|1|(1001;476f48657265;~;~;[])")
            if refused != "ERR|8|StaticBootstrapUnsupported|QueueInteraction|":
                raise AssertionError(f"unexpected refusal for unsupported verb: {refused!r}")

            state_fields, _ = c1.next_event("SimStateChanged", time.monotonic() + timeout)
            visible_state = parse_sim_state_changed(state_fields)
            if int(visible_state["sim_id"]) in claimed_ids:
                raise AssertionError(f"visible_state emitted claimed Sim {visible_state['sim_id']}")
            transitions = _exercise_postures_and_doors(c1, 9, time.monotonic() + timeout)

            return {
                "world_folder": _hex_decode(world_fields[0]),
                "dbpf_world": True,
                "nhd_lots": int(meta["nhd_lots"]),
                "nhd_rooms": int(meta.get("nhd_rooms", "0")),
                "nhd_nav_cells": int(meta.get("nhd_nav_cells", "0")),
                "nhd_nav_portals": int(meta.get("nhd_nav_portals", "0")),
                "nhd_nav_cross_lot": int(meta.get("nhd_nav_cross_lot", "0")),
                "nhd_nav_doors": int(meta.get("nhd_nav_doors", "0")),
                "simnav_hash": meta.get("simnav_hash", ""),
                "start_lot_id": start_target["lot_id"],
                "goal_lot_id": goal_target["lot_id"],
                "walk1_rt": lines1_c1[0].removeprefix("0|"),
                "walk1_legs": len(waypoints1),
                "walk1_door_legs": door_legs,
                "walk2_rt": lines2_c1[0].removeprefix("0|"),
                "walk2_first_cm": [waypoints2[0]["x_cm"], waypoints2[0]["y_cm"], waypoints2[0]["z_cm"]],
                "walk2_last_cm": [waypoints2[-1]["x_cm"], waypoints2[-1]["y_cm"], waypoints2[-1]["z_cm"]],
                "walk2_pose_ack": pose_ack,
                "unsupported_refusal": refused,
                **posture_telemetry,
                "visible_state_sim_id": visible_state["sim_id"],
                "visible_state_motives": visible_state["motives"],
                "visible_state_buffs": visible_state["buffs"],
                **transitions,
            }

        walk1_ack = c1.exchange(f"CMD|5|NavigateAStar|5|1|{DEFAULT_ACTOR_ALICE}|5|0")
        if not walk1_ack.startswith("ACK|5|NavigateAStar|legs=10|"):
            raise AssertionError(f"unexpected walk1 ACK: {walk1_ack!r}")
        anim1_list = [parse_sim_animation(p.next_event("SimAnimation", time.monotonic() + timeout)[0]) for p in peers]
        lines1_c1 = anim1_list[0]
        for other_lines in anim1_list[1:]:
            if other_lines != lines1_c1:
                raise AssertionError("broadcast mismatch between clients on walk 1")
        waypoints1 = [parse_vp_rt(line) for line in lines1_c1[1:]]
        door_legs = sum(1 for wp in waypoints1 if wp["path_type"] == DOOR_PATH_TYPE)
        if door_legs != 2:
            raise AssertionError(f"expected 2 door Through legs, got {door_legs}")

        walk2_ack = c1.exchange(f"CMD|6|NavigateAStar|6|1|{DEFAULT_ACTOR_ALICE}|1000|0|1000|0")
        if not walk2_ack.startswith("ACK|6|NavigateAStar|legs=10|"):
            raise AssertionError(f"unexpected walk2 ACK: {walk2_ack!r}")
        anim2_list = [parse_sim_animation(p.next_event("SimAnimation", time.monotonic() + timeout)[0]) for p in peers]
        lines2_c1 = anim2_list[0]
        for other_lines in anim2_list[1:]:
            if other_lines != lines2_c1:
                raise AssertionError("broadcast mismatch between clients on walk 2")
        waypoints2 = [parse_vp_rt(line) for line in lines2_c1[1:]]
        if (waypoints2[0]["x_cm"], waypoints2[0]["z_cm"]) != (900, 100):
            raise AssertionError(f"walk 2 did not continue from cell 5: {waypoints2[0]}")
        if (waypoints2[-1]["x_cm"], waypoints2[-1]["z_cm"]) != (100, 100):
            raise AssertionError(f"walk 2 did not reach cell 0: {waypoints2[-1]}")

        pose_ack = c1.exchange(f"CMD|7|QuerySimPose|7|1|{DEFAULT_ACTOR_ALICE}")
        if pose_ack != f"ACK|7|QuerySimPose|{DEFAULT_ACTOR_ALICE}|1000|0|1000|100|0|0|active=0":
            raise AssertionError(f"unexpected QuerySimPose after walk 2: {pose_ack!r}")

        refused = c1.exchange("CMD|8|QueueInteraction|8|1|(1001;476f48657265;~;~;[])")
        if refused != "ERR|8|StaticBootstrapUnsupported|QueueInteraction|":
            raise AssertionError(f"unexpected refusal for TS3W verb: {refused!r}")

        state_fields, _ = c1.next_event("SimStateChanged", time.monotonic() + timeout)
        visible_state = parse_sim_state_changed(state_fields)
        if int(visible_state["sim_id"]) in claimed_ids:
            raise AssertionError(f"visible_state emitted claimed Sim {visible_state['sim_id']}")
        transitions = _exercise_postures_and_doors(c1, 9, time.monotonic() + timeout)

        return {
            "world_folder": _hex_decode(world_fields[0]),
            "walk1_rt": lines1_c1[0].removeprefix("0|"),
            "walk1_legs": len(waypoints1),
            "walk1_door_legs": door_legs,
            "walk2_rt": lines2_c1[0].removeprefix("0|"),
            "walk2_first_cm": [waypoints2[0]["x_cm"], waypoints2[0]["y_cm"], waypoints2[0]["z_cm"]],
            "walk2_last_cm": [waypoints2[-1]["x_cm"], waypoints2[-1]["y_cm"], waypoints2[-1]["z_cm"]],
            "walk2_pose_ack": pose_ack,
            "unsupported_refusal": refused,
            **posture_telemetry,
            "visible_state_sim_id": visible_state["sim_id"],
            "visible_state_motives": visible_state["motives"],
            "visible_state_buffs": visible_state["buffs"],
            **transitions,
        }
    finally:
        for peer in peers:
            peer.close()


def run_demo(
    binary: Path | None = None,
    timeout: float = 15.0,
    *,
    public: str | None = None,
    connect_host: str | None = None,
    admin: str | None = None,
    clients: int = 2,
    include_status: bool = False,
    wait_seconds: float | None = None,
    world_dbpf: Path | None = None,
) -> dict[str, object]:
    """Launch simlink_headless_server --static-bootstrap (or connect to a LAN host) and run walk/status checks."""
    if clients < 0:
        raise CliInputError("--clients must be >= 0")

    admin_bind = admin or "127.0.0.1:0"
    try:
        admin_host, _ = parse_host_port(admin_bind, allow_zero_port=True)
    except ValueError as err:
        raise CliInputError(str(err)) from err
    if not is_loopback_host(admin_host):
        raise CliInputError("--admin must bind a loopback address")

    # Remote attach mode: --connect-host host[:port] with no local --public server requested.
    if public is None and connect_host is not None:
        if world_dbpf is not None:
            raise CliInputError("--world-dbpf applies when hosting a server (pass --public); remote --connect-host auto-detects DBPF worlds")
        try:
            remote_host, remote_port = parse_connect_target(connect_host)
        except ValueError as err:
            raise CliInputError(str(err)) from err
        if clients == 0:
            raise CliInputError("--clients 0 requires hosting a local server (pass --public)")
        connect_ep = (remote_host, remote_port if remote_port is not None else DEFAULT_PUBLIC_PORT)
        walk = _verify_client_sessions(connect_ep, clients, timeout)
        mode = "world-dbpf-remote" if walk.get("dbpf_world") else "static-bootstrap-remote"
        summary: dict[str, object] = {
            "passed": True,
            "mode": mode,
            "ts3w_processes": 0,
            "simnav_files_written": 0,
            "clients": clients,
            "connect_endpoint": f"{connect_ep[0]}:{connect_ep[1]}",
            "lan_join_hints": format_lan_join_hints(connect_ep),
            **walk,
        }
        if include_status:
            adm_h, adm_p = parse_host_port(
                admin or f"{DEFAULT_ADMIN_ENDPOINT[0]}:{DEFAULT_ADMIN_ENDPOINT[1]}",
                allow_zero_port=False,
            )
            status_report = query_status(adm_h, adm_p, timeout=timeout)
            if not status_report.get("passed"):
                raise AssertionError(f"admin query failed: {status_report!r}")
            metrics = status_report["metrics"]
            if metrics.get("tick_drops_during_join") != "0" or metrics.get("native_oracle_owned") != "0":
                raise AssertionError(f"unexpected metrics: {metrics!r}")
            summary.update(
                {
                    "join_drops": _parse_int_or_raw(metrics.get("tick_drops_during_join", "0")),
                    "joins_completed": int(metrics.get("joins_completed", "0")),
                    "navigate_requests": int(metrics.get("navigate_requests", "0")),
                    "plans_served": int(metrics.get("plans_served", "0")),
                    "visible_state_candidates": int(metrics.get("candidates", "0")),
                    "visible_state_probes": int(metrics.get("probes", "0")),
                    "visible_state_delivered": int(metrics.get("delivered", "0")),
                    "visible_state_errors": int(metrics.get("errors", "0")),
                    "status_report": status_report,
                }
            )
        return summary

    if world_dbpf is not None and not world_dbpf.is_file():
        raise CliInputError(f"--world-dbpf file not found: {world_dbpf}")

    public_bind = public or "127.0.0.1:0"
    try:
        parse_host_port(public_bind, allow_zero_port=True)
    except ValueError as err:
        raise CliInputError(str(err)) from err
    exe = find_or_build_binary(binary)
    cmd_args = [
        str(exe),
        "--public",
        public_bind,
        "--admin",
        admin_bind,
        "--serve",
        "--static-bootstrap",
        "--sync-broadcast-seconds",
        "1",
    ]
    if world_dbpf is not None:
        cmd_args.extend(["--world-dbpf", str(world_dbpf.resolve())])
    with tempfile.TemporaryDirectory(prefix="demo-sb01-", ignore_cleanup_errors=True) as tmp:
        tmp_dir = Path(tmp)
        proc = subprocess.Popen(
            cmd_args,
            cwd=tmp_dir,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
        )
        public_ep: tuple[str, int] | None = None
        admin_ep: tuple[str, int] | None = None
        try:
            assert proc.stdout is not None
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                line = proc.stdout.readline()
                if not line:
                    stderr_tail = proc.stderr.read() if proc.stderr else ""
                    raise RuntimeError(f"server exited before ready: {stderr_tail}")
                line = line.strip()
                if "public listener bound to " in line:
                    ep = line.split("public listener bound to ", 1)[1].split()[0]
                    public_ep = parse_host_port(ep, allow_zero_port=False)
                elif "admin listener bound to " in line:
                    ep = line.split("admin listener bound to ", 1)[1].split()[0]
                    admin_ep = parse_host_port(ep, allow_zero_port=False)
                elif ": serving " in line:
                    break
            if public_ep is None or admin_ep is None:
                raise TimeoutError("server did not report bound endpoints")

            connect_ep = resolve_connect_endpoint(public_ep, connect_host)
            join_hints = format_lan_join_hints(connect_ep)

            if clients == 0:
                banner = {
                    "passed": True,
                    "mode": "world-dbpf-lan-host" if world_dbpf is not None else "static-bootstrap-lan-host",
                    "ts3w_processes": 0,
                    "simnav_files_written": 0,
                    "clients": 0,
                    "public_endpoint": f"{public_ep[0]}:{public_ep[1]}",
                    "connect_endpoint": f"{connect_ep[0]}:{connect_ep[1]}",
                    "admin_endpoint": f"{admin_ep[0]}:{admin_ep[1]}",
                    "lan_join_hints": join_hints,
                }
                if include_status:
                    banner["status_report"] = query_status(*admin_ep, timeout=timeout)
                print(json.dumps(banner, indent=2), flush=True)
                if wait_seconds is not None:
                    end_wait = time.monotonic() + max(0.0, wait_seconds)
                    while time.monotonic() < end_wait and proc.poll() is None:
                        time.sleep(0.05)
                else:
                    try:
                        while proc.poll() is None:
                            time.sleep(0.2)
                    except KeyboardInterrupt:
                        pass
                status_after = query_status(*admin_ep, timeout=timeout)
                metrics = status_after.get("metrics", {})
            else:
                walk = _verify_client_sessions(connect_ep, clients, timeout)
                status_after = query_status(*admin_ep, timeout=timeout)
                if not status_after.get("passed"):
                    raise AssertionError(f"admin query failed: {status_after!r}")
                metrics = status_after["metrics"]
                if metrics.get("tick_drops_during_join") != "0" or metrics.get("native_oracle_owned") != "0":
                    raise AssertionError(f"unexpected metrics: {metrics!r}")

            assert proc.stdin is not None
            proc.stdin.write("QUIT\n")
            proc.stdin.flush()
            proc.stdin.close()
            exit_code = proc.wait(timeout=timeout)
            if exit_code != 0:
                stderr_tail = proc.stderr.read() if proc.stderr else ""
                raise RuntimeError(f"server exited with {exit_code}: {stderr_tail}")
            simnav_files = list(tmp_dir.rglob("*.simnav"))
            if simnav_files:
                raise AssertionError(f"unexpected .simnav disk writes: {simnav_files}")

            summary = {
                "passed": True,
                "mode": "world-dbpf" if world_dbpf is not None else "static-bootstrap",
                "ts3w_processes": 0,
                "simnav_files_written": 0,
                "clients": clients,
                "public_endpoint": f"{public_ep[0]}:{public_ep[1]}",
                "connect_endpoint": f"{connect_ep[0]}:{connect_ep[1]}",
                "admin_endpoint": f"{admin_ep[0]}:{admin_ep[1]}",
                "lan_join_hints": join_hints,
                "join_drops": _parse_int_or_raw(metrics.get("tick_drops_during_join", "0")),
                "joins_completed": int(metrics.get("joins_completed", "0")),
                "navigate_requests": int(metrics.get("navigate_requests", "0")),
                "plans_served": int(metrics.get("plans_served", "0")),
                "visible_state_candidates": int(metrics.get("candidates", "0")),
                "visible_state_probes": int(metrics.get("probes", "0")),
                "visible_state_delivered": int(metrics.get("delivered", "0")),
                "visible_state_errors": int(metrics.get("errors", "0")),
            }
            if clients > 0:
                summary.update(walk)
            if include_status:
                summary["status_report"] = status_after
            return summary
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=5)
            for stream in (proc.stdin, proc.stdout, proc.stderr):
                if stream is not None and not stream.closed:
                    stream.close()


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", type=Path, default=None, help="optional path to simlink_headless_server binary")
    parser.add_argument("--timeout", type=float, default=15.0, help="per-step socket/process timeout seconds")
    parser.add_argument(
        "--offline-self-test",
        action="store_true",
        help="run the full offline deterministic static-bootstrap walk self-test",
    )
    parser.add_argument(
        "--public",
        default=None,
        help="public listener <host>:<port> for simlink_headless_server (e.g. 0.0.0.0:34019 for LAN)",
    )
    parser.add_argument(
        "--connect-host",
        default=None,
        help="reachable LAN host (or <host>:<port> for an already-running server) that clients dial",
    )
    parser.add_argument(
        "--admin",
        default=None,
        help="loopback admin listener <host>:<port> (default 127.0.0.1:0 when hosting, 127.0.0.1:34029 for --status)",
    )
    parser.add_argument(
        "--clients",
        type=int,
        default=2,
        help="number of synthetic clients to verify (use 0 to host for external TS3W.exe LAN clients)",
    )
    parser.add_argument(
        "--status",
        action="store_true",
        help="query FRONT_DOOR_STATE/PRESENTATION_SENT on --admin (standalone when no server/test flags are passed)",
    )
    parser.add_argument(
        "--wait-seconds",
        type=float,
        default=None,
        help="optional bounded wait duration in seconds when hosting with --clients 0",
    )
    parser.add_argument(
        "--world-dbpf",
        type=Path,
        default=None,
        help="optional path to DBPF v2.0 .nhd world archive passed to simlink_headless_server",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    standalone_status = (
        args.status
        and not args.offline_self_test
        and args.public is None
        and args.connect_host is None
        and args.binary is None
        and args.world_dbpf is None
        and args.clients == 2
        and args.wait_seconds is None
    )
    if standalone_status:
        admin_ep = parse_host_port(
            args.admin or f"{DEFAULT_ADMIN_ENDPOINT[0]}:{DEFAULT_ADMIN_ENDPOINT[1]}",
            allow_zero_port=False,
        )
        if not is_loopback_host(admin_ep[0]):
            parser.error("--admin must be a loopback address")
        report = query_status(*admin_ep, timeout=args.timeout)
        print(json.dumps(report, indent=2))
        return 0 if report.get("passed") else 1

    try:
        summary = run_demo(
            binary=args.binary,
            timeout=args.timeout,
            public=args.public,
            connect_host=args.connect_host,
            admin=args.admin,
            clients=args.clients,
            include_status=args.status,
            wait_seconds=args.wait_seconds,
            world_dbpf=args.world_dbpf,
        )
    except CliInputError as err:
        parser.error(str(err))
    if args.clients != 0:
        print(json.dumps(summary, indent=2))
    return 0 if summary.get("passed") else 1


if __name__ == "__main__":
    raise SystemExit(main())
