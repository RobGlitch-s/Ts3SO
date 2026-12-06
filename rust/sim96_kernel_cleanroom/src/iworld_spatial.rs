#![forbid(unsafe_code)]
//! Cleanroom `IWorld` spatial, elevation, room-connectivity, and footprint store.
//!
//! Models the spatial invariants underlying `ScriptCore.World` / `RouteManager`
//! contracts in deterministic integer millimetres (`i32`):
//! - Terrain height (`get_terrain_height_mm`) vs per-level surface elevation
//!   (`get_level_height_mm`), explicitly distinguishing bare terrain from deck
//!   foundations (`is_deck_foundation_at_lot_loc`), interior/split-level
//!   platforms (`is_on_platform`), solid floors (`has_solid_floor`), and upper
//!   stories.
//! - Lot corner bounds (`LotCorners`) and floor-aware tile/room lookups
//!   (`get_lot_location_at_floor`, `get_room_id_at_pos_on_lot`).
//! - Bidirectional room-portal graph (`get_door_rooms`, `get_connected_rooms`,
//!   `set_portal_lock_status`) with key-gated lock status.
//! - Placed objects with AABB bounds and togglable named footprint boxes
//!   (`object_enable_footprint`, `object_get_footprint_extents`,
//!   `test_if_objects_intersect`, `test_object_placement`).
//! - Deterministic 64-bit FNV-1a state fingerprint (`fingerprint`).

use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fmt;

use crate::routing_astar::SimNav;
use crate::ObjectGuid;

const FNV_OFFSET: u64 = 0xCBF2_9CE4_8422_2325;
const FNV_PRIME: u64 = 0x0000_0100_0000_01B3;

/// Default tile side length in millimetres (`1.0 m`).
pub const DEFAULT_TILE_SIZE_MM: i32 = 1_000;
/// Default vertical snap tolerance in millimetres (`0.5 m`).
pub const DEFAULT_ELEVATION_TOLERANCE_MM: i32 = 500;
/// Invalid room sentinel matching managed `Lot.kInvalidRoomId` (`-1`).
pub const INVALID_ROOM_ID: i16 = -1;
/// Outside / unenclosed lot room ID (`0`).
pub const OUTSIDE_ROOM_ID: i16 = 0;

/// Structured errors for spatial mutations and queries.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SpatialError {
    /// Lot tile dimensions or tile size are non-positive.
    InvalidLotDimensions,
    /// Lot already exists in the store.
    DuplicateLot { lot_id: u64 },
    /// Referenced lot does not exist.
    UnknownLot { lot_id: u64 },
    /// Tile coordinate lies outside the lot's grid bounds.
    TileOutOfBounds { lot_id: u64, x: i32, z: i32 },
    /// Door/portal already registered.
    DuplicateDoor { door_id: ObjectGuid },
    /// Referenced door/portal does not exist.
    UnknownDoor { door_id: ObjectGuid },
    /// Placed object GUID already exists.
    DuplicateObject { guid: ObjectGuid },
    /// Axis-aligned bounding box has `min > max` on at least one axis.
    InvalidBounds,
}

impl fmt::Display for SpatialError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::InvalidLotDimensions => f.write_str("invalid lot dimensions or tile size"),
            Self::DuplicateLot { lot_id } => write!(f, "duplicate lot {lot_id}"),
            Self::UnknownLot { lot_id } => write!(f, "unknown lot {lot_id}"),
            Self::TileOutOfBounds { lot_id, x, z } => {
                write!(f, "tile ({x}, {z}) out of bounds for lot {lot_id}")
            }
            Self::DuplicateDoor { door_id } => write!(f, "duplicate door {}", door_id.0),
            Self::UnknownDoor { door_id } => write!(f, "unknown door {}", door_id.0),
            Self::DuplicateObject { guid } => write!(f, "duplicate object {}", guid.0),
            Self::InvalidBounds => f.write_str("invalid AABB bounds (min > max)"),
        }
    }
}

impl std::error::Error for SpatialError {}

/// Four world-space corner points `(x, y, z)` in millimetres defining a lot boundary.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct LotCorners {
    pub corners_mm: [[i32; 3]; 4],
}

impl LotCorners {
    /// Construct axis-aligned corners from `[min_x, min_z]` to `[max_x, max_z]` at `y_mm`.
    #[must_use]
    pub const fn from_rect_mm(min_x: i32, min_z: i32, max_x: i32, max_z: i32, y_mm: i32) -> Self {
        Self {
            corners_mm: [
                [min_x, y_mm, min_z],
                [min_x, y_mm, max_z],
                [max_x, y_mm, max_z],
                [max_x, y_mm, min_z],
            ],
        }
    }

    /// Minimum `[x, z]` coordinates across the four corners.
    #[must_use]
    pub fn min_xz_mm(&self) -> [i32; 2] {
        let mut min_x = self.corners_mm[0][0];
        let mut min_z = self.corners_mm[0][2];
        for c in &self.corners_mm[1..] {
            min_x = min_x.min(c[0]);
            min_z = min_z.min(c[2]);
        }
        [min_x, min_z]
    }

    /// Maximum `[x, z]` coordinates across the four corners.
    #[must_use]
    pub fn max_xz_mm(&self) -> [i32; 2] {
        let mut max_x = self.corners_mm[0][0];
        let mut max_z = self.corners_mm[0][2];
        for c in &self.corners_mm[1..] {
            max_x = max_x.max(c[0]);
            max_z = max_z.max(c[2]);
        }
        [max_x, max_z]
    }

