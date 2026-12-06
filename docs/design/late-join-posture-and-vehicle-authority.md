# Late-Join Posture Entry, Standing Idle Suppression, and Single-Seam Vehicle Authority

`2026-12-06` — W1 design note covering Suite 16 (`20261206-211216`) Tier 1 targets:
- **`late-join-bed` (`211734`)**: `1.10 m in 27 ms` (`mirror Pz`, `facing settle`, `replay`) after `GetOutOfBed`
- **`conv-save-stale` (`211245`)**: `e9a2077ed45629ff:2083806798` (`standing_idle`) entered again after `101 ms` (`replay`)
- **`two-lots-late-join` (`214625`)**: multi-lot join placement & cutover parity (`BoundaryReplay` + `DeliverJoinGatherAsync`)
- **Vehicle curb-stop + `TransformPlayout.cs:890` `stillUntil`** (`park-walk` `212132`, `two-lots-walk` `215711`, `two-lots-apart` `213547`)

Grounded in `Sims3Online-dev-docs` REA proofs `(c)`, `(e)`, `(f)` and `20261206-211216` motion traces.

---

## 1. Root Causes at the Engine Boundaries

### 1.1 Container Postures on Late Join (`late-join-bed` `211734`)
`BedPostureBase` performs **no `ISlots` parenting** (`BedPostureBase.cs:129, 142`). All displacement from the bed routing slot onto the mattress (~`0.94–1.10 m`) is root motion inside `BedRelax` (`d56dd95823681f24`) `GetIn` / `Get Out` clips.

In a late-join snapshot (`seq = 0`):
1. `BoundaryState.Lines` (`BoundaryState.cs:414-433`) emits `0|Z|<sim>` (`SACS_StopAllAnimationImpl`) and `0|Ob|<sim>|SetTransform:m|<current world transform>` (already on the mattress).
2. `PublishPostures` (`ServerHostMain.cs:8271`) previously only rang `Po|` on the live stream and did **not** store `Po|<sim>|...` in `BoundaryState`, so `0|Po|...` was absent from `BoundaryState.Lines`.
3. `SacsRecorder.SnapshotDriver` then emitted `BedRelax` history (`0|A`, `0|S`, `0|P`, `0|E|...|entryStateName`, `0|R|...|Relax`).
4. `ShouldEnterSeatedJoinStateForLine` (`ServerHostMain.cs:8345-8405`) only entered directly via `ISacsProxy.EnterState` for `ServerSimOnSeat` (`containmentSlot != 0`) or `sit_template`, so `BedRelax` executed `ISacsProxy.RequestState(..., "Relax")`, replaying `GetIn` root motion a second time starting from the mattress transform. `Walks.SettleMirror` masked the offset while `ServerSimOnObject` held, then `mirror Pz` snapped Pablo `1.10 m in 27 ms` once `GetOutOfBed` stood him up.

### 1.2 Repeated Historical `idle` Requests in Late-Join Replay (`conv-save-stale` `211245`)
On a standing Sim, `LoopIdle` repeatedly calls `RequestState("x", "standing_idle")` (`2083806798`) with `kRequestAllowRequestForCurrentState` (`0x100`). `Driver.Tail` in `SacsRecorder` retains up to `HistoryTail` (`64`) historical calls. During `rejoin:warm` (`conv-save-stale` `211245`), `SnapshotDriver` replayed multiple historical `0|R|<idle>|x|2083806798|...` lines across consecutive batches (`10:13:04.343` and `10:13:04.441`), forcing SACS to enter `2083806798` again `101 ms` later.

### 1.3 Multi-Lot Join Placement & Cutover Guard (`two-lots-late-join` `214625`)
1. `BoundaryReplay.Replay` moves a Sim via `IObjects.SetTransform` / `IObjects.SetPosition`, which updates native `TransformComponent` (`0x11e9158`) and managed `LotCurrent` (via world event 17), but does **not** call `IWorld.LotSetDetailPriority` (`0x388600`) or `Autonomy.SetIsHighAutonomyLOD(true)` (Sims are skipped by native `ReassignObjectLotFromPosition`). `ReplayStreamPosture` only promoted LOD when `!GetCachedHighLODValue` and a `Po|` line ran.
2. In `AuthoritativeSession.DeliverJoinGatherAsync` (`AuthoritativeSession.cs:1495-1496`), hitting `JoinGatherLimit` while `history.MaxCursor > _presentationSeq` (`catchingUp`) executed `history = null;` and dropped the entire `BoundaryState` (`0|Z|`, `0|Ob|SetTransform:m`, `0|Po|`, `0|En|`, `0|Wl|`, `0|Iv|`) along with driver history.

