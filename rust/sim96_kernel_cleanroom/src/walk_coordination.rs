#![forbid(unsafe_code)]
//! Clean-room multi-Sim walk coordination and doorway / portal lane reservation.
//!
//! Coordinates concurrent `RoutePlan` executions across multiple Sims on an
//! authoritative [`SlotReservationStore`] (`KernelSlots`) without native `TS3W.exe`:
//! - Entering a doorway (`LegKind::Through`) atomically reserves the portal's
//!   entry and exit lane slots on `ObjectGuid(door_guid)`.
//! - Any conflicting reservation (another Sim currently crossing the same door
//!   in either direction, or an explicit `RouteSlotClaim` on the portal) causes
//!   a deterministic yield (`WalkYielded`) instead of overlapping traversal.
//! - Exiting the doorway (`LegKind::Exit`) releases the portal lane slots so
//!   queued Sims advance on subsequent ticks.
//! - Canceling or re-routing a walk immediately releases any held portal slots.

use std::collections::{BTreeMap, VecDeque};

use crate::kernel_iface::{LockingPolicy, SlotIndex, SlotReservation, SlotReservationStore};
use crate::live_navigation::PinnedPlan;
use crate::routing_astar::{LegKind, RouteLeg};
use crate::{KernelError, ObjectGuid, SimId};

/// A portal lane conflict that caused a Sim to yield at a doorway.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct PortalConflict {
    pub sim: SimId,
    pub blocker: SimId,
    pub door_guid: u64,
    pub slot: SlotIndex,
    pub tick: u64,
}

/// Deterministic event emitted while stepping coordinated multi-Sim walks.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum WalkStepEvent {
    PortalReserved {
        sim: SimId,
        door_guid: u64,
        slots: Vec<SlotIndex>,
        generation: u32,
        tick: u64,
    },
    PortalReleased {
        sim: SimId,
        door_guid: u64,
        slots: Vec<SlotIndex>,
        tick: u64,
    },
    WalkYielded {
        sim: SimId,
        blocker: SimId,
        door_guid: u64,
        slot: SlotIndex,
        leg_index: usize,
        tick: u64,
    },
    WalkLegAdvanced {
        sim: SimId,
        corr: u64,
        leg_index: usize,
        kind: LegKind,
        cell_id: u32,
        xyz_mm: [i32; 3],
        tick: u64,
    },
    WalkCompleted {
        sim: SimId,
        corr: u64,
        goal_cell: u32,
        xyz_mm: [i32; 3],
        tick: u64,
        yields: u32,
    },
    WalkCancelled {
        sim: SimId,
        corr: u64,
        tick: u64,
    },
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct HeldPortal {
    door_guid: u64,
    reservations: Vec<SlotReservation>,
}

/// In-flight authoritative walk state for one Sim.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ActiveSimWalk {
    pub sim: SimId,
    pub actor_sim_id: u64,
    pub corr: u64,
    pub enqueue_seq: u64,
    pub start_cell: u32,
    pub goal_cell: u32,
    pub goal_xyz_mm: [i32; 3],
    pub goal_identity: (u64, u64, i16),
    pub legs: Vec<RouteLeg>,
    pub next_leg: usize,
    pub current_xyz_mm: [i32; 3],
    portal_queue: VecDeque<(u64, (u32, u32))>,
    held_portal: Option<HeldPortal>,
    pub blocked_by: Option<PortalConflict>,
    pub yield_count: u32,
}

impl ActiveSimWalk {
    #[must_use]
    pub fn held_door_guid(&self) -> Option<u64> {
        self.held_portal.as_ref().map(|h| h.door_guid)
    }
}

/// Authoritative multi-Sim walk coordinator backed by [`SlotReservationStore`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WalkCoordinator {
    active: BTreeMap<SimId, ActiveSimWalk>,
    next_enqueue_seq: u64,
    next_slot_gen: u32,
}

impl Default for WalkCoordinator {
    fn default() -> Self {
        Self {
            active: BTreeMap::new(),
            next_enqueue_seq: 1,
            next_slot_gen: 1,
        }
    }
}