    /// Convex 2D containment test in the XZ plane (boundary inclusive).
    #[must_use]
    pub fn contains_xz_mm(&self, x_mm: i32, z_mm: i32) -> bool {
        let mut sign = 0i8;
        for i in 0..4 {
            let a = self.corners_mm[i];
            let b = self.corners_mm[(i + 1) % 4];
            let cross = (i64::from(b[0]) - i64::from(a[0])) * (i64::from(z_mm) - i64::from(a[2]))
                - (i64::from(b[2]) - i64::from(a[2])) * (i64::from(x_mm) - i64::from(a[0]));
            if cross == 0 {
                continue;
            }
            let cur = if cross > 0 { 1 } else { -1 };
            if sign == 0 {
                sign = cur;
            } else if sign != cur {
                return false;
            }
        }
        let min_xz = self.min_xz_mm();
        let max_xz = self.max_xz_mm();
        x_mm >= min_xz[0] && x_mm <= max_xz[0] && z_mm >= min_xz[1] && z_mm <= max_xz[1]
    }
}

/// Grid-addressed location within a lot (`ScriptCore.LotLocation` equivalent).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct LotLocation {
    pub x: i32,
    pub z: i32,
    pub level: i8,
}

impl LotLocation {
    pub const INVALID: Self = Self {
        x: i32::MIN,
        z: i32::MIN,
        level: i8::MIN,
    };
}

/// Classification of the walkable surface at `(x, z, level)`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum FloorSurfaceKind {
    /// Bare unfloored terrain at `level == 0`.
    BareTerrain,
    /// Built ground-level or slab floor tile.
    SolidFloor,
    /// Raised deck or foundation structure (`IsDeckFoundationAtLotLoc == true`).
    DeckFoundation,
    /// Interior/exterior split-level platform (`IsOnPlatform == true`).
    Platform,
    /// Upper story or basement floor (`level != 0`).
    UpperStory,
}

impl FloorSurfaceKind {
    #[must_use]
    const fn tag(self) -> u8 {
        match self {
            Self::BareTerrain => 0,
            Self::SolidFloor => 1,
            Self::DeckFoundation => 2,
            Self::Platform => 3,
            Self::UpperStory => 4,
        }
    }
}

/// Per-cell spatial state at `(x, z, level)`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FloorCell {
    pub elevation_mm: i32,
    pub room_id: i16,
    pub surface: FloorSurfaceKind,
    pub has_solid_floor: bool,
}

impl FloorCell {
    /// Construct a cell whose flags derive consistently from `surface`.
    #[must_use]
    pub const fn new(elevation_mm: i32, room_id: i16, surface: FloorSurfaceKind) -> Self {
        let has_solid_floor = !matches!(surface, FloorSurfaceKind::BareTerrain);
        Self {
            elevation_mm,
            room_id,
            surface,
            has_solid_floor,
        }
    }
}

/// Explicit distinction between terrain height and elevated floor/surface height.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SurfaceQuery {
    /// Point sits on bare terrain (terrain height == surface height).
    BareTerrain { terrain_y_mm: i32, lot_id: Option<u64> },
    /// Point sits on a solid floor, deck foundation, platform, or upper story.
    ElevatedOrSolidSurface {
        lot_id: u64,
        location: LotLocation,
        room_id: i16,
        surface: FloorSurfaceKind,
        surface_y_mm: i32,
        terrain_y_mm: i32,
    },
    /// Point's Y does not match terrain or any valid floor within tolerance.
    Ungrounded {
        terrain_y_mm: i32,
        nearest_surface_y_mm: Option<i32>,
    },
}

/// Lot spatial definition stored inside [`WorldSpatialStore`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct LotSpatial {
    pub lot_id: u64,
    pub corners: LotCorners,
    pub origin_xz_mm: [i32; 2],
    pub tile_size_mm: i32,
    pub width_tiles: u16,
    pub depth_tiles: u16,
    pub base_terrain_y_mm: i32,
    pub terrain_overrides_mm: BTreeMap<(i32, i32), i32>,
    pub cells: BTreeMap<LotLocation, FloorCell>,
}

impl LotSpatial {
    /// Create an axis-aligned lot grounded at `base_terrain_y_mm`.
    pub fn new_axis_aligned(
        lot_id: u64,
        origin_xz_mm: [i32; 2],
        width_tiles: u16,
        depth_tiles: u16,
        tile_size_mm: i32,
        base_terrain_y_mm: i32,
    ) -> Result<Self, SpatialError> {
        if width_tiles == 0 || depth_tiles == 0 || tile_size_mm <= 0 {
            return Err(SpatialError::InvalidLotDimensions);
        }
        let span_x = i32::from(width_tiles)
            .checked_mul(tile_size_mm)
            .ok_or(SpatialError::InvalidLotDimensions)?;
        let span_z = i32::from(depth_tiles)
            .checked_mul(tile_size_mm)
            .ok_or(SpatialError::InvalidLotDimensions)?;
        let max_x = origin_xz_mm[0]
            .checked_add(span_x)
            .ok_or(SpatialError::InvalidLotDimensions)?;
        let max_z = origin_xz_mm[1]
            .checked_add(span_z)
            .ok_or(SpatialError::InvalidLotDimensions)?;
        Ok(Self {
            lot_id,
            corners: LotCorners::from_rect_mm(
                origin_xz_mm[0],
                origin_xz_mm[1],
                max_x,
                max_z,
                base_terrain_y_mm,
            ),
            origin_xz_mm,
            tile_size_mm,
            width_tiles,
            depth_tiles,
            base_terrain_y_mm,
            terrain_overrides_mm: BTreeMap::new(),
            cells: BTreeMap::new(),
        })
    }

