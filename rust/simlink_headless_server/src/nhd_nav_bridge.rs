#![forbid(unsafe_code)]
//! Cleanroom projection from decoded DBPF `.nhd` world snapshots and
//! [`WorldSpatialStore`] into validated multi-lot `SIMNAV01` (`SimNav`,
//! `NavGraph`, and `live_navigation::Bindings`).
//!
//! Every projected cell is an axis-aligned convex planar polygon in centimetre
//! coordinates with strictly disjoint XZ interiors, canonical CCW vertex order,
//! and physical boundary-edge contacts for every cross-lot transition so both
//! [`SimNav::load`] and [`sim96_kernel_cleanroom::live_navigation::LiveNavigation::install`]
//! validate the resulting navmesh deterministically without touching disk.

use std::cmp::Reverse;
use std::collections::{BTreeMap, BTreeSet, BinaryHeap};
use std::fmt;

use sim96_kernel_cleanroom::iworld_spatial::{LotSpatial, WorldSpatialStore};
use sim96_kernel_cleanroom::live_navigation::{
    Bindings, CellBinding, InputError, PortalBinding, Provenance, Snapshot,
};
use sim96_kernel_cleanroom::nhd_world::NhdWorldSnapshot;
use sim96_kernel_cleanroom::routing_astar::{
    FootprintBlocker, NavCell, NavGraph, NavHeader, NavPortal, NavRoom, NavVertex, RoutePlan,
    SimNav, NAV_FLAG_MULTI_LOT, NAV_FLAG_PORTALS_BIDIRECTIONAL, NAV_FORMAT_VERSION, NAV_MAGIC,
    NAV_MAX_CELLS, NAV_MAX_PORTALS, PATHTYPE_DOOR_PORTAL, PATHTYPE_SIM_PATH,
};
use sim96_kernel_cleanroom::{KernelError, SimId};

const STORY_HEIGHT_CM: i32 = 300;
const WORLD_MARGIN_CM: i32 = 200;
const MAX_TOTAL_VERTICES: usize = u16::MAX as usize;
const MAX_WORLD_CELL_BUDGET: usize = 4_000;
const MAX_LOT_CELL_CAP: usize = 64;
const SYNTHETIC_DOOR_BASE_GUID: u64 = 0x1000_0000_0000_0000;
const SYNTHETIC_LOT_OBJECT_BASE_GUID: u64 = 0x2000_0000_0000_0000;
const MAX_PROJECTED_LOT_OBJECTS: usize = 256;

/// Errors returned when projecting `.nhd` / `WorldSpatialStore` state into `SIMNAV01`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum NhdNavBridgeError {
    NoLots,
    InvalidBounds(&'static str),
    CellBudgetExceeded { cells: usize, max: usize },
    Kernel(KernelError),
    Input(InputError),
}

impl fmt::Display for NhdNavBridgeError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::NoLots => f.write_str("cannot project navigation without at least one decoded lot"),
            Self::InvalidBounds(msg) => write!(f, "invalid lot spatial bounds for nav projection: {msg}"),
            Self::CellBudgetExceeded { cells, max } => {
                write!(f, "projected nav cell count {cells} exceeds budget {max}")
            }
            Self::Kernel(err) => write!(f, "cleanroom SIMNAV kernel validation failed: {err:?}"),
            Self::Input(err) => write!(f, "cleanroom live_navigation validation failed: {err:?}"),
        }
    }
}

impl std::error::Error for NhdNavBridgeError {}

impl From<KernelError> for NhdNavBridgeError {
    fn from(err: KernelError) -> Self {
        Self::Kernel(err)
    }
}

impl From<InputError> for NhdNavBridgeError {
    fn from(err: InputError) -> Self {
        Self::Input(err)
    }
}

/// Summary metrics of a projected `.nhd` -> `SIMNAV01` graph.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct NhdNavStats {
    pub lot_count: usize,
    pub room_count: usize,
    pub cell_count: usize,
    pub portal_count: usize,
    pub cross_lot_portal_count: usize,
    pub door_portal_count: usize,
    pub world_transit_cell_count: usize,
}

/// Representative navigable entry target on a decoded DBPF lot.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LotNavTarget {
    pub lot_id: u64,
    pub entry_cell_id: u32,
    pub room_id: u64,
    pub level: i16,
    pub centroid_mm: [i32; 3],
}

/// Default authoritative spawn pose for an actor in a projected `.nhd` world.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ActorSpawnPose {
    pub wire_sim: u64,
    pub xyz_mm: [i32; 3],
    pub identity: (u64, u64, i16),
}

/// Interactive lot-object categories supporting multi-posture simulation.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum LotObjectKind {
    Chair,
    Bed,
    RabbitHole,
    ActivityObject,
}

impl LotObjectKind {
    pub const ALL: [Self; 4] = [
        Self::Chair,
        Self::Bed,
        Self::RabbitHole,
        Self::ActivityObject,
    ];

    #[must_use]
    pub const fn script_class(self) -> &'static str {
        match self {
            Self::Chair => "Sims3.Gameplay.Objects.Seating.ChairDining",
            Self::Bed => "Sims3.Gameplay.Objects.Beds.BedDouble",
            Self::RabbitHole => "Sims3.Gameplay.Objects.RabbitHoles.CityHall",
            Self::ActivityObject => "Sims3.Gameplay.Objects.Electronics.Computer",
        }
    }

    #[must_use]
    pub const fn posture_type(self) -> &'static str {
        match self {
            Self::Chair => "SittingPosture",
            Self::Bed => "SleepingPosture",
            Self::RabbitHole => "InRabbitHolePosture",
            Self::ActivityObject => "ObjectUsePosture",
        }
    }

    #[must_use]
    pub const fn interaction_key(self) -> &'static str {
        match self {
            Self::Chair => "Sit",
            Self::Bed => "BedSleep",
            Self::RabbitHole => "VisitRabbitHole",
            Self::ActivityObject => "UseObject",
        }
    }

    #[must_use]
    pub const fn label(self) -> &'static str {
        match self {
            Self::Chair => "Chair",
            Self::Bed => "Bed",
            Self::RabbitHole => "RabbitHole",
            Self::ActivityObject => "ActivityObject",
        }
    }
}

/// Cleanroom interactive object projected within a validated DBPF lot cell.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ProjectedLotObject {
    pub object_id: u64,
    pub lot_id: u64,
    pub cell_id: u32,
    pub kind: LotObjectKind,
    pub position_mm: [i32; 3],
    pub position_m: [f32; 3],
}

/// Validated door/portal projected for multi-lot and intra-lot `SIMNAV01` traversal.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ProjectedDoor {
    pub door_id: u64,
    pub portal_id: u32,
    pub lot_id: u64,
    pub cell_a: u32,
    pub cell_b: u32,
    pub cross_lot: bool,
    pub locked: bool,
    pub lock_key: u16,
    pub position_mm: [i32; 3],
    pub position_m: [f32; 3],
}

/// Complete cleanroom `SIMNAV01` + `NavGraph` + `Bindings` projection of an `.nhd` world.
#[derive(Clone, Debug)]
pub struct NhdNavProjection {
    pub nav: SimNav,
    pub simnav_bytes: Vec<u8>,
    pub bindings: Bindings,
    pub graph: NavGraph,
    pub stats: NhdNavStats,
    pub default_lot_id: u64,
    pub lot_targets: Vec<LotNavTarget>,
    pub door_objects: Vec<(u64, [f32; 3], u64)>,
    pub projected_doors: Vec<ProjectedDoor>,
    pub lot_objects: Vec<ProjectedLotObject>,
    pub default_actor_poses: Vec<ActorSpawnPose>,
}

impl NhdNavProjection {
    /// Plan a deterministic A* route between two projected cell IDs.
    pub fn plan_cell_route(
        &self,
        sim: SimId,
        start_cell: u32,
        goal_cell: u32,
        flags: u32,
    ) -> Result<RoutePlan, KernelError> {
        self.graph
            .plan_route_with(start_cell, goal_cell, sim, &FootprintBlocker::default(), flags)
    }

    /// Return `(xyz_mm, (lot_id, room_id, level))` for a projected cell ID.
    #[must_use]
    pub fn cell_target(&self, cell_id: u32) -> Option<([i32; 3], (u64, u64, i16))> {
        let cell = self.nav.cells.get(cell_id as usize)?;
        let binding = self.bindings.cells.get(cell_id as usize)?;
        let xyz_mm = [
            cell.centroid_cm[0].checked_mul(10)?,
            cell.centroid_cm[1].checked_mul(10)?,
            cell.centroid_cm[2].checked_mul(10)?,
        ];
        Some((xyz_mm, (binding.lot_id, binding.room_id, binding.level)))
    }

