# WalkTrack Own-Pace Playout, Copy-Route Stop/Handoff, and Client Replay Cost (2026-12-06)

Addresses Suite 16 (`20261206-211216`) Tier 1 failures in `sleep-bed` (`212445`, `212445-c3`), `stairs-sit` (`212601`), and client frame stalls (`walks.mirror`, `drain.lines.P`).

## Observed Root Causes

1. **`WalkTrack` post-stall catch-up (`sleep-bed` `212445` / `212445-c3`):**
   - `Walks.TrackUpdate` passed raw `DateTime.UtcNow` into `WalkTrack.Decide`, which sampled `WalkTrackBuffer.At(nowMs - DelayOf(delayMs))`.
   - After a `553 ms` (client 1) or `411 ms` (client 3) frame stall, TS3's simulator drained up to `ticks 10` in rapid succession. The target jumped across the entire stall on the first tick, and `Decide` sprinted at `DefaultMaxStep = 0.18 m/tick` (`2.39–2.40 m/s` vs server `1.71–1.73 m/s`, `1.38x–1.40x`).

2. **`stairs-sit` (`212601`) failure chain:**
   - **Frame starvation + fixed per-tick step cap:** `walks.mirror` burned `25.7 s` (`95–251 ms/frame`), starving `TrackTask` to `11 samples/s` (`ticks 2` frames). Meanwhile Jennifer ran at `5.04 m/s`, but `WalkTrack.Decide` capped each tick at `0.18 m` regardless of `dt`, falling `3.00 m` behind and hitting `GiveUp` (`212601:594`, `748`), followed by `mirror Pz` / `facing settle` slides up the stairs.
   - **Premature last-leg hand-off (`HandOffLastLeg`):** At `10:26:10.771`, `route.GetDistanceRemaining()` was `6.83 m` vs polyline `PathAfter` `6.85 m`. `LastLegHandsOff` fired `6.83 m` from the goal and called `KillRoute(true)`, leaving `sim.IsRouting == false` (`walking=0`) for the remaining `4.89 m` (`5` client-only slide/teleport events).
   - **Raw `Route.Stop(kStop_Hard)` -> `RouteFailed=4`:** At `10:26:57.718`, `StopClientRoute` called `entry.Current.Stop(StopMode.kStop_Hard)` directly instead of `RoutingComponent.KillRoute(false)`. Native `EventStopped(Cancelled)` left `mKillType == None`, so `SteeringAdaptor.HandleRouteEvent` killed the route with `RouteFail`, adding `ExitReason.RouteFailed=4`, holding 23 sit lines (`RecoveryRunnerReturned`), and leaving client 1 at `! pos` / `! facing`.

3. **Client frame stalls (`walks.mirror` and `SacsRecorder` replay self-recording):**
   - `Walks.SettleMirror()` polled all `42–52` copies in `sMirrorTargets` on every due pass, running `Slots.GetParentId` twice (the second inside `Vehicles.EscapeStrandedForSim`, which is dead code whenever `RootPlacementAllowed` just proved no parent exists), `sim.IsRouting` twice, `sim.Position`, and `sim.ForwardVector` for idle settled copies.
   - `SacsRecorder` had `Replaying == true` on clients (`!RingEnabled`), yet `SetParam` (all 4 overloads) and `Remember` still allocated `"P|..."` / `"0|P|..."` strings, called `Split('|')`, ran `KeepGap` tail evictions, and inserted into `sParams` for replayed server lines.

## Boundary-First Fix Design

