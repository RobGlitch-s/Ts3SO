# The position mirror's pass: what it costs, and what can stop being done (2026-12-06)

## What we measured

These figures come from the scenario records of suites 7 and 8 (runs 20261206-021809 and 20261206-035458). Each is a
per-client sum over all scenarios of the DIAG counters `mirrorMs`, `mirrorPasses`, `mirrorTargets` and
`mirrorApplyMs`.

| Suite | Client | Passes | ms per pass | Copies | µs per copy per pass | Share of the mod's own frame time |
|---|---|---|---|---|---|---|
| 7 | 1 | 48,352 | 8.4 | ~27 | 308 | 40% |
| 7 | 2 | 41,591 | 4.3 | ~20 | 217 | 36% |
| 7 | 3 | 40,809 | 4.2 | ~34 | 125 | 15% |
| 8 | 1 | 9,250 | 6.0 | ~22 | 268 | 38% |
| 8 | 2 | 12,781 | 8.0 | ~24 | 330 | 42% |
| 8 | 3 | 12,511 | 7.6 | ~24 | 313 | 40% |

- The passes that cost most run 12 to 14 ms over 46 to 49 copies (the two-player scenarios).
- `walks.mirror-apply`, the moves, is about 5% of the mirror's time. **The per-copy reads are the cost**, not the moves.
- Single frames charge 57 to 121 ms to `walks.mirror` (for example two-park-meet, 16:38:50).
- These are ledger numbers: a GC pause or another task's pause landing inside the pass is charged to it too.

## What a pass does for each copy (Walks.SettleMirror)

It runs once per replay batch, over every mirror target:

1. `Vehicles.HoldsPosition`: loops over the riders, with a ReplayObject lookup for each.
2. `ObjectFromId<Sim>`, `HasBeenDestroyed`, `Reconcile.RebuildRetired`.
3. `RootPlacementAllowed`: an attachment fence check, then `Slots.GetParentId` (native).
4. `ServerSimOnObject` and `ServerSimStanding`: dictionary reads.
5. `Vehicles.EscapeStrandedForSim`: `Slots.GetParentId` again (native). Only when the Sim has a parent does it read
   more (the parent object, its position, the hidden flags).
6. **Two ledger stage switches**, to `walks:mirror-apply` and back, around `TryApplyVehicleDismount`, whose first check
   (`ShouldApplyNow`) is false for nearly every copy.
7. `sPendingFacingTurns`, `JoinResetUtc`, then `sim.Position` and `sim.ForwardVector` (native), `IsWalking` and
   `sim.IsRouting`.
8. A walking or moving copy stops here. A copy at rest goes through the settle decision: dictionary reads, the
   JoinSettlePlan arithmetic, and a placement only when it is off.

**Each stage switch** (`ServerHostMain.SetReplayStage`):
- reads `DateTime.UtcNow`;
- compares strings (`EndsWith` twice);
- builds the class name: `FrameLedger.Stage` → `Clean` allocates a StringBuilder and a string for any name with a
  `:`, then concatenates a third string;
- reads the engine StopWatch;
- updates a string-keyed dictionary (`Ledger.Spend`).

At about 48 copies and two switches each, that is around 100 switches and 300 garbage strings per pass. At about 30
passes a second, that is on the order of 10,000 short-lived strings a second from bookkeeping alone, and the garbage
feeds the GC pauses that the ledger then charges to the pass.

## What can stop, with identical output (this PR)

- **A. `FrameLedger.Stage` builds each name once.** It keeps a dictionary of the names it has built (up to 64; the
  modules' stage names are a handful of constants) and returns the same string. Every stage switch everywhere
  benefits; no class name changes.
- **B. The mirror switches stages only for a copy with a dismount to apply.** `ShouldApplyNow` is asked for every copy
  in the same place and with the same arguments as before. It must be: it also drops expired dismount entries. Only
  when it says yes does the pass enter `walks:mirror-apply` and apply the dismount (`ApplyVehicleDismount`, the old
  body of `TryApplyVehicleDismount` after the check). The other caller of `TryApplyVehicleDismount` is unchanged.
  - **Ledger effect:** the check's few microseconds are now charged to `walks.mirror` instead of `mirror-apply`.
  - **Game effect:** none.

## What cannot stop without changing output, and why

- **"Work only for copies whose record changed" does not hold on its own.** A copy at rest can move with no new
  record: root motion from a clip, the game's own idle, a placement by another module. Catching that move is the
  mirror's job, so its position must still be read. The settle decision also depends on time: the settle wait, the
  animation hold and the join ticks all run out with no event. So skipping a copy because its record is unchanged
  would change when, or whether, it settles.
- **The parent reads** (steps 3 and 5) must stay each pass. The engine can parent or unparent a Sim (vehicles,
  slots) with no line.
- **What could be cut next** (it needs per-call numbers first): the second `Slots.GetParentId` (step 5 repeats
  step 3's read), and `HoldsPosition`'s rider loop (one set of riders per pass instead of a loop per copy). Both are
  identical in output. Before doing them, a suite with A and B should show how much of the 125 to 330 µs per copy was
  bookkeeping and how much was the native reads.

## How to check

- **The next suite's records:** `mirrorMs / mirrorPasses / mirrorTargets` per client against the table above, and the
  frame notes' `walks.mirror` share. The scorer is unchanged.
- **Unit tests:**
  - `FrameLedger.AStageNameIsBuiltOnceAndReadTheSame`: the same string, the same names, and names past the cache
    limit are still built as before.
  - `Walks.MirrorMovesAreTheirOwnLedgerClass`: the dismount check is asked before the apply stage, and every move
    still runs inside it.