    /// Map world `(x_mm, z_mm)` to tile `(tx, tz)` if within lot bounds.
    #[must_use]
    pub fn world_to_tile(&self, x_mm: i32, z_mm: i32) -> Option<(i32, i32)> {
        if !self.corners.contains_xz_mm(x_mm, z_mm) {
            return None;
        }
        let dx = i64::from(x_mm) - i64::from(self.origin_xz_mm[0]);
        let dz = i64::from(z_mm) - i64::from(self.origin_xz_mm[1]);
        if dx < 0 || dz < 0 {
            return None;
        }
        let tile = i64::from(self.tile_size_mm);
        let max_x = i64::from(self.width_tiles);
        let max_z = i64::from(self.depth_tiles);
        let tx = (dx / tile).min(max_x - 1);
        let tz = (dz / tile).min(max_z - 1);
        Some((tx as i32, tz as i32))
    }

    /// Check whether `(tx, tz)` lies inside the lot tile grid.
    #[must_use]
    pub fn in_tile_bounds(&self, tx: i32, tz: i32) -> bool {
        tx >= 0
            && tz >= 0
            && tx < i32::from(self.width_tiles)
            && tz < i32::from(self.depth_tiles)
    }

    /// Terrain height at tile `(tx, tz)` in millimetres.
    #[must_use]
    pub fn terrain_height_at_tile_mm(&self, tx: i32, tz: i32) -> i32 {
        self.terrain_overrides_mm
            .get(&(tx, tz))
            .copied()
            .unwrap_or(self.base_terrain_y_mm)
    }
}

/// Bidirectional door/portal connection between two rooms on a lot.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct DoorPortal {
    pub door_id: ObjectGuid,
    pub lot_id: u64,
    pub room_a: i16,
    pub room_b: i16,
    pub level_a: i8,
    pub level_b: i8,
    pub lock_key: u16,
    pub locked: bool,
}

/// 3D integer-millimetre axis-aligned bounding box.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct AabbMm {
    pub min_mm: [i32; 3],
    pub max_mm: [i32; 3],
}

impl AabbMm {
    /// Construct an AABB after verifying `min_mm <= max_mm` on all 3 axes.
    pub fn new(min_mm: [i32; 3], max_mm: [i32; 3]) -> Result<Self, SpatialError> {
        if min_mm[0] > max_mm[0] || min_mm[1] > max_mm[1] || min_mm[2] > max_mm[2] {
            return Err(SpatialError::InvalidBounds);
        }
        Ok(Self { min_mm, max_mm })
    }

    /// Positive-volume intersection check (`min < other.max && other.min < max`).
    #[must_use]
    pub const fn intersects(&self, other: &Self) -> bool {
        self.min_mm[0] < other.max_mm[0]
            && other.min_mm[0] < self.max_mm[0]
            && self.min_mm[1] < other.max_mm[1]
            && other.min_mm[1] < self.max_mm[1]
            && self.min_mm[2] < other.max_mm[2]
            && other.min_mm[2] < self.max_mm[2]
    }

    /// Inclusive point containment test.
    #[must_use]
    pub const fn contains_point(&self, p: [i32; 3]) -> bool {
        p[0] >= self.min_mm[0]
            && p[0] <= self.max_mm[0]
            && p[1] >= self.min_mm[1]
            && p[1] <= self.max_mm[1]
            && p[2] >= self.min_mm[2]
            && p[2] <= self.max_mm[2]
    }
}

/// Named togglable footprint box attached to a placed object.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FootprintBox {
    pub name_hash: u32,
    pub bounds_mm: AabbMm,
    pub level: i8,
    pub enabled: bool,
}

/// Object placed in the world with base AABB and named footprint boxes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PlacedObject {
    pub guid: ObjectGuid,
    pub lot_id: u64,
    pub position_mm: [i32; 3],
    pub bounds_mm: AabbMm,
    pub footprints: BTreeMap<u32, FootprintBox>,
}

impl PlacedObject {
    /// Active collision boxes: enabled footprints if the object defines any
    /// footprints; otherwise its base `bounds_mm` (if no footprints are defined).
    /// When footprints are defined and all disabled, yields no active collision boxes.
    #[must_use]
    pub fn active_collision_boxes(&self) -> Vec<AabbMm> {
        if self.footprints.is_empty() {
            return vec![self.bounds_mm];
        }
        self.footprints
            .values()
            .filter(|fp| fp.enabled)
            .map(|fp| fp.bounds_mm)
            .collect()
    }
}

/// Result of cleanroom `TestObjectPlacement` query.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PlacementResult {
    pub valid: bool,
    pub out_of_lot_bounds: bool,
    pub blocking_objects: Vec<ObjectGuid>,
}

/// Cleanroom `IWorld` spatial, elevation, room-graph, and footprint state store.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct WorldSpatialStore {
    pub world_terrain_y_mm: i32,
    pub lots: BTreeMap<u64, LotSpatial>,
    pub doors: BTreeMap<u64, DoorPortal>,
    pub objects: BTreeMap<u64, PlacedObject>,
}

fn fnv_u8(h: &mut u64, v: u8) {
    *h ^= u64::from(v);
    *h = h.wrapping_mul(FNV_PRIME);
}

fn fnv_bytes(h: &mut u64, bytes: &[u8]) {
    for &b in bytes {
        fnv_u8(h, b);
    }
}

impl WorldSpatialStore {
    /// Create an empty spatial store with default terrain height `0 mm`.
    #[must_use]
    pub fn new(world_terrain_y_mm: i32) -> Self {
        Self {
            world_terrain_y_mm,
            lots: BTreeMap::new(),
            doors: BTreeMap::new(),
            objects: BTreeMap::new(),
        }
    }

