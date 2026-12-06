# Copy walks: the door hand-off flicker (design note, walking freeze)

2026-12-06. This is a design pass under the sync patch freeze. It names the seam and the writer, and it adds a
recorder only. The fix waits on the one open question below.

## The fault

On a copy walk through a door, the copy stands on the door's entry point for exactly one sample. That happens as the
door leg hands over to the next walking leg. On the next sample the copy is back on the walk track, 1.4 to 2.4 m
ahead. The scorer reads it as `jitter` or `teleport`.

## Classifying suite 10 (run 20261206-055605, base d91eb4c8)

| Case | Motion folder | Class |
|---|---|---|
| carry-paper, client 1, Pablo, 18:57:11.155 and 21.453 | `055655` | **door hand-off.** 1.40 m and 1.53 m back to the door's entry, then forward again |
| sleep-bed, client 3, Pablo, 19:29:09.567 | `062900-c3` | **door hand-off.** 2.23 m back to the door's entry, then 2.35 m forward |
| shower, client 1, Pablo, 19:27:14.301 | `062708` | **not this.** The walk was not laid ("no-path"). The copy stood still about 1.1 s, then a reconcile place moved it 0.85 m |
| stairs-sit, client 1, Jennifer, 19:31:43.554 | `063120` | **not this.** A car ride at the server's pace. The sample's position and its game tick are out of step, so this is a measurement flag |

Shower and stairs-sit are separate items. They are not a walk-track-versus-mirror alternation either: the shower copy
had no laid walk, and stairs-sit is a car ride.

## What the evidence fixes

Carry-paper, client 1 (`events.txt` and `samples.json` in `055655`):

1. The door leg (`PortalRouteThroughAction`) starts at 10.226. The walk track then places the copy smoothly through
   the door, about 5 cm per update.
2. The door leg ends at 11.130 with `EventAtDestination` and `EventStopped`. It reports "left 1.49 m", the same
   figure as at the door leg's start (10.090). The copy's own route follower made no progress along the door path.
   The walk track had moved the copy, but the follower's own place stayed on the entry.
3. The 11.155 sample is (1133.610, **45.900**, 988.660). That is the door's entry from the server's `Rs` field 17,
   which the server writes with two decimals (`AppendPoint`, F2). Every walk-track write has y 45.898.
4. At 11.158 the next walking leg starts following (`SimScriptAdaptor.OnAboutToStartFollowingRoute`, whose
   clothing check logs "outfit change … skipped"). "walk leg 2 FollowSubPathRouteAction" is logged at 11.248.
5. At 11.157 the walk track writes the copy back to its record (1134.634, 987.628).

`events.txt` has no script write at 11.155: no IObjects `SetPosition` and no "by mirror Pz". So the writer is the
engine's native route follower. When the door leg hands over, it applies its own place on the door path, and that
place is still the entry.

The sleep-bed copy (`062900-c3`) shows the same pattern. Its target is (1133.960, 45.900, 988.250), the door's entry,
in the same place in the leg sequence. Suite 8's stairs-sit client 1 had the same one-sample return at four door ends
(17:31:01.1, 12.0, 15.5 and 19.2; see the stair-ends note).

## Ruled out

- **A new `Rs` re-laying the walk.** "walk goes on: the server's next leg (n)" only counts the leg (`Walks.cs`,
  NextLeg branch).
- **A walk-style change killing and restarting the route** (`OnWalkStyleChange` → `KillRoute`). Both legs are in
  Walk, so `ArmLegStyle` returns without a request, and no "armed for leg" line is logged.
- **The laid next piece's start.** `CopyRoutePath.Build` starts the next walking piece at the door path's exit. The
  jump goes to the entry.
- **The mirror (`Pz`).** The `Pz` lines near both jumps carry the server's forward position.

## The seam

There are two writers on one door leg:

- **The walk track.** Under the 2026-11-16 decision (the client is a display), the walk track places a routing copy
  through doors and stairs from the server's record (`WalkTrack`, `Walks.TrackStep`).