### 1.4 Vehicle Curb-Stop Overwrite & `stillUntil` Window (`park-walk`, `two-lots-walk`, `two-lots-apart`)
1. **`TransformPlayout.cs:890` (`stillUntil` bug):** `TransformPlayout.Update` computed `stillUntil` only from `track.Queue[0]`. When multiple contiguous queued poses share the same position (`SamePlace`), `ShownAtOwnPace` stopped accelerating at `track.Queue[0].ArrivedMs` instead of the end of the contiguous still span. Additionally, when `!track.Playing` became `true` after a client frame stall while `track.ShownMs == 0L`, `PlayoutClock.Shown` jumped `ShownMs` straight to `now - hold` in one update instead of starting from `track.FromMs`.
2. **Dual curb-stop transform writers (`IObjects` `Ob|SetTransform:m` vs `Ve` `Vehicles.Tick`):**
   - `TransformPlayout.EndVehicleRoute` (`TransformPlayout.cs:322-345`) flushed every queued pose at once (even poses stamped after `Ve`) and deleted `sTracks[obj.Value]`.
   - `Vehicles.Replay` (`Vehicles.cs:328`) immediately ran `Vehicles.Tick()`, where `PlayoutOwnsVehicle` (`OwnsObject`) returned `false` because `sTracks` had just been removed—causing `Vehicles.Tick()` to overwrite the vehicle's 4x4 `SetTransform:m` pose with `Ve`'s position-only `vehicle.SetPosition(...)`.
3. **`RoutedObjectPoseCapture` cross-route duplication:** `RoutedObjectPoseCapture` only deduplicated within one `Entry` (`owner != entry.Owner || pose != entry.Last`), not across consecutive route lifetimes for the same owner without an intervening `Clear()`.

---

## 2. Seam-Level Design

1. **`BoundaryState` + `ISacsProxy` Posture & Idle Snapshot Entry (`BoundaryState.cs`, `ServerHostMain.cs`):**
   - Remember each Sim's latest `Po|<sim>|...` line in `BoundaryState.Remember("Po|" + id, line, true)` inside `PublishPostures`, so `BoundaryState.Lines` delivers `0|Po|<sim>|...` right after `0|Z|` and `0|Ob|SetTransform:m`—before any driver history (`0|A`/`0|R`) replays.
   - In `ServerHostMain.ShouldEnterSeatedJoinStateForLine`, extend direct `ISacsProxy.EnterState` entry to any non-bridged `seq = 0` container posture history request (`postureKnownForJoin && ServerSimInContainerPosture(localActorId) && postureDriver == serverDriver && !isExitOrEnterState`, also treating `ExitStanding` as an exit state that stays on `RequestState`), eliminating double root-motion shifts across beds, tubs, sofas, and chairs without altering `CopyReconcile.ShouldEnterSeatedJoinState` contracts.
   - In `ApplyReplayBatchBody`, suppress redundant `seq = 0` non-bridged `R` lines on the `idle` machine (`ResourceUtils.HashString64("idle")`) when `sReplayStates` is already at `(actorHash, stateHash)`, preventing historical `LoopIdle` `0x100` repeats across paged batches from re-entering `standing_idle` `101 ms` apart.