1. **Shared stream-clock pacing in `WalkTrack` + `PlayoutClock` (`PlayoutClock.cs`, `Presentation/WalkTrack.cs`, `Presentation/Walks.cs`):**
   - Give each `WalkTrackBuffer` a stateful `ShownMs` cursor advanced by `WalkTrackBuffer.AdvanceShown(nowMs, delayMs, dtMs, rate, serverEnded)` through `PlayoutClock.ShownAtOwnPace` and `PlayoutClock.Dt`:
     - `dtMs` is clamped to `PlayoutClock.DtClampMs` (`100 ms`).
     - While moving (`StillUntil(shownMs) == 0`), `shownMs` advances at `1.0x` real time; lag is absorbed only across stationary `Rm` spans (`StillUntil`) or post-`Re` hold (`serverEnded`) at `playout.catchup-rate`.
     - While `!serverEnded`, `shownMs` never advances past `NewestMs` (matching `TransformPlayout`'s dry-queue rule so delayed `Rm` batches play smoothly instead of skipping).
   - Add `WalkTrack.DecideAt(..., dtMs)` using `StepLimitForDt(maxStep, dtMs)` so `100 ms` frame steps during `5 m/s` `Run` legs advance proportionally (`<= 5.4 m/s`, under the `6.0 m/s` teleport ceiling) without falling `3.00 m` behind into `GiveUp`, while keeping `33 ms` ticks at `DefaultMaxStep` (`0.18 m`).
   - Drive `TrackStep`, `WindowStep`, `StandStep`, `PlaceHeight`, `NextRecordFacing`, `TrackRecordedEnd`, `HandOffLastLeg`, and `TrackDrain` from the same `shownAt` cursor.

2. **Copy-route handoff and clean stop (`Presentation/WalkTrack.cs`, `Presentation/Walks.cs`):**
   - Gate `WalkTrack.LastLegHandsOff` on `copyPathLeft <= WalkTrack.StandMetres` (`0.5f`) so the copy's route only hands off near native arrival, never `6.8 m` early.
   - In `Walks.StopClientRoute`, when `mode == StopMode.kStop_Hard` and `FollowedLeg(sim) != null`, call `sim.RoutingComponent.KillRoute(false)` (`KillType.Cancel`, `ActionResult.Terminate`) instead of raw `entry.Current.Stop(StopMode.kStop_Hard)`, eliminating `ExitReason.RouteFailed=4`.

3. **Eliminate replay self-recording at `ISacsProxy` (`SacsRecorder.cs`):**
   - When `Replaying && !RingEnabled`, bypass `HoldOwn`, `Remember`, `NoteParam`, `Ring`, and string formatting in `SetParam` (all 4 overloads), `SetActor`, `RecordState`, `AcquireDriver`, `Interrupt`, `Pause`, and `Continue`, forwarding directly to `mInner` while keeping `sDrivers`, `Actors`, `IdleGate`/`IdleNote`, and `MotionWatch` intact.

4. **Dirty-set `SettleMirror` (`Presentation/Walks.cs`):**
   - Maintain `sMirrorPending` for unsettled/moving/fenced/dismounting/owed copies and drop idle settled copies out of per-pass polling, paired with a 1-copy/pass round-robin background sweep over `sMirrorTargets` to catch any out-of-band `JoinResetUtc` or orphan route.
   - Remove the redundant `Vehicles.EscapeStrandedForSim` call after `RootPlacementAllowed` (`!Slots.GetParentId(sim.ObjectId).IsValid` already proved) and cache `sim.IsRouting` once per copy per pass.

5. **Out-of-scope companion items (to report to `@coordinator`):**
   - `ServerHostMain.cs` (`IsEventQueueValid` per-batch cache at `:16980`, O(1) `sReplaySetup` param map at `:17197`) and `LineDelay.cs` (`WorkBudget.On` / `UpdateApplyMs`) are outside this worker's file ownership and remain untouched here.


## Run #2 (`20261206-233036`) Follow-Up: StartWalk Continuity, Posture Clip Root-Motion Unlock, and Prop/Snapshot Storms

Three remaining root causes isolated in Run #2 (`sleep-bed` `234237`, `stairs-sit` `234356`, `two-lots-apart` `235026`, `fridge-snack` `233213`):

1. **`StartWalk` continuity after slow frames (`stairs-sit` `234356`, `1.79x` pace at `12:44:44–45`):**
   - When `mShownMs` trails `nowMs - delay` after a slow frame, `WalkTrackBuffer.StartWalk` tested continuity only against `At(nowMs - delay)` and `Newest`. Because the copy at `At(mShownMs)` was `> ContinuityMetres` behind `nowMs - delay`, `StartWalk` called `Clear()` (resetting `mShownMs = 0L`) and re-seeded at `nowMs`, causing the next `AdvanceShown` to jump straight to `nowMs - delay` (`+400 ms` -> `1.79x` sprint).
   - **Fix (`WalkTrack.cs`):** Also test `At(mShownMs)` as a continuity candidate whenever `mShownMs != 0L` so mid-walk legs continuing from the copy's live playout cursor preserve the buffer and `mShownMs` at `1x` own pace.

2. **`WindowYieldsToClip` root-motion lock on non-idle posture clips (`stairs-sit` `234356` c1 `! pos` / `! facing`):**
   - `OpenWindow` keeps `RootMotion` disabled (`SwitchRootMotion(id, true)`). On client 1, `sit_template:Enter_N` (`5c500c0de441695c:1630450194`) replayed at `12:44:55.473` and entered native SACS (`StateEntered` at `55.870`) while `TrackWindow` remained open because `WindowYieldsToClip` waited for `movedBy >= DeadZone || turnedBy >= ClipTurnDegrees`, which cannot trigger while `RootMotion` is disabled. `WindowStep` also called `SetForward` at `55.889` mid-clip and only closed `~400 ms` later (`played out`), chopping `Enter_N`'s `180°` root-motion turn to `+131°` along `-4°`.
   - **Fix (`ISacsProxy` + `WalkTrack`):** Track non-idle interaction animations separately from `SacsRecorder.IdleMachine` / `FacialIdleMachine` in `ServerHostMain.NoteStreamAnimated` (`StreamPostureClipUtc`), and yield/close `TrackWindow` immediately in `WalkTrack.WindowYieldsToClip` when a non-idle interaction clip plays while `!routing`. Standing `idle` clips continue to wait for actual root motion (`movedBy` / `turnedBy`) per `docs/design/copy-walk-end-facing.md`.

3. **Unchanged `H`/`Pl`/`Iv` broadcast storms and redundant `World.ObjectSetHiddenFlags` (`PollPropVisibility` / `ReplayProp`):**
   - `action == "snapshot"` sets global `sStateResendWanted = true`, re-dumping all watched props (`H|`, `Pl|`) and inventories (`Iv|`) onto the shared `SacsRecorder.RingLine` broadcast stream for already-live clients (`70–84 ms` each in `drain.lines.H`/`Pl`/`Iv`, pushing client frames to `202–808 ms` and causing `PlayoutClock.DtClampMs` `0.54x–0.76x` slow-pace windows). On clients, `ReplayProp("H")` also called `World.ObjectSetHiddenFlags` unconditionally even when flags already matched (`Wd ObjectSetHiddenFlags:u/0`).
   - **Fix (`IWorld` + `BoundaryState`):** Guard `ReplayProp("H")` with `World.ObjectGetHiddenFlags(obj) != flags`; remember `H|` and `Pl|` changes into `BoundaryState` (`BoundaryState.Lines` already sends `H|`, `Pl|`, and `InventorySnapshotLines` directly to joiners via `SnapshotBoundaryFrozen`) and emit `H|`, `Pl|`, `Iv|` onto `SacsRecorder.RingLine` only on state changes rather than rebroadcasting full tables to already-connected clients.