- **The copy's native route follower.** It still runs the laid door path (`RouteRecorder.LaidLayer.Portal`,
  `InsertPortalSubPathAtIndex`). It doesn't move the copy while the walk track does. It writes its own place once,
  when the door path hands over.

The walk track overrides the follower on every update, so the follower is never visible except at that hand-off. The
seam is the copy's laid route, where the walk track and the follower meet: RouteCtor and RouteRecorder's laid layer.
It is not a door, an interaction or the scorer.

## Open question, answered before any fix

Why doesn't the follower advance along a laid door path while the walk track places the copy? Walking paths don't
show this: after a walking leg ends, the next leg starts where the walk track left the copy. There are two readings:

- **(a)** The follower's door path is animation-driven from the path's portal start (`PathData.PortalStartPos`). If
  so, the follower never reads the copy's actual place on a door path, and at the hand-off it applies
  start + root motion. On a copy that motion is zero.
- **(b)** The follower restarts the remaining route from its current path index at the hand-off. Its index is still
  on the door path, so it starts from the entry.

One native read settles it: the route follower's portal-path update and its path hand-off, through disassembler and the
TS3W route follower. Each reading leads to a different fix:

| Reading | Fix at the seam |
|---|---|
| (a) | The laid door path carries the walk track's place. The copy's route keeps the door's object for the door's own animation and state, but its traversal is the walk track's: the laid layer inserts the door so that its traversal follows the object's place. Whether the portal insert allows that is part of the native read. |
| (b) | The follower starts each copy leg from where the copy is. That is one place, the laid route's leg start, using a start option of the copy's route (`RouteStartFlags`) if the native read finds one that does this. |

Ruled out under the boundary rule: a per-door snap, a hold on the scorer, or a skip of the next sample. Each is a
repair after the divergence.

## The recorder (this change)

The walk track already measures native drift between its updates (`drift` in the walk-track telemetry), but only as
totals. Now, when a routing copy has moved further than any tracker step (`WalkTrack.StepCeiling`) between two
updates, it notes the move:

```
placed off the walk track: 1.40 m from where the tracker put it, at x,y,z (copy leg n, <route action>)
```

The note shows the place, its height and the leg's route action, and the telemetry adds `otherPlaced`. The note goes
into the motion watch's `events.txt` beside the scorer's flag. The next suite then names this writer directly, with no
re-derivation from samples.

## How to check

- Next suite with this recorder. Carry-paper and sleep-bed show one "placed off the walk track" line per door end, on
  `FollowSubPathRouteAction` or `PortalRouteThroughAction`, at the door's entry with y in two decimals.
- After the native read and the chosen fix: no "placed off the walk track" line at door ends, and no `jitter` or
  `teleport` flag at those times.

## The native read (2026-12-06, static, from the TS3W decompile)

Reading (a) holds for the jump target. Reading (b) does not hold for the leg start.

