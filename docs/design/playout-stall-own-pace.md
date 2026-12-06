# A stall falls behind; the playout does not rush (2026-12-06, design note)

Vehicle presentation (W4). This covers the client's playout of the server's streamed transforms (`TransformPlayout`,
`Ob|obj|SetTransform:m`, a car on the road) and the rule for what it does after a client frame stall.

## What suite 15 showed (park-walk, 20261206-141458, motion 144437)

park-walk's client-only jumps, 2.10 m and 1.82 m in about 20 ms each, were Iliana riding in the car on client 1.

| | Server | Client 1 |
|---|---|---|
| Sample cadence around the jump | one every ~33 ms, no gap | a 231 ms gap |
| Step after the gap | 1.10 m, the car's ~33 m/s | 6.63 m (across the stall, excused as a frame stall), then 2.10 m and 1.82 m in ~20 ms each: about 100 m/s |
| What came before | | a 253 ms client frame: own 238 ms (`drain.lines.P` 101, `drain.lines.R` 34, `walks.mirror` 27), gc 0 |

So the cause is a client frame, not a gap in the server's stream. The stall step itself is not the writer of the flagged
jumps. The writer is the steps after it: the playout's catch-up.

## The rule that wrote it

With the stamps on (the default), `TransformPlayout.Update` shows each object where the server had it a hold ago. Two
rules interact after a stall:

1. `PlayoutClock.Dt` clamps one update's real time to 100 ms. A 253 ms frame advances the shown time 100 ms, leaving it
   about 150 ms behind.
2. `PlayoutClock.Shown` runs a shown time that is behind at `playout.catchup-rate` (2) times real time until it is back.

On a car at ~33 m/s, whose server poses come clumped (1.1 m and 2.2 m steps), 2× comes out at 60-100 m/s for a few
frames. The motion watch flags that as a client-only teleport: the copy rushes where the server's car did not.

## The design: play the record at its own pace

- **While the object moves, the shown time runs at real time.** A stall leaves the copy behind by the part the clamp
  cut off, and it stays behind. No frame plays the record faster than the record ran.
- **The lag is made up only where the record stands still.** When the next pose is the same position as the one the copy
  shows (exact equality, the server sends what its game holds), the shown time may run at the catch-up rate, but only up
  to that pose's stamp. Skipping time where nothing moves cannot show. A car stopping at the curb, or standing before
  the get-out, makes the whole lag up.
- **The existing limits stay.** More than `CatchUpMostMs` (1.5 s) behind still jumps, and 48 waiting poses still
  restart. Both are counted (`limitJumps`, `catchUps`). A drive with many stalls and no stop could reach them, and the
  counters would show it.
- `playout.catchup-rate` keeps its key and default. It now means the rate through a still span. Under 1 it is the old
  jump, unchanged.

It is not a repair, a tolerance or a timeout. It is the playout's one clock rule, and it changes what the clock does
when
it is behind. The seam is the Ob SetTransform playout (`PlayoutClock.ShownAtOwnPace`, called from
`TransformPlayout.Update`).

## What it costs

- The copy stays up to a few hundred ms behind after a stall, until the next stop. At 33 m/s, 150 ms is 5 m on the
  road. Nothing compares the copy against the server mid-drive: the watch's distance is after the lag.
- A rider's Pz line already waits until the car reaches the pose it came with, so the rider stays in the seat.
- A get-out placement brings the car to its newest pose first. A car still behind at that moment would step forward by
  the lag. A car parks and stands before its get-out, so the still span makes the lag up first. If suites show get-out
  steps, that is where to look.

## How to check (suite 16 and later)

- park-walk and the two-lots rides: no client-only teleports right after a long client frame on the ride's machine
  (f974c01809e2e249:577793763 while riding).
- Client status: `playoutLimited` still counts, and `limitJumps` should not rise.

The long client frames themselves are the other half. `drain.lines.P` took 101 ms of the 253 ms frame, and that is a
separate item for the frame ledger.
