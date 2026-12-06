import json
from pathlib import Path
import socket
import tempfile
import threading
import time
import unittest
from unittest.mock import patch
import observer

REPORT = "client|7|ack_lag=4|queue=0\ntotals|joins_completed=99|outbound_drops=0|navigate_requests=2|plans_served=2"


class ObserverTests(unittest.TestCase):
    def test_counts_real_rows_and_known_omitted_zero_history(self):
        got = observer.fields(REPORT)
        self.assertEqual((got["joined_clients"], got["joins_completed"], got["ack_lag_max"]), (1,99,4))
        self.assertEqual(got["presentation_history_failures"], 0)

    def test_malformed_counters_and_wrong_scopes_fail_closed(self):
        invalid = [REPORT.replace("outbound_drops=0", f"outbound_drops={value}")
                   for value in ("oops", "-1", "+1", "1.0", "9223372036854775808", "")]
        invalid += [REPORT.replace("ack_lag=4", "ack_lag=-1"),
                    REPORT.replace("|outbound_drops=0", ""),
                    REPORT.replace("queue=0", "queue=0|outbound_drops=0").replace("totals|joins_completed=99|outbound_drops=0", "totals|joins_completed=99"),
                    REPORT.replace("plans_served=2", "plans_served=2|presentation_history_failures=bad"),
                    REPORT + "\ntotals|outbound_drops=0",
                    REPORT.replace("outbound_drops=0", "outbound_drops=0|outbound_drops=1"),
                    REPORT + "\nclient|7|ack_lag=0"]
        for report in invalid:
            with self.subTest(report=report), self.assertRaises((ValueError, KeyError)):
                observer.fields(report)

    def test_tcp_response_decoded_once_and_actual_rejection_preserved(self):
        for accepted in (True, False):
            response = {"ok": True, "accepted": accepted, "report": REPORT}
            with patch.object(observer, "request", return_value=json.dumps(response)) as read:
                capture = observer.capture("127.0.0.1:34029", 2)
            read.assert_called_once()
            self.assertEqual(capture["FRONT_DOOR_STATE"], response)
            if accepted:
                self.assertEqual(observer.validate(capture)["navigate_requests"], 2)
            else:
                with self.assertRaises(ValueError):
                    observer.validate(capture)

    def test_bad_json_status_and_duplicate_keys_are_rejected(self):
        for text in ('[]', 'not-json', '{"ok":true,"ok":false}', '"double encoded"'):
            with self.subTest(text=text), self.assertRaises(ValueError):
                observer.decode(text)
        for status in ("true", 1, None):
            with self.assertRaises(ValueError):
                observer.validate({"FRONT_DOOR_STATE": {"ok": status,"accepted":True,"report":REPORT}})

    def test_stale_or_missing_capture_age_is_unavailable(self):
        base = {"FRONT_DOOR_STATE": {"ok":True,"accepted":True,"report":REPORT}}
        for stamp in (None, True, 1, time.time_ns() // 1_000_000 + 100000):
            with self.subTest(stamp=stamp), self.assertRaises(ValueError):
                observer.validate(dict(base, captured_unix_ms=stamp))

    def server(self, payload, delay=0):
        listener = socket.socket()
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(2)
        endpoint = f"127.0.0.1:{listener.getsockname()[1]}"
        requests = []
        def serve():
            with listener:
                sock, _ = listener.accept()
                with sock:
                    requests.append(sock.recv(4096))
                    if delay:
                        time.sleep(delay)
                    try:
                        sock.sendall(payload)
                    except OSError:
                        pass
        thread = threading.Thread(target=serve, daemon=True)
        thread.start()
        self.addCleanup(thread.join, 3)
        return endpoint, requests

    def test_socket_only_sends_read_and_handles_real_json(self):
        response = {"ok":True,"accepted":True,"report":REPORT}
        endpoint, requests = self.server(json.dumps(response).encode() + b"\n")
        self.assertEqual(observer.capture(endpoint, 1)["FRONT_DOOR_STATE"], response)
        self.assertEqual(requests, [b"FRONT_DOOR_STATE\n"])

    def test_socket_timeout_eof_size_and_utf8_are_bounded(self):
        for data in (b"{}", b"{}\n{}\n", b"\xff\n", b"x" * (observer.MAX_BYTES + 1)):
            endpoint, _ = self.server(data)
            with self.subTest(data=data[:20]), self.assertRaises((ValueError, UnicodeError)):
                observer.request(endpoint, 1)
        endpoint, _ = self.server(b"{}\n", delay=.15)
        started = time.monotonic()
        with self.assertRaises(TimeoutError):
            observer.request(endpoint, .03)
        self.assertLess(time.monotonic()-started, .5)

    def test_numeric_loopback_only(self):
        for endpoint in ("8.8.8.8:80", "example.com:80"):
            with self.assertRaises(ValueError):
                observer.request(endpoint, 1)

    def test_atomic_publication_is_complete_utf8(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "capture.json"
            payload = {"FRONT_DOOR_STATE":{"ok":True,"accepted":True,"report":REPORT},"captured_unix_ms":1}
            observer.atomic_write(path, payload)
            self.assertEqual(observer.decode(path.read_bytes().decode("utf-8")), payload)
            self.assertFalse(path.read_bytes().startswith(b"\xef\xbb\xbf"))
            self.assertEqual(list(Path(directory).glob("*.next")), [])

    def test_atomic_publication_retries_only_bounded_sharing_failures(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "capture.json"
            real = observer.os.replace
            calls = []
            def replace(source, target):
                calls.append(1)
                if len(calls) == 1:
                    raise PermissionError("temporary Windows sharing conflict")
                return real(source, target)
            with patch.object(observer.os, "replace", side_effect=replace):
                observer.atomic_write(path, {"generation":2})
            self.assertEqual(json.loads(path.read_text()), {"generation":2})
            self.assertEqual(len(calls),2)


if __name__ == "__main__":
    unittest.main()
