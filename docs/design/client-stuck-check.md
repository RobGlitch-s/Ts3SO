# A client's own stuck check: who planned the wild horse's route (2026-12-06)

## What happened

- **Suite 8** (main ffecb160, with PR 367) lost client 3 to a STUCK during park-walk, at 04:22 local.
  - The dump is `E:/AI/SimsOnline-archive/hang-dumps/client3-stuck-20261206-042210-pid13980.dmp`, with its
    `.stacks.txt`.
  - When the ring re-armed, `.omo/run/client3.log` line 43147 named the slowest native search:
    `slowPlan:7123.game.Plan.FailedBecauseNoPathToDestination.Wild_Horse_~none@Route_PlanToPoint<RunSt…`
- **Reading the plan census's fields** (PlanCensus.SlowestSince, MotionWatch.Callers):
  - It was a 7.1 s game search, not a copy walk.
  - It was for a wild horse copy that had no current interaction.
  - It came from `Route.PlanToPoint`, called from the class `LotManager.RunStuckCheckHelper` (the truncated `RunSt…`).

## Who starts it

The game's own **stuck check**:
- **When it is armed:** once a game day, the lot manager arms an alarm for every Sim in the world, in its daily
  loop. A debug interaction can arm it too. The alarm fires 20 to 60 game minutes later.
- **What it does when it fires:** it does nothing if the Sim is on the active household's lot, has moved since the
  alarm was armed, or is in a rabbit hole. Otherwise it searches routes from the Sim:
  - **On a community lot** (the park), it searches to random points on the lot, a few times.
  - **On the world lot** (selectable Sims only), it searches to four points 2 m around the Sim.
- **If every search fails:** it arms itself again. After the third failed round it resets the Sim.

A wild horse in the park idles in place, so its position is unchanged when the alarm fires. On client 3, the search
for its copy found no path and took 7.1 s on the simulator thread. A display client's world is not the server's: the
stream places a copy, and the client's routing world (footprints, other copies) differs. So a search the server's
game would answer quickly can fail slowly there. If it had failed three rounds running, the client's game would also
have reset a copy the server owns.

None of this is the client's to decide. The server's game runs the same check on its own Sim, and if it resets one
the reset streams to the clients.

## Why the existing gates let it through

- **The route seam** (`RouteRecorder.ClientGameGate`, the RouteCtor seam): it refuses a client's game search for a
  Sim the client does not own, but only while the Sim has a current interaction.
  - A search with no current interaction is let through on purpose. Those callers are game systems, and refusing them
    makes the game think the Sim is stuck and reset it (boot claude-v18k).
  - The stuck check is exactly such a caller, and refusing its search leads straight to that reset.
- **The fork's authority gates** cover the following:
  - interaction inserts (slice 6);
  - the heartbeat (7);
  - money (8);
  - pregnancy and aging (9);
  - ambient spawns (10). This one is why the client never spawns a wild horse of its own. The horse it planned for
    is the server's streamed copy.

  The daily stuck check had no gate.

## The seam

**The fork's one choke point: the top of the stuck check** (`LotManager.RunStuckCheckHelper.RunStuckCheck`). A new
overlay slice, `stuck-check-gate`, asks `AuthorityHook.SkipStuckCheck` before the check reads the Sim:
- **In Enforce (a client):** the check returns at once, for every Sim. There is no search, no re-arm and no reset.
- **Off (the server, a solo game):** the game's own check runs unchanged.
- **Observe:** it runs and is counted.

There is no owned exemption. This is the autonomy gate's rule (`ClosedTesting.AutonomyCannotUseOwnedExemption`): the
server checks the player's Sim too, and a reset made by the client's game alone would put the client's Sim somewhere
the server's is not.

**Why not the other seams:**
- **The route seam** cannot tell a stuck check from any other system search, except by the caller's name, which is a
  per-call-site patch. Refusing the search there causes the reset.
- **Answering the search with a made-up success** would hide the cost and lie to the game.
- **The alarm itself** has no seam of ours.

The gate removes the whole check, which is the one place the decision is made.

Counters: `stuckCheckChecked` and `stuckCheckSkipped` in the authority status, and the field for the last Sim skipped
(`LastStuckCheckSkipped`).

## What it does not cover

- **A client without the fork** (the friend kits run `--no-fork`) still runs the stuck check. The no-fork copy of the
  hook (`NoForkAuthorityHook`, regenerated) carries the gate and its counters, but nothing there calls it yet. The
  no-fork equivalent is a startup method swap of the stuck check (MethodSwap, like the LoopIdle and outfit swaps)
  that asks the same gate. It is a follow-up.
- **Other game systems that search with no current interaction** remain possible. The plan census names each by its
  caller (`gated@` / `none@` rows). The next slow `none@` search on a client names its system, which then gets its own
  gate at its own choke point.

## How to check

- **Fork build:** the overlay applies with 181 of 181 files and wave 5 at 0 pending, and the fork builds with
  0 errors. This was checked on a copy of the E: tree in a scratch folder, with this branch's hooks.
- **Unit tests:**
  - `AuthorityHook.StuckCheckIsTheServersOnAnEnforcingClient`: the gate in Off, Observe and Enforce, for an owned Sim,
    and with the gate switched off.
  - `AuthorityHook.TheStuckCheckGateSliceAsksTheHookFirst`: the slice's anchor and order, and the no-fork copy.
- **The next suite with the fork installed:**
  - `stuckCheckSkipped` above 0 on every client;
  - no slow-plan row whose caller is the stuck-check helper;
  - no STUCK whose re-arm line names a `none@` search from it.
