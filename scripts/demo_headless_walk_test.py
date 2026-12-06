"""Offline unit and end-to-end tests for scripts/demo_headless_walk.py."""

from __future__ import annotations

import contextlib
import io
import json
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

try:
    from . import demo_headless_walk as demo_module
    from .demo_headless_walk import (
        REPO_ROOT,
        format_lan_join_hints,
        main,
        parse_admin_metrics,
        parse_connect_target,
        parse_door_state_changed,
        parse_door_states_ack,
        parse_front_door_report,
        parse_host_port,
        parse_lot_objects_ack,
        parse_nav_targets,
        parse_nav_legs,
        collect_walk_animation,
        parse_sim_animation,
        parse_sim_posture_changed,
        parse_sim_state_changed,
        parse_snapshot_postures,
        parse_vp_rt,
        parse_world_meta,
        resolve_connect_endpoint,
    )
except ImportError:
    import demo_headless_walk as demo_module
    from demo_headless_walk import (
        REPO_ROOT,
        format_lan_join_hints,
        main,
        parse_admin_metrics,
        parse_connect_target,
        parse_door_state_changed,
        parse_door_states_ack,
        parse_front_door_report,
        parse_host_port,
        parse_lot_objects_ack,
        parse_nav_targets,
        parse_nav_legs,
        collect_walk_animation,
        parse_sim_animation,
        parse_sim_posture_changed,
        parse_sim_state_changed,
        parse_snapshot_postures,
        parse_vp_rt,
        parse_world_meta,
        resolve_connect_endpoint,
    )


