"""Tests for scripts/gap_attrib.py (sync rework piece 7, test 15): cut-down copies of saved rides, read-only."""
from __future__ import annotations

import contextlib
import datetime as dt
import io
import json
import tempfile
import unittest
from pathlib import Path

from scripts import gap_attrib, void_attrib

# rig-360 (motion 230836 and 230836-c2): the paired client frame, 333 ms on client 1 and 347 ms on client 2 at the same
# wall time within 6 ms (sample times in ms since 0001-01-01 UTC, as samples.json keeps them).
C1_GAP = (63930600540576, 63930600540909)
C2_GAP = (63930600540582, 63930600540929)
SIM = "18031287978496800272"

# A p3h-shaped stall record (stall_p3h.txt #81: rig-330's ride, 19:55:22.133 local, 203 ms, in a lot cell search).
_UNNAMED_PREFIX = "FUN_"
P3H_ROUTING = f"""server: stallWatch=on,state=1,ms=150,beats=20222,records=126,sim=118,main=8
  126 record(s) so far, 64 read from #62, 42 under 200 ms not shown
  #81 sim thread, {{clock}}, 203 ms
     over before the second sample
     sim  at GetRoutingHostSingleton+5 <- stalled
          0080c358 {_UNNAMED_PREFIX}0080c300+58
          00669984 LotQuadTree_CollectLeaf+134
          0066b224 QuadTreeCellPos_C+194
     main at ShaderTechnique_DrawPasses__h15+a
          0071aafc ~{_UNNAMED_PREFIX}0071aa75+87
          007a0ad9 ShaderTechnique_DrawPasses+69
  where the time went (the stalled thread's innermost named place):
       203 ms in  1 stall(s), longest 203 ms: sim thread, GetRoutingHostSingleton
"""


def rows(times: list[int]) -> list[list]:
    return [[t, 1.0, 0.0, 1.0, 0.0, 1.0, False, "-", 0, i] for i, t in enumerate(times)]


def cadence(start: int, gap: tuple[int, int], end: int) -> list[int]:
    """33 ms samples from start to end with no sample inside the gap."""
    out = list(range(start, gap[0] + 1, 33))
    if out[-1] != gap[0]:
        out.append(gap[0])
    out += list(range(gap[1], end, 33))
    return out


def write_folder(root: Path, name: str, client: list[int], server: list[int], events: list | None = None) -> Path:
    folder = root / name
    folder.mkdir()
    saved = {"ids": [SIM], "data": {"server": {SIM: rows(server)}, "client": {SIM: rows(client)}},
             "events": {"server": {}, "client": {SIM: events or []}}}
    (folder / "samples.json").write_text(json.dumps(saved), encoding="utf-8")
    return folder


def local_clock(sample_ms: int) -> str:
    return dt.datetime.fromtimestamp(void_attrib.unix(sample_ms), dt.timezone.utc).astimezone().strftime(
        "%H:%M:%S.%f")[:-3]


