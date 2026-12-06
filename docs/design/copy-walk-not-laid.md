# Copy walks the copy could not lay: the record places the copy (2026-12-06, design note, walking freeze)

## The fault

Suites 12 and 13 fridge-snack were known-failing on every client. Runs 20261206-092025 and 20261206-105604; motion
`093432` and `111147` with their `-c2` and `-c3` folders. In each:

- **The server walked 3.41 m toward the fridge.** It took one SimPath, and its path ended 2.55 m from the walk's goal
  (the server's own "segmentEndGap=2.55").
- **The copy didn't lay the walk.** `Authority.Lay` answered `not-laid:off-goal` (`CopyRoutePath.Build`: the path ends
  farther than the goal tolerance from the goal). The runner noted "walk not laid … (no route, the walk track places the
  copy)" and left.
- **Nothing placed the copy.** It stood (walking=0, standing idle `e9a2077ed45629ff:2689084685`) while the server's Sim
  walked.
- **The reconciler then repaired it** about 1 s later: "reconcile place" moved it 1 to 2 m, and "reconcile resync"
  moved it a further 1.3 to 1.65 m with a 60 to 67 deg turn. These are the scorer's client-only jumps and turns.

## Why nothing placed the copy

The not-laid branch relies on the walk track. The walk track has two ways to place a copy:

- **`WalkTrack.Decide`**, for a copy whose own route runs. It skips a copy that doesn't route, by design: the tracker
  never moves a copy that has no route.
- **The walk window** (`WindowStep`). It places and faces the copy from the record whether or not the copy routes. But
  it opens only from a `Decide` hold or move, which never happens for a copy that doesn't route.

So a walk that wasn't laid had no writer until the reconciler stepped in, which is a repair after divergence.

## The change (RouteCtor record, the walk track)

A walk the copy couldn't lay opens the walk window at once (`WalkTrack.NotLaidWindowOpens`, in the not-laid branch of
the walk runner):

- `TrackStep`'s window branch already runs for a copy that neither runs a walk nor routes. It places the copy at the
  record one line delay behind the server's Sim and faces it from the record.
- The window closes "played out" at the server's walk end, or "record dry", as on any walk.
- A clip that moves the copy still takes over (`WindowYieldsToClip`).
- A vehicle leg keeps the window shut: the copy rides, and the attachment places it.

The off-goal rule itself is unchanged: the copy still lays no route it can't end where the server's walk ends. Counted
as `notLaidWindows` in the walk status.

## How to check

The next fridge-snack:

- every client shows "walk not laid … off-goal" followed by "by walk track" `SetPosition` and `SetForward` lines;
- there is no "reconcile place" or "reconcile resync" at the fridge, and no client-only jump or turn there.

If it passes, the known-failing marker can come off.