- **Where the door path's place comes from.** `ICALL_Route_InsertPortalSubPathAtIndex` (TS3W 0x00762e10) gives the
  door it inserts a start transform. At an index above 0, that transform is the previous path's end point and end
  facing (the previous path's virtual calls at 0x134 and 0x140). At index 0, it is the routed object's current
  transform.
  - The copy's laid route inserts each door after its walking piece, so the door's start is that piece's last point.
    That point is the server's two-decimal door entry, which is exactly the jump target (y 45.900).
- **A leg's start takes the object's place, not the path's.** `ICALL_Route_BeginFollowingRouteAnimationSpec` leads
  to 0x00752c20 and then to the steering start at 0x00956e60. That start reads the object's own transform
  (0x00959000) and hands it to the follower (0x00954240). So the next walking leg starts where the walk track left
  the copy, which matches "walk leg 2" starting from 1134.599,987.473. Reading (b) is ruled out.
- **So the hand-off write is the door's own end.** As the door path ends, the follower applies its start place plus
  the traversal's displacement. On the copy that displacement is zero ("left 1.49 m" at both ends), so it writes the
  entry. The 1.4 m jump is how far the walk track carried the copy through the door in those 0.9 s.

### Still open: why the copy's door traversal shows no displacement

The follower's per-tick update for a portal path has no symbol names in the corpus, and reading it statically did not
settle the question. These are the candidates for a live check, cheapest first:

1. The follower takes its displacement from the clip's root track, and the copy's traversal clip doesn't play.
2. The traversal waits on the door's approach (`OnApproachingPortalObject`) and ends on a timeout.
3. The follower measures progress against where the copy is, and the walk track keeps the copy off the copy's own
   lane.

### Fix options after this read

- **Lay the door at index 0 when the copy's door leg starts.** The door's place would then be the copy's own place.
  This is the seam the note named, but it means re-laying the rest of the route for each door.
- **Answer the open question above first, live,** with one recorded door leg: the follower's progress and the clip
  played. Then the fix is chosen from evidence.

No fix lands until one of these is decided. Neither is a symptom patch.

## Suite 11's door-leg readings (2026-12-06, run 20261206-072806)

The recorder (PR 400) logged 14 door legs on sleep-bed (Pablo, 20:29) and dj-booth (Jennifer, 20:37, all three
clients). Every line shows the same thing.

- **The door path has no length.** In 13 of the 14 legs the path's start and end are the same point ("of 0.00 m").
  The path is only an anchor. Any movement through the door has to come from the traversal clip's root motion.
- **The "follower" is the copy itself.** `Route.IsObjectRouting` reports the object's own place, so "from the
  follower up to 0.00 m" holds on every leg. The recorder cannot see a separate follower place. Its "candidate 3"
  verdicts are an artefact: with a zero-length lane, "off the lane" is just how far the copy walked from the anchor.
- **The anchor is where the jump lands.** In dj-booth the jump target (1128.94, 989.40) is where the walk track had
  the copy when the door leg began. That is an index-0 insert, anchored on the object's own place. In carry-paper the
  target was the previous path's end, the server's door entry.

### The mechanism: candidate 1, through our own root-motion switch

While a copy walks, the walk track's window is open (`OpenWindow`, `Walks.TrackStep`). An open window turns the
copy's root motion off (`PresentationApi.RootMotion`, SimLink native 21), so that only the walk track moves it. The
`SetForward ... by walk track` lines all through each door leg show that the window was open. With root motion off,
the door traversal clip adds nothing. When the door path hands over, the follower applies anchor + zero, and the copy
jumps back by however far the walk track carried it during the leg (1.4 to 2.5 m).

So the hand-off is not a door problem or a laying problem. It comes from two settings working against each other:
- the walk track takes the copy's movement (root motion off);
- the follower still owns one write at each portal path's end (anchor + root motion).

### Fix direction (design, not code yet)

The fix belongs at the root-motion switch and the laid layer, where these two settings meet. Two options:

1. **A door leg runs on the copy's own root motion, as stairs already do.** The tracker closes the window on a stair
   leg ("climbing"), so the native traversal moves the copy. The rule would cover any portal leg: a door's traversal
   then carries the copy to the exit, the hand-off writes about where the copy is, and the record's place is still
   checked against it. Risk: two movers during the leg (root motion plus the tracker's placement). Stair legs already
   live with that, so their numbers are the test.
2. **The laid copy route carries no traversal for a door.** The door object keeps its own open/close state from the
   stream, and the copy's laid route walks straight through as one walking path. This needs a route that crosses the
   door's portal without the portal path, which the native follower may refuse. That has to be checked first.

Option 1 is the smaller change, and the stair legs are precedent for it. Either one is a design decision under the
walking freeze.

## Suite 12, after option 1 (2026-12-06, run 20261206-092025, main d092e123)

carry-paper and dj-booth still fail at their doors. The 1.4–2.5 m jumps back are gone, and turns and reversals have
taken their place: dj-booth 142 deg in 45 ms (clients 1 and 3), carry-paper 73 deg and "movement reversed 4 times"
(clients 1 and 3), and a catch-up at 1.78x the server's pace (dj-booth client 2). The events and samples
(dj-booth client 1, motion 093225) show two separate faults.

### Which writer turns the copy

**Neither the door clip's root rotation nor the walk track's facing.** No `Ob` write reaches the copy between the
door leg's start and the turn. The sequence on dj-booth client 1:

1. The server walks through the door without stopping. Its route is one `Route.Start` per leg: leg 1 at 33.272,
   leg 2 at 34.03 and leg 3 at 34.34.
2. At 33.394, leg 0's `Re` (AtDestination, 5) reaches the copy. `TrackRecordedEnd` takes it for the walk's end and
   stops the copy's route hard.
3. The copy's door leg (33.60–34.52) does not move it. The follower's distance left stays at 5.98 m, and the copy
   drifts 0.16 m back.
4. The next legs' points are dropped as "away from the copy". The walk track gives up at 3.03 m ("left to the copy's
   route").
5. The copy's own next leg (`FollowSubPathRouteAction`) walks its laid piece from the door's anchor to the walk's goal,
   1123.71,986.61. That bearing is -119.1 deg, exactly the heading after the snap, while the server's Sim goes north
   through the door. **The turn is the copy's native follower steering onto its own laid piece.**

carry-paper client 1 has the same order (27.298 leg 1, 27.434 stop, the door in place, 28.365 dropped, 28.56 the
copy's own leg).

### Fault 1: a leg's end taken for the walk's end (fixed by this change)

The server's follower reports AtDestination at the end of every leg, and the copy's route is laid for the whole walk.
`Re` from 5 was always a walk end on the client; only Stopped (3) was a point of the trajectory. It shows since
option 1: with the window open, the stop never ran at a door's entry in suite 11 (no "recorded end" line before any
door in 14 legs).

Rule (`WalkTrack.RecordedEndEndsWalk`): an AtDestination ends the copy's walk only on the copy's last leg (no
`FollowRouteAction` after the one it is on). Before a further leg it is a point of the walk; the walk ends on the last
leg's `Re`, or by `Rx`. Failed (6) ends it on any leg. No tunable.

### Fault 2: the door traversal moves the copy 0 m with root motion on (open, decision)

Client 2 is the control: no stop ran before its doors, and the traversal still moved it 0.00 m (dj-booth and all three
carry-paper doors). It then caught up at 1.78x. So option 1's premise fails: with root motion on, the copy's door
traversal does not carry it.

- Suite 11, root motion off: 0.00 m.
- Suite 12, root motion on: 0.00 m, with a native velocity of 0.10–0.26 m/s.

The door path has no length (start = end), so nothing in the copy's door leg moves it. Candidate 1 of "Still open"
(the traversal clip does not play on the copy, or plays with no displacement) is now the only one standing.

Fault 1's fix makes clients 1 and 3 behave like client 2: the copy stands about 1 s at the door, then the record
catches it up (a pace flag, no turn). Removing the stand needs one of these decisions:

- **(a) Keep the door on the record:** the window stays open through a door leg (undo option 1 for doors, not stairs),
  with the door laid so that its anchor is the door's exit and not its entry. The hand-off then writes about where the
  walk track has carried the copy. This changes the laid layer (`RouteRecorder.LaidLayer.Portal` /
  `CopyRoutePath.Build`) and needs the server's door exit in the record.
- **(b) Option 2 above:** no traversal in the copy's laid route for a door. It first needs a check that the follower
  accepts a route across a portal with no portal path.
- **(c) First, one live read of the clip the copy's `PortalRouteThroughAction` plays,** and its root displacement.
  The step-back rule: two designs have now failed on an unread mechanism.

I recommend (c), then (a).

## What moves a Sim through a door (static, 2026-12-06)

Fault 2 was the door traversal moving the copy 0 m even with root motion on. The engine's door action
(`PortalRouteThroughAction`, through `PortalAction.PerformAction`) has the answer: **a door is walked, not
animated.**

1. **The lane lock.** `PerformAction` locks a routing lane with `LockRoutingLane(sim, portalStartPos)`, which says
   whether the Sim's preferred lane was free. With no lane at all, the leg waits on a route interrupt or fails.
2. **The lane paths.** `DoPortal`, when the preferred lane was not selected **and the leg's route has more than two
   paths**, pops the leg's first three paths. In their place it lays:
   - `GetPathToLane`;
   - `GetPathThroughLane`, typed as the portal traversal with the door's id and start position;
   - a short exit path from the lane's far slot.

   With the preferred lane it keeps the planned paths. The planner's own door paths already run through that lane.
3. **The door's state.** `TestShouldUsePortal` and `OnApproachingPortalObject`: the door object plays its open clip.
   That moves the door, not the Sim.
4. **The walk.** `PerformRoute` walks those paths. The translation is the follower walking a real path through the
   lane; it is not a clip's root displacement.

**What the copy lacks.**
- The server streams a door as two typed paths: the portal path and the traversal path.
- `CopyRoutePath` merges them into one piece ("one portal insert lays both").
- `LaidLayer.Portal` lays that piece with `InsertPortalSubPathAtIndex` alone, which on the copy gives a zero-length
  anchor (suite 11: 13 of 14 legs had start = end).

So the copy's door leg is [PortalPath 0 m, SimPath]: **two paths**. `DoPortal`'s lane branch (more than two) never
runs, and with or without a preferred lane the follower walks a path of no length. The lane lock and the door's state
are not the gap: the copy's door legs end in Success, so `TestShouldUsePortal`, `OnApproachingPortalObject` and the
lane lock passed.

That is why neither switch setting moved the copy. With root motion off (suite 11), the walk track carried it and the
hand-off wrote the anchor. With root motion on (suite 12), nothing carried it.

**Live check (this change).**
- The copy's door-leg line now ends with `paths [n: Type length; ...]`: what its door leg held at the start.
- The server's `route start leg=…` line ends with the same list for each leg.

Suite 13 confirms or rules out the reading. Expected: the copy shows `2: PortalPath 0.00; SimPath …`. The server's leg
1 shows three paths, with a portal or traversal path of real length.

**The fix this points to** is at the laid layer (RouteCtor seam), not per door. Lay the server's door as the engine
does, with the traversal path as its own typed path, so the copy's door leg holds the path it walks:
`InsertPortalSubPathAtIndex`, then the server's traversal as a `PortalTraversalPath` carrying the door's id and start
position, the way `DoPortal` types its lane path.

Either way the copy's follower then walks through the door at the server's pace:
- with more than two paths and no preferred lane, the engine re-lays the lane itself from the copy's own door;
- otherwise it walks the laid traversal.

Option 1 (root motion on for portal legs) can then stay or go: the door leg moves by walking.

## The fix: the copy lays the server's door paths (2026-12-06)

Main's direction: the copy's door leg carries the server's door paths, from the record.

**The record already has them.** `Rs` field 17 (`RoutePathsForStream`) sends each of the server's paths with:
- its type;
- the server's object id;
- `PortalStartPos`;
- its start and end.

The copy dropped all of that.
- `CopyRoutePath` merged a door's paths into one piece.
- `LaidLayer.Portal` asked the engine for its own insert, which came out as a zero-length anchor.

**Rule (RouteRecorder laid layer, the RouteCtor seam).** A door or stair is laid as each of the server's paths, in
order:
1. A one-path route is made for the same follower (`Route.Create(follower, ageGenderFlags)`).
2. The server's path goes in from its start to its end (`InsertCustomPathAtIndex`, with the server's type).
3. The path is typed with the door's local id and the server's `PortalStartPos` (`SetPathData`, as `DoPortal` types
   its lane path).
4. The route goes in after the paths laid so far (`InsertRouteSubPathsAtIndex`).

The walking path after the door starts at the server's door end. `ICopyRouteLayer.Portal` (one engine insert per door)
becomes `PortalPath` (one call per server door path). No per-door case and no tunable.

**What the copy's door leg then holds.** The same paths as the server's leg. On dj-booth that is the server's door
paths, walked 1.65 m and then 0.7 m in suite 12, followed by the walk on. The engine's door action walks them as it
walks the server's.

**Risk.**
- `DoPortal` lays its own lane crossing when a leg has more than two paths and the preferred lane was not free. It
  pops the leg's first three paths, and on a copy the third is the walk after the door.
- The server's legs show no such re-lay (paths 3 → 2 → 1, one leg per path), so the preferred lane was free there.
- On a copy it would cut the walk short at the lane's exit. The walk track and `Rx` still end the walk, and PR 418's
  path lists on both sides show it if it happens.

**Stairs** go through the same rule. A stair's climb comes from the climb lines, not from its path, so laying the
server's stair paths changes their geometry only. Suite 13's stairs-sit and walk scenarios check that.

**Option 1 stays.** A portal leg still runs on the copy's root motion with the window closed. The follower now moves
the copy by walking the laid door paths.

## The follower's place never becomes the copy's place: leg hand-offs from the record (2026-12-06)

### The fault (suite 12 sleep-bed, client 2, motion `095548-c2`)

The copy's route was laid as [walk 6.6 m, door, walk 6.72 m]. The server walked the same walk as four legs (Rs leg 0
to 3). The copy took each later leg as "walk goes on" and kept its own plan.

