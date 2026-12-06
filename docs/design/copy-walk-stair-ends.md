# Copy walks that stop at a staircase (2026-12-06, design note, walking)

## What the suite showed

Suite 8 stairs-sit (run 20261206-035458). After the car, Jennifer walks to a seat on an upper floor. The motion
folders are `.omo/run/motion/043021` (client 1) and `043021-c2` (client 2).

- **Client 1, two walks ended early:**
  - walk A (17:30:51 → 56.8) ended after `EventStopped` with 35 m left;
  - walk B (17:30:58.9 → 31:03.7) ended after `EventStopped` with 26 m left.

  Both logged `walk end failed -5652485 … exit before -5652481/-5652485, plan Succeeded`. About a second later the
  copy showed 1.5 to 2.5 m jumps.
- **Client 2** laid the same route from the same `Rs` and climbed both staircases. It failed twice later with
  `RouteFailed` (17:31:12, 17:31:22), after a door's traversal.

## What it is not

- **Not a new `Rs` re-laying the walk.** A new server leg in the middle of a copy walk only advances the leg count in
  the walk's `NextLeg` branch (Walks.cs, about lines 3038 to 3087). The copy keeps its own laid plan, and walk B ran
  3.6 s through a door with a traversal on that plan.
- **Not the laid path.** Client 2 walked the identical laid route (from `Rs` leg 4, 13 paths) through both stairs.

## What it is: the copy's own exit reasons cancel the engine's stair action

- **Where both early ends happen:** at the two door pieces with no traversal piece after them. These are the
  staircases: the next walking piece starts 0.75 m and then 3 m higher.
- **The engine's stair action** (`PortalAnimateThroughAction.DoPortal`, through the route's script adaptor) sets the
  route's exit-reason interrupt to `CancelExternal` while it plays, then resets it.
- **The copy walk** clears the route's interrupt mask at its start (`route.ExitReasonsInterrupt = 0`, Walks.cs about
  line 3335). The reason, from cold-test-084: exit reasons the client sets on its copy (its queue mirror, input
  capture) must not abort a walk the server drives. The stair action re-arms the mask for its own duration, so for
  that stretch the copy's flags count again.
- **Client 1's copy** already carried `ExitReason.Default` (-5652481, every reason) before walk A. That includes all
  of `CancelExternal`, so the stair action cancelled at once and the route failed: -5652485 is Default without
  `RouteFailed`, which the route start removes.
- **Client 2's copy** carried only `RouteFailed`, which isn't in `CancelExternal`, so its stairs played.
- **Walk C on client 1 arrived.** It was laid from a later leg, past the staircase, so no stair action ran in it.
  This is the subagent's reading of the `Rs` sequence; I did not check it line by line.

So the cold-test-084 decision (the server drives a copy's walk; the client's own exit reasons don't stop it) is
applied only to the route's top-level mask. It is not applied to the engine actions inside the route that set their
own interrupt mask. The stair action is one of them; the bit-for-bit check is in the next section.

## Where the flags come from: open

Something on client 1 left `Default` on the copy before walk A. The walk just before it was the car ride, which ended
with the car's get-out. I did not find the writer.
- `AddExitReason` has about 1,800 call sites in the engine, and nothing in the mod writes a Sim's exit reasons.
- Before choosing a seam, the next suite should record each change to a copy's exit reasons, with its caller. A probe
  or the motion watch can read `Sim.ExitReason` at each walk start (the "exit before" word already does) and at each
  vehicle and posture line.

## Options (for decision; no code in this note)

1. **The source seam, preferred if the writer is a replay path.** If the car's get-out on a copy (the vehicle
   replay, an `ISacsProxy` state line) or the queue mirror's cancel leaves `Default`, then the line that applies it
   should not leave exit reasons on a copy. That is one change at the recorder or replay seam that wrote them.
2. **The copy walk's start: a server-driven walk starts with the copy's exit reasons cleared.** This extends the
   cold-test-084 decision from the route's mask to the Sim's flags.
   - It is one place: the walk setup, beside the mask.
   - It holds for every nested engine action, including stairs, elevators and pools.
   - Risk: it also drops a reason the presentation set on purpose. None is known: a copy's interactions are the
     server's, and the copy walk already ignores the mask.
   - This works around a flag whose writer is unknown, so it should land only together with the recording from the
     section above, which names the writer.
3. **Not:** special-casing `PortalAnimateThroughAction`, or a stair-specific snap. Both are per-call-site patches.

## The writer: the save (suite 13, 2026-12-06; option 1 built)

Suite 13 stairs-sit (run 20261206-105604, motion `113442` and `113442-c2`) ran with the exit-reason watch (PR 420).

