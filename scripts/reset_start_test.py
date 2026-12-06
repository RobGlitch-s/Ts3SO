"""Offline checks for the native reset gate before a scenario arms its motion watch."""
from __future__ import annotations

from collections import Counter
import sys
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import reset_start  # noqa: E402


SERVER_ID = 18031287978496800304
DESCRIPTION = 12001
HOME = (1128.4, 45.898, 988.0)
PARK = (986.214, 42.173, 1069.052)
SPOTS = {"Jennifer": [HOME[0], HOME[2], 0.34, 0.94]}
ENDPOINTS = ("server", "client1", "client2")
LOCAL_IDS = dict(zip(ENDPOINTS, (SERVER_ID, 501, 701)))
RESET_SEQ = 228593


def placements(published=RESET_SEQ):
    return {role: {"Jennifer": (local_id, DESCRIPTION, HOME[1], published if role == "server" else 0)}
            for role, local_id in LOCAL_IDS.items()}


def row(role, native=HOME, latest=RESET_SEQ, target=HOME, applied=RESET_SEQ, description=DESCRIPTION, local_id=None):
    return {SERVER_ID: (LOCAL_IDS[role] if local_id is None else local_id, description, native, latest, target, applied)}


class Samples:
    """Each game returns its successive frames, then repeats its final frame. No bridge or real timer is used."""

    def __init__(self, **frames):
        self.frames = frames
        self.calls = Counter()
        self.requested = []
        self.elapsed = 0.0

    def read(self, endpoint, server_ids, timeout):
        serial = self.calls[endpoint]
        self.calls[endpoint] += 1
        assert serial < 80, "reset gate did not stop polling"
        self.requested.extend(server_ids)
        values = self.frames[endpoint]
        frame = values[min(serial, len(values) - 1)]
        if isinstance(frame, Exception):
            raise frame
        return frame

    def sleep(self, interval):
        assert interval > 0
        self.elapsed += interval

    def wait(self, placed=None, *, targets=SPOTS, limit=6.0, attachment_stalls=None):
        return reset_start.wait_for_start(targets, placements() if placed is None else placed, list(ENDPOINTS),
                                          read=self.read, limit=limit, now=lambda: self.elapsed, sleep=self.sleep,
                                          attachment_stalls=attachment_stalls)


def sample_all(*client2):
    return Samples(server=[row("server")], client1=[row("client1")], client2=list(client2))


class IdleText(unittest.TestCase):
    """Suite 12 two-lots-apart: the server's idle check names why the game routes a Sim off its start."""

    def test_idle_text(self):
        self.assertEqual(reset_start.idle_text("Ok,0,-"), "idle check Ok")
        self.assertEqual(reset_start.idle_text("TooCloseToObject,16,RouteAway"), "idle check TooCloseToObject (16), head RouteAway")
        self.assertEqual(reset_start.idle_text("-,-1,-"), "idle check unreadable")
        self.assertEqual(reset_start.idle_text(""), "")
        self.assertEqual(reset_start.idle_text("x,y"), "")