- **The copy's follower ran at its own pace.** Its first walking leg took 6.8 s (56.37 to 03.20). The server walked the
  same leg in 3.65 s (56.18 to 59.83), both in FastWalk.
- **The walk track ran at the server's pace.** It carried the copy's transform along the record, about 5 m past the
  door.
- **The door leg came 3.4 s late.** It ran for 0.05 s ("follower moved 0.00 m"). The door path's end write then put the
  copy on the door's end, 1133.96, 988.25: "placed off the walk track 5.42 m (copy leg 0, PortalRouteThroughAction)".
- **What followed:** the walk track gave up (5.51 m), the copy's own route failed, and a reconcile placement moved it
  2.69 m and turned it 105 deg.

These are two position writers again. The 12-04 decision says a copy's walk takes its place, facing and end from the
record, and its own route is only for legs. Here the copy's route decided when the copy reached the door.

### Where the native follower writes

From "The native read" above:

- **A walking leg's start does not move the copy.** Its start reads the object's own transform:
  `ICALL_Route_BeginFollowingRouteAnimationSpec`, then the steering start at TS3W 0x00956e60, which reads 0x00959000 and
  hands it to the follower at 0x00954240. The follower is re-seated at the walk track's place at every walking leg's
  start already.
- **The one place write is a portal path's end.** The follower applies the door path's start transform plus the
  traversal's displacement. Since PR 419, that start transform is the server's door entry (Rs field 17).