class Rig360Tests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.run = self.root / "run"
        self.run.mkdir()
        start, end = C1_GAP[0] - 2000, C1_GAP[1] + 2000
        server = list(range(start, end, 33))
        self.folder = write_folder(self.root, "230836", cadence(start, C1_GAP, end), server)
        write_folder(self.root, "230836-c2", cadence(start, C2_GAP, end), server)

    def tearDown(self):
        self.tmp.cleanup()

    def paired(self, gaps):
        return {g.side: g for g in gaps if g.ms >= 300}

    def test_without_the_ledger_the_paired_frame_is_unknown(self):
        gaps, _ = gap_attrib.attribute(self.folder, run=self.run)
        paired = self.paired(gaps)
        self.assertEqual({side: g.ms for side, g in paired.items()}, {"client1": 333, "client2": 347})
        self.assertEqual({g.cls for g in paired.values()}, {"unknown"})
        self.assertFalse([g for g in gaps if g.side == "server"], "the server's samples ran on")

    def test_with_the_ledger_the_frame_is_own_or_machine(self):
        frames = {"client1": "ok=1;frames=n:900/worst:333:290:43:10:drain.lines+120:10:110:3:playout",
                  "client2": "ok=1;frames=n:900/worst:345:30:315:10:playout"}
        gaps, _ = gap_attrib.attribute(self.folder, run=self.run, frames=frames)
        paired = self.paired(gaps)
        self.assertEqual(paired["client1"].cls, "own:drain.lines")
        self.assertEqual(paired["client2"].cls, "machine", "the ledger saw it, the mod's work was small, no stall")
        lines = gap_attrib.decision_lines(gaps, {})
        self.assertTrue(lines[0].startswith("client rule: own work at least half in 1 of 2 client frames"), lines[0])

    def test_a_motion_watch_frame_note_names_the_frame_by_its_time(self):
        note = [[C1_GAP[1] + 1, "frame 333 ms: own 290 (drain.lines:Z 180, reconcile.repair 90), rest 43, ticks 10"]]
        (self.root / "230836" / "samples.json").unlink()
        (self.root / "230836").rmdir()
        start, end = C1_GAP[0] - 2000, C1_GAP[1] + 2000
        write_folder(self.root, "230836", cadence(start, C1_GAP, end), list(range(start, end, 33)), note)
        gaps, _ = gap_attrib.attribute(self.folder, run=self.run)
        g = self.paired(gaps)["client1"]
        self.assertEqual((g.cls, g.frame["source"]), ("own:drain.lines", "note"))

    def test_a_command_to_the_same_game_is_tool_and_one_to_another_game_is_not(self):
        t0 = void_attrib.unix(C1_GAP[0]) + 0.12
        spans = [{"caller": "bridgectl.py", "endpoint": "127.0.0.1:34029", "cmd": "@30 PROBE_PRESENTATION -", "t0": t0,
                  "t1": t0 + 0.06, "pid": 1},
                 {"caller": "simctl.py", "endpoint": "127.0.0.1:34031", "cmd": "DIAG_STATE", "t0": t0, "t1": t0 + 0.05,
                  "pid": 2}]
        (self.run / "bridge-spans.jsonl").write_text("\n".join(json.dumps(s) for s in spans), encoding="utf-8")
        paired = self.paired(gap_attrib.attribute(self.folder, run=self.run)[0])
        self.assertEqual(paired["client1"].cls, "unknown", "rig-360's probe went to the server, not client 1")
        self.assertEqual(paired["client2"].cls, "tool")
        self.assertIn("DIAG_STATE", paired["client2"].detail)

    def test_a_command_sent_into_a_freeze_and_answered_at_its_end_waited_and_is_not_tool(self):
        # m7-8 (11-19): a probe sent 748 ms into a 20.9 s server freeze, answered as it ended, was named the cause.
        start, end = void_attrib.unix(C1_GAP[0]), void_attrib.unix(C1_GAP[1])
        spans = [{"caller": "simctl.py", "endpoint": "127.0.0.1:34031", "cmd": "DIAG_STATE", "t0": start + 0.12,
                  "t1": end + 0.01, "pid": 2}]
        (self.run / "bridge-spans.jsonl").write_text("\n".join(json.dumps(s) for s in spans), encoding="utf-8")
        paired = self.paired(gap_attrib.attribute(self.folder, run=self.run)[0])
        self.assertNotEqual(paired["client2"].cls, "tool")

    def test_the_cli_prints_one_line_a_gap_and_the_rules(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(gap_attrib.main([str(self.folder), "--run", str(self.run)]), 0)
        text = out.getvalue()
        self.assertIn("230836 client1: 333 ms at", text)
        self.assertIn("server rule:", text)
        with contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(gap_attrib.main([str(self.root / "missing")]), 2)


class Rig330Tests(unittest.TestCase):
    def test_a_stall_record_inside_the_server_gap_is_game_routing(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gap = (63930589521980, 63930589522225)  # a 245 ms server gap
            server = cadence(gap[0] - 2000, gap, gap[1] + 2000)
            folder = write_folder(root, "195444", list(range(gap[0] - 2000, gap[1] + 2000, 33)), server)
            # noticed 150 ms (the threshold) after the thread stopped, 20 ms into the gap
            text = P3H_ROUTING.format(clock=local_clock(gap[0] + 20 + 150))
            gaps, _ = gap_attrib.attribute(folder, run=root, stall_text=text)
            g = [g for g in gaps if g.side == "server"][0]
            self.assertEqual((g.ms, g.cls), (245, "game:routing"))
            self.assertIn("stall #81", g.detail)
            # the same record an hour off does not cover it
            late = P3H_ROUTING.format(clock=local_clock(gap[0] + 3600000))
            g = [g for g in gap_attrib.attribute(folder, run=root, stall_text=late)[0] if g.side == "server"][0]
            self.assertEqual(g.cls, "unknown")


class StallParseTests(unittest.TestCase):
    def test_records_frames_and_thresholds(self):
        records, thresholds = gap_attrib.parse_stalls(P3H_ROUTING.format(clock="19:55:22.133"))
        self.assertEqual(thresholds, {"server": 150.0})
        self.assertEqual(len(records), 1)
        r = records[0]
        self.assertEqual((r.seq, r.thread, r.clock, r.ms), (81, "sim", "19:55:22.133", 203))
        self.assertEqual(r.frames, ["GetRoutingHostSingleton", f"{_UNNAMED_PREFIX}0080c300", "LotQuadTree_CollectLeaf",
                                    "QuadTreeCellPos_C"], "the stalled thread only, offsets cut")

    def test_categories_by_the_innermost_named_frame(self):
        def cat(frames, collections=0):
            return gap_attrib.StallRecord("server", 1, "sim", "00:00:00.000", 300, collections, frames).category()
        self.assertEqual(cat([f"~{_UNNAMED_PREFIX}00e5492f", "ves_exec_method_with_context", "LockEngineMutexWithTimeout"]), "game:mono")
        self.assertEqual(cat(["ntdll.dl", "LockEngineMutexWithTimeout"]), "game:lock")
        self.assertEqual(cat(["GC_mark_hot_b", "GC_mark_hot"]), "game:gc")
        self.assertEqual(cat([f"{_UNNAMED_PREFIX}00e0cc70"], collections=1), "game:gc")
        self.assertEqual(cat(["ResourceMan_FindDatabase"]), "game:resource")
        self.assertEqual(cat(["AStarBucket_InsertSorted"]), "game:routing")
        self.assertIsNone(cat([f"{_UNNAMED_PREFIX}00e0cc70", f"{_UNNAMED_PREFIX}0061b400"]))


if __name__ == "__main__":
    unittest.main()