class NativeResetStart(unittest.TestCase):
    def test_native_reader_preserves_uint64_identity_position_receipt_and_remaining_deadline(self):
        fields = {"ok": "true", f"actor{SERVER_ID}": f"701,{DESCRIPTION},1128.4,45.898,988,353244,1128.4,45.898,988,71631,"
                                       "353244,71620,Deferred,client-walk",
                  "actor14": "704,34034,1,2,3,0,-,-,-,0", "actor15": "5,6,NaN,2,3,0,-,-,-,0",
                  "missing16": "no instantiated Sim"}
        reply = mock.Mock(return_value=fields)
        with mock.patch.object(reset_start.probe_source, "write", return_value=reset_start.ROOT / "probe.cs"):
            reader = reset_start.native_reader([SERVER_ID, 14, 15, 16], reply)
            result = reader("client2", [SERVER_ID, 14, 15, 16], 1.25)
        self.assertEqual(result[15], "malformed native actor row")
        self.assertEqual(result[16], "no instantiated Sim")
        self.assertEqual(result[SERVER_ID], (701, DESCRIPTION, HOME, 353244, HOME, 71631,
                                            353244, 71620, "Deferred", "client-walk"))
        self.assertEqual(result[14][:6], (704, 34034, (1.0, 2.0, 3.0), 0, None, 0))  # earlier wire format
        reply.assert_called_once_with("client2", "probe.cs", timeout=2, process_limit=1.25)

    def test_placement_report_keeps_local_identity_height_and_exact_published_sequence(self):
        above_float_precision = 2**53 + 1
        self.assertEqual(reset_start.placement_rows(f"Jennifer,{SERVER_ID},{DESCRIPTION},45.898,{above_float_precision}|"
                                                    "absent,0,4,1,2|bad,2,4,inf,5|Pablo,14,15,3,0"),
                         {"Jennifer": (SERVER_ID, DESCRIPTION, HOME[1], above_float_precision), "Pablo": (14, 15, 3.0, 0)})

    def test_client_with_local_teleport_then_old_park_pose_waits_for_applied_home_pose(self):
        # In 20261204-095920 the client had already received home Pz 228593 when it still showed the park.
        # Also model its earlier local --place-all briefly putting it at home before the old park frame lands.
        samples = sample_all(row("client2", latest=RESET_SEQ - 1, target=PARK, applied=RESET_SEQ - 1),
                             row("client2", native=PARK, applied=RESET_SEQ - 1),
                             row("client2", applied=RESET_SEQ - 1), row("client2"))
        problems, _ = samples.wait()
        self.assertEqual(problems, [])
        self.assertGreaterEqual(samples.calls["client2"], 4)
        self.assertEqual(set(samples.calls), set(ENDPOINTS))

    def test_short_final_poll_retains_earlier_native_disposition_but_cannot_pass(self):
        import subprocess
        held = {SERVER_ID: row("client2", applied=71631)[SERVER_ID] + (RESET_SEQ, 0, "Deferred", "attachment-run")}
        for missing, expected in ((subprocess.TimeoutExpired("probe", .7), "probe process timed out (0.70 s)"),
                                  (ValueError("probe command refused"), "probe command refused"),
                                  ({SERVER_ID: "unresolved object"}, "unresolved object")):
            with self.subTest(reason=expected):
                stalls = {}
                samples = sample_all(held, missing)
                problems, log = samples.wait(limit=1.5, attachment_stalls=stalls)
                self.assertEqual(len(problems), 1)
                self.assertIn(expected, problems[0])
                self.assertIn("previous native sample", problems[0])
                self.assertIn("last Deferred/attachment-run", problems[0])
                self.assertTrue(any("71631" in line for line in log))
                self.assertEqual(stalls, {})

    def test_no_later_round_starts_on_the_deadline_last_fraction(self):
        # Suite 10, two-park-meet: the last round started with 0.26 s left, timed out, and put the probe's timeout in
        # front of the real miss. Now the last full round's reading is the result.
        samples = sample_all(row("client2", native=PARK))
        timeouts = []

        def read(endpoint, server_ids, timeout):
            timeouts.append(timeout)
            return samples.read(endpoint, server_ids, timeout)
        problems, _ = reset_start.wait_for_start(SPOTS, placements(), list(ENDPOINTS), read=read, limit=2.25,
                                                 now=lambda: samples.elapsed, sleep=samples.sleep)
        self.assertGreaterEqual(min(timeouts), reset_start.MIN_ROUND_S)
        self.assertEqual(samples.calls["client2"], 3)  # at 0, 0.5 and 1.0 s; not at 1.5 s with 0.75 s left
        self.assertEqual(len(problems), 1)
        self.assertIn("outside start tolerance", problems[0])
        self.assertNotIn("timed out", problems[0])

    def test_newer_matching_resend_must_itself_have_applied(self):
        samples = sample_all(row("client2", applied=RESET_SEQ - 1),
                             row("client2", latest=RESET_SEQ + 10),
                             row("client2", latest=RESET_SEQ + 10, applied=RESET_SEQ + 10))
        self.assertEqual(samples.wait()[0], [])
        self.assertGreaterEqual(samples.calls["client2"], 3)

    def test_newer_away_receipt_keeps_watch_disarmed_even_at_the_native_start(self):
        samples = sample_all(row("client2", applied=RESET_SEQ - 1),
                             row("client2", latest=RESET_SEQ + 1, target=PARK, applied=RESET_SEQ + 1))
        problems, _ = samples.wait(limit=2.0)
        self.assertTrue(problems)
        self.assertLessEqual(samples.elapsed, 2.0)

    def test_intervening_away_receipt_requires_latest_return_home_to_apply(self):
        samples = sample_all(row("client2", applied=RESET_SEQ - 1),
                             row("client2", latest=RESET_SEQ + 1, target=PARK),
                             row("client2", latest=RESET_SEQ + 2),
                             row("client2", latest=RESET_SEQ + 3, applied=RESET_SEQ + 2),
                             row("client2", latest=RESET_SEQ + 3, applied=RESET_SEQ + 3))
        self.assertEqual(samples.wait()[0], [])
        self.assertGreaterEqual(samples.calls["client2"], 5)

    def test_a_previously_ready_role_is_read_again_while_another_client_settles(self):
        samples = Samples(server=[row("server")],
                          client1=[row("client1"), row("client1", native=PARK), row("client1")],
                          client2=[row("client2", applied=RESET_SEQ - 1), row("client2")])
        self.assertEqual(samples.wait()[0], [])
        self.assertGreaterEqual(samples.calls["client1"], 3)

    def test_received_but_unapplied_or_pre_reset_receipt_expires(self):
        for frame in (row("client2", applied=RESET_SEQ - 1), row("client2", latest=RESET_SEQ - 1, applied=RESET_SEQ - 1)):
            with self.subTest(frame=frame):
                samples = sample_all(frame)
                self.assertTrue(samples.wait(limit=2.0)[0])
                self.assertLessEqual(samples.elapsed, 2.0)

    def test_timeout_preserves_native_position_and_apply_outcome_from_final_sample(self):
        # Reproduce a home pose with the observed lag. The outcome and reason are example ledger values.
        early = row("client2", latest=353240, applied=71631)[SERVER_ID] + (353240, 71620, "Rejected", "absent")
        late = row("client2", latest=353244, applied=71631)[SERVER_ID] + (353244, 71620, "Deferred", "client-walk")
        samples = sample_all({SERVER_ID: early}, {SERVER_ID: late})
        problems, log = samples.wait(limit=2.0)
        self.assertTrue(problems)
        self.assertGreaterEqual(samples.calls["client2"], 2)
        self.assertLessEqual(samples.elapsed, 2.0)
        for lines in (problems, log):
            diagnostic = "\n".join(lines)
            for value in ("Jennifer", "0.000 m", "latest Pz 353244", "applied 71631", "received 353244",
                          "retired 71620", "last Deferred/client-walk"):
                self.assertIn(value, diagnostic)
            self.assertNotIn("Rejected", diagnostic)

    def test_wrong_native_floor_or_actor_identity_cannot_pass_at_matching_horizontal_coordinates(self):
        for frame in (row("client2", native=(HOME[0], HOME[1] + 3.8, HOME[2])),
                      row("client2", target=(HOME[0], HOME[1] + 3.8, HOME[2])),
                      row("client2", description=DESCRIPTION + 1), row("client2", local_id=999)):
            with self.subTest(frame=frame):
                self.assertTrue(sample_all(frame).wait(limit=2.0)[0])

    def test_capture_only_the_unapplied_attachment_from_the_last_matching_native_observation(self):
        observed = row("client2", latest=353244, applied=71631)[SERVER_ID]
        held = {SERVER_ID: observed + (353244, 0, "Deferred", "attachment-run")}
        stalls = {}
        self.assertTrue(sample_all(held).wait(limit=1, attachment_stalls=stalls)[0])
        self.assertEqual(stalls, {"client2": [{
            "name": "Jennifer", "serverId": SERVER_ID, "localId": 701, "descriptionId": DESCRIPTION,
            "published": RESET_SEQ, "latest": 353244, "received": 353244, "applied": 71631,
        }]})
        for later in (row("client2"), {}, {SERVER_ID: observed + (353244, 0, "Deferred", "client-walk")},
                      {SERVER_ID: observed + (71632, 0, "Deferred", "attachment-run")},
                      {SERVER_ID: (999,) + held[SERVER_ID][1:]}):
            with self.subTest(later=later):
                sample_all(held, later).wait(limit=1.5, attachment_stalls=stalls)
                self.assertEqual(stalls, {})

    def test_unavailable_reader_placement_or_published_sequence_blocks_watch(self):
        self.assertTrue(sample_all({}).wait(limit=2.0)[0])
        missing = placements()
        del missing["client2"]["Jennifer"]
        self.assertTrue(sample_all(row("client2")).wait(missing, limit=2.0)[0])
        self.assertTrue(sample_all(row("client2")).wait(placements(published=0), limit=2.0)[0])

    def test_actor_outside_watch_needs_no_native_observation_or_receipt(self):
        placed = placements()
        for role in ENDPOINTS:
            placed[role]["Pablo"] = (800, 900, 100.0, 0)  # household member outside the watch
        samples = sample_all(row("client2"))
        self.assertEqual(samples.wait(placed)[0], [])
        self.assertEqual(set(samples.requested), {SERVER_ID})

    def test_every_watched_actor_must_arrive_on_each_client(self):
        pablo_id = 800
        pablo_seq = RESET_SEQ + 72
        pablo_home = (1127.4, HOME[1], 988.9)
        targets = {**SPOTS, "Pablo": [pablo_home[0], pablo_home[2], 0.0, 1.0]}
        placed = placements()
        by_game = {}
        for n, role in enumerate(ENDPOINTS):
            local_id = pablo_id + n
            placed[role]["Pablo"] = (local_id, 900, pablo_home[1], pablo_seq if role == "server" else 0)
            settled = {**row(role), pablo_id: (local_id, 900, pablo_home, pablo_seq, pablo_home, pablo_seq)}
            stale = {**row(role), pablo_id: (local_id, 900, pablo_home, RESET_SEQ, pablo_home, RESET_SEQ)}
            by_game[role] = [settled] if role != "client2" else [row(role), stale, settled]
        samples = Samples(**by_game)
        self.assertEqual(samples.wait(placed, targets=targets)[0], [])
        self.assertGreaterEqual(samples.calls["client2"], 3)
        self.assertEqual(set(samples.requested), {SERVER_ID, pablo_id})

    def test_both_clients_must_apply_server_placement_even_when_native_pose_already_matches(self):
        samples = Samples(server=[row("server", latest=0, target=None, applied=0)],
                          client1=[row("client1", latest=0, target=None, applied=0), row("client1", applied=RESET_SEQ - 1),
                                   row("client1")],
                          client2=[row("client2", applied=RESET_SEQ - 1), row("client2")])
        self.assertEqual(samples.wait()[0], [])
        self.assertGreaterEqual(samples.calls["client1"], 3)
        self.assertGreaterEqual(samples.calls["client2"], 2)

    def test_stationary_old_home_sample_hiding_unseen_park_update_waits_for_authoritative_reset(self):
        samples = sample_all(row("client2", latest=RESET_SEQ - 2, applied=RESET_SEQ - 2),
                             row("client2", native=PARK, latest=RESET_SEQ - 1, target=PARK, applied=RESET_SEQ - 1),
                             row("client2", applied=RESET_SEQ - 1), row("client2"))
        self.assertEqual(samples.wait()[0], [])
        self.assertGreaterEqual(samples.calls["client2"], 4)

    def test_a_resolved_copy_may_have_its_own_description_and_object_ids(self):
        placed = placements()
        placed["client2"]["Jennifer"] = (LOCAL_IDS["client2"], 34034, HOME[1], 0)
        self.assertEqual(sample_all(row("client2", description=34034)).wait(placed)[0], [])

    def test_no_resolved_watched_start_needs_no_probe(self):
        samples = Samples()
        self.assertEqual(samples.wait(targets={})[0], [])
        self.assertFalse(samples.calls)