2. **Multi-Lot `IWorld` + `IObjects` Promotion & Join Cutover (`ServerHostMain.cs`, `DedicatedServer/`):**
   - When `BoundaryReplay.Replay` places a `Sim` (`kind == "Ob"` placement), immediately invoke `PromoteSimAndLotDetail(sim, sim.Position)` so `World.LotSetDetailPriority` and `Autonomy.SetIsHighAutonomyLOD(true)` apply atomically with `IObjects` placement.
   - In `AuthoritativeSession.DeliverJoinGatherAsync`, if `catchingUp` expires `JoinGatherLimit`, retain `BoundaryState` (non-driver) lines from `history` via `PresentationHistory.BoundarySnapshotOnly()` instead of discarding all `0|Z|`/`0|Ob|`/`0|Po|`/`0|Cv|`/`0|En|`/`0|Wl|`/`0|Iv|` state.
3. **Single-Seam `IObjects` Vehicle Authority & `stillUntil` Fix (`TransformPlayout.cs`, `Presentation/Vehicles.cs`, `RoutedObjectPoseCapture.cs`):**
   - Extend `TransformPlayout.cs:890` `stillUntil` across all contiguous `SamePlace(track.From, track.Queue[qi].Transform)` poses in `track.Queue`, and initialize `track.ShownMs = track.FromMs` when a track begins playing (`!track.Playing -> true`) so a pre-play stall never jumps `ShownMs` to `now - hold` on frame 1.
   - Make `IObjects` (`Ob|SetTransform:m`) authoritative at curb stop:
     - In `TransformPlayout.EndVehicleRoute`, flush only poses up to `sDelayed ? sLineArrivedMs : long.MaxValue` (`FinishThrough`) and record the vehicle in `sPlayoutDrivenVehicles` (cleared on `SessionOwner.Drop`, when `AfterDirectPlacement` runs, or when a new non-playout state resets it).
     - Expose `VehiclePlayoutBridge.IsPlayoutDriven(ulong localObjectId)` (`OwnsObject || sPlayoutDrivenVehicles.ContainsKey(...)`) and use it in `Vehicles.Tick()` so `Ve` never overwrites a vehicle whose transform is driven by `IObjects` `Ob|SetTransform:m`.
   - In `RoutedObjectPoseCapture`, track `mLastByOwner` (cleared on `Clear()`) so consecutive route legs for the same owner at an identical pose do not emit duplicate `Ob|SetTransform:m` lines.


## 3. Follow-Up Snapshot & Reset Boundary Hardening (`2026-12-07`)

1. **`BoundaryState` `0|Ob|...|SetTransform:m` exclusion from `TransformPlayout`:**
   - `LineDelay.Arrive` sends every `Ob|SetTransform:m` through `TransformPlayout.TakeOnArrival` without checking `seq == "0"`.
   - When `TakeCore` took `0|Ob|<sim>|SetTransform:m`, it extracted it out of the join snapshot ahead of `0|Z|` and held it `HoldMs` (`200 ms`), bypassing `ServerHostMain.PromoteSimAndLotDetail` and `TransformGuard.AfterLine`, and marking stationary parked vehicles `sPlayoutDriven`.
   - `TransformPlayout.TakeCore` now barriers and returns `false` on `f[0] == "0"` so late-join snapshots apply atomically at the `IObjects` / `IWorld` boundary.
2. **`scenarios.py` bounded post-place spot settle loop (`three-park-meet` `RESET-FAILED`):**
   - Settling one busy/drifted Sim (`Jennifer`) left other placed Sims (`Iliana`) un-rechecked if they picked up autonomous socials (`SocialInteractionB`) during `settle`/`place`. `reset` now re-checks all `spots` in a 3-pass bounded loop until clean.
3. **Remaining multi-client `~1.8 s` vehicle freeze finding (`000519`, `014102`, `233929`):**
   - Archived `client2.log` (`000519` at `13:05:38.923..40.724Z`) proves `SimLinkClientShadowSession` (`mode=ring`, `full_fallback=0`, `p99=50.875 ms`) delivered valid moving `Ob|SetTransform:m` + `Ck` every `33 ms` throughout the freeze, and `014102` froze two separate vehicles synchronously on both clients for `1768-1864 ms` while SACS `AnimationDone` and `MotionWatch` ran normally without frame stalls before jumping `+1.8 s` (`CatchUpMostMs = 1500` / `MaxQueue = 48`). Live mod-side `TransformPlayout.Report()` instrumentation is pending user resume of `TS3W.exe` runs.