def _utf16_prefixed(text: str) -> bytes:
    raw = text.encode("utf-16-le")
    return struct.pack("<I", len(raw) // 2) + raw


def build_synthetic_multilot_nhd_bytes() -> bytes:
    """Construct a cleanroom 2-lot DBPF v2.0 archive for offline/LAN walk tests."""
    records: list[tuple[int, int, int, bytes]] = []
    lots = [
        (501, "AlphaLot", 100.0, 40.0, 200.0, 30, 20, 2, [(1, 1), (2, 2)]),
        (502, "BetaLot", 300.0, 36.0, 400.0, 20, 20, 1, [(3, 1)]),
    ]
    for lot_id, name, xm, ym, zm, w, d, levels, rooms in lots:
        hdr = (
            struct.pack("<H", 69)
            + b"\x00" * 24
            + _utf16_prefixed(name)
            + _utf16_prefixed("10 Cleanroom Way")
            + _utf16_prefixed("Synthetic multi-lot fixture")
            + struct.pack("<ffffII", xm, ym, zm, 0.0, w, d)
        )
        records.append((0xD063_545B, 0, lot_id, hdr))

        room_bytes = bytearray(struct.pack("<II", 14, len(rooms)))
        for room_id, flags in rooms:
            room_bytes.extend(struct.pack("<HI", room_id, flags))
        room_bytes.extend(b"\x00" * 12)
        records.append((0x04EE_6ABB, 0, lot_id, bytes(room_bytes)))

        grid = struct.pack("<IIII", 1, w, d, levels)
        records.append((0x060E_1826, 0, lot_id, grid))

    # Door/window portal state count header (2 portals).
    records.append((0xCF84_EC98, 0, 1, struct.pack("<II", 1, 2)))

    payload_blob = bytearray()
    index_blob = bytearray(struct.pack("<I", 0))
    cursor = 96
    for type_id, group_id, iid, payload in records:
        payload_blob.extend(payload)
        sz = len(payload)
        index_blob.extend(
            struct.pack(
                "<IIIIIIIHH",
                type_id,
                group_id,
                (iid >> 32) & 0xFFFF_FFFF,
                iid & 0xFFFF_FFFF,
                cursor,
                sz | 0x8000_0000,
                sz,
                0,
                1,
            )
        )
        cursor += sz

    header = bytearray(96)
    header[0:4] = b"DBPF"
    struct.pack_into("<II", header, 0x04, 2, 0)
    struct.pack_into("<I", header, 0x24, len(records))
    struct.pack_into("<I", header, 0x2C, len(index_blob))
    struct.pack_into("<I", header, 0x3C, 3)
    struct.pack_into("<I", header, 0x40, 96 + len(payload_blob))
    return bytes(header) + bytes(payload_blob) + bytes(index_blob)


class DemoHeadlessWalkTests(unittest.TestCase):
    def test_help_exits_zero_and_documents_lan_options(self) -> None:
        result = subprocess.run(
            [sys.executable, str(Path(__file__).resolve().with_name("demo_headless_walk.py")), "--help"],
            cwd=REPO_ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        for flag in ("--offline-self-test", "--public", "--connect-host", "--clients", "--status", "--world-dbpf"):
            self.assertIn(flag, result.stdout)

    def test_parse_world_meta_and_nav_targets(self) -> None:
        raw = (
            "mode=static-bootstrap;lot=501;rooms=5;cells=7;portals=7;"
            "nhd_lots=2;nav_targets=501@0:107500,40000,210000,1,0|502@3:310000,36000,410000,3,0\n"
        )
        meta = parse_world_meta(raw)
        self.assertEqual(meta["lot"], "501")
        self.assertEqual(meta["nhd_lots"], "2")
        targets = parse_nav_targets(meta["nav_targets"])
        self.assertEqual(
            targets,
            [
                {
                    "lot_id": 501,
                    "cell_id": 0,
                    "x_mm": 107500,
                    "y_mm": 40000,
                    "z_mm": 210000,
                    "room_id": 1,
                    "level": 0,
                },
                {
                    "lot_id": 502,
                    "cell_id": 3,
                    "x_mm": 310000,
                    "y_mm": 36000,
                    "z_mm": 410000,
                    "room_id": 3,
                    "level": 0,
                },
            ],
        )

    def test_parse_sim_animation_and_nine_field_vp_rt(self) -> None:
        rt = "0|Rt|5|1001|2|0123456789abcdef|2000"
        vp = "0|Vp|rt|5|1001|0|2147483648|410|0|100"
        encoded = f"[{rt.encode('utf-8').hex()},{vp.encode('utf-8').hex()}]"
        lines = parse_sim_animation([encoded])
        self.assertEqual(lines, [rt, vp])
        parsed = parse_vp_rt(lines[1])
        self.assertEqual(
            parsed,
            {
                "corr": 5,
                "actor": 1001,
                "leg_index": 0,
                "path_type": "2147483648",
                "x_cm": 410,
                "y_cm": 0,
                "z_cm": 100,
            },
        )
        with self.assertRaises(ValueError):
            parse_vp_rt("0|Vp|rt|5|1001|0|0|100|0")

    def test_parse_admin_metrics_and_front_door_report(self) -> None:
        report = (
            "client|1|remote=127.0.0.1:50001|queue=0|last_seq=4|ack_lag=0|drops=0|relay_gaps=0|history_trimmed=0\n"
            "totals|joins_completed=2|tick_drops_during_join=0|outbound_drops=0|navigate_requests=2|plans_served=2"
        )
        metrics = parse_admin_metrics(report)
        self.assertEqual(metrics["tick_drops_during_join"], "0")
        self.assertEqual(metrics["plans_served"], "2")
        parsed = parse_front_door_report(report)
        self.assertEqual(len(parsed["clients"]), 1)
        self.assertEqual(parsed["clients"][0]["player_id"], "1")
        self.assertEqual(parsed["clients"][0]["remote"], "127.0.0.1:50001")

    def test_lan_endpoint_parsing_resolution_and_hints(self) -> None:
        self.assertEqual(parse_host_port("0.0.0.0:34019"), ("0.0.0.0", 34019))
        self.assertEqual(parse_host_port("[::]:34019"), ("::", 34019))
        self.assertEqual(parse_connect_target("192.168.1.50"), ("192.168.1.50", None))
        self.assertEqual(parse_connect_target("192.168.1.50:34019"), ("192.168.1.50", 34019))
        self.assertEqual(resolve_connect_endpoint(("0.0.0.0", 34019), "192.168.1.50"), ("192.168.1.50", 34019))
        self.assertEqual(resolve_connect_endpoint(("127.0.0.1", 40000), "10.0.0.5:34019"), ("10.0.0.5", 34019))
        with patch.object(demo_module, "detect_lan_ipv4", return_value="10.20.30.40"):
            self.assertEqual(resolve_connect_endpoint(("0.0.0.0", 34019), None), ("10.20.30.40", 34019))
        hints = format_lan_join_hints(("10.20.30.40", 34019))
        self.assertEqual(hints["endpoint"], "10.20.30.40:34019")
        self.assertIn('-Server "10.20.30.40:34019"', hints["tester_kit_join"])
        self.assertIn("--endpoint 10.20.30.40:34019", hints["dotnet_client"])

    def test_standalone_status_queries_loopback_admin_socket(self) -> None:
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.bind(("127.0.0.1", 0))
        listener.listen(4)
        host, port = listener.getsockname()

        def serve_two() -> None:
            try:
                for _ in range(2):
                    conn, _ = listener.accept()
                    with conn:
                        req = conn.recv(1024).decode("utf-8").strip()
                        if req == "FRONT_DOOR_STATE":
                            payload = {
                                "ok": True,
                                "accepted": True,
                                "report": (
                                    "client|2|remote=192.168.1.99:55112|last_seq=3\n"
                                    "totals|joins_completed=1|tick_drops_during_join=0|native_oracle_owned=0"
                                ),
                            }
                        else:
                            payload = {"ok": True, "accepted": True, "report": "p2=Rt:1/Vp:9"}
                        conn.sendall((json.dumps(payload) + "\n").encode("utf-8"))
            finally:
                listener.close()

        thread = threading.Thread(target=serve_two, daemon=True)
        thread.start()
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = main(["--status", "--admin", f"{host}:{port}"])
        thread.join(timeout=2.0)
        self.assertEqual(code, 0)
        report = json.loads(out.getvalue())
        self.assertTrue(report["passed"])
        self.assertTrue(report["reachable"])
        self.assertEqual(report["clients"][0]["remote"], "192.168.1.99:55112")
        self.assertEqual(report["presentation"], "p2=Rt:1/Vp:9")

    def test_zero_clients_host_mode_and_status_end_to_end(self) -> None:
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = main([
                "--public", "127.0.0.1:0",
                "--connect-host", "127.0.0.1",
                "--clients", "0",
                "--status",
                "--wait-seconds", "0.1",
            ])
        self.assertEqual(code, 0)
        payload = json.loads(out.getvalue())
        self.assertTrue(payload["passed"])
        self.assertEqual(payload["clients"], 0)
        self.assertTrue(payload["status_report"]["passed"])

    def test_remote_attach_defaults_port_and_extracts_status_metrics(self) -> None:
        fake_walk = {
            "world_folder": "StaticBootstrap.sims3",
            "walk1_rt": "Rt|5|1001|10|9710f6902a4af75c|10500",
            "walk1_legs": 10,
            "walk1_door_legs": 2,
            "walk2_rt": "Rt|6|1001|10|57f83f83315b6fe8|10500",
            "walk2_first_cm": [900, 0, 100],
            "walk2_last_cm": [100, 0, 100],
            "walk2_pose_ack": "ACK|7|QuerySimPose|1001|1000|0|1000|100|0|0|active=0",
            "unsupported_refusal": "ERR|8|StaticBootstrapUnsupported|QueueInteraction|",
        }
        fake_status = {
            "passed": True,
            "reachable": True,
            "admin_endpoint": "127.0.0.1:34029",
            "clients": [],
            "metrics": {
                "joins_completed": "2",
                "tick_drops_during_join": "0",
                "navigate_requests": "2",
                "plans_served": "2",
                "native_oracle_owned": "0",
            },
            "presentation": "p1=Rt:2/Vp:20",
        }
        with (
            patch.object(demo_module, "_verify_client_sessions", return_value=fake_walk) as verify,
            patch.object(demo_module, "query_status", return_value=fake_status) as status,
            patch.object(demo_module, "find_or_build_binary") as build,
        ):
            summary = demo_module.run_demo(
                connect_host="192.168.0.250",
                admin="127.0.0.1:34029",
                clients=2,
                include_status=True,
            )
        build.assert_not_called()
        verify.assert_called_once_with(("192.168.0.250", demo_module.DEFAULT_PUBLIC_PORT), 2, 15.0)
        status.assert_called_once_with("127.0.0.1", 34029, timeout=15.0)
        self.assertTrue(summary["passed"])
        self.assertEqual(summary["mode"], "static-bootstrap-remote")
        self.assertEqual(summary["simnav_files_written"], 0)
        self.assertEqual(summary["join_drops"], 0)
        self.assertEqual(summary["plans_served"], 2)

    def test_offline_self_test_end_to_end(self) -> None:
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = main(["--offline-self-test"])
        self.assertEqual(code, 0)
        payload = json.loads(out.getvalue())
        self.assertTrue(payload["passed"])
        self.assertGreaterEqual(payload["door_state_events"], 2)
        self.assertGreaterEqual(payload["door_traversals_total"], 2)
        self.assertEqual(payload["lot_objects_count"], 4)
        self.assertEqual(
            payload["postures_verified"],
            [
                "SittingPosture",
                "SleepingPosture",
                "InRabbitHolePosture",
                "ObjectUsePosture",
                "StandingPosture",
            ],
        )
        self.assertTrue(payload["apply_sim_state_verified"])
        self.assertEqual(payload["apply_sim_state_motives"], [92.5, 84.0, 75.5, 66.0, 57.5, 48.0])
        self.assertIn("RouteFailed|SetDoorState", payload["locked_door_refusal"])

    def test_world_dbpf_multilot_walk_end_to_end(self) -> None:
        with tempfile.TemporaryDirectory(prefix="dbpf-walk-test-") as tmp:
            nhd_path = Path(tmp) / "synthetic_multilot.nhd"
            nhd_path.write_bytes(build_synthetic_multilot_nhd_bytes())
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                code = main(["--world-dbpf", str(nhd_path), "--status"])
            self.assertEqual(code, 0)
            payload = json.loads(out.getvalue())
            self.assertTrue(payload["passed"])
            self.assertEqual(payload["mode"], "world-dbpf")
            self.assertTrue(payload["dbpf_world"])
            self.assertEqual(payload["nhd_lots"], 2)
            self.assertEqual(payload["nhd_rooms"], 3)
            self.assertGreaterEqual(payload["nhd_nav_cross_lot"], 2)
            self.assertGreaterEqual(payload["walk1_door_legs"], 1)
            self.assertEqual(payload["start_lot_id"], 501)
            self.assertEqual(payload["goal_lot_id"], 502)
            self.assertEqual(payload["simnav_files_written"], 0)
            self.assertEqual(payload["plans_served"], 2)
            self.assertGreaterEqual(payload["posture_sims"], 3)
            self.assertGreaterEqual(payload["unclaimed_snapshot_sims"], 1)
            self.assertIn("StandingPosture", payload["posture_types"])
            self.assertNotIn(payload["visible_state_sim_id"], (1001, 1002))
            self.assertEqual(len(payload["visible_state_motives"]), 6)
            self.assertGreaterEqual(payload["visible_state_delivered"], 1)
            self.assertEqual(payload["visible_state_errors"], 0)
            self.assertGreaterEqual(payload["door_state_events"], 2)
            self.assertGreaterEqual(payload["door_traversals_total"], 2)
            self.assertGreaterEqual(payload["lot_objects_count"], 8)
            self.assertEqual(
                payload["postures_verified"],
                [
                    "SittingPosture",
                    "SleepingPosture",
                    "InRabbitHolePosture",
                    "ObjectUsePosture",
                    "StandingPosture",
                ],
            )
            self.assertTrue(payload["apply_sim_state_verified"])
            self.assertIn("RouteFailed|SetDoorState", payload["locked_door_refusal"])

    def test_parse_door_and_posture_wire_helpers(self) -> None:
        door_ev = parse_door_state_changed(["7001", "100", "Open", "0", "1001"])
        self.assertEqual(
            door_ev,
            {"door_id": 7001, "lot_id": 100, "state": "Open", "locked": False, "actor_sim_id": 1001},
        )
        posture_ev = parse_sim_posture_changed(
            ["1001", "SittingPosture".encode().hex(), "7101", "100", "Sit".encode().hex()]
        )
        self.assertEqual(
            posture_ev,
            {
                "sim_id": 1001,
                "posture_type": "SittingPosture",
                "container_id": 7101,
                "lot_id": 100,
                "interaction_key": "Sit",
            },
        )
        doors = parse_door_states_ack("ACK|4|QueryDoorState|7001:100:Closed:0:2|7002:100:Locked:1:0")
        self.assertEqual(len(doors), 2)
        self.assertEqual(doors[0]["traversals"], 2)
        self.assertTrue(doors[1]["locked"])
        objs = parse_lot_objects_ack("ACK|5|QueryLotObjects|7101:100:Chair:1500,0,1500:1001")
        self.assertEqual(objs[0]["kind"], "Chair")
        self.assertEqual(objs[0]["occupant"], 1001)
        with self.assertRaises(ValueError):
            parse_door_state_changed(["7001", "100"])

    def test_parse_snapshot_postures_and_sim_state_changed(self) -> None:
        standing = "StandingPosture".encode("utf-8").hex()
        snap = (
            f"(1;537461746963;537461746963;Normal;["
            f"(1001;416c696365;1;(1;0;1);~;1;~;501;0;1001;{standing};1001),"
            f"(1003;436861726c6965;3;(5;0;1);~;~;~;501;0;1003;{standing};1003)"
            f"];[])"
        )
        postures = parse_snapshot_postures(snap)
        self.assertEqual(postures["snapshot_sims"], 2)
        self.assertEqual(postures["unclaimed_snapshot_sims"], 1)
        self.assertEqual(postures["posture_sims"], 2)
        self.assertEqual(postures["posture_types"], ["StandingPosture"])

        parsed_state = parse_sim_state_changed(
            ["1003", "[74,68,79,76,82,71]", "[(1342177283;1003)]"]
        )
        self.assertEqual(parsed_state["sim_id"], 1003)
        self.assertEqual(len(parsed_state["motives"]), 6)
        self.assertEqual(parsed_state["buffs"], [[1342177283, 1003]])
        with self.assertRaises(ValueError):
            parse_sim_state_changed(["1003", "[1,2,3]", "[]"])

    def test_collect_walk_animation_reassembles_multichunk_route(self) -> None:
        rt = "0|Rt|5|1001|205|0123456789abcdef|10000"
        vps = [f"0|Vp|rt|5|1001|{i}|0|100|0|100" for i in range(205)]
        chunk1 = [rt] + vps[:199]
        chunk2 = vps[199:]
        ev1 = "EV|1|1|5|SimAnimation|[" + ",".join(x.encode("utf-8").hex() for x in chunk1) + "]"
        ev2 = "EV|2|1|5|SimAnimation|[" + ",".join(x.encode("utf-8").hex() for x in chunk2) + "]"
        self.assertEqual(parse_nav_legs("ACK|5|NavigateAStar|legs=205|cost_mm=10000"), 205)

        class FakePeer(demo_module.LineClient):
            def __init__(self, pending: list[str]) -> None:
                self.pending = pending
                self.buf = bytearray()

        fake = FakePeer([ev1, ev2])
        assembled = collect_walk_animation(fake, 205, 10**12)
        self.assertEqual(len(assembled), 206)
        self.assertEqual(assembled[0], rt)
        self.assertEqual(assembled[-1], vps[-1])


if __name__ == "__main__":
    unittest.main()