impl WalkCoordinator {
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.active.is_empty()
    }

    #[must_use]
    pub fn active_count(&self) -> usize {
        self.active.len()
    }

    #[must_use]
    pub fn active_walk(&self, sim: SimId) -> Option<&ActiveSimWalk> {
        self.active.get(&sim)
    }

    #[must_use]
    pub fn active_sims(&self) -> Vec<SimId> {
        self.active.keys().copied().collect()
    }

    #[must_use]
    pub fn sim_position_mm(&self, sim: SimId) -> Option<[i32; 3]> {
        self.active.get(&sim).map(|w| w.current_xyz_mm)
    }

    #[must_use]
    pub fn is_yielding(&self, sim: SimId) -> Option<PortalConflict> {
        self.active.get(&sim).and_then(|w| w.blocked_by)
    }

    /// Register a validated [`PinnedPlan`] for progressive coordinated execution.
    /// Any existing in-flight walk for `sim` is cancelled first so held portal
    /// lanes are released cleanly.
    pub fn start_walk(
        &mut self,
        pinned: &PinnedPlan,
        current_xyz_mm: [i32; 3],
        slots: &mut impl SlotReservationStore,
        tick: u64,
    ) -> Result<Vec<WalkStepEvent>, KernelError> {
        let mut events = Vec::new();
        let req = pinned.request();
        let plan = pinned.plan();
        if let Some(cancelled) = self.cancel_walk(req.kernel_sim, slots, tick) {
            events.extend(cancelled);
        }

        let snapshot = pinned.snapshot();
        let mut portal_queue = VecDeque::with_capacity(plan.door_crossings.len());
        for edge in &plan.door_crossings {
            let pair = snapshot
                .portal_slots_for_edge(edge)
                .ok_or(KernelError::NavFormatUnsupported)?;
            portal_queue.push_back((edge.door_guid, pair));
        }

        let legs = snapshot.graph().boundary_legs(plan);
        let enqueue_seq = self.next_enqueue_seq;
        self.next_enqueue_seq = self
            .next_enqueue_seq
            .checked_add(1)
            .ok_or(KernelError::SlotRetired)?;

        self.active.insert(
            req.kernel_sim,
            ActiveSimWalk {
                sim: req.kernel_sim,
                actor_sim_id: req.actor_sim_id,
                corr: req.corr,
                enqueue_seq,
                start_cell: plan.start_cell,
                goal_cell: plan.goal_cell,
                goal_xyz_mm: req.goal_xyz_mm,
                goal_identity: req.goal_identity,
                legs,
                next_leg: 0,
                current_xyz_mm,
                portal_queue,
                held_portal: None,
                blocked_by: None,
                yield_count: 0,
            },
        );
        Ok(events)
    }

    /// Cancel an active walk for `sim`, releasing any held doorway portal slots.
    pub fn cancel_walk(
        &mut self,
        sim: SimId,
        slots: &mut impl SlotReservationStore,
        tick: u64,
    ) -> Option<Vec<WalkStepEvent>> {
        let walk = self.active.remove(&sim)?;
        let mut events = Vec::new();
        if let Some(held) = walk.held_portal {
            let released = release_held_portal(held, slots, tick);
            events.push(released);
        }
        events.push(WalkStepEvent::WalkCancelled {
            sim,
            corr: walk.corr,
            tick,
        });
        Some(events)
    }

    /// Cancel all active walks (e.g. on navigation invalidation), releasing held portal slots.
    pub fn cancel_all(
        &mut self,
        slots: &mut impl SlotReservationStore,
        tick: u64,
    ) -> Vec<WalkStepEvent> {
        let sims: Vec<SimId> = self.active.keys().copied().collect();
        let mut events = Vec::new();
        for sim in sims {
            if let Some(cancelled) = self.cancel_walk(sim, slots, tick) {
                events.extend(cancelled);
            }
        }
        events
    }

    /// Advance all active walks by one coordination tick in deterministic
    /// `(enqueue_seq, sim)` priority order.
    pub fn step_tick(
        &mut self,
        slots: &mut impl SlotReservationStore,
        tick: u64,
    ) -> Vec<WalkStepEvent> {
        let mut order: Vec<(u64, SimId)> = self
            .active
            .values()
            .map(|w| (w.enqueue_seq, w.sim))
            .collect();
        order.sort_unstable();

        let mut events = Vec::new();
        let mut completed = Vec::new();

        for (_, sim) in order {
            let Some(walk) = self.active.get_mut(&sim) else {
                continue;
            };
            if walk.next_leg >= walk.legs.len() {
                if let Some(held) = walk.held_portal.take() {
                    events.push(release_held_portal(held, slots, tick));
                }
                completed.push(sim);
                continue;
            }

            let leg_index = walk.next_leg;
            let leg = walk.legs[leg_index];

            if leg.kind == LegKind::Through
                && walk
                    .held_portal
                    .as_ref()
                    .is_none_or(|h| h.door_guid != leg.door_id)
            {
                let pair = walk
                    .portal_queue
                    .front()
                    .filter(|(door, _)| *door == leg.door_id)
                    .map(|(_, pair)| *pair)
                    .unwrap_or((0, 0));
                match try_reserve_portal_lane(
                    sim,
                    leg.door_id,
                    pair,
                    &mut self.next_slot_gen,
                    slots,
                ) {
                    Ok((held, gen_used)) => {
                        let slot_list = held.reservations.iter().map(|r| r.slot).collect();
                        walk.held_portal = Some(held);
                        walk.blocked_by = None;
                        events.push(WalkStepEvent::PortalReserved {
                            sim,
                            door_guid: leg.door_id,
                            slots: slot_list,
                            generation: gen_used,
                            tick,
                        });
                    }
                    Err((blocker, slot)) => {
                        let conflict = PortalConflict {
                            sim,
                            blocker,
                            door_guid: leg.door_id,
                            slot,
                            tick,
                        };
                        walk.blocked_by = Some(conflict);
                        walk.yield_count = walk.yield_count.saturating_add(1);
                        events.push(WalkStepEvent::WalkYielded {
                            sim,
                            blocker,
                            door_guid: leg.door_id,
                            slot,
                            leg_index,
                            tick,
                        });
                        continue;
                    }
                }
            }

            let is_last = leg_index + 1 == walk.legs.len();
            let next_xyz_mm = if is_last {
                walk.goal_xyz_mm
            } else {
                [
                    leg.to_cm[0].saturating_mul(10),
                    leg.to_cm[1].saturating_mul(10),
                    leg.to_cm[2].saturating_mul(10),
                ]
            };
            walk.current_xyz_mm = next_xyz_mm;
            walk.next_leg = leg_index + 1;
            walk.blocked_by = None;
            events.push(WalkStepEvent::WalkLegAdvanced {
                sim,
                corr: walk.corr,
                leg_index,
                kind: leg.kind,
                cell_id: leg.cell_id,
                xyz_mm: next_xyz_mm,
                tick,
            });

            if leg.kind == LegKind::Exit {
                if let Some(held) = walk.held_portal.take() {
                    if walk
                        .portal_queue
                        .front()
                        .is_some_and(|(door, _)| *door == held.door_guid)
                    {
                        walk.portal_queue.pop_front();
                    }
                    events.push(release_held_portal(held, slots, tick));
                }
            }

            if is_last {
                if let Some(held) = walk.held_portal.take() {
                    events.push(release_held_portal(held, slots, tick));
                }
                completed.push(sim);
            }
        }

        for sim in completed {
            if let Some(walk) = self.active.remove(&sim) {
                events.push(WalkStepEvent::WalkCompleted {
                    sim,
                    corr: walk.corr,
                    goal_cell: walk.goal_cell,
                    xyz_mm: walk.goal_xyz_mm,
                    tick,
                    yields: walk.yield_count,
                });
            }
        }

        events
    }

    /// Step until all walks complete OR every remaining active walk is blocked
    /// on an external slot claim (making no progress in a full step).
    pub fn step_until_idle(
        &mut self,
        slots: &mut impl SlotReservationStore,
        start_tick: u64,
        max_steps: usize,
    ) -> (u64, Vec<WalkStepEvent>) {
        let mut tick = start_tick;
        let mut all_events = Vec::new();
        for _ in 0..max_steps {
            if self.active.is_empty() {
                break;
            }
            tick = tick.saturating_add(1);
            let step_events = self.step_tick(slots, tick);
            let progressed = step_events.iter().any(|ev| {
                matches!(
                    ev,
                    WalkStepEvent::WalkLegAdvanced { .. }
                        | WalkStepEvent::WalkCompleted { .. }
                        | WalkStepEvent::PortalReleased { .. }
                )
            });
            all_events.extend(step_events);
            if !progressed {
                break;
            }
        }
        (tick, all_events)
    }
}