- **So the write is harmless when the door leg starts while the record is at the door.** The copy is then where the
  door path begins, and the write lands where the record goes on.

The fault is when the door leg starts. It is not the write itself, which the engine owns and we cannot skip.

### The rule

At a server leg's end that isn't the walk's end, the copy's walking leg hands off if the copy is still on the walking
path before a door (`WalkTrack.CopyLegHandsOff`). That end is PR 417's branch ("the server's leg ended here … a point of
the walk"), reached when the walk track has the copy on the server's recorded leg end at its moment.

The engine's own call ends the leg: **`RoutingComponent.KillRoute(true)`**.

1. `FollowRouteAction.Kill(KillType.Success, (StopMode)1)` runs, the same call the game uses for cars (`CarNpcManager`)
   and birds.
2. `PerformRoute` returns `ContinueAndPopPath`.
3. `RoutingComponent.DoRoute` pops the walked path and runs the door's action.
4. The door leg starts from where the walk track has the copy, which is the server's door entry at that moment.

The rule leaves two cases alone:

- **A copy already on a door, or past it.** Its route is ahead of the record, and the native traversal still runs with
  the window closed (option 1).
- **A leg end with no door next.** The copy's walking leg goes on.

**Seam:** RouteCtor, the copy's laid route. Its legs are sequenced by the record's leg boundaries, through the engine's
own leg-ending call. There is no repair after the jump, no placement, and no threshold.

