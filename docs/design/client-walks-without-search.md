# Client walks without a route search

Status: proposal (walking freeze design pass, 2026-12-06). Seam: RouteCtor.

## The problem

A client's game hangs whenever it runs a long native route search. The search runs on the simulation thread. While it
runs, no script task runs: not the client ring task, not the bridge pump, not the copy's walk runner. The controller sees
the ring stop and calls the session STUCK.

Suite 6 (20261206-011727) has one measured case:

- **What stopped:** client 2's game answered neither the ring nor the bridge from 14:44:13.4 to about 14:44:32 UTC. No
  snapshot acks went out, and ApplySimState timed out after 10 s.
- **Where the thread was:** the hang dump at 14:44:20 had one busy thread inside the native planner, in this order:
  `LotPlan_Inner`, `RoomToRoomAStar`, `InRoomPlan`, `QuadTreeCellAStar`, the quad-cell neighbour expansion,
  `PathPlan_WithRetries`. The frames were symbolized with the s3m table.
- **Earlier evidence:** on 2026-11-16 the stall watch measured the same thread held 1.2-4.7 s in `InRoomPlan` for the
  client's own interactions. The own-queue sweep removed those.

A client presents the server's Sims. It should not search for routes at all: the server already searched, and its
result is on the wire.

## Who searches on a client today

Every copy walk searches. `Walks.RunClientRoutes` builds the copy's route with `NewCopyRoute`. It then tries the
authority's plans in order (`ChooseWalkPlan`, `NextWalkPlan`, up to 8 attempts). Each attempt is a native search:

| Plan | Call | Searches |
|---|---|---|
| slot | `route.PlanToSlotFromPoint(sim.Position, dest, slot)` | the whole walk, to the slot |
| corner (the server's path) | `route.PlanToPointFromPoint(sim.Position, waypoints[0])`, then `Append` for the rest | from the copy to the server's first corner |
| own | `route.PlanToPointFromPoint(sim.Position, entry.Goal)` | the whole walk |

There is one more search during the walk. `DoRoute` replans when an action asks for it (`ContinueAndPopPathAndReplan`,
`ReplanFromPoint`, RoutingComponent.cs:612-681) unless the route has `ReplanAllowed` false. `NewCopyRoute` leaves it
true.

**Why the corner plan is not cheap:** it searches from where the copy *is*. A copy that is far from the server's Sim
searches across the world. Examples: a copy held behind a stuck attachment run (park-menu-parity, Iliana 329 m off), a
copy not yet moved by a cross-lot teleport, or a copy that just rejoined. That search is `LotPlan_Inner` →
`RoomToRoomAStar`, the frame in the dump. A failed search is the worst case, because it exhausts the space before it
returns `FailedBecauseNoPathToDestination`. Client 2 already recorded own-plan failures of that kind in this suite.

**Other searches a client could make:**
- Its own interactions and autonomy. The authority gate and the own-queue sweep stop these.
- Town Sims the client owns. There are none in this model.

`PlanCensus` (copy/game split) counts each search. PR 364 names the slowest one in the re-arm's stall words, which will
confirm the split live.

## What is already on the wire

The server's Rs line carries:
- field 9: the walk's waypoints. For a foot walk, `FootWaypointsForStream` gives the route's points from its start.
- field 17: the typed paths (`RouteLegs`) when the route has a door, stair or vehicle path. It was written in 2026-11-16
  "for a client to rebuild with no search" (ServerHostMain.cs:9981), but no client reads it. Only the follower trace
  parses it.

The engine can take a path without a search. The G1b pattern (RouteRecorder.TryRustPlan, card 55 section I.1) proves it:
1. `InsertCustomPathAtIndex(i, points, false, true, PathType.SimPath)` for each walking path.
2. `InsertPortalSubPathAtIndex(i, portalObject)` for a door or stair, which gives the engine's typed portal path
   (`PrivateBuilder.Portal`).
3. `ReplanAllowed = false`.
4. `PlanResult.mType = Succeeded`.

`DoRoute` then walks it. It needs only a succeeded plan result, `PushActionsForRoute` and the paths
(RoutingComponent.cs:519-548), and never calls `Plan*`.

## Proposal

The copy's route is built from the server's path, with no search, at the RouteCtor seam. That is one choke point, not
one per plan kind.

1. **One builder.** `RouteRecorder` (the client's route class) gets `LayServerPath(start, legs or waypoints)`. It lays:
   - a straight SimPath from the copy's position to the server path's start, when that gap is short;
   - the server's walking points as one SimPath;
   - each door or stair from field 17 as `InsertPortalSubPathAtIndex` with the portal's object, then the walking leg
     after it, exactly as `PrivateBuilder` does;
   - then sets replans off and the plan result Succeeded.

   It returns false when the engine refuses a path. It never falls back to a search.
2. **Walks.** `RunClientRoutes` calls it in place of the plan ladder. Every plan kind becomes the server's path.
   - The slot walk's end facing comes from the server's path end plus the slot's facing. The record (WalkTrack) already
     places facing, and the end Pz settles it.
   - `ChooseWalkPlan` keeps its job of choosing *whether* the copy walks (slot gone, no path). It no longer chooses
     *how* to search.
3. **A copy far from the path start does not walk to it.** The gap leg is laid only up to the leg-length bound the
   walk track already uses for a stride. Past that, the copy is out of place, and that is the reconcile's job: rebuild or
   rebaseline puts it at the server's position. The walk then starts from there. This is the 329 m case: a search there
   was never the server's walk anyway.
4. **No search remains on a client.** Walks gets no `Plan*` calls and `DoRoute` gets no replans. A copy whose path the
   engine refuses stands and is placed by the stream's end Pz. This is the "stands and snaps" outcome the plan-failed
   branch has today, minus the search.
5. **Guard.** A unit and source test asserts that Walks has no `PlanTo*` call. `PlanCensus` on a client must read
   `copy:0` searches after a suite. A `boundary_check` pattern for `PlanTo` under `Presentation/` keeps it at zero.

## Risks and what decides them

- **Doors and stairs:** field 17 is sent only for typed routes, and the portal leg must match the engine's portal (the
  PrivateBuilder checks). Measure it with the stairs-sit and stairs scenarios, and with the door count in
  `typed:`/`typedUnmatched:`.
- **Slot facing:** the old reason for slot plans was a dining-chair sidestep in 2026-10. The walk track now places the
  record's facing. Measure it with sit-dining, sit-loveseat and fridge-snack.
- **Obstacles:** with replans off, a copy walks through a Sim standing on the server's path. On the server that Sim had
  already moved, or the server's walk replanned, and the client gets the new Rs.
- **Path length:** `RouteLegs.MaxPoints` 96 and `MaxChars` 3200. A longer walk arrives as `legs:many`. Waypoints
  (field 9) still cover a plain walk. A long typed walk with no legs is the one case without a path. It stands and is
  placed, and it is counted.

## Order of work

1. This note.
2. The PR: `LayServerPath` at RouteCtor, `RunClientRoutes` on it, the plan ladder and replans removed, tests, and the
   `PlanTo` guard.
3. Suite 7 or later: the walk scenarios, stairs, doors and sits, plus `copy:` searches at 0 and no STUCK with a planner
   frame.