- **Client 1 failed at both staircases again.** Its walks from 00:35:08 ended `walk end failed -5652485 … exit before
  -5652485` at 35:13.985, 35:21.121 and 35:22.375, each at a stair leg ("stairs leg" / "stairs climb begins" at 35:13.98
  and 35:23.12). Client 2's copy carried no `Default` and climbed.
- **The watch logged no write of `Default` on the copy**: only the route's own `RouteFailed` add and remove. The three
  writers (`AddExitReason`, `RemoveExitReason`, `ClearExitReasons`) are the only ones in the game. So the copy had it
  before the watch began.
- **The walk-end notes across the suite date it.** Client 1's copy of Jennifer had `None` at 00:13 (motion `111352`)
  and `-5652481` at 00:25 (`112554`), and kept it to the end of the suite.
- **In between, client 1 rejoined.** Its bridge client started at 00:20:49 and loaded the server's world at about 00:21:31
  (`world_requested`; the server's `WorldFileChunk` send ended 00:21:41). At 00:20:00.108 the server's Jennifer had
  `AddExitReason(Default)` from the phone's `BrowseTheWeb.BrowseTheWebLoop` (it ends the browse after its page count),
  and queued no interaction until after the save, so nothing cleared it.
- **`Sim.mExitReason` is saved** (no `Persistable(false)`). The save carries no interaction. The game clears a Sim's
  reasons when its next interaction starts (`InteractionQueue.ProcessOneInteraction`, the server's "exit clear" notes).
  A copy never starts one, so a loaded copy keeps the server's reasons for the whole session. The same holds for
  client 2's `Finished` (00:13, `111352-c2`).

So the source is a replay path, as option 1 asks: the world the server sends a joining client.

**The change.** Once per world, in client role, the client drops the exit reasons its Sims loaded with
(`ServerHostMain.DropLoadedExitReasons`, gated by `SavedExitReasons.Due`):

- It runs in the pump's policy step, beside the client's Story Progression policy, so it waits for both the client role
  and the world. Every world load arms it again.
- It clears each Sim through the game's own `ClearExitReasons`, which is what the game would do at the Sim's next
  interaction. The route's interrupt mask and the copy walk are unchanged.
- The server keeps its Sims' reasons: its queues clear them.
- `DIAG` (method-swap status) counts the copies cleared: `savedExitDropped=N`.

Option 2 is not needed for this case. A reason the client sets on a copy later in the session is still the game's own
and still counts at a stair. The watch names its writer if one shows up.

**Client 1's 10 client-only events, by cause:**

- 1 pace (35:10, 0.73x): the client's frames slowed (one took 369 ms) and the walk track placed nothing for 382 ms. Not
  a writer.
- 1 turn jitter (35:13) and 1 movement jitter (35:14): at the first failed walk end (35:13.985), the copy stopped at
  the stair leg and the next walk was laid from there.
- 7 slides of 0.25 to 0.63 m (35:23 to 35:27, standing idle `e9a2077ed45629ff:2689084685`): the copy stood after the
  third failed walk (35:22.375) while the server's Sim climbed. The server's own samples show its stair stutter at the
  same time.

So 9 of the 10 follow from the stair cancels.

**How to check:** in the next stairs-sit after any rejoin, the walk-end notes show `exit before None` (or
`RouteFailed`), there is no `walk end failed` at a stair leg, and `savedExitDropped` is non-zero on a client that
loaded a world while a server Sim carried reasons.

## The other faults in the same run (separate notes and PRs)

- **Door flicker:**
  - What happens: right after each door action ends, the copy goes back to the door's entry point for one sample
    (about 24 ms), then forward again, 1.5 to 2.5 m each way. This is client 1 at 17:31:01.1, 12.0, 15.5 and 19.2.
  - What it isn't: the walk track's positions stay continuous, so it is a native placement at the start of the next
    walking sub-path, where the door path's end meets the laid walking piece (`CopyRoutePath.Build` starts that
    piece at the door path's exit).
  - What's needed: a look at the door insert (`RouteRecorder.LaidLayer.Portal`) and the next piece's first point.
- **Client 2's `RouteFailed` after a door traversal** (`data 2`, 17:31:12): not explained yet.
- **After walk A on client 1:** the walk track and the mirror's `Pz` took turns writing the copy's position
  (0.36 to 0.65 m steps while not walking). This is the stand-after-failed-walk case. Once the stairs no longer fail,
  it should go away; if not, it gets its own note.

## How to check

- The next stairs-sit run, with option 1 or 2:
  - no `walk end failed` at a staircase on any client;
  - the "exit before" word at each walk start, logged by the recording;
  - the stair legs climbed in one walk.
- The recording first: the run that names the writer decides between options 1 and 2.