### Telemetry and how to check (suite 13)

- **Telemetry:** the walk-track report counts `legHandOffs`. Each hand-off is noted: "the copy's walking leg hands off
  at the server's leg end (…, next path PortalPath)".
- **Expected in suite 13:**
  - sleep-bed, carry-paper and dj-booth: no "placed off the walk track" over 1 m at a door, and no "walk track gave up"
    after one;
  - each door leg's start within one walk-track step of the server's door leg start.

### Risk

- **The kill passes a stop mode to the steering adaptor.** A stop clip at the hand-off would show as a pause at the
  door. Option 1 has the window closed during the door leg, so it would show as a short hold, not a jump.
- **If the server's leg end comes before the copy's laid door,** for a door the copy's route doesn't have, the rule
  doesn't fire because no portal path is next.

## Door legs from the record (2026-12-06, suite 13, design pass and fix)

### What suite 13 shows (run 20261206-105604, main cb26e6ce, PRs 416 to 427)

With the server's door paths laid (PR 419) and leg hand-offs (PR 423), the copy's follower now walks its door legs
("follower walked the door"), but only part of the way (0.36 of 0.88 m, 0.37 of 1.16 m). The walk track is shut out
for each door leg (`NativePortalLeg`, option 1), so the copy's native follower moves and turns it. Every flag left at a
door is at a boundary between two owners of the copy's transform:

| Case | Boundary | What the copy did | The server |
|---|---|---|---|
| dj-booth, clients 1-3 (motion `110944`) | the traversal leg's end (`PortalTraversalAction`, EventStopped) | stepped 0.14 m back onto "ended at 1129.68,991.71", turned 150 deg, then 180 deg back in 51 ms | heading 20 to -5, no turn |
| burnt-floor, client 2 (`105649-c2`) | first door leg to second door leg | heading 111, 82, 95, 51 and a 5 cm back step: the "turn jitter" | 84, 54, 24, 20 |
| burnt-floor, client 3 (`105649-c3`) | the second door leg's end, back to the walk track | 63 deg in 33 ms, the record's facing after the traversal's | no turn |

No `Ob` write by a script is on the copy at any of these moments: the writer is the copy's native door leg (its
follower's end write and its steering), as before PR 419. Option 1 moved that writer from position to facing; it did not
remove it.

### The decision

The 12-04 decision says a copy's walk takes its place, facing and end from the record, and its own route is only for
legs. Doors are the one place that still breaks it. Five changes in a row (options 1 and 2 above, the server's door
paths, the leg-end rule, leg hand-offs) each moved the fault from one door boundary to another, because each kept the
copy's door legs native. The step-back answer is to stop giving the copy door legs at all.

**A door is part of the copy's walking leg.** The copy's laid route lays the server's door paths as walking points,
joined to the walks either side. The walk track then places and faces the copy through the door from `Rm` (which carries
the server's height and facing), with its window open and root motion off, as on any walking leg. There is no
portal-path end write, no leg boundary at the door, and no hand-off in either direction.

- **Seam:** RouteCtor, the copy's laid route (`CopyRoutePath.Build`, `DoorsAsWalks`). One rule by geometry: a portal
  whose server paths stay within `LevelMetres` (0.5 m) of its entry height is a door. A stair rises a whole level
  (about 2.8 m), keeps its portal paths, and its leg still runs natively with the climb lines (`NativePortalLeg`). No
  per-door case and no tunable.
- **The walk's end:** the copy's route no longer has a leg for each server leg, so "is this AtDestination the walk's
  end" is read from the record. Each leg's `Rs` field 17 lists the server's remaining paths, one leg per path
  (`CopyRoutePath.PathsLeft`). `RecordedEndEndsWalk` takes that count in place of the copy's route actions. Its rule is
  unchanged: AtDestination ends the walk on the server's last leg, Failed on any.

### What it leaves alone

- **The door object.** On the server the door's own open and close play on the door object from the Sim's door action.
  The copy's route no longer runs a door action, so the copy's game no longer opens its door by itself. The door's state
  has to come from the server's stream, as every other object's does.
  - Check in the next suite: the door object's machine lines (`A`/`S`/`E` on the door's id) in a door walk's
    `events.txt`.
  - If they are not streamed, the gap is in the SACS recorder's targets for a portal object, not in the walk.
- **Stairs.** These are unchanged. stairs-sit and the walk scenarios check them.
- **`HandOffCopyLeg` (PR 423) and the door-leg recorder.** They now fire only for stairs. They stay; nothing calls
  them for a door.

### Risks