    /// Construct a cleanroom spatial store populated from a [`SimNav`] graph.
    #[must_use]
    pub fn from_simnav(nav: &SimNav) -> Self {
        let mut store = Self::new(0);
        let lot_id = nav.header.lot_id;
        let mut min_x = i32::MAX;
        let mut max_x = i32::MIN;
        let mut min_z = i32::MAX;
        let mut max_z = i32::MIN;
        for v in &nav.vertices {
            min_x = min_x.min(v.x_cm.saturating_mul(10));
            max_x = max_x.max(v.x_cm.saturating_mul(10));
            min_z = min_z.min(v.z_cm.saturating_mul(10));
            max_z = max_z.max(v.z_cm.saturating_mul(10));
        }
        if min_x <= max_x && min_z <= max_z {
            let width_tiles = ((i64::from(max_x) - i64::from(min_x)) / i64::from(DEFAULT_TILE_SIZE_MM))
                .clamp(1, i64::from(u16::MAX)) as u16;
            let depth_tiles = ((i64::from(max_z) - i64::from(min_z)) / i64::from(DEFAULT_TILE_SIZE_MM))
                .clamp(1, i64::from(u16::MAX)) as u16;
            if let Ok(mut lot) = LotSpatial::new_axis_aligned(
                lot_id,
                [min_x, min_z],
                width_tiles,
                depth_tiles,
                DEFAULT_TILE_SIZE_MM,
                0,
            ) {
                for cell in &nav.cells {
                    let level = nav
                        .rooms
                        .get(cell.room_id as usize)
                        .map_or(0i8, |r| i8::try_from(r.level).unwrap_or(0));
                    let x_mm = cell.centroid_cm[0].saturating_mul(10);
                    let y_mm = cell.centroid_cm[1].saturating_mul(10);
                    let z_mm = cell.centroid_cm[2].saturating_mul(10);
                    if let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) {
                        let surface = if level != 0 {
                            FloorSurfaceKind::UpperStory
                        } else if y_mm > lot.base_terrain_y_mm {
                            FloorSurfaceKind::DeckFoundation
                        } else {
                            FloorSurfaceKind::SolidFloor
                        };
                        let room_id = i16::try_from(cell.room_id).unwrap_or(OUTSIDE_ROOM_ID);
                        lot.cells.insert(
                            LotLocation { x: tx, z: tz, level },
                            FloorCell::new(y_mm, room_id, surface),
                        );
                    }
                }
                let _ = store.add_lot(lot);
            }
        }
        for p in &nav.portals {
            if p.door_id != 0 {
                let cell_a = nav.cells.get(p.cell_a as usize);
                let cell_b = nav.cells.get(p.cell_b as usize);
                let room_a = cell_a
                    .and_then(|c| i16::try_from(c.room_id).ok())
                    .unwrap_or(OUTSIDE_ROOM_ID);
                let room_b = cell_b
                    .and_then(|c| i16::try_from(c.room_id).ok())
                    .unwrap_or(OUTSIDE_ROOM_ID);
                let level_a = cell_a
                    .and_then(|c| nav.rooms.get(c.room_id as usize))
                    .and_then(|r| i8::try_from(r.level).ok())
                    .unwrap_or(0);
                let level_b = cell_b
                    .and_then(|c| nav.rooms.get(c.room_id as usize))
                    .and_then(|r| i8::try_from(r.level).ok())
                    .unwrap_or(0);
                let _ = store.add_door(DoorPortal {
                    door_id: ObjectGuid(p.door_id),
                    lot_id,
                    room_a,
                    room_b,
                    level_a,
                    level_b,
                    lock_key: p.lock_key,
                    locked: p.lock_key != 0,
                });
            }
        }
        store
    }

    /// Add a lot to the world store.
    pub fn add_lot(&mut self, lot: LotSpatial) -> Result<(), SpatialError> {
        if self.lots.contains_key(&lot.lot_id) {
            return Err(SpatialError::DuplicateLot { lot_id: lot.lot_id });
        }
        self.lots.insert(lot.lot_id, lot);
        Ok(())
    }

    /// Set terrain height override for a tile on `lot_id`.
    pub fn set_lot_terrain_height_mm(
        &mut self,
        lot_id: u64,
        x_mm: i32,
        z_mm: i32,
        height_mm: i32,
    ) -> Result<(), SpatialError> {
        let lot = self
            .lots
            .get_mut(&lot_id)
            .ok_or(SpatialError::UnknownLot { lot_id })?;
        let (tx, tz) = lot
            .world_to_tile(x_mm, z_mm)
            .ok_or(SpatialError::TileOutOfBounds {
                lot_id,
                x: x_mm,
                z: z_mm,
            })?;
        lot.terrain_overrides_mm.insert((tx, tz), height_mm);
        Ok(())
    }

    /// Insert or update a floor cell on `lot_id`.
    pub fn set_floor_cell(
        &mut self,
        lot_id: u64,
        loc: LotLocation,
        cell: FloorCell,
    ) -> Result<(), SpatialError> {
        let lot = self
            .lots
            .get_mut(&lot_id)
            .ok_or(SpatialError::UnknownLot { lot_id })?;
        if !lot.in_tile_bounds(loc.x, loc.z) {
            return Err(SpatialError::TileOutOfBounds {
                lot_id,
                x: loc.x,
                z: loc.z,
            });
        }
        lot.cells.insert(loc, cell);
        Ok(())
    }

    /// Register a bidirectional door/portal connecting two rooms.
    pub fn add_door(&mut self, door: DoorPortal) -> Result<(), SpatialError> {
        if self.doors.contains_key(&door.door_id.0) {
            return Err(SpatialError::DuplicateDoor {
                door_id: door.door_id,
            });
        }
        self.doors.insert(door.door_id.0, door);
        Ok(())
    }

    /// Place an object with optional named footprint boxes.
    pub fn place_object(&mut self, obj: PlacedObject) -> Result<(), SpatialError> {
        if self.objects.contains_key(&obj.guid.0) {
            return Err(SpatialError::DuplicateObject { guid: obj.guid });
        }
        self.objects.insert(obj.guid.0, obj);
        Ok(())
    }

    /// `IWorld.LotGetCorners` cleanroom equivalent.
    #[must_use]
    pub fn lot_corners(&self, lot_id: u64) -> Option<LotCorners> {
        self.lots.get(&lot_id).map(|lot| lot.corners)
    }

    /// Locate the lot containing `(x_mm, z_mm)` in the XZ plane.
    #[must_use]
    pub fn lot_at_xz_mm(&self, x_mm: i32, z_mm: i32) -> Option<&LotSpatial> {
        self.lots
            .values()
            .find(|lot| lot.corners.contains_xz_mm(x_mm, z_mm))
    }

    /// `IWorld.GetTerrainHeight(x, z)` cleanroom equivalent (terrain only, never floors/decks).
    #[must_use]
    pub fn get_terrain_height_mm(&self, x_mm: i32, z_mm: i32) -> i32 {
        if let Some(lot) = self.lot_at_xz_mm(x_mm, z_mm) {
            if let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) {
                return lot.terrain_height_at_tile_mm(tx, tz);
            }
            return lot.base_terrain_y_mm;
        }
        self.world_terrain_y_mm
    }

    /// `IWorld.GetLevelHeight(x, z, level)` cleanroom equivalent.
    ///
    /// Returns explicit floor/deck/platform/story elevation when present on a lot,
    /// falling back to terrain height only at `level == 0`.
    #[must_use]
    pub fn get_level_height_mm(&self, x_mm: i32, z_mm: i32, level: i8) -> Option<i32> {
        if let Some(lot) = self.lot_at_xz_mm(x_mm, z_mm) {
            if let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) {
                if let Some(cell) = lot.cells.get(&LotLocation { x: tx, z: tz, level }) {
                    return Some(cell.elevation_mm);
                }
            }
            if level == 0 {
                return Some(self.get_terrain_height_mm(x_mm, z_mm));
            }
            return None;
        }
        (level == 0).then_some(self.world_terrain_y_mm)
    }

    /// `IWorld.IsDeckFoundationAtLotLoc` cleanroom equivalent.
    #[must_use]
    pub fn is_deck_foundation_at_lot_loc(
        &self,
        lot_id: u64,
        x_mm: i32,
        z_mm: i32,
        level: i8,
    ) -> bool {
        let Some(lot) = self.lots.get(&lot_id) else {
            return false;
        };
        let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) else {
            return false;
        };
        lot.cells
            .get(&LotLocation { x: tx, z: tz, level })
            .is_some_and(|cell| cell.surface == FloorSurfaceKind::DeckFoundation)
    }

    /// `IWorld.IsOnPlatform(worldPos)` cleanroom equivalent.
    #[must_use]
    pub fn is_on_platform(&self, x_mm: i32, y_mm: i32, z_mm: i32, tolerance_mm: i32) -> bool {
        let tol = tolerance_mm.max(0);
        let Some(lot) = self.lot_at_xz_mm(x_mm, z_mm) else {
            return false;
        };
        let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) else {
            return false;
        };
        lot.cells.iter().any(|(loc, cell)| {
            loc.x == tx
                && loc.z == tz
                && cell.surface == FloorSurfaceKind::Platform
                && (cell.elevation_mm - y_mm).abs() <= tol
        })
    }

    /// `IWorld.HasSolidFloor(lotId, location)` cleanroom equivalent.
    #[must_use]
    pub fn has_solid_floor(&self, lot_id: u64, loc: LotLocation) -> bool {
        self.lots
            .get(&lot_id)
            .and_then(|lot| lot.cells.get(&loc))
            .is_some_and(|cell| cell.has_solid_floor)
    }

    /// `IWorld.GetLotLocationAtFloor(worldPos, ref location)` cleanroom equivalent.
    #[must_use]
    pub fn get_lot_location_at_floor(
        &self,
        x_mm: i32,
        y_mm: i32,
        z_mm: i32,
        tolerance_mm: i32,
    ) -> Option<(u64, LotLocation)> {
        let tol = tolerance_mm.max(0);
        let lot = self.lot_at_xz_mm(x_mm, z_mm)?;
        let (tx, tz) = lot.world_to_tile(x_mm, z_mm)?;

        let best = lot
            .cells
            .iter()
            .filter(|(loc, cell)| {
                loc.x == tx && loc.z == tz && (cell.elevation_mm - y_mm).abs() <= tol
            })
            .min_by_key(|(loc, cell)| ((cell.elevation_mm - y_mm).abs(), loc.level));
        if let Some((loc, _)) = best {
            return Some((lot.lot_id, *loc));
        }

        let terrain_y = lot.terrain_height_at_tile_mm(tx, tz);
        if (terrain_y - y_mm).abs() <= tol {
            return Some((
                lot.lot_id,
                LotLocation {
                    x: tx,
                    z: tz,
                    level: 0,
                },
            ));
        }
        None
    }

    /// Explicit surface query distinguishing bare terrain vs deck foundation /
    /// platform / upper floor / ungrounded positions.
    #[must_use]
    pub fn query_surface_at(
        &self,
        x_mm: i32,
        y_mm: i32,
        z_mm: i32,
        tolerance_mm: i32,
    ) -> SurfaceQuery {
        let tol = tolerance_mm.max(0);
        let terrain_y_mm = self.get_terrain_height_mm(x_mm, z_mm);
        let Some(lot) = self.lot_at_xz_mm(x_mm, z_mm) else {
            return if (terrain_y_mm - y_mm).abs() <= tol {
                SurfaceQuery::BareTerrain {
                    terrain_y_mm,
                    lot_id: None,
                }
            } else {
                SurfaceQuery::Ungrounded {
                    terrain_y_mm,
                    nearest_surface_y_mm: None,
                }
            };
        };
        let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) else {
            return SurfaceQuery::Ungrounded {
                terrain_y_mm,
                nearest_surface_y_mm: None,
            };
        };

        let matching_cell = lot
            .cells
            .iter()
            .filter(|(loc, cell)| {
                loc.x == tx && loc.z == tz && (cell.elevation_mm - y_mm).abs() <= tol
            })
            .min_by_key(|(loc, cell)| ((cell.elevation_mm - y_mm).abs(), loc.level));

        if let Some((loc, cell)) = matching_cell {
            if cell.surface == FloorSurfaceKind::BareTerrain {
                return SurfaceQuery::BareTerrain {
                    terrain_y_mm: cell.elevation_mm,
                    lot_id: Some(lot.lot_id),
                };
            }
            return SurfaceQuery::ElevatedOrSolidSurface {
                lot_id: lot.lot_id,
                location: *loc,
                room_id: cell.room_id,
                surface: cell.surface,
                surface_y_mm: cell.elevation_mm,
                terrain_y_mm,
            };
        }

        if (terrain_y_mm - y_mm).abs() <= tol {
            return SurfaceQuery::BareTerrain {
                terrain_y_mm,
                lot_id: Some(lot.lot_id),
            };
        }

        let nearest_surface_y_mm = lot
            .cells
            .iter()
            .filter(|(loc, _)| loc.x == tx && loc.z == tz)
            .map(|(_, cell)| cell.elevation_mm)
            .min_by_key(|&elev| (elev - y_mm).abs());

        SurfaceQuery::Ungrounded {
            terrain_y_mm,
            nearest_surface_y_mm,
        }
    }

    /// `IWorld.GetRoomIdAtPosOnLot(lotId, position)` cleanroom equivalent.
    #[must_use]
    pub fn get_room_id_at_pos_on_lot(
        &self,
        lot_id: u64,
        x_mm: i32,
        y_mm: i32,
        z_mm: i32,
        tolerance_mm: i32,
    ) -> i16 {
        let Some(lot) = self.lots.get(&lot_id) else {
            return INVALID_ROOM_ID;
        };
        let Some((tx, tz)) = lot.world_to_tile(x_mm, z_mm) else {
            return INVALID_ROOM_ID;
        };
        let tol = tolerance_mm.max(0);
        if let Some((_, cell)) = lot
            .cells
            .iter()
            .filter(|(loc, cell)| {
                loc.x == tx && loc.z == tz && (cell.elevation_mm - y_mm).abs() <= tol
            })
            .min_by_key(|(loc, cell)| ((cell.elevation_mm - y_mm).abs(), loc.level))
        {
            return cell.room_id;
        }
        let terrain_y = lot.terrain_height_at_tile_mm(tx, tz);
        if (terrain_y - y_mm).abs() <= tol {
            OUTSIDE_ROOM_ID
        } else {
            INVALID_ROOM_ID
        }
    }

    /// `RouteManager.SetPortalLockStatus` cleanroom equivalent.
    pub fn set_portal_lock_status(
        &mut self,
        door_id: ObjectGuid,
        locked: bool,
        lock_key: u16,
    ) -> Result<(), SpatialError> {
        let door = self
            .doors
            .get_mut(&door_id.0)
            .ok_or(SpatialError::UnknownDoor { door_id })?;
        door.locked = locked;
        door.lock_key = lock_key;
        Ok(())
    }

    /// `IWorld.GetDoorRooms(scriptHandle)` cleanroom equivalent.
    #[must_use]
    pub fn get_door_rooms(&self, door_id: ObjectGuid) -> Option<[i16; 2]> {
        self.doors
            .get(&door_id.0)
            .map(|door| [door.room_a, door.room_b])
    }

    /// `IWorld.GetConnectedRooms(lotId, roomId, level)` cleanroom equivalent,
    /// traversing unlocked portals or locked portals whose `lock_key` is held.
    #[must_use]
    pub fn get_connected_rooms(
        &self,
        lot_id: u64,
        room_id: i16,
        level: i8,
        keys_held: &[u16],
    ) -> Vec<i16> {
        if !self.lots.contains_key(&lot_id) {
            return Vec::new();
        }
        let mut visited: BTreeSet<(i16, i8)> = BTreeSet::new();
        let mut queue: VecDeque<(i16, i8)> = VecDeque::new();
        visited.insert((room_id, level));
        queue.push_back((room_id, level));

        while let Some((cur_room, cur_level)) = queue.pop_front() {
            for door in self.doors.values() {
                if door.lot_id != lot_id {
                    continue;
                }
                let passable = !door.locked || (door.lock_key != 0 && keys_held.contains(&door.lock_key));
                if !passable {
                    continue;
                }
                if (door.room_a, door.level_a) == (cur_room, cur_level) {
                    let next = (door.room_b, door.level_b);
                    if visited.insert(next) {
                        queue.push_back(next);
                    }
                } else if (door.room_b, door.level_b) == (cur_room, cur_level) {
                    let next = (door.room_a, door.level_a);
                    if visited.insert(next) {
                        queue.push_back(next);
                    }
                }
            }
        }

        visited.remove(&(room_id, level));
        let rooms: BTreeSet<i16> = visited.into_iter().map(|(r, _)| r).collect();
        rooms.into_iter().collect()
    }

    /// Validate that `xyz_mm` lies inside `lot_id`'s XZ bounds and return its resolved room ID.
    pub fn validate_lot_point_mm(
        &self,
        lot_id: u64,
        xyz_mm: [i32; 3],
    ) -> Result<i16, SpatialError> {
        let lot = self
            .lots
            .get(&lot_id)
            .ok_or(SpatialError::UnknownLot { lot_id })?;
        if !lot.corners.contains_xz_mm(xyz_mm[0], xyz_mm[2]) {
            return Err(SpatialError::InvalidBounds);
        }
        Ok(self.get_room_id_at_pos_on_lot(
            lot_id,
            xyz_mm[0],
            xyz_mm[1],
            xyz_mm[2],
            DEFAULT_ELEVATION_TOLERANCE_MM,
        ))
    }

    /// Find a registered door on `lot_id` connecting `room_a` and `room_b` (either direction).
    #[must_use]
    pub fn door_between_rooms(
        &self,
        lot_id: u64,
        room_a: i16,
        room_b: i16,
    ) -> Option<&DoorPortal> {
        self.doors.values().find(|door| {
            door.lot_id == lot_id
                && ((door.room_a == room_a && door.room_b == room_b)
                    || (door.room_a == room_b && door.room_b == room_a))
        })
    }

    /// Return whether `door_id` is unlocked or unlocked by `keys_held`.
    pub fn is_door_passable(
        &self,
        door_id: ObjectGuid,
        keys_held: &[u16],
    ) -> Result<bool, SpatialError> {
        let door = self
            .doors
            .get(&door_id.0)
            .ok_or(SpatialError::UnknownDoor { door_id })?;
        Ok(!door.locked || (door.lock_key != 0 && keys_held.contains(&door.lock_key)))
    }

    /// `IWorld.ObjectEnableFootprint(objId, footprintNameHash, enable)` cleanroom equivalent.
    pub fn object_enable_footprint(
        &mut self,
        guid: ObjectGuid,
        footprint_name_hash: u32,
        enable: bool,
    ) -> bool {
        let Some(obj) = self.objects.get_mut(&guid.0) else {
            return false;
        };
        let Some(fp) = obj.footprints.get_mut(&footprint_name_hash) else {
            return false;
        };
        fp.enabled = enable;
        true
    }

    /// Query whether a named footprint on `guid` is currently enabled.
    #[must_use]
    pub fn object_is_footprint_enabled(&self, guid: ObjectGuid, footprint_name_hash: u32) -> bool {
        self.objects
            .get(&guid.0)
            .and_then(|obj| obj.footprints.get(&footprint_name_hash))
            .is_some_and(|fp| fp.enabled)
    }

    /// `IWorld.ObjectGetFootprintExtents` cleanroom equivalent: returns `(min_xz, max_xz, level)`.
    #[must_use]
    pub fn object_get_footprint_extents(
        &self,
        guid: ObjectGuid,
        footprint_name_hash: u32,
    ) -> Option<([i32; 2], [i32; 2], i8)> {
        let fp = self
            .objects
            .get(&guid.0)?
            .footprints
            .get(&footprint_name_hash)?;
        Some((
            [fp.bounds_mm.min_mm[0], fp.bounds_mm.min_mm[2]],
            [fp.bounds_mm.max_mm[0], fp.bounds_mm.max_mm[2]],
            fp.level,
        ))
    }

    /// `IWorld.TestIfObjectsIntersect` cleanroom equivalent over active footprints/bounds.
    #[must_use]
    pub fn test_if_objects_intersect(&self, obj_a: ObjectGuid, obj_b: ObjectGuid) -> bool {
        if obj_a == obj_b {
            return false;
        }
        let Some(a) = self.objects.get(&obj_a.0) else {
            return false;
        };
        let Some(b) = self.objects.get(&obj_b.0) else {
            return false;
        };
        let boxes_a = a.active_collision_boxes();
        let boxes_b = b.active_collision_boxes();
        boxes_a
            .iter()
            .any(|ba| boxes_b.iter().any(|bb| ba.intersects(bb)))
    }

    /// `IWorld.TestObjectPlacement` cleanroom equivalent.
    #[must_use]
    pub fn test_object_placement(
        &self,
        candidate_guid: Option<ObjectGuid>,
        candidate_bounds: AabbMm,
        lot_id: Option<u64>,
        ignore: &[ObjectGuid],
    ) -> PlacementResult {
        let out_of_lot_bounds = if let Some(lid) = lot_id {
            match self.lots.get(&lid) {
                Some(lot) => {
                    !lot.corners
                        .contains_xz_mm(candidate_bounds.min_mm[0], candidate_bounds.min_mm[2])
                        || !lot
                            .corners
                            .contains_xz_mm(candidate_bounds.max_mm[0], candidate_bounds.max_mm[2])
                }
                None => true,
            }
        } else {
            false
        };

        let mut blocking_objects = Vec::new();
        for obj in self.objects.values() {
            if Some(obj.guid) == candidate_guid || ignore.contains(&obj.guid) {
                continue;
            }
            if obj
                .active_collision_boxes()
                .iter()
                .any(|b| b.intersects(&candidate_bounds))
            {
                blocking_objects.push(obj.guid);
            }
        }

        let valid = !out_of_lot_bounds && blocking_objects.is_empty();
        PlacementResult {
            valid,
            out_of_lot_bounds,
            blocking_objects,
        }
    }

    /// Deterministic 64-bit FNV-1a fingerprint of the entire spatial store state.
    #[must_use]
    pub fn fingerprint(&self) -> u64 {
        let mut h = FNV_OFFSET;
        fnv_bytes(&mut h, &self.world_terrain_y_mm.to_le_bytes());

        fnv_bytes(&mut h, &(self.lots.len() as u64).to_le_bytes());
        for lot in self.lots.values() {
            fnv_bytes(&mut h, &lot.lot_id.to_le_bytes());
            for c in &lot.corners.corners_mm {
                for axis in c {
                    fnv_bytes(&mut h, &axis.to_le_bytes());
                }
            }
            fnv_bytes(&mut h, &lot.origin_xz_mm[0].to_le_bytes());
            fnv_bytes(&mut h, &lot.origin_xz_mm[1].to_le_bytes());
            fnv_bytes(&mut h, &lot.tile_size_mm.to_le_bytes());
            fnv_bytes(&mut h, &lot.width_tiles.to_le_bytes());
            fnv_bytes(&mut h, &lot.depth_tiles.to_le_bytes());
            fnv_bytes(&mut h, &lot.base_terrain_y_mm.to_le_bytes());

            fnv_bytes(&mut h, &(lot.terrain_overrides_mm.len() as u64).to_le_bytes());
            for ((tx, tz), y) in &lot.terrain_overrides_mm {
                fnv_bytes(&mut h, &tx.to_le_bytes());
                fnv_bytes(&mut h, &tz.to_le_bytes());
                fnv_bytes(&mut h, &y.to_le_bytes());
            }

            fnv_bytes(&mut h, &(lot.cells.len() as u64).to_le_bytes());
            for (loc, cell) in &lot.cells {
                fnv_bytes(&mut h, &loc.x.to_le_bytes());
                fnv_bytes(&mut h, &loc.z.to_le_bytes());
                fnv_u8(&mut h, loc.level as u8);
                fnv_bytes(&mut h, &cell.elevation_mm.to_le_bytes());
                fnv_bytes(&mut h, &cell.room_id.to_le_bytes());
                fnv_u8(&mut h, cell.surface.tag());
                fnv_u8(&mut h, u8::from(cell.has_solid_floor));
            }
        }

        fnv_bytes(&mut h, &(self.doors.len() as u64).to_le_bytes());
        for door in self.doors.values() {
            fnv_bytes(&mut h, &door.door_id.0.to_le_bytes());
            fnv_bytes(&mut h, &door.lot_id.to_le_bytes());
            fnv_bytes(&mut h, &door.room_a.to_le_bytes());
            fnv_bytes(&mut h, &door.room_b.to_le_bytes());
            fnv_u8(&mut h, door.level_a as u8);
            fnv_u8(&mut h, door.level_b as u8);
            fnv_bytes(&mut h, &door.lock_key.to_le_bytes());
            fnv_u8(&mut h, u8::from(door.locked));
        }

        fnv_bytes(&mut h, &(self.objects.len() as u64).to_le_bytes());
        for obj in self.objects.values() {
            fnv_bytes(&mut h, &obj.guid.0.to_le_bytes());
            fnv_bytes(&mut h, &obj.lot_id.to_le_bytes());
            for axis in &obj.position_mm {
                fnv_bytes(&mut h, &axis.to_le_bytes());
            }
            for axis in &obj.bounds_mm.min_mm {
                fnv_bytes(&mut h, &axis.to_le_bytes());
            }
            for axis in &obj.bounds_mm.max_mm {
                fnv_bytes(&mut h, &axis.to_le_bytes());
            }
            fnv_bytes(&mut h, &(obj.footprints.len() as u64).to_le_bytes());
            for fp in obj.footprints.values() {
                fnv_bytes(&mut h, &fp.name_hash.to_le_bytes());
                for axis in &fp.bounds_mm.min_mm {
                    fnv_bytes(&mut h, &axis.to_le_bytes());
                }
                for axis in &fp.bounds_mm.max_mm {
                    fnv_bytes(&mut h, &axis.to_le_bytes());
                }
                fnv_u8(&mut h, fp.level as u8);
                fnv_u8(&mut h, u8::from(fp.enabled));
            }
        }

        h
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validate_lot_point_and_door_passability_checks_enforce_bounds_and_keys() {
        let mut store = WorldSpatialStore::new(0);
        let mut lot = LotSpatial::new_axis_aligned(501, [10_000, 20_000], 10, 10, 1_000, 40_000).unwrap();
        lot.cells
            .insert(LotLocation { x: 2, z: 3, level: 0 }, FloorCell::new(40_000, 4, FloorSurfaceKind::SolidFloor));
        store.add_lot(lot).unwrap();
        store
            .add_door(DoorPortal {
                door_id: ObjectGuid(9001),
                lot_id: 501,
                room_a: 1,
                room_b: 4,
                level_a: 0,
                level_b: 0,
                lock_key: 77,
                locked: true,
            })
            .unwrap();

        assert_eq!(store.validate_lot_point_mm(501, [12_500, 40_000, 23_500]), Ok(4));
        assert_eq!(store.validate_lot_point_mm(501, [9_500, 40_000, 23_500]), Err(SpatialError::InvalidBounds));
        assert_eq!(store.validate_lot_point_mm(999, [12_500, 40_000, 23_500]), Err(SpatialError::UnknownLot { lot_id: 999 }));
        assert_eq!(store.door_between_rooms(501, 4, 1).map(|d| d.door_id), Some(ObjectGuid(9001)));
        assert_eq!(store.is_door_passable(ObjectGuid(9001), &[]), Ok(false));
        assert_eq!(store.is_door_passable(ObjectGuid(9001), &[77]), Ok(true));
        assert_eq!(store.is_door_passable(ObjectGuid(9999), &[]), Err(SpatialError::UnknownDoor { door_id: ObjectGuid(9999) }));
    }
}
