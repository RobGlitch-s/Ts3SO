# Copy walks: the record plays to its end, turn in place included (design note, walking freeze)

2026-12-06. This is a design pass under the sync patch freeze, for suite 13's two-chairs failure. Main approved it on
2026-12-06. It follows the 12-04 walking decision: a copy's walk takes its place, its facing and its end from the server's
record.

## The fault

Suite 13 (run 20261206-105604), two-chairs, client 2, Jennifer (motion `114154-c2`):

- At 00:42:11.039 a "join settle" moved the seated copy 0.70 m and turned it 63 deg in one frame.
- There was no join. The placement was the position mirror's on-object branch: `JoinSettlePlan.ShouldSettle` with
  `onObject && transformOff`. It corrects a seated copy that is off the server's place.

## Why the copy was off

The server's Sim turned in place before it sat:

- Its walk reached (1129.36, 988.985) at 03.378.
- It then turned from facing (1.00, -0.01) to (0.42, -0.91), about 65 deg. The record carries every step of the turn:
  - Rm facings (0.704, -0.710), (0.496, -0.868), (0.475, -0.880), and so on, arriving from 03.443;
  - Re types 3 and 5, and Rx, at (0.4226, -0.9063), arriving 04.104 to 04.225.
- The sit clip (`446c9ce1af1b84b7`, ChairDining) then carried the server's Sim +0.65 m along that heading.

The copy never took the turn:

1. The copy's own route reached its destination first (EventAtDestination at 03.772, "walk end arrived" at 03.811). The
   walk window then played out the record, facing the copy from it (`Walks.WindowStep`, `FaceRecord`).
2. At 03.939 the stream replayed the standing idle (state E `1cd370850c0ee83d`) on the copy. The window closed
   "stream animating", by the rule of `copy-walk-window-clip.md`. The record's turn had not been shown yet: the copy
   still faced (1.00, -0.01).
3. The replayed sit started at 04.313 with the copy facing the walk's last heading. The clip's root motion moved the
   copy +0.20 m x and +0.62 m z, against the server's +0.65 m x.

The same chain caused suite 12's phone-seated failure (Walks.cs, the StandStep comment).

## The seam

The walk track is the one writer of a walking copy's root from the record (RouteCtor record). Its window is
open from the walk's first placement until the record is played out.

Since `copy-walk-window-clip.md` the window also closes when the stream animates the copy, so that the clip's turn
and the record's facing don't undo each other (two-families-home, two-shelf-read). That rule reads "the stream
animates the copy" as "a clip places the copy". The standing idle is a clip the stream plays that leaves the root
alone. The server's own Sim ran the same idle machine during its turn: the server samples show
`1cd370850c0ee83d:2368844905` from 03.378 to 04.100. So the record still owned the root.

## The change

The window gives the copy to a clip only when a clip actually moves or turns it (`WalkTrack.WindowYieldsToClip`):

- The stream has animated the copy within `mirror.anim-hold`. This test is unchanged.
- Since the window's last update, the copy moved at least `DeadZone` (5 mm) or turned at least `ClipTurnDegrees`
  (0.25 deg) from where the window left it.
  - The window's own writes are what it left, so any other change is another writer's.
  - The copy's own route is not running in the window.
  - 0.25 deg is above the rounding of a `SetForward` read back. In two-families-home the clip turned the root 0.4 to
    3 deg past the record's facing between updates.

A clip that leaves the root alone no longer ends the record. The window plays the record to its end: the turn in place,
then the end facing of Re and Rx, and it closes "played out" at Rx. A clip that moves or turns the copy still takes
over at once, as before. Its first update's motion is the evidence.

`StandStep` (the standing facing, after the window) keeps the plain rule, `RecordYieldsToClip`. It runs only after the
record is played out.

## Not this change

- **The on-object branch of the join settle** (`JoinSettlePlan.ShouldSettle`'s `onObject && transformOff`, and the
  `joinDue || onObject` placement in `Walks.SettleMirror`). With the copy's facing right at the sit's start, it should
  find nothing to correct after a sit. Whether it can go is a suite question: two-chairs, phone-seated and sit-dining
  should log no "join settle" on a sit without a join. If they don't, removing that branch is the next PR.
- **The turn's points arrived late on the shown timeline.** Rm lines sent 19 ms apart got clock times about 160 ms
  apart. The server ran tick 257425 for 123 ms and then ran 5 ticks in one frame, and LineClock's even tick clock places
  tick 257430 167 ms after tick 257425. That is by design.
- **A clip that moves the root before the record is played out** still ends the record early. The clip's line comes
  after the record's earlier points in the stream, so they are shown by then. Only the record's last delay's worth is
  given up, as in `copy-walk-window-clip.md`.

## How to check

In the next suite:

- two-chairs, phone-seated and sit-dining show no "join settle … turned" on a sit without a join.
- Their `events.txt` shows "by walk track" `SetForward` stepping through the server's turn after "walk end arrived".
- The walk-track telemetry's `lastClose` is `played-out` or `stream animating` at the sit, not at the idle.
- two-families-home and two-shelf-read still show no `turn jitter` at the walk's end.
