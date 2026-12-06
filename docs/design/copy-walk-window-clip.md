# Copy walks: the walk window against the stream's clip (design note, walking freeze)

2026-12-06. This is a design pass under the sync patch freeze, for suite 10's turn-jitter family. It names the two
writers and moves one rule to the one writer that lacked it.

## The fault

The scorer flags `turn jitter: turning reversed N times in 1 s` at a walk's end, where the Sim goes straight into an
interaction:

- two-families-home: Jennifer, 4 reversals, motion `064055`, 19:41:01.9 to 02.9.
- two-shelf-read: 5 reversals, motion `071710`, 20:17:28.0 to 28.9.

## The two writers

`events.txt` in both folders shows the same pattern after "walk end arrived":

- **The walk track's window.** The copy's own route has stopped, and the window plays out the rest of the server's
  record (`Walks.WindowStep`). Each update, `FaceRecord` sets the record's facing: a constant 155.0 deg in
  two-families-home (forward 0.4222, -0.9065) through 02.864, and 18.7 deg in two-shelf-read.
- **The stream's clip.** The interaction's clip that the stream replays on the copy (two-families-home: state
  `446c9ce1af1b84b7` from 02.040; two-shelf-read: `5c500c0de441695c`) turns the root: 155.4 to 158 deg, and 12 to
  17 deg.

Each writer undoes the other's turn on alternate frames, which reads as the reversals.

## The rule that already exists

The position mirror and reconcile already yield to a clip. While the stream is animating the copy through an acquired
machine (`PresentationApi.StreamAnimatedUtc` within `mirror.anim-hold`, 3 s), the mirror logs "mirror held: the stream
is animating the copy" and reconcile counts it as `postureClip` and does not place. The walk window was the one copy
writer without that rule.

## The change

When the stream animates the copy, the window closes ("stream animating"), and the clip places and turns the copy. The
check is `WalkTrack.RecordYieldsToClip` (named `WindowYieldsToClip` until suite 12), the same age-against-hold test the mirror uses. The window only runs once the
copy's own route has stopped (at its end, or returned), so closing it early gives up only the last delay's worth of
record replay, which is the stretch the clip now plays.

This is not a per-interaction case or a threshold for this symptom. It is the existing ownership rule (a clip the
stream plays owns the copy's transform), applied at the third writer.

## Not this change

- **two-shelf-read's 58 deg in 76 ms (27.42 to 27.498)** happens during the walk. It is the walk track's own
  `FaceRecord` turn, following the record. Whether the server turned that fast is a question for the server's samples.
  It is not the window-against-clip alternation.

## How to check

In suite 11, two-families-home and two-shelf-read show no `turn jitter` flag at the walk's end. Their `events.txt` shows
the window closed "stream animating" (walk-track telemetry `lastClose stream-animating`) and no "by walk track" `SetForward` after the
clip's state line.

## Suite 12: the standing facing, the fourth writer

phone-seated failed again with the new fork (cold-test-002, after PR 374). On all three clients, Pablo's seated copy
moved and turned in one frame:

| client | motion folder | move | turn |
|---|---|---|---|
| 1 | `095137` | 0.55 m | 76 deg in 53 ms |
| 2 | `095137-c2` | 0.52 m | 65 deg in 33 ms |
| 3 | `095137-c3` | 0.32 m | not flagged |

**The writer of the jump.** It is the position mirror's join settle ("join settle 0.55 m, turned"), not the fork's
SettleSeat. PR 374 deleted SettleSeat and handed seated copies to the mirror.

**Why the copy was off.** In `events.txt`:

1. The copy's walk ended where the server's did (1127.36, 988.24, at 43.88).
2. The replayed sit started at 43.97 (state E, then R `577793763`).
3. From 43.88 to 44.84, "by walk track" set the copy's facing on every frame, holding the walk's end facing
   (-0.30, -0.95). On client 2, the scorer flags `turn jitter: turning reversed 7 times in 1 s` at 44.

That writer is `Walks.StandStep`, the standing facing. It faces a copy with no walk and no window from the record at the
walk's delay, until the record is older than `StaleMs` (750 ms). It is the same alternation as above, at the one record
writer that never got the rule: the window closed "stream animating", and StandStep took over the facing.

The sit's turn to the seat was overwritten, so the copy finished its sit turned and off the server's place. Root motion
is relative to where the clip starts. Suite 7's 0.42-0.52 m and 50-67 deg SettleSeat move is the same size, so this is
the likely cause of both.

**The change.** StandStep asks `WalkTrack.RecordYieldsToClip`, the window's rule, before it sets a facing. Both of the
record's writers on a copy that is not walking now go through one rule. The walk-track telemetry counts `standYields`.

**How to check (suite 13).**

- phone-seated: no "by walk track" `SetForward` after the sit's state line.
- No `turn jitter` at the walk's end.
- The join settle on the seat is small, or "in place" (`joinInPlace`), instead of 0.3-0.55 m and turned.

If the copy still sits off, the next reading is the sit clip's start: where the copy's root is when E lands, compared
with the server's.