- **The follower refuses or stalls on a walking path across a door's footprint.** The copy's position doesn't depend on
  it, since the walk track places the copy. A refusal would show as `refused-walk` (not laid), and a route failure as
  "walk end failed" before the server's end. Both are named in `events.txt`.
- **The leg animation through the door is the walk cycle.** That matches what the server's Sim shows through an open
  door, since doors are walked, not animated ("What moves a Sim through a door").

### How to check (next suite)

- burnt-floor, carry-paper and dj-booth: no `snap turn`, `turn jitter` or `teleport` flag at the door's time on any
  client, and no "door leg" line for a door (only for stairs).
- The copy's walk through a door is one "walk leg" with no `PortalRouteThroughAction`.
- Every walk still ends on the server's last leg ("recorded end"), not at a door entry.

## The last leg: the follower's arrival never becomes the copy's place (2026-12-06)

### The fault (suite 13 two-nap-refused, client 1, motion `121523`)

The walk was 0.43 m, laid with waypoints as one path, with the walk window open. The record first turned in place for
about 600 ms, then moved slowly.

- At 01:15:29.284 the copy's own route ended: "placed off the walk track: 0.25 m … (copy leg 0,
  FollowSubPathRouteAction)", then "walk end arrived" at 29.287.
- The record was still 0.22 m short of the end. One update later the walk track put the copy back on the record and
  walked the last 0.18 m over 450 ms.
- The same writer shows in `101936` / `101936-c2` (0.49 m).

So the last leg has the same fault as the door legs: the follower runs on its own clock, and on arrival the native side
places the Sim at the route's end. That write comes before the managed `EventAtDestination`, and no route option, start
flag or goal tolerance turns it off (the decompile pass in the shared notes).

### KillRoute(true) does not place the Sim

From the decompile:

- `RoutingComponent.KillRoute(true)` → `FollowRouteAction.Kill(Success, StopMode 1)`.
- `SteeringAdaptor.Kill` sets the route context's stop mode and success flag. On a running route it calls
  `RouteStop()` → `Route.Stop(stopMode)` → the native `Route_StopFollowingRoute(handle, stopMode)`.
- The native stop is given the stop mode (`kStop_Hard`) and nothing else. It isn't told success or cancel, so a success
  kill stops the follower exactly as a cancel does, and a cancelled walk leaves a Sim where it stands.
- `PathAdaptor.Kill` removes callbacks. `ScriptAdaptor.Kill` adds `RouteFailed` only on a failed kill.
  `SimScriptAdaptor.Kill` locks the route's slots on success. None of them writes a position.

### The rule (`WalkTrack.LastLegHandsOff`)

On the copy's last walking leg (one route action left, not a portal path) of the server's last leg (`Rs` legs left 1),
after each walk-track update:

- the copy's path left is its route's `GetDistanceRemaining()`;
- the record's path left is the record's path from the delayed point along the buffered points to the newest one
  (`WalkTrackBuffer.PathAfter`), plus the step to the server's end once `Re` has given it.

When the copy's path left is shorter, the follower is ahead and would arrive first. The leg then ends with
`KillRoute(true)`, once per walk, and the walk window places the rest from the record until it is played out (433). A
record still arriving only makes the record's path longer later, so it can delay the hand-off but never invent one.

Unchanged: a walk's held lines still wait for the server's walk end (`ReleaseRouteHold`), so an earlier route return
doesn't start the next stage early. The door hand-off (above) is unchanged.

**Seam:** RouteCtor, the copy's laid route, with the same engine call as the door hand-off. Two path lengths are
compared. There is no tunable, no threshold and no placement.

### Telemetry and how to check (next suite)

- **Telemetry:** the walk-track report counts `lastLegHandOffs`. Each hand-off is noted: "the copy's last leg hands off
  to the record (…): its route has x m left, the record y m".
- **Expected:** two-nap-refused shows no "placed off the walk track" with `FollowSubPathRouteAction` on a last leg, and
  no step flag at the walk's end on any client.
- **Risk:** the hard stop may play the stop clip at the hand-off. With root motion off, the window places the copy, so
  that would show as an early stop pose, not a jump.