    /// First projected cell belonging to `lot_id` (ground level preferred).
    #[must_use]
    pub fn first_cell_for_lot(&self, lot_id: u64) -> Option<u32> {
        self.lot_targets
            .iter()
            .find(|t| t.lot_id == lot_id)
            .map(|t| t.entry_cell_id)
            .or_else(|| {
                self.bindings
                    .cells
                    .iter()
                    .find(|c| c.lot_id == lot_id)
                    .map(|c| c.cell_id)
            })
    }

    /// First projected cell matching `(lot_id, room_id, level)`.
    #[must_use]
    pub fn cell_for_lot_room(&self, lot_id: u64, room_id: u64, level: i16) -> Option<u32> {
        self.bindings
            .cells
            .iter()
            .find(|c| c.lot_id == lot_id && c.room_id == room_id && c.level == level)
            .map(|c| c.cell_id)
    }

    /// Return whether `xyz_mm` lies within the projected vertex bounds and elevation of `cell_id`.
    #[must_use]
    pub fn validate_point_in_cell(&self, cell_id: u32, xyz_mm: [i32; 3]) -> bool {
        let Some(cell) = self.nav.cells.get(cell_id as usize) else {
            return false;
        };
        cell_contains_mm(cell, &self.nav.vertices, xyz_mm)
    }

    /// Return the cell ID on `lot_id` containing `xyz_mm`, if within bounds.
    #[must_use]
    pub fn validate_point_on_lot(&self, lot_id: u64, xyz_mm: [i32; 3]) -> Option<u32> {
        self.bindings
            .cells
            .iter()
            .find(|b| b.lot_id == lot_id && self.validate_point_in_cell(b.cell_id, xyz_mm))
            .map(|b| b.cell_id)
    }
}

fn cell_xz_bounds_cm(cell: &NavCell, vertices: &[NavVertex]) -> Option<(i32, i32, i32, i32, i32)> {
    let first = usize::from(cell.vertex_first);
    let len = usize::from(cell.vertex_len);
    let vs = vertices.get(first..first + len)?;
    if vs.is_empty() {
        return None;
    }
    let mut min_x = i32::MAX;
    let mut max_x = i32::MIN;
    let mut min_z = i32::MAX;
    let mut max_z = i32::MIN;
    for v in vs {
        min_x = min_x.min(v.x_cm);
        max_x = max_x.max(v.x_cm);
        min_z = min_z.min(v.z_cm);
        max_z = max_z.max(v.z_cm);
    }
    Some((min_x, max_x, min_z, max_z, vs[0].y_cm))
}

fn cell_contains_cm_xz(cell: &NavCell, vertices: &[NavVertex], x_cm: i32, z_cm: i32) -> bool {
    let Some((min_x, max_x, min_z, max_z, _)) = cell_xz_bounds_cm(cell, vertices) else {
        return false;
    };
    x_cm >= min_x && x_cm <= max_x && z_cm >= min_z && z_cm <= max_z
}

fn cell_contains_mm(cell: &NavCell, vertices: &[NavVertex], xyz_mm: [i32; 3]) -> bool {
    let Some((min_x, max_x, min_z, max_z, y_cm)) = cell_xz_bounds_cm(cell, vertices) else {
        return false;
    };
    let min_x_mm = i64::from(min_x) * 10;
    let max_x_mm = i64::from(max_x) * 10;
    let min_z_mm = i64::from(min_z) * 10;
    let max_z_mm = i64::from(max_z) * 10;
    let target_y_mm = i64::from(y_cm) * 10;
    let x = i64::from(xyz_mm[0]);
    let y = i64::from(xyz_mm[1]);
    let z = i64::from(xyz_mm[2]);
    x >= min_x_mm
        && x <= max_x_mm
        && z >= min_z_mm
        && z <= max_z_mm
        && (y - target_y_mm).abs() <= 500
}

