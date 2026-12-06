"""Tests for void_attrib.py: gaps from merged sample times, and the commands laid over each."""
import json
import tempfile
import unittest
from pathlib import Path

from scripts import void_attrib as va

BASE = 1794880000.0  # a Unix time


def sample_ms(t: float) -> int:
    return int(round(t * 1000)) + va.EPOCH_MS


class GapsTest(unittest.TestCase):
    def test_gaps_at_or_over_the_limit(self):
        times = [0.0, 0.1, 0.3, 0.31, 1.5]
        self.assertEqual(va.gaps(times, 200), [(0.1, 0.3), (0.31, 1.5)])
        self.assertEqual(va.gaps(times, 1000), [(0.31, 1.5)])

    def test_samples_merge_every_sim(self):
        # one Sim quiet for a second while the other keeps sampling: no gap on that game
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp) / "120000"
            folder.mkdir()
            a = [[sample_ms(BASE + i * 0.1)] for i in range(5)]
            b = [[sample_ms(BASE + 0.05 + i * 0.1)] for i in range(5)]
            data = {"data": {"server": {"1": a[:1] + a[4:], "2": b}, "client": {"1": a}}}
            (folder / "samples.json").write_text(json.dumps(data), encoding="utf-8")
            times = va.load_samples(folder)
            self.assertEqual(va.gaps(times["server"], 200), [])
            self.assertAlmostEqual(times["client"][0], BASE, places=3)


class AttributeTest(unittest.TestCase):
    def test_overlapping_and_recent_spans_named(self):
        spans = [
            {"t0": BASE - 0.3, "t1": BASE + 0.9, "endpoint": "127.0.0.1:34029", "caller": "tune.py", "pid": 1,
             "cmd": "SACS_RECORDER tune x 1"},
            {"t0": BASE - 0.4, "t1": BASE - 0.2, "endpoint": "127.0.0.1:34030", "caller": "a.py", "pid": 2,
             "cmd": "SACS_RECORDER status"},
            {"t0": BASE - 5.0, "t1": BASE - 4.0, "endpoint": "127.0.0.1:34030", "caller": "old.py", "pid": 3,
             "cmd": "DIAG_STATE"},
        ]
        lines = va.attribute(BASE, BASE + 1.0, spans, [], lead=0.5)
        self.assertEqual(len(lines), 2)
        self.assertIn("tune.py -> server", lines[0])
        self.assertIn("took 1200 ms", lines[0])
        self.assertIn("a.py -> client1", lines[1])

    def test_journal_send_without_span_listed_once(self):
        spans = [{"t0": BASE + 0.101, "t1": BASE + 0.2, "endpoint": "127.0.0.1:34029", "caller": "x.py", "pid": 7,
                  "cmd": "A"}]
        journal = [
            {"t": BASE + 0.1, "endpoint": "127.0.0.1:34029", "caller": "x.py", "pid": 7, "cmd": "A"},  # has a span
            {"t": BASE + 0.3, "endpoint": "127.0.0.1:34031", "caller": "y.py", "pid": 8, "cmd": "B"},
        ]
        lines = va.attribute(BASE, BASE + 1.0, spans, journal, lead=0.5)
        self.assertEqual(len(lines), 2)
        self.assertIn("y.py -> client2: B (sent +300 ms, no answer time)", lines[1])

    def test_nothing_running(self):
        self.assertEqual(va.attribute(BASE, BASE + 1.0, [], [], lead=0.5), [])


if __name__ == "__main__":
    unittest.main()