fn release_held_portal(
    held: HeldPortal,
    slots: &mut impl SlotReservationStore,
    tick: u64,
) -> WalkStepEvent {
    let sim = held.reservations.first().map_or(SimId(0), |r| r.sim);
    let mut released_slots = Vec::with_capacity(held.reservations.len());
    for res in held.reservations {
        let _ = slots.release(res);
        released_slots.push(res.slot);
    }
    WalkStepEvent::PortalReleased {
        sim,
        door_guid: held.door_guid,
        slots: released_slots,
        tick,
    }
}

fn try_reserve_portal_lane(
    sim: SimId,
    door_guid: u64,
    (entry_slot, exit_slot): (u32, u32),
    next_slot_gen: &mut u32,
    slots: &mut impl SlotReservationStore,
) -> Result<(HeldPortal, u32), (SimId, SlotIndex)> {
    let object = ObjectGuid(door_guid);
    let mut slot_indices = vec![SlotIndex(entry_slot)];
    if exit_slot != entry_slot {
        slot_indices.push(SlotIndex(exit_slot));
    }

    let mut reserved = Vec::with_capacity(slot_indices.len());
    let mut used_gen = *next_slot_gen;

    for slot in slot_indices {
        let mut attempt_gen = *next_slot_gen;
        let mut res_ok = None;
        for _ in 0..32 {
            let candidate = SlotReservation {
                sim,
                object,
                slot,
                policy: LockingPolicy::MustNotHaveKey,
                generation: attempt_gen,
            };
            match slots.reserve(candidate) {
                Ok(()) => {
                    *next_slot_gen = attempt_gen.saturating_add(1);
                    used_gen = attempt_gen;
                    res_ok = Some(candidate);
                    break;
                }
                Err(holder) if holder == sim && slots.holder(object, slot).is_none() => {
                    // An external claim previously retired a higher generation on this free slot.
                    attempt_gen = attempt_gen
                        .saturating_mul(2)
                        .max(attempt_gen.saturating_add(1));
                }
                Err(holder) => {
                    for prev in reserved {
                        let _ = slots.release(prev);
                    }
                    return Err((holder, slot));
                }
            }
        }
        let Some(candidate) = res_ok else {
            for prev in reserved {
                let _ = slots.release(prev);
            }
            return Err((sim, slot));
        };
        reserved.push(candidate);
    }

    Ok((
        HeldPortal {
            door_guid,
            reservations: reserved,
        },
        used_gen,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::live_navigation::{Bindings, CellBinding, LiveNavigation, PortalBinding, Provenance, Request};
    use crate::routing_astar::{
        NavCell, NavHeader, NavPortal, NavRoom, NavVertex, SimNav, NAV_FLAG_PORTALS_BIDIRECTIONAL,
        NAV_FORMAT_VERSION, NAV_MAGIC, PATHTYPE_DOOR_PORTAL, PATHTYPE_SIM_PATH,
    };
    use crate::KernelSlots;

    const DOOR_A: u64 = 7001;
    const DOOR_B: u64 = 7002;

    fn build_two_door_floorplan() -> (Vec<u8>, Bindings) {
        let rooms = vec![
            NavRoom { room_id: 0, level: 0, portal_first: 0, portal_len: 2, cell_first: 0, cell_len: 2, reserved: 0 },
            NavRoom { room_id: 1, level: 0, portal_first: 1, portal_len: 3, cell_first: 2, cell_len: 2, reserved: 0 },
            NavRoom { room_id: 2, level: 0, portal_first: 3, portal_len: 2, cell_first: 4, cell_len: 2, reserved: 0 },
        ];
        let mut cells = Vec::new();
        let mut vertices = Vec::new();
        let mut cell_bindings = Vec::new();
        for i in 0..6u32 {
            let x0 = i as i32 * 200;
            let room_id = i / 2;
            vertices.extend([
                NavVertex { x_cm: x0, y_cm: 0, z_cm: 0 },
                NavVertex { x_cm: x0, y_cm: 0, z_cm: 200 },
                NavVertex { x_cm: x0 + 200, y_cm: 0, z_cm: 200 },
                NavVertex { x_cm: x0 + 200, y_cm: 0, z_cm: 0 },
            ]);
            let (portal_first, portal_len) = match i {
                0 => (0, 1),
                1 => (0, 2),
                2 => (1, 2),
                3 => (2, 2),
                4 => (3, 2),
                _ => (4, 1),
            };
            cells.push(NavCell {
                cell_id: i,
                room_id,
                vertex_first: (i * 4) as u16,
                vertex_len: 4,
                portal_first,
                portal_len,
                centroid_cm: [x0 + 100, 0, 100],
                flags: 0,
            });
            cell_bindings.push(CellBinding {
                cell_id: i,
                lot_id: 100,
                room_id: u64::from(room_id),
                level: 0,
            });
        }
        let portals = vec![
            NavPortal {
                portal_id: 0, cell_a: 0, cell_b: 1, path_type: PATHTYPE_SIM_PATH, door_id: 0,
                jamb_a_cm: [200, 50], jamb_b_cm: [200, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
            },
            NavPortal {
                portal_id: 1, cell_a: 1, cell_b: 2, path_type: PATHTYPE_DOOR_PORTAL, door_id: DOOR_A,
                jamb_a_cm: [400, 50], jamb_b_cm: [400, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
            },
            NavPortal {
                portal_id: 2, cell_a: 2, cell_b: 3, path_type: PATHTYPE_SIM_PATH, door_id: 0,
                jamb_a_cm: [600, 50], jamb_b_cm: [600, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
            },
            NavPortal {
                portal_id: 3, cell_a: 3, cell_b: 4, path_type: PATHTYPE_DOOR_PORTAL, door_id: DOOR_B,
                jamb_a_cm: [800, 50], jamb_b_cm: [800, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
            },
            NavPortal {
                portal_id: 4, cell_a: 4, cell_b: 5, path_type: PATHTYPE_SIM_PATH, door_id: 0,
                jamb_a_cm: [1000, 50], jamb_b_cm: [1000, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
            },
        ];
        let portal_bindings = vec![
            PortalBinding { portal_id: 0, object_id: 0, entry_slot: 0, exit_slot: 0, cross_lot: false },
            PortalBinding { portal_id: 1, object_id: DOOR_A, entry_slot: 1, exit_slot: 2, cross_lot: false },
            PortalBinding { portal_id: 2, object_id: 0, entry_slot: 0, exit_slot: 0, cross_lot: false },
            PortalBinding { portal_id: 3, object_id: DOOR_B, entry_slot: 3, exit_slot: 4, cross_lot: false },
            PortalBinding { portal_id: 4, object_id: 0, entry_slot: 0, exit_slot: 0, cross_lot: false },
        ];
        let nav = SimNav {
            header: NavHeader {
                magic: *NAV_MAGIC,
                format_version: NAV_FORMAT_VERSION,
                flags: NAV_FLAG_PORTALS_BIDIRECTIONAL,
                lot_id: 100,
                world_seed: 1,
                ..NavHeader::default()
            },
            rooms,
            cells,
            portals,
            templates: Vec::new(),
            vertices,
        };
        let bindings = Bindings {
            schema_version: 1,
            epoch: 1,
            generation: 1,
            provenance: Provenance::Authored,
            cells: cell_bindings,
            portals: portal_bindings,
            keys_held: Vec::new(),
            obstacles: Vec::new(),
            actors: vec![(1001, SimId(2)), (1002, SimId(3))],
        };
        (nav.to_bytes(), bindings)
    }

    fn cell_center_mm(cell: u32) -> [i32; 3] {
        [(cell as i32 * 200 + 100) * 10, 0, 1000]
    }

    fn cell_identity(cell: u32) -> (u64, u64, i16) {
        (100, u64::from(cell / 2), 0)
    }

    fn make_req(corr: u64, actor: u64, sim: SimId, start_cell: u32, goal_cell: u32) -> Request {
        Request {
            epoch: 1,
            generation: 1,
            corr,
            actor_sim_id: actor,
            kernel_sim: sim,
            start_xyz_mm: cell_center_mm(start_cell),
            goal_xyz_mm: cell_center_mm(goal_cell),
            start_identity: cell_identity(start_cell),
            goal_identity: cell_identity(goal_cell),
            flags: 0,
        }
    }

    #[test]
    fn simultaneous_head_on_doorway_walk_reserves_yields_deterministically_and_completes() {
        let (bytes, bindings) = build_two_door_floorplan();
        let mut nav = LiveNavigation::default();
        nav.invalidate(1, false);
        nav.install(&bytes, bindings).unwrap();

        let alice_plan = nav.plan(make_req(1, 1001, SimId(2), 1, 2)).unwrap();
        let bob_plan = nav.plan(make_req(2, 1002, SimId(3), 2, 1)).unwrap();

        let mut slots = KernelSlots::default();
        let mut coord = WalkCoordinator::new();
        coord.start_walk(&alice_plan, cell_center_mm(1), &mut slots, 0).unwrap();
        coord.start_walk(&bob_plan, cell_center_mm(2), &mut slots, 0).unwrap();

        // Tick 1: both execute Approach to DOOR_A center (400 cm).
        let t1 = coord.step_tick(&mut slots, 1);
        assert_eq!(coord.sim_position_mm(SimId(2)), Some([4_000, 0, 1_000]));
        assert_eq!(coord.sim_position_mm(SimId(3)), Some([4_000, 0, 1_000]));
        assert!(!t1.iter().any(|e| matches!(e, WalkStepEvent::WalkYielded { .. })));

        // Tick 2: Alice (enqueued first) reserves DOOR_A (slots 1 & 2) and crosses Through;
        // Bob attempts Through in reverse (slots 2 & 1), is blocked by Alice, and yields deterministically!
        let t2 = coord.step_tick(&mut slots, 2);
        assert!(t2.iter().any(|e| matches!(
            e,
            WalkStepEvent::PortalReserved { sim, door_guid, .. }
            if *sim == SimId(2) && *door_guid == DOOR_A
        )));
        assert!(t2.iter().any(|e| matches!(
            e,
            WalkStepEvent::WalkYielded { sim, blocker, door_guid, .. }
            if *sim == SimId(3) && *blocker == SimId(2) && *door_guid == DOOR_A
        )));
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), Some(SimId(2)));
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(2)), Some(SimId(2)));
        assert_eq!(coord.sim_position_mm(SimId(3)), Some([4_000, 0, 1_000]));

        // Tick 3: Alice completes Exit & releases DOOR_A; Bob still waited before Through until Tick 4
        // (because Alice ran first on Tick 3 or wait — Alice released on Tick 3 before Bob ran on Tick 3!).
        // Either on Tick 3 or Tick 4 Bob acquires DOOR_A cleanly without overlap!
        let (final_tick, rest) = coord.step_until_idle(&mut slots, 2, 16);
        assert!(coord.is_empty());
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), None);
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(2)), None);
        assert!(final_tick <= 6);
        assert!(rest.iter().any(|e| matches!(
            e,
            WalkStepEvent::WalkCompleted { sim, goal_cell, yields, .. }
            if *sim == SimId(3) && *goal_cell == 1 && *yields >= 1
        )));
        assert!(rest.iter().any(|e| matches!(
            e,
            WalkStepEvent::WalkCompleted { sim, goal_cell, yields, .. }
            if *sim == SimId(2) && *goal_cell == 2 && *yields == 0
        )));
    }

    #[test]
    fn distinct_doors_advance_in_parallel_without_yielding() {
        let (bytes, bindings) = build_two_door_floorplan();
        let mut nav = LiveNavigation::default();
        nav.invalidate(1, false);
        nav.install(&bytes, bindings).unwrap();

        // Alice crosses DOOR_A (cell 1 -> cell 2), Bob crosses DOOR_B (cell 3 -> cell 4).
        let alice_plan = nav.plan(make_req(1, 1001, SimId(2), 1, 2)).unwrap();
        let bob_plan = nav.plan(make_req(2, 1002, SimId(3), 3, 4)).unwrap();

        let mut slots = KernelSlots::default();
        let mut coord = WalkCoordinator::new();
        coord.start_walk(&alice_plan, cell_center_mm(1), &mut slots, 0).unwrap();
        coord.start_walk(&bob_plan, cell_center_mm(3), &mut slots, 0).unwrap();

        let (_, events) = coord.step_until_idle(&mut slots, 0, 16);
        assert!(coord.is_empty());
        assert!(!events.iter().any(|e| matches!(e, WalkStepEvent::WalkYielded { .. })));
        assert!(events.iter().any(|e| matches!(
            e,
            WalkStepEvent::PortalReserved { sim, door_guid, .. }
            if *sim == SimId(2) && *door_guid == DOOR_A
        )));
        assert!(events.iter().any(|e| matches!(
            e,
            WalkStepEvent::PortalReserved { sim, door_guid, .. }
            if *sim == SimId(3) && *door_guid == DOOR_B
        )));
    }

    #[test]
    fn external_slot_claim_blocks_doorway_and_cancel_releases_held_portal() {
        let (bytes, bindings) = build_two_door_floorplan();
        let mut nav = LiveNavigation::default();
        nav.invalidate(1, false);
        nav.install(&bytes, bindings).unwrap();

        let alice_plan = nav.plan(make_req(1, 1001, SimId(2), 1, 2)).unwrap();
        let mut slots = KernelSlots::default();
        let claim = SlotReservation {
            sim: SimId(9),
            object: ObjectGuid(DOOR_A),
            slot: SlotIndex(2),
            policy: LockingPolicy::MustNotHaveKey,
            generation: 5,
        };
        slots.reserve(claim).unwrap();

        let mut coord = WalkCoordinator::new();
        coord.start_walk(&alice_plan, cell_center_mm(1), &mut slots, 0).unwrap();
        let (tick, events) = coord.step_until_idle(&mut slots, 0, 10);
        // Alice advances Approach to door center, then blocks on DOOR_A slot 2 without partial leak of slot 1!
        assert_eq!(coord.active_count(), 1);
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), None);
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(2)), Some(SimId(9)));
        assert!(coord.is_yielding(SimId(2)).is_some());
        assert!(events.iter().any(|e| matches!(
            e,
            WalkStepEvent::WalkYielded { sim, blocker, door_guid, slot, .. }
            if *sim == SimId(2) && *blocker == SimId(9) && *door_guid == DOOR_A && *slot == SlotIndex(2)
        )));

        // Releasing external claim lets Alice cross and finish cleanly (advancing past gen 5).
        assert_eq!(slots.release(claim), Some(SimId(9)));
        let (_, resumed) = coord.step_until_idle(&mut slots, tick, 10);
        assert!(coord.is_empty());
        assert!(resumed.iter().any(|e| matches!(
            e,
            WalkStepEvent::WalkCompleted { sim, goal_cell, .. }
            if *sim == SimId(2) && *goal_cell == 2
        )));

        // Cancel mid-doorway releases the held portal lane immediately.
        coord.start_walk(&alice_plan, cell_center_mm(1), &mut slots, 20).unwrap();
        coord.step_tick(&mut slots, 21); // Approach
        coord.step_tick(&mut slots, 22); // Through (holds DOOR_A)
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), Some(SimId(2)));
        let cancelled = coord.cancel_walk(SimId(2), &mut slots, 23).unwrap();
        assert!(cancelled.iter().any(|e| matches!(e, WalkStepEvent::PortalReleased { door_guid: DOOR_A, .. })));
        assert!(cancelled.iter().any(|e| matches!(e, WalkStepEvent::WalkCancelled { sim, .. } if *sim == SimId(2))));
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), None);
        assert_eq!(slots.holder(ObjectGuid(DOOR_A), SlotIndex(2)), None);
    }

    #[test]
    fn authority_world_coordinated_walks_are_deterministic_and_invalidate_cleanly() {
        let (bytes, bindings) = build_two_door_floorplan();
        let make_world = || {
            let mut w = crate::runtime_bridge::AuthorityWorld::new();
            w.invalidate_navigation(1, false);
            w.install_navigation(&bytes, bindings.clone()).unwrap();
            w
        };
        let mut w1 = make_world();
        let mut w2 = make_world();
        for w in [&mut w1, &mut w2] {
            w.start_coordinated_walk(make_req(10, 1001, SimId(2), 1, 2), cell_center_mm(1))
                .unwrap();
            w.start_coordinated_walk(make_req(11, 1002, SimId(3), 2, 1), cell_center_mm(2))
                .unwrap();
        }
        let e1 = w1.step_coordinated_walks_until_idle(16);
        let e2 = w2.step_coordinated_walks_until_idle(16);
        assert_eq!(e1, e2);
        assert_eq!(w1.state_hash(), w2.state_hash());

        // Invalidation mid-doorway cancels walks and frees DOOR_A slots.
        w1.start_coordinated_walk(make_req(12, 1001, SimId(2), 1, 2), cell_center_mm(1))
            .unwrap();
        w1.step_coordinated_walks(); // Approach
        w1.step_coordinated_walks(); // Through (holds DOOR_A)
        assert_eq!(w1.slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), Some(SimId(2)));
        w1.invalidate_navigation(2, false);
        assert!(w1.walk_coordinator.is_empty());
        assert_eq!(w1.slots.holder(ObjectGuid(DOOR_A), SlotIndex(1)), None);
        assert_eq!(w1.slots.holder(ObjectGuid(DOOR_A), SlotIndex(2)), None);
    }
}