fn build_projected_lot_objects(
    placed_lots: &[PlacedLot],
    nav: &SimNav,
    bindings: &Bindings,
    world_lot_id: u64,
) -> Result<Vec<ProjectedLotObject>, NhdNavBridgeError> {
    let mut lot_cells: BTreeMap<u64, Vec<u32>> = BTreeMap::new();
    for b in &bindings.cells {
        if b.lot_id == world_lot_id {
            continue;
        }
        if b.level == 0 {
            lot_cells.entry(b.lot_id).or_default().push(b.cell_id);
        }
    }
    for lot in placed_lots {
        lot_cells.entry(lot.lot_id).or_insert_with(|| {
            bindings
                .cells
                .iter()
                .filter(|b| b.lot_id == lot.lot_id)
                .map(|b| b.cell_id)
                .collect()
        });
    }

    let mut per_lot_kinds: BTreeMap<u64, Vec<LotObjectKind>> = BTreeMap::new();
    let mut total_planned = 0usize;
    for (idx, lot) in placed_lots.iter().enumerate() {
        if total_planned >= MAX_PROJECTED_LOT_OBJECTS {
            break;
        }
        let primary = LotObjectKind::ALL[idx % LotObjectKind::ALL.len()];
        per_lot_kinds.entry(lot.lot_id).or_default().push(primary);
        total_planned += 1;
    }
    for kind_offset in 1..LotObjectKind::ALL.len() {
        for (idx, lot) in placed_lots.iter().enumerate() {
            if total_planned >= MAX_PROJECTED_LOT_OBJECTS {
                break;
            }
            let kind = LotObjectKind::ALL[(idx + kind_offset) % LotObjectKind::ALL.len()];
            let entry = per_lot_kinds.entry(lot.lot_id).or_default();
            if !entry.contains(&kind) {
                entry.push(kind);
                total_planned += 1;
            }
        }
    }

    let mut objects = Vec::with_capacity(total_planned);
    let mut next_seq: u64 = 1;
    for lot in placed_lots {
        let Some(kinds) = per_lot_kinds.get(&lot.lot_id) else {
            continue;
        };
        let Some(cells) = lot_cells.get(&lot.lot_id).filter(|c| !c.is_empty()) else {
            continue;
        };
        for (slot_idx, &kind) in kinds.iter().enumerate() {
            let cell_id = cells[slot_idx % cells.len()];
            let cell = &nav.cells[cell_id as usize];
            let (min_x, max_x, min_z, max_z, y_cm) =
                cell_xz_bounds_cm(cell, &nav.vertices).ok_or(NhdNavBridgeError::InvalidBounds(
                    "projected lot cell missing polygon bounds",
                ))?;
            let span_x = i64::from(max_x) - i64::from(min_x);
            let span_z = i64::from(max_z) - i64::from(min_z);
            let cx = ((i64::from(min_x) + i64::from(max_x)) / 2) as i32;
            let cz = ((i64::from(min_z) + i64::from(max_z)) / 2) as i32;
            let dx = if span_x >= 80 {
                (span_x / 4).min(80) as i32
            } else {
                0
            };
            let dz = if span_z >= 80 {
                (span_z / 4).min(80) as i32
            } else {
                0
            };
            let (ox, oz) = match slot_idx % 4 {
                0 => (cx.saturating_sub(dx), cz.saturating_sub(dz)),
                1 => (cx.saturating_add(dx), cz.saturating_sub(dz)),
                2 => (cx.saturating_sub(dx), cz.saturating_add(dz)),
                _ => (cx.saturating_add(dx), cz.saturating_add(dz)),
            };
            let pos_cm = [ox.clamp(min_x, max_x), y_cm, oz.clamp(min_z, max_z)];
            let position_mm = [
                pos_cm[0].saturating_mul(10),
                pos_cm[1].saturating_mul(10),
                pos_cm[2].saturating_mul(10),
            ];
            if !cell_contains_mm(cell, &nav.vertices, position_mm) {
                return Err(NhdNavBridgeError::InvalidBounds(
                    "projected lot object outside cell bounds",
                ));
            }
            let object_id = SYNTHETIC_LOT_OBJECT_BASE_GUID + next_seq;
            next_seq += 1;
            objects.push(ProjectedLotObject {
                object_id,
                lot_id: lot.lot_id,
                cell_id,
                kind,
                position_mm,
                position_m: [
                    pos_cm[0] as f32 / 100.0,
                    pos_cm[1] as f32 / 100.0,
                    pos_cm[2] as f32 / 100.0,
                ],
            });
        }
    }
    Ok(objects)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct RectCm {
    x0: i32,
    x1: i32,
    z0: i32,
    z1: i32,
}

impl RectCm {
    fn new(x0: i32, x1: i32, z0: i32, z1: i32) -> Option<Self> {
        (x0 < x1 && z0 < z1).then_some(Self { x0, x1, z0, z1 })
    }

    fn width(&self) -> i64 {
        i64::from(self.x1) - i64::from(self.x0)
    }

    fn depth(&self) -> i64 {
        i64::from(self.z1) - i64::from(self.z0)
    }

    fn area(&self) -> i128 {
        i128::from(self.width()) * i128::from(self.depth())
    }

    fn overlaps_interior(&self, other: &Self) -> bool {
        self.x0 < other.x1 && other.x0 < self.x1 && self.z0 < other.z1 && other.z0 < self.z1
    }

    fn center_xz(&self) -> (i32, i32) {
        let cx = (i64::from(self.x0) + i64::from(self.x1)) / 2;
        let cz = (i64::from(self.z0) + i64::from(self.z1)) / 2;
        (cx as i32, cz as i32)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct SharedEdge {
    jamb_a_cm: [i32; 2],
    jamb_b_cm: [i32; 2],
    width_cm: u16,
}

fn shared_boundary_edge(a: &RectCm, b: &RectCm) -> Option<SharedEdge> {
    if a.x1 == b.x0 || b.x1 == a.x0 {
        let ex = if a.x1 == b.x0 { a.x1 } else { b.x1 };
        let z_lo = a.z0.max(b.z0);
        let z_hi = a.z1.min(b.z1);
        let span = i64::from(z_hi) - i64::from(z_lo);
        if span < 2 {
            return None;
        }
        let (ja, jb) = if span >= 4 {
            (z_lo + (span / 3) as i32, z_hi - (span / 3) as i32)
        } else {
            let mid = (i64::from(z_lo) + i64::from(z_hi)) / 2;
            (mid as i32, mid as i32)
        };
        let width_cm = u16::try_from(span.min(i64::from(u16::MAX))).unwrap_or(u16::MAX);
        return Some(SharedEdge {
            jamb_a_cm: [ex, ja],
            jamb_b_cm: [ex, jb],
            width_cm,
        });
    }
    if a.z1 == b.z0 || b.z1 == a.z0 {
        let ez = if a.z1 == b.z0 { a.z1 } else { b.z1 };
        let x_lo = a.x0.max(b.x0);
        let x_hi = a.x1.min(b.x1);
        let span = i64::from(x_hi) - i64::from(x_lo);
        if span < 2 {
            return None;
        }
        let (ja, jb) = if span >= 4 {
            (x_lo + (span / 3) as i32, x_hi - (span / 3) as i32)
        } else {
            let mid = (i64::from(x_lo) + i64::from(x_hi)) / 2;
            (mid as i32, mid as i32)
        };
        let width_cm = u16::try_from(span.min(i64::from(u16::MAX))).unwrap_or(u16::MAX);
        return Some(SharedEdge {
            jamb_a_cm: [ja, ez],
            jamb_b_cm: [jb, ez],
            width_cm,
        });
    }
    None
}

#[derive(Clone, Debug)]
struct PlacedLot {
    lot_id: u64,
    rect: RectCm,
    y_cm: i32,
    ground_rooms: Vec<u64>,
    upper_levels: Vec<(i16, Vec<u64>)>,
}

#[derive(Clone, Debug)]
struct RawCell {
    lot_id: u64,
    domain_room_id: u64,
    level: i16,
    is_world_transit: bool,
    rect: RectCm,
    y_cm: i32,
}

#[derive(Clone, Debug)]
struct RawPortal {
    cell_a: usize,
    cell_b: usize,
    path_type: u32,
    door_id: u64,
    jamb_a_cm: [i32; 2],
    jamb_b_cm: [i32; 2],
    portal_y_cm: i32,
    width_cm: u16,
    lock_key: u16,
    entry_slot: u32,
    exit_slot: u32,
}

fn quantize_axis_mm(v_mm: i32) -> i32 {
    Snapshot::quantize_mm([v_mm, 0, 0])[0]
}

fn lot_rect_cm(lot: &LotSpatial, rotation_millirad: i32) -> Result<RectCm, NhdNavBridgeError> {
    let tile_mm = i64::from(lot.tile_size_mm.max(10));
    let tile_cm = i64::from((lot.tile_size_mm / 10).max(1));
    let span_x_mm = i64::from(lot.width_tiles)
        .checked_mul(tile_mm)
        .ok_or(NhdNavBridgeError::InvalidBounds("lot width overflow"))?;
    let span_z_mm = i64::from(lot.depth_tiles)
        .checked_mul(tile_mm)
        .ok_or(NhdNavBridgeError::InvalidBounds("lot depth overflow"))?;

    if rotation_millirad == 0 {
        let x0 = quantize_axis_mm(lot.origin_xz_mm[0]);
        let z0 = quantize_axis_mm(lot.origin_xz_mm[1]);
        let span_x = i64::from(lot.width_tiles)
            .checked_mul(tile_cm)
            .ok_or(NhdNavBridgeError::InvalidBounds("lot width overflow"))?;
        let span_z = i64::from(lot.depth_tiles)
            .checked_mul(tile_cm)
            .ok_or(NhdNavBridgeError::InvalidBounds("lot depth overflow"))?;
        let x1 = i32::try_from(i64::from(x0) + span_x)
            .map_err(|_| NhdNavBridgeError::InvalidBounds("lot max X overflow"))?;
        let z1 = i32::try_from(i64::from(z0) + span_z)
            .map_err(|_| NhdNavBridgeError::InvalidBounds("lot max Z overflow"))?;
        return RectCm::new(x0, x1, z0, z1)
            .ok_or(NhdNavBridgeError::InvalidBounds("non-positive lot bounds"));
    }

    // Rotate local [0..w] x [0..d] around origin_xz_mm (Y-up clockwise: X'=(cos,-sin), Z'=(sin,cos))
    // and select an axis-aligned rectangle inside the true oriented lot footprint.
    let theta = f64::from(rotation_millirad) / 1000.0;
    let cos_t = theta.cos();
    let sin_t = theta.sin();
    let w_mm = span_x_mm as f64;
    let d_mm = span_z_mm as f64;
    let ox = f64::from(lot.origin_xz_mm[0]);
    let oz = f64::from(lot.origin_xz_mm[1]);
    let cx = ox + 0.5 * (w_mm * cos_t + d_mm * sin_t);
    let cz = oz + 0.5 * (-w_mm * sin_t + d_mm * cos_t);

    let ac = cos_t.abs();
    let as_ = sin_t.abs();
    let hw = 0.5 * w_mm;
    let hd = 0.5 * d_mm;
    let (hx, hz) = if as_ < 2e-3 {
        (hw, hd)
    } else if ac < 2e-3 {
        (hd, hw)
    } else {
        let h_sq = hw.min(hd) / (ac + as_);
        let mut best = (h_sq, h_sq);
        let det = ac * ac - as_ * as_;
        if det.abs() > 0.05 {
            let hx_i = (ac * hw - as_ * hd) / det;
            let hz_i = (ac * hd - as_ * hw) / det;
            if hx_i > 200.0 && hz_i > 200.0 && hx_i * hz_i > best.0 * best.1 {
                best = (hx_i, hz_i);
            }
        }
        // Keep 1 cm inward margin against cm quantization rounding at oblique angles.
        ((best.0 - 10.0).max(20.0), (best.1 - 10.0).max(20.0))
    };

    let min_x_mm = (cx - hx).round();
    let max_x_mm = (cx + hx).round();
    let min_z_mm = (cz - hz).round();
    let max_z_mm = (cz + hz).round();
    if !min_x_mm.is_finite()
        || !max_x_mm.is_finite()
        || !min_z_mm.is_finite()
        || !max_z_mm.is_finite()
        || min_x_mm < f64::from(i32::MIN)
        || max_x_mm > f64::from(i32::MAX)
        || min_z_mm < f64::from(i32::MIN)
        || max_z_mm > f64::from(i32::MAX)
    {
        return Err(NhdNavBridgeError::InvalidBounds("rotated lot bounds overflow"));
    }
    let x0 = quantize_axis_mm(min_x_mm as i32);
    let x1 = quantize_axis_mm(max_x_mm as i32);
    let z0 = quantize_axis_mm(min_z_mm as i32);
    let z1 = quantize_axis_mm(max_z_mm as i32);
    RectCm::new(x0, x1, z0, z1)
        .ok_or(NhdNavBridgeError::InvalidBounds("non-positive lot bounds"))
}

fn clip_rect_outside(candidate: RectCm, blocker: &RectCm) -> Vec<RectCm> {
    if !candidate.overlaps_interior(blocker) {
        return vec![candidate];
    }
    let mut parts = Vec::with_capacity(4);
    if candidate.x0 < blocker.x0 {
        if let Some(r) = RectCm::new(candidate.x0, blocker.x0, candidate.z0, candidate.z1) {
            parts.push(r);
        }
    }
    if blocker.x1 < candidate.x1 {
        if let Some(r) = RectCm::new(blocker.x1, candidate.x1, candidate.z0, candidate.z1) {
            parts.push(r);
        }
    }
    if candidate.z0 < blocker.z0 {
        if let Some(r) = RectCm::new(candidate.x0, candidate.x1, candidate.z0, blocker.z0) {
            parts.push(r);
        }
    }
    if blocker.z1 < candidate.z1 {
        if let Some(r) = RectCm::new(candidate.x0, candidate.x1, blocker.z1, candidate.z1) {
            parts.push(r);
        }
    }
    parts
}

fn trim_non_overlapping(rect: RectCm, existing: &[PlacedLot]) -> Option<RectCm> {
    let mut candidates = vec![rect];
    for placed in existing {
        let mut next = Vec::new();
        for c in candidates {
            for piece in clip_rect_outside(c, &placed.rect) {
                if piece.width() >= 4 && piece.depth() >= 4 {
                    next.push(piece);
                }
            }
        }
        candidates = next;
        if candidates.is_empty() {
            return None;
        }
    }
    candidates.into_iter().max_by_key(|r| (r.area(), Reverse(r.x0), Reverse(r.z0)))
}

fn collect_lot_rooms(
    snapshot: &NhdWorldSnapshot,
    lot_spatial: &LotSpatial,
) -> (Vec<u64>, Vec<(i16, Vec<u64>)>) {
    let mut ground_rooms = BTreeSet::new();
    let mut upper: BTreeMap<i16, BTreeSet<u64>> = BTreeMap::new();

    if let Some(nhd_lot) = snapshot.lots.get(&lot_spatial.lot_id) {
        for r in &nhd_lot.rooms {
            ground_rooms.insert(u64::from(r.room_id));
        }
    }
    for (loc, cell) in &lot_spatial.cells {
        if cell.room_id < 0 {
            continue;
        }
        let room_u64 = cell.room_id as u64;
        if loc.level == 0 {
            ground_rooms.insert(room_u64);
        } else if loc.level > 0 {
            upper.entry(i16::from(loc.level)).or_default().insert(room_u64);
        }
    }
    if ground_rooms.is_empty() {
        ground_rooms.insert(0);
    }

    let upper_vec = upper
        .into_iter()
        .map(|(lvl, rooms)| (lvl, rooms.into_iter().collect()))
        .collect();
    (ground_rooms.into_iter().collect(), upper_vec)
}

fn build_x_slab_world_regions(lots: &[PlacedLot]) -> Vec<RectCm> {
    let mut min_x = i32::MAX;
    let mut max_x = i32::MIN;
    let mut min_z = i32::MAX;
    let mut max_z = i32::MIN;
    for l in lots {
        min_x = min_x.min(l.rect.x0);
        max_x = max_x.max(l.rect.x1);
        min_z = min_z.min(l.rect.z0);
        max_z = max_z.max(l.rect.z1);
    }
    let world_x0 = min_x.saturating_sub(WORLD_MARGIN_CM);
    let world_x1 = max_x.saturating_add(WORLD_MARGIN_CM);
    let world_z0 = min_z.saturating_sub(WORLD_MARGIN_CM);
    let world_z1 = max_z.saturating_add(WORLD_MARGIN_CM);

    let mut xs = Vec::with_capacity(lots.len() * 2 + 2);
    xs.push(world_x0);
    xs.push(world_x1);
    for l in lots {
        xs.push(l.rect.x0);
        xs.push(l.rect.x1);
    }
    xs.sort_unstable();
    xs.dedup();

    let mut regions = Vec::new();
    for pair in xs.windows(2) {
        let (xa, xb) = (pair[0], pair[1]);
        if xb - xa < 2 {
            continue;
        }
        let mut active: Vec<&PlacedLot> = lots
            .iter()
            .filter(|l| l.rect.x0 <= xa && xb <= l.rect.x1)
            .collect();
        active.sort_by_key(|l| (l.rect.z0, l.rect.z1, l.lot_id));

        let mut cur_z = world_z0;
        for l in active {
            if l.rect.z0 > cur_z {
                if let Some(r) = RectCm::new(xa, xb, cur_z, l.rect.z0) {
                    if r.depth() >= 2 {
                        regions.push(r);
                    }
                }
            }
            cur_z = cur_z.max(l.rect.z1);
        }
        if world_z1 > cur_z {
            if let Some(r) = RectCm::new(xa, xb, cur_z, world_z1) {
                if r.depth() >= 2 {
                    regions.push(r);
                }
            }
        }
    }
    regions
}

fn split_rect_by_cuts(rect: RectCm, x_cuts: &[i32], z_cuts: &[i32]) -> Vec<RectCm> {
    let mut xs = vec![rect.x0, rect.x1];
    for &x in x_cuts {
        if x > rect.x0 && x < rect.x1 {
            xs.push(x);
        }
    }
    xs.sort_unstable();
    xs.dedup();

    let mut zs = vec![rect.z0, rect.z1];
    for &z in z_cuts {
        if z > rect.z0 && z < rect.z1 {
            zs.push(z);
        }
    }
    zs.sort_unstable();
    zs.dedup();

    let mut out = Vec::new();
    for xpair in xs.windows(2) {
        if xpair[1] - xpair[0] < 2 {
            continue;
        }
        for zpair in zs.windows(2) {
            if zpair[1] - zpair[0] < 2 {
                continue;
            }
            if let Some(sub) = RectCm::new(xpair[0], xpair[1], zpair[0], zpair[1]) {
                out.push(sub);
            }
        }
    }
    if out.is_empty() {
        out.push(rect);
    }
    out
}

fn isolate_multi_lot_world_rect(
    rect: RectCm,
    touching_lots: &[(usize, i32)],
    lots: &[PlacedLot],
) -> Vec<(RectCm, i32)> {
    // Collect lot boundaries along X and Z to split shared edges cleanly.
    let mut x_cuts = Vec::new();
    let mut z_cuts = Vec::new();
    for &(lot_idx, _) in touching_lots {
        let lr = lots[lot_idx].rect;
        x_cuts.push(lr.x0);
        x_cuts.push(lr.x1);
        z_cuts.push(lr.z0);
        z_cuts.push(lr.z1);
    }
    let mut pieces = split_rect_by_cuts(rect, &x_cuts, &z_cuts);

    // If any piece still touches >= 2 lots with different Y elevations, halve it along its longer axis.
    let mut queue = Vec::new();
    for p in pieces.drain(..) {
        queue.push(p);
    }
    let mut resolved: Vec<(RectCm, i32)> = Vec::new();
    let mut passes = 0usize;
    while let Some(piece) = queue.pop() {
        passes += 1;
        let mut touching: Vec<(usize, i32)> = Vec::new();
        for &(lot_idx, y_cm) in touching_lots {
            if shared_boundary_edge(&piece, &lots[lot_idx].rect).is_some() {
                touching.push((lot_idx, y_cm));
            }
        }
        let distinct_ys: BTreeSet<i32> = touching.iter().map(|(_, y)| *y).collect();
        if distinct_ys.len() <= 1 || passes > 64 {
            let y_cm = touching.first().map_or(lots[touching_lots[0].0].y_cm, |(_, y)| *y);
            resolved.push((piece, y_cm));
            continue;
        }
        if piece.width() >= piece.depth() && piece.width() >= 4 {
            let mid_x = (i64::from(piece.x0) + i64::from(piece.x1)) / 2;
            let mx = mid_x as i32;
            if let (Some(a), Some(b)) = (
                RectCm::new(piece.x0, mx, piece.z0, piece.z1),
                RectCm::new(mx, piece.x1, piece.z0, piece.z1),
            ) {
                queue.push(a);
                queue.push(b);
                continue;
            }
        } else if piece.depth() >= 4 {
            let mid_z = (i64::from(piece.z0) + i64::from(piece.z1)) / 2;
            let mz = mid_z as i32;
            if let (Some(a), Some(b)) = (
                RectCm::new(piece.x0, piece.x1, piece.z0, mz),
                RectCm::new(piece.x0, piece.x1, mz, piece.z1),
            ) {
                queue.push(a);
                queue.push(b);
                continue;
            }
        }
        let y_cm = touching.first().map_or(lots[touching_lots[0].0].y_cm, |(_, y)| *y);
        resolved.push((piece, y_cm));
    }
    resolved
}

fn prepare_world_regions_with_elevations(
    lots: &[PlacedLot],
    raw_regions: Vec<RectCm>,
    default_y_cm: i32,
) -> Vec<(RectCm, i32)> {
    let mut out = Vec::with_capacity(raw_regions.len());
    for reg in raw_regions {
        let touching: Vec<(usize, i32)> = lots
            .iter()
            .enumerate()
            .filter_map(|(li, l)| shared_boundary_edge(&reg, &l.rect).map(|_| (li, l.y_cm)))
            .collect();
        if touching.is_empty() {
            out.push((reg, default_y_cm));
            continue;
        }
        let ys: BTreeSet<i32> = touching.iter().map(|(_, y)| *y).collect();
        if ys.len() <= 1 {
            out.push((reg, touching[0].1));
        } else {
            out.extend(isolate_multi_lot_world_rect(reg, &touching, lots));
        }
    }
    out
}

fn edge_distance_mm(a: &RectCm, y_a: i32, b: &RectCm, y_b: i32) -> u64 {
    let ca = a.center_xz();
    let cb = b.center_xz();
    sim96_kernel_cleanroom::routing_astar::ast_octile_mm((ca.0, y_a, ca.1), (cb.0, y_b, cb.1))
}

fn select_spanning_world_regions(
    lots: &[PlacedLot],
    regions: &[(RectCm, i32)],
) -> Vec<usize> {
    let lot_count = lots.len();
    if lot_count <= 1 || regions.is_empty() {
        return Vec::new();
    }
    let total_nodes = lot_count + regions.len();
    let mut adj: Vec<Vec<(usize, u64)>> = vec![Vec::new(); total_nodes];

    // Lot <-> Lot direct edges only when elevations match (cross-lot shared edge requires equal Y).
    for i in 0..lot_count {
        for j in (i + 1)..lot_count {
            if lots[i].y_cm == lots[j].y_cm
                && shared_boundary_edge(&lots[i].rect, &lots[j].rect).is_some()
            {
                let d = edge_distance_mm(&lots[i].rect, lots[i].y_cm, &lots[j].rect, lots[j].y_cm);
                adj[i].push((j, d));
                adj[j].push((i, d));
            }
        }
    }
    // Lot <-> WorldRegion edges only when elevations match (cross-lot shared edge requires equal Y).
    for i in 0..lot_count {
        for (r_idx, (reg, reg_y)) in regions.iter().enumerate() {
            if lots[i].y_cm == *reg_y && shared_boundary_edge(&lots[i].rect, reg).is_some() {
                let node = lot_count + r_idx;
                let d = edge_distance_mm(&lots[i].rect, lots[i].y_cm, reg, *reg_y);
                adj[i].push((node, d));
                adj[node].push((i, d));
            }
        }
    }
    // WorldRegion <-> WorldRegion edges (same world_lot_id: cross_lot=false, any Y elevation delta OK).
    for i in 0..regions.len() {
        for j in (i + 1)..regions.len() {
            if shared_boundary_edge(&regions[i].0, &regions[j].0).is_some() {
                let d = edge_distance_mm(
                    &regions[i].0,
                    regions[i].1,
                    &regions[j].0,
                    regions[j].1,
                );
                let ni = lot_count + i;
                let nj = lot_count + j;
                adj[ni].push((nj, d));
                adj[nj].push((ni, d));
            }
        }
    }

    // Multi-source Dijkstra Steiner tree: connect lot 0 to all remaining lots deterministically.
    let mut connected_lots: BTreeSet<usize> = BTreeSet::new();
    let mut selected_regions: BTreeSet<usize> = BTreeSet::new();
    connected_lots.insert(0);

    while connected_lots.len() < lot_count {
        let mut dist: Vec<u64> = vec![u64::MAX; total_nodes];
        let mut prev: Vec<Option<usize>> = vec![None; total_nodes];
        let mut heap: BinaryHeap<Reverse<(u64, usize)>> = BinaryHeap::new();

        for &l in &connected_lots {
            dist[l] = 0;
            heap.push(Reverse((0, l)));
        }
        for &r in &selected_regions {
            let n = lot_count + r;
            dist[n] = 0;
            heap.push(Reverse((0, n)));
        }

        let mut found_lot: Option<usize> = None;
        while let Some(Reverse((d, u))) = heap.pop() {
            if d > dist[u] {
                continue;
            }
            if u < lot_count && !connected_lots.contains(&u) {
                found_lot = Some(u);
                break;
            }
            for &(v, w) in &adj[u] {
                if v < lot_count && !connected_lots.contains(&v) && found_lot.is_some() {
                    continue;
                }
                let nd = d.saturating_add(w);
                if nd < dist[v] {
                    dist[v] = nd;
                    prev[v] = Some(u);
                    heap.push(Reverse((nd, v)));
                }
            }
        }

        let Some(target_lot) = found_lot else {
            break;
        };
        connected_lots.insert(target_lot);
        let mut cur = prev[target_lot];
        while let Some(node) = cur {
            if node >= lot_count {
                selected_regions.insert(node - lot_count);
            }
            cur = prev[node];
        }
    }
    selected_regions.into_iter().collect()
}

/// Project a decoded [`NhdWorldSnapshot`] and [`WorldSpatialStore`] into a
/// validated cleanroom `SIMNAV01` graph, binary blob, and `Bindings`.
pub fn project_nhd_to_simnav(
    snapshot: &NhdWorldSnapshot,
    spatial: &WorldSpatialStore,
    epoch: u64,
    generation: u64,
    actors: &[(u64, SimId)],
    keys_held: &[u16],
) -> Result<NhdNavProjection, NhdNavBridgeError> {
    if spatial.lots.is_empty() {
        return Err(NhdNavBridgeError::NoLots);
    }

    let mut placed_lots: Vec<PlacedLot> = Vec::new();
    for lot_spatial in spatial.lots.values() {
        let rotation_millirad = snapshot
            .lots
            .get(&lot_spatial.lot_id)
            .map_or(0, |l| l.rotation_millirad);
        let raw_rect = lot_rect_cm(lot_spatial, rotation_millirad)?;
        let Some(rect) = trim_non_overlapping(raw_rect, &placed_lots) else {
            continue;
        };
        let (ground_rooms, upper_levels) = collect_lot_rooms(snapshot, lot_spatial);
        placed_lots.push(PlacedLot {
            lot_id: lot_spatial.lot_id,
            rect,
            y_cm: quantize_axis_mm(lot_spatial.base_terrain_y_mm),
            ground_rooms,
            upper_levels,
        });
    }

    if placed_lots.is_empty() {
        return Err(NhdNavBridgeError::NoLots);
    }

    let lot_count = placed_lots.len();
    let max_cells_per_lot = ((12_000usize / lot_count).clamp(1, MAX_LOT_CELL_CAP)).min(u16::MAX as usize);
    let world_lot_id = if placed_lots.iter().any(|l| l.lot_id == 0) {
        u64::MAX
    } else {
        0
    };
    let default_y_cm = quantize_axis_mm(spatial.world_terrain_y_mm);

    let mut raw_cells: Vec<RawCell> = Vec::new();
    let mut raw_portals: Vec<RawPortal> = Vec::new();
    let mut lot_ground_cells: Vec<Vec<usize>> = Vec::with_capacity(lot_count);
    let mut lot_room_cell_map: BTreeMap<(u64, u64, i16), usize> = BTreeMap::new();
    let mut next_synth_door_seq: u64 = 1;

    // 1. Project per-lot rooms and levels into non-overlapping planar cells.
    for lot in &placed_lots {
        let has_explicit_doors = spatial.doors.values().any(|d| d.lot_id == lot.lot_id);
        let mut lot_cells_used = 0usize;
        let max_width_strips = ((lot.rect.width() / 2).max(1) as usize).min(max_cells_per_lot);

        let ground_budget = if !lot.upper_levels.is_empty() && max_width_strips > 1 {
            max_width_strips - 1
        } else {
            max_width_strips
        };

        let mut ground_room_ids: Vec<u64> = lot
            .ground_rooms
            .iter()
            .copied()
            .take(ground_budget.max(1))
            .collect();

        // Ensure even a 1-lot 1-room world gets 2 walkable cells when wide enough.
        let split_single_room = lot_count == 1
            && ground_room_ids.len() == 1
            && lot.upper_levels.is_empty()
            && lot.rect.width() >= 4;
        if split_single_room {
            ground_room_ids.push(ground_room_ids[0]);
        }

        let n_ground = ground_room_ids.len();
        let mut this_lot_ground_cells = Vec::with_capacity(n_ground);
        for (i, &room_id) in ground_room_ids.iter().enumerate() {
            let sx0 = lot.rect.x0 + ((lot.rect.width() * i as i64) / n_ground as i64) as i32;
            let sx1 = if i + 1 == n_ground {
                lot.rect.x1
            } else {
                lot.rect.x0 + ((lot.rect.width() * (i + 1) as i64) / n_ground as i64) as i32
            };
            let cell_rect = RectCm::new(sx0, sx1, lot.rect.z0, lot.rect.z1)
                .ok_or(NhdNavBridgeError::InvalidBounds("degenerate room strip"))?;
            let cell_idx = raw_cells.len();
            raw_cells.push(RawCell {
                lot_id: lot.lot_id,
                domain_room_id: room_id,
                level: 0,
                is_world_transit: false,
                rect: cell_rect,
                y_cm: lot.y_cm,
            });
            lot_room_cell_map
                .entry((lot.lot_id, room_id, 0))
                .or_insert(cell_idx);
            this_lot_ground_cells.push(cell_idx);
            lot_cells_used += 1;
        }

        // Connect adjacent ground cells on this lot.
        if !has_explicit_doors {
            for pair in this_lot_ground_cells.windows(2) {
                let (ca, cb) = (pair[0], pair[1]);
                let shared = shared_boundary_edge(&raw_cells[ca].rect, &raw_cells[cb].rect)
                    .ok_or(NhdNavBridgeError::InvalidBounds("adjacent lot rooms lack shared edge"))?;
                let same_room = raw_cells[ca].domain_room_id == raw_cells[cb].domain_room_id;
                if same_room {
                    raw_portals.push(RawPortal {
                        cell_a: ca,
                        cell_b: cb,
                        path_type: PATHTYPE_SIM_PATH,
                        door_id: 0,
                        jamb_a_cm: shared.jamb_a_cm,
                        jamb_b_cm: shared.jamb_b_cm,
                        portal_y_cm: lot.y_cm,
                        width_cm: shared.width_cm,
                        lock_key: 0,
                        entry_slot: 0,
                        exit_slot: 0,
                    });
                } else {
                    let door_id = SYNTHETIC_DOOR_BASE_GUID + next_synth_door_seq;
                    next_synth_door_seq += 1;
                    raw_portals.push(RawPortal {
                        cell_a: ca,
                        cell_b: cb,
                        path_type: PATHTYPE_DOOR_PORTAL,
                        door_id,
                        jamb_a_cm: shared.jamb_a_cm,
                        jamb_b_cm: shared.jamb_b_cm,
                        portal_y_cm: lot.y_cm,
                        width_cm: shared.width_cm,
                        lock_key: 0,
                        entry_slot: 1,
                        exit_slot: 2,
                    });
                }
            }
        }

        // Upper levels (level > 0) within remaining lot cell budget.
        let mut prev_level_anchor = this_lot_ground_cells[0];
        for (lvl, rooms_on_lvl) in &lot.upper_levels {
            if lot_cells_used >= max_cells_per_lot {
                break;
            }
            let remaining = (max_cells_per_lot - lot_cells_used)
                .min((lot.rect.width() / 2).max(1) as usize);
            let taken: Vec<u64> = rooms_on_lvl.iter().copied().take(remaining).collect();
            if taken.is_empty() {
                break;
            }
            let lvl_y_cm = lot.y_cm.saturating_add(i32::from(*lvl).saturating_mul(STORY_HEIGHT_CM));
            let n_lvl = taken.len();
            let mut lvl_cells = Vec::with_capacity(n_lvl);
            for (i, &room_id) in taken.iter().enumerate() {
                let sx0 = lot.rect.x0 + ((lot.rect.width() * i as i64) / n_lvl as i64) as i32;
                let sx1 = if i + 1 == n_lvl {
                    lot.rect.x1
                } else {
                    lot.rect.x0 + ((lot.rect.width() * (i + 1) as i64) / n_lvl as i64) as i32
                };
                let cell_rect = RectCm::new(sx0, sx1, lot.rect.z0, lot.rect.z1)
                    .ok_or(NhdNavBridgeError::InvalidBounds("degenerate upper room strip"))?;
                let cell_idx = raw_cells.len();
                raw_cells.push(RawCell {
                    lot_id: lot.lot_id,
                    domain_room_id: room_id,
                    level: *lvl,
                    is_world_transit: false,
                    rect: cell_rect,
                    y_cm: lvl_y_cm,
                });
                lot_room_cell_map
                    .entry((lot.lot_id, room_id, *lvl))
                    .or_insert(cell_idx);
                lvl_cells.push(cell_idx);
                lot_cells_used += 1;
            }
            if !has_explicit_doors {
                for pair in lvl_cells.windows(2) {
                    let (ca, cb) = (pair[0], pair[1]);
                    let shared = shared_boundary_edge(&raw_cells[ca].rect, &raw_cells[cb].rect)
                        .ok_or(NhdNavBridgeError::InvalidBounds("adjacent upper rooms lack shared edge"))?;
                    let door_id = SYNTHETIC_DOOR_BASE_GUID + next_synth_door_seq;
                    next_synth_door_seq += 1;
                    raw_portals.push(RawPortal {
                        cell_a: ca,
                        cell_b: cb,
                        path_type: PATHTYPE_DOOR_PORTAL,
                        door_id,
                        jamb_a_cm: shared.jamb_a_cm,
                        jamb_b_cm: shared.jamb_b_cm,
                        portal_y_cm: lvl_y_cm,
                        width_cm: shared.width_cm,
                        lock_key: 0,
                        entry_slot: 1,
                        exit_slot: 2,
                    });
                }
                // Connect previous story anchor to this upper story anchor via stair/landing path.
                let anchor_b = lvl_cells[0];
                let c_a = raw_cells[prev_level_anchor].rect.center_xz();
                let c_b = raw_cells[anchor_b].rect.center_xz();
                raw_portals.push(RawPortal {
                    cell_a: prev_level_anchor,
                    cell_b: anchor_b,
                    path_type: PATHTYPE_SIM_PATH,
                    door_id: 0,
                    jamb_a_cm: [c_a.0, c_a.1],
                    jamb_b_cm: [c_b.0, c_b.1],
                    portal_y_cm: raw_cells[prev_level_anchor].y_cm,
                    width_cm: 100,
                    lock_key: 0,
                    entry_slot: 0,
                    exit_slot: 0,
                });
            }
            prev_level_anchor = lvl_cells[0];
        }

        // Wire explicit WorldSpatialStore doors for this lot if present.
        if has_explicit_doors {
            for door in spatial.doors.values().filter(|d| d.lot_id == lot.lot_id) {
                if door.room_a < 0 || door.room_b < 0 {
                    continue;
                }
                let Some(&ca) =
                    lot_room_cell_map.get(&(lot.lot_id, door.room_a as u64, i16::from(door.level_a)))
                else {
                    continue;
                };
                let Some(&cb) =
                    lot_room_cell_map.get(&(lot.lot_id, door.room_b as u64, i16::from(door.level_b)))
                else {
                    continue;
                };
                if ca == cb {
                    continue;
                }
                let shared = shared_boundary_edge(&raw_cells[ca].rect, &raw_cells[cb].rect);
                let (jamb_a_cm, jamb_b_cm, width_cm) = match shared {
                    Some(edge) => (edge.jamb_a_cm, edge.jamb_b_cm, edge.width_cm),
                    None => {
                        let pa = raw_cells[ca].rect.center_xz();
                        let pb = raw_cells[cb].rect.center_xz();
                        ([pa.0, pa.1], [pb.0, pb.1], 100)
                    }
                };
                let lock_key = if door.locked && door.lock_key == 0 {
                    u16::MAX
                } else if door.locked {
                    door.lock_key
                } else {
                    0
                };
                raw_portals.push(RawPortal {
                    cell_a: ca,
                    cell_b: cb,
                    path_type: PATHTYPE_DOOR_PORTAL,
                    door_id: door.door_id.0,
                    jamb_a_cm,
                    jamb_b_cm,
                    portal_y_cm: raw_cells[ca].y_cm,
                    width_cm,
                    lock_key,
                    entry_slot: 1,
                    exit_slot: 2,
                });
            }
        }

        lot_ground_cells.push(this_lot_ground_cells);
    }

    // 2. Multi-lot world transit cells and cross-lot physical boundary connectors.
    let mut world_transit_cell_count = 0usize;
    if lot_count > 1 {
        let raw_regions = build_x_slab_world_regions(&placed_lots);
        let prepared_regions =
            prepare_world_regions_with_elevations(&placed_lots, raw_regions, default_y_cm);
        let selected_indices = select_spanning_world_regions(&placed_lots, &prepared_regions);

        let mut world_cell_indices: Vec<usize> = Vec::new();
        for &r_idx in &selected_indices {
            let (sub_rect, sub_y) = prepared_regions[r_idx];
            if world_transit_cell_count >= MAX_WORLD_CELL_BUDGET {
                break;
            }
            let cell_idx = raw_cells.len();
            raw_cells.push(RawCell {
                lot_id: world_lot_id,
                domain_room_id: 0,
                level: 0,
                is_world_transit: true,
                rect: sub_rect,
                y_cm: sub_y,
            });
            world_cell_indices.push(cell_idx);
            world_transit_cell_count += 1;
        }

        // Connect world-to-world adjacent cells (same lot_id = world_lot_id, cross_lot = false).
        for i in 0..world_cell_indices.len() {
            for j in (i + 1)..world_cell_indices.len() {
                let (ca, cb) = (world_cell_indices[i], world_cell_indices[j]);
                if let Some(edge) = shared_boundary_edge(&raw_cells[ca].rect, &raw_cells[cb].rect) {
                    raw_portals.push(RawPortal {
                        cell_a: ca,
                        cell_b: cb,
                        path_type: PATHTYPE_SIM_PATH,
                        door_id: 0,
                        jamb_a_cm: edge.jamb_a_cm,
                        jamb_b_cm: edge.jamb_b_cm,
                        portal_y_cm: raw_cells[ca].y_cm,
                        width_cm: edge.width_cm,
                        lock_key: 0,
                        entry_slot: 0,
                        exit_slot: 0,
                    });
                }
            }
        }

        // Connect every touching lot ground cell <-> world transit cell (with equal Y!)
        // through a dedicated lot-boundary door portal so multi-lot navigation opens and
        // traverses deterministic lot-entry portals even on single-room lots.
        for (li, ground_cells) in lot_ground_cells.iter().enumerate() {
            let lot_y = placed_lots[li].y_cm;
            for &wc in &world_cell_indices {
                if raw_cells[wc].y_cm != lot_y {
                    continue;
                }
                for &lc in ground_cells {
                    if let Some(edge) = shared_boundary_edge(&raw_cells[lc].rect, &raw_cells[wc].rect) {
                        let door_id = SYNTHETIC_DOOR_BASE_GUID + next_synth_door_seq;
                        next_synth_door_seq += 1;
                        raw_portals.push(RawPortal {
                            cell_a: lc,
                            cell_b: wc,
                            path_type: PATHTYPE_DOOR_PORTAL,
                            door_id,
                            jamb_a_cm: edge.jamb_a_cm,
                            jamb_b_cm: edge.jamb_b_cm,
                            portal_y_cm: lot_y,
                            width_cm: edge.width_cm,
                            lock_key: 0,
                            entry_slot: 1,
                            exit_slot: 2,
                        });
                    }
                }
            }
        }

        // Connect directly touching lots when they share the exact same elevation.
        for i in 0..lot_count {
            for j in (i + 1)..lot_count {
                if placed_lots[i].y_cm != placed_lots[j].y_cm {
                    continue;
                }
                for &ca in &lot_ground_cells[i] {
                    for &cb in &lot_ground_cells[j] {
                        if let Some(edge) = shared_boundary_edge(&raw_cells[ca].rect, &raw_cells[cb].rect) {
                            let door_id = SYNTHETIC_DOOR_BASE_GUID + next_synth_door_seq;
                            next_synth_door_seq += 1;
                            raw_portals.push(RawPortal {
                                cell_a: ca,
                                cell_b: cb,
                                path_type: PATHTYPE_DOOR_PORTAL,
                                door_id,
                                jamb_a_cm: edge.jamb_a_cm,
                                jamb_b_cm: edge.jamb_b_cm,
                                portal_y_cm: placed_lots[i].y_cm,
                                width_cm: edge.width_cm,
                                lock_key: 0,
                                entry_slot: 1,
                                exit_slot: 2,
                            });
                        }
                    }
                }
            }
        }
    }

    if raw_cells.len() > NAV_MAX_CELLS as usize || raw_cells.len() * 4 > MAX_TOTAL_VERTICES {
        return Err(NhdNavBridgeError::CellBudgetExceeded {
            cells: raw_cells.len(),
            max: (MAX_TOTAL_VERTICES / 4).min(NAV_MAX_CELLS as usize),
        });
    }
    if raw_portals.len() > NAV_MAX_PORTALS as usize {
        return Err(NhdNavBridgeError::CellBudgetExceeded {
            cells: raw_portals.len(),
            max: NAV_MAX_PORTALS as usize,
        });
    }

    // 3. Group cells into dense NavRooms (real lots first, world-transit last).
    type RoomKey = (bool, u64, i16, u64);
    let mut grouped: BTreeMap<RoomKey, Vec<usize>> = BTreeMap::new();
    for (raw_idx, cell) in raw_cells.iter().enumerate() {
        let key = (
            cell.is_world_transit,
            cell.lot_id,
            cell.level,
            cell.domain_room_id,
        );
        grouped.entry(key).or_default().push(raw_idx);
    }

    let mut raw_to_final_cell = vec![0u32; raw_cells.len()];
    let mut nav_rooms: Vec<NavRoom> = Vec::with_capacity(grouped.len());
    let mut nav_cells: Vec<NavCell> = Vec::with_capacity(raw_cells.len());
    let mut nav_vertices: Vec<NavVertex> = Vec::with_capacity(raw_cells.len() * 4);
    let mut cell_bindings: Vec<CellBinding> = Vec::with_capacity(raw_cells.len());

    for (room_idx_usize, ((_, lot_id, level, domain_room_id), member_raw_indices)) in
        grouped.into_iter().enumerate()
    {
        let nav_room_id = u32::try_from(room_idx_usize)
            .map_err(|_| NhdNavBridgeError::Kernel(KernelError::NavFormatUnsupported))?;
        let cell_first = u16::try_from(nav_cells.len())
            .map_err(|_| NhdNavBridgeError::Kernel(KernelError::NavFormatUnsupported))?;
        let cell_len = u16::try_from(member_raw_indices.len())
            .map_err(|_| NhdNavBridgeError::Kernel(KernelError::NavFormatUnsupported))?;

        nav_rooms.push(NavRoom {
            room_id: nav_room_id,
            level,
            portal_first: 0,
            portal_len: 0,
            cell_first,
            cell_len,
            reserved: 0,
        });

        for raw_idx in member_raw_indices {
            let rc = &raw_cells[raw_idx];
            let cell_id = u32::try_from(nav_cells.len())
                .map_err(|_| NhdNavBridgeError::Kernel(KernelError::NavFormatUnsupported))?;
            let vertex_first = u16::try_from(nav_vertices.len())
                .map_err(|_| NhdNavBridgeError::Kernel(KernelError::NavFormatUnsupported))?;
            let r = rc.rect;
            let y = rc.y_cm;
            let verts = [
                NavVertex { x_cm: r.x0, y_cm: y, z_cm: r.z0 },
                NavVertex { x_cm: r.x0, y_cm: y, z_cm: r.z1 },
                NavVertex { x_cm: r.x1, y_cm: y, z_cm: r.z1 },
                NavVertex { x_cm: r.x1, y_cm: y, z_cm: r.z0 },
            ];
            let sum_x: i64 = verts.iter().map(|v| i64::from(v.x_cm)).sum();
            let sum_y: i64 = verts.iter().map(|v| i64::from(v.y_cm)).sum();
            let sum_z: i64 = verts.iter().map(|v| i64::from(v.z_cm)).sum();
            let centroid_cm = [(sum_x / 4) as i32, (sum_y / 4) as i32, (sum_z / 4) as i32];
            nav_vertices.extend_from_slice(&verts);
            nav_cells.push(NavCell {
                cell_id,
                room_id: nav_room_id,
                vertex_first,
                vertex_len: 4,
                portal_first: 0,
                portal_len: 0,
                centroid_cm,
                flags: 0,
            });
            cell_bindings.push(CellBinding {
                cell_id,
                lot_id,
                room_id: domain_room_id,
                level,
            });
            raw_to_final_cell[raw_idx] = cell_id;
        }
    }

    // 4. Remap portals to canonical cell_a < cell_b order and deduplicate pairs.
    let mut seen_pairs: BTreeSet<(u32, u32, u32, u64)> = BTreeSet::new();
    let mut remapped_portals: Vec<RawPortal> = Vec::with_capacity(raw_portals.len());
    for rp in raw_portals {
        let fa = raw_to_final_cell[rp.cell_a];
        let fb = raw_to_final_cell[rp.cell_b];
        if fa == fb {
            continue;
        }
        let (ca, cb, entry_slot, exit_slot) = if fa < fb {
            (fa, fb, rp.entry_slot, rp.exit_slot)
        } else {
            (fb, fa, rp.exit_slot, rp.entry_slot)
        };
        if !seen_pairs.insert((ca, cb, rp.path_type, rp.door_id)) {
            continue;
        }
        remapped_portals.push(RawPortal {
            cell_a: ca as usize,
            cell_b: cb as usize,
            path_type: rp.path_type,
            door_id: rp.door_id,
            jamb_a_cm: rp.jamb_a_cm,
            jamb_b_cm: rp.jamb_b_cm,
            portal_y_cm: rp.portal_y_cm,
            width_cm: rp.width_cm,
            lock_key: rp.lock_key,
            entry_slot,
            exit_slot,
        });
    }
    remapped_portals.sort_by_key(|p| (p.cell_a, p.cell_b, p.path_type, p.door_id));

    let mut nav_portals: Vec<NavPortal> = Vec::with_capacity(remapped_portals.len());
    let mut portal_bindings: Vec<PortalBinding> = Vec::with_capacity(remapped_portals.len());
    let mut projected_doors: Vec<ProjectedDoor> = Vec::new();
    let mut validated_door_objects: Vec<(u64, [f32; 3], u64)> = Vec::new();
    let mut cross_lot_portal_count = 0usize;
    let mut door_portal_count = 0usize;

    for (p_idx, rp) in remapped_portals.into_iter().enumerate() {
        let portal_id = u32::try_from(p_idx)
            .map_err(|_| NhdNavBridgeError::Kernel(KernelError::NavFormatUnsupported))?;
        let cell_a = rp.cell_a as u32;
        let cell_b = rp.cell_b as u32;
        let cross_lot = cell_bindings[rp.cell_a].lot_id != cell_bindings[rp.cell_b].lot_id;
        if cross_lot {
            cross_lot_portal_count += 1;
        }
        if rp.path_type & 0x8000_0000 != 0 {
            door_portal_count += 1;
            if rp.door_id == 0 || rp.width_cm < 2 {
                return Err(NhdNavBridgeError::InvalidBounds(
                    "door portal requires nonzero door_id and width >= 2 cm",
                ));
            }
            let ca = &nav_cells[rp.cell_a];
            let cb = &nav_cells[rp.cell_b];
            let jamb_a_ok = cell_contains_cm_xz(ca, &nav_vertices, rp.jamb_a_cm[0], rp.jamb_a_cm[1])
                || cell_contains_cm_xz(cb, &nav_vertices, rp.jamb_a_cm[0], rp.jamb_a_cm[1]);
            let jamb_b_ok = cell_contains_cm_xz(ca, &nav_vertices, rp.jamb_b_cm[0], rp.jamb_b_cm[1])
                || cell_contains_cm_xz(cb, &nav_vertices, rp.jamb_b_cm[0], rp.jamb_b_cm[1]);
            if !jamb_a_ok || !jamb_b_ok {
                return Err(NhdNavBridgeError::InvalidBounds(
                    "door portal jambs lie outside endpoint cell bounds",
                ));
            }
            let lot_id = if cell_bindings[rp.cell_a].lot_id != world_lot_id {
                cell_bindings[rp.cell_a].lot_id
            } else {
                cell_bindings[rp.cell_b].lot_id
            };
            let mx_cm = ((i64::from(rp.jamb_a_cm[0]) + i64::from(rp.jamb_b_cm[0])) / 2) as i32;
            let mz_cm = ((i64::from(rp.jamb_a_cm[1]) + i64::from(rp.jamb_b_cm[1])) / 2) as i32;
            let position_mm = [
                mx_cm.saturating_mul(10),
                rp.portal_y_cm.saturating_mul(10),
                mz_cm.saturating_mul(10),
            ];
            let position_m = [
                (i64::from(rp.jamb_a_cm[0]) + i64::from(rp.jamb_b_cm[0])) as f32 / 200.0,
                rp.portal_y_cm as f32 / 100.0,
                (i64::from(rp.jamb_a_cm[1]) + i64::from(rp.jamb_b_cm[1])) as f32 / 200.0,
            ];
            let locked = rp.lock_key != 0 && !keys_held.contains(&rp.lock_key);
            projected_doors.push(ProjectedDoor {
                door_id: rp.door_id,
                portal_id,
                lot_id,
                cell_a,
                cell_b,
                cross_lot,
                locked,
                lock_key: rp.lock_key,
                position_mm,
                position_m,
            });
            validated_door_objects.push((rp.door_id, position_m, lot_id));
        }
        nav_portals.push(NavPortal {
            portal_id,
            cell_a,
            cell_b,
            path_type: rp.path_type,
            door_id: rp.door_id,
            jamb_a_cm: rp.jamb_a_cm,
            jamb_b_cm: rp.jamb_b_cm,
            portal_y_cm: rp.portal_y_cm,
            width_cm: rp.width_cm,
            lock_key: rp.lock_key,
        });
        portal_bindings.push(PortalBinding {
            portal_id,
            object_id: rp.door_id,
            entry_slot: rp.entry_slot,
            exit_slot: rp.exit_slot,
            cross_lot,
        });
    }
    let door_objects = validated_door_objects;

    let default_lot_id = placed_lots[0].lot_id;
    let world_seed = snapshot
        .stream_info
        .as_ref()
        .map_or(snapshot.fingerprint, |s| s.world_seed);
    let flags = NAV_FLAG_PORTALS_BIDIRECTIONAL
        | if cross_lot_portal_count > 0 || lot_count > 1 {
            NAV_FLAG_MULTI_LOT
        } else {
            0
        };

    let nav = SimNav {
        header: NavHeader {
            magic: *NAV_MAGIC,
            format_version: NAV_FORMAT_VERSION,
            flags,
            lot_id: default_lot_id,
            world_seed,
            ..NavHeader::default()
        },
        rooms: nav_rooms,
        cells: nav_cells,
        portals: nav_portals,
        templates: Vec::new(),
        vertices: nav_vertices,
    };

    let simnav_bytes = nav.to_bytes();
    let validated_nav = SimNav::load(&simnav_bytes)?;

    let bindings = Bindings {
        schema_version: 1,
        epoch,
        generation,
        provenance: Provenance::Authored,
        cells: cell_bindings,
        portals: portal_bindings,
        keys_held: keys_held.to_vec(),
        obstacles: Vec::new(),
        actors: actors.to_vec(),
    };

    // Validate through LiveNavigation::install so every runtime invariant is proven.
    let mut verifier = sim96_kernel_cleanroom::live_navigation::LiveNavigation::default();
    verifier.invalidate(epoch, false);
    verifier.install(&simnav_bytes, bindings.clone())?;

    let mut graph = validated_nav.to_graph(keys_held);
    for b in &bindings.cells {
        graph.cell_lots.insert(b.cell_id, b.lot_id);
    }

    let mut lot_targets = Vec::with_capacity(lot_count);
    for lot in &placed_lots {
        if let Some(binding) = bindings
            .cells
            .iter()
            .find(|c| c.lot_id == lot.lot_id && c.level == 0)
            .or_else(|| bindings.cells.iter().find(|c| c.lot_id == lot.lot_id))
        {
            let c = &validated_nav.cells[binding.cell_id as usize];
            lot_targets.push(LotNavTarget {
                lot_id: lot.lot_id,
                entry_cell_id: binding.cell_id,
                room_id: binding.room_id,
                level: binding.level,
                centroid_mm: [
                    c.centroid_cm[0].saturating_mul(10),
                    c.centroid_cm[1].saturating_mul(10),
                    c.centroid_cm[2].saturating_mul(10),
                ],
            });
        }
    }

    let mut default_actor_poses = Vec::with_capacity(actors.len());
    for (idx, &(wire_sim, _)) in actors.iter().enumerate() {
        let cell_idx = if idx == 0 {
            0usize
        } else if lot_targets.len() > 1 {
            let lot_idx = idx % lot_targets.len();
            lot_targets[lot_idx].entry_cell_id as usize
        } else {
            idx.min(validated_nav.cells.len().saturating_sub(1))
        };
        let c = &validated_nav.cells[cell_idx];
        let b = &bindings.cells[cell_idx];
        default_actor_poses.push(ActorSpawnPose {
            wire_sim,
            xyz_mm: [
                c.centroid_cm[0].saturating_mul(10),
                c.centroid_cm[1].saturating_mul(10),
                c.centroid_cm[2].saturating_mul(10),
            ],
            identity: (b.lot_id, b.room_id, b.level),
        });
    }

    let lot_objects =
        build_projected_lot_objects(&placed_lots, &validated_nav, &bindings, world_lot_id)?;

    let stats = NhdNavStats {
        lot_count,
        room_count: validated_nav.rooms.len(),
        cell_count: validated_nav.cells.len(),
        portal_count: validated_nav.portals.len(),
        cross_lot_portal_count,
        door_portal_count,
        world_transit_cell_count,
    };

    Ok(NhdNavProjection {
        nav: validated_nav,
        simnav_bytes,
        bindings,
        graph,
        stats,
        default_lot_id,
        lot_targets,
        door_objects,
        projected_doors,
        lot_objects,
        default_actor_poses,
    })
}
