#![forbid(unsafe_code)]
//! Cleanroom DBPF `.nhd` world, lot, room, layer, object, and Sim record decoder.
//!
//! Decodes admitted DBPF v2.0 resource types into deterministic cleanroom structs
//! ([`NhdWorldSnapshot`]) and projects decoded lots, elevations, and room cells
//! into [`WorldSpatialStore`]. Every record decoder uses checked arithmetic,
//! explicit length/count caps, finite-float validation, and fail-closed bounds.

use std::collections::BTreeMap;
use std::fmt;

use crate::dbpf::{DbpfArchive, DbpfBuilder, DbpfError};
use crate::iworld_spatial::{
    FloorCell, FloorSurfaceKind, LotLocation, LotSpatial, SpatialError, WorldSpatialStore,
    DEFAULT_TILE_SIZE_MM, OUTSIDE_ROOM_ID,
};
use crate::ObjectGuid;

/// DBPF TypeID for `Meta.data` save summary records (`version`, world, household, description).
pub const TYPE_SAVE_META_DATA: u32 = 0x0000_0007;
/// DBPF TypeID for the native world stream header (`"S3\0"`, engine/content tags, `.world` name).
pub const TYPE_WORLD_STREAM_HEADER: u32 = 0x03E8_0CDC;
/// DBPF TypeID for aggregate world dimensions and lot/household counters.
pub const TYPE_WORLD_LOT_SUMMARY: u32 = 0x06CE_4804;
/// DBPF TypeID for per-lot metadata (lot name, world XYZ elevation, rotation, tile bounds).
pub const TYPE_LOT_HEADER: u32 = 0xD063_545B;
/// DBPF TypeID for per-lot room IDs and room count.
pub const TYPE_LOT_ROOM_SUMMARY: u32 = 0x04EE_6ABB;
/// DBPF TypeID for per-lot tile grid dimensions and story/level count.
pub const TYPE_LOT_LEVEL_GRID: u32 = 0x060E_1826;
/// DBPF TypeID for named object layer registries `(object_guid, flags)`.
pub const TYPE_OBJECT_LAYER_REGISTRY: u32 = 0x03D8_6EA4;
/// DBPF TypeID for the `OBJS` managed script-object group container.
pub const TYPE_SCRIPT_OBJECT_GROUP: u32 = 0x06B9_81ED;
/// DBPF TypeID for per-Sim description records.
pub const TYPE_SIM_DESCRIPTION: u32 = 0x0166_1233;
/// DBPF TypeID for door/window portal state table header.
pub const TYPE_DOOR_WINDOW_STATE: u32 = 0xCF84_EC98;
/// DBPF TypeID for the world object GUID index.
pub const TYPE_WORLD_OBJECT_INDEX: u32 = 0x9062_0000;

/// Maximum UTF-16/ASCII character count admitted in a single `.nhd` string field.
pub const MAX_NHD_STRING_CHARS: usize = 4_096;
/// Maximum number of lots admitted in a single `.nhd` archive.
pub const MAX_NHD_LOTS: usize = 4_096;
/// Maximum number of rooms admitted on a single lot.
pub const MAX_ROOMS_PER_LOT: usize = 4_096;
/// Maximum number of levels/stories admitted on a single lot.
pub const MAX_LOT_LEVELS: u32 = 64;
/// Maximum object entries admitted in a single layer registry record.
pub const MAX_LAYER_OBJECTS: usize = 65_536;
/// Maximum object entries admitted in the world object index record.
pub const MAX_WORLD_INDEX_OBJECTS: usize = 65_536;
/// Maximum door/window portal state entries admitted in `0xCF84_EC98`.
pub const MAX_DOOR_RECORDS: u32 = 65_536;

const FNV_OFFSET: u64 = 0xCBF2_9CE4_8422_2325;
const FNV_PRIME: u64 = 0x0000_0100_0000_01B3;
const STORY_HEIGHT_MM: i32 = 3_000;
const LOT_HEADER_GUID_BLOCK_LEN: usize = 24;

/// Structured errors returned when decoding `.nhd` records or projecting to [`WorldSpatialStore`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum NhdDecodeError {
    Dbpf(DbpfError),
    Spatial(SpatialError),
    TruncatedRecord {
        type_id: u32,
        instance_id: u64,
        needed: usize,
        available: usize,
    },
    InvalidMagic {
        type_id: u32,
        instance_id: u64,
    },
    InvalidStringLength {
        type_id: u32,
        instance_id: u64,
        len: usize,
        max: usize,
    },
    InvalidUtf8 {
        type_id: u32,
        instance_id: u64,
    },
    InvalidUtf16 {
        type_id: u32,
        instance_id: u64,
    },
    NonFiniteFloat {
        type_id: u32,
        instance_id: u64,
    },
    OutOfRangeValue {
        type_id: u32,
        instance_id: u64,
        field: &'static str,
    },
    CountLimitExceeded {
        type_id: u32,
        instance_id: u64,
        count: usize,
        max: usize,
    },
    DuplicateLot {
        lot_id: u64,
    },
    DuplicateLotSubrecord {
        type_id: u32,
        lot_id: u64,
    },
    OrphanLotSubrecord {
        type_id: u32,
        lot_id: u64,
    },
    LotDimensionMismatch {
        lot_id: u64,
        header: (u16, u16),
        grid: (u16, u16),
    },
    DuplicateSingletonRecord {
        type_id: u32,
    },
    SectionOutOfBounds {
        type_id: u32,
        instance_id: u64,
    },
}

impl fmt::Display for NhdDecodeError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Dbpf(err) => write!(f, "DBPF decode error: {err}"),
            Self::Spatial(err) => write!(f, "spatial projection error: {err}"),
            Self::TruncatedRecord {
                type_id,
                instance_id,
                needed,
                available,
            } => write!(
                f,
                "truncated record type={type_id:#010x} instance={instance_id:#018x}: needed {needed} bytes, had {available}"
            ),
            Self::InvalidMagic {
                type_id,
                instance_id,
            } => write!(
                f,
                "invalid magic in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::InvalidStringLength {
                type_id,
                instance_id,
                len,
                max,
            } => write!(
                f,
                "string length {len} exceeds cap {max} in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::InvalidUtf8 {
                type_id,
                instance_id,
            } => write!(
                f,
                "invalid UTF-8 string in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::InvalidUtf16 {
                type_id,
                instance_id,
            } => write!(
                f,
                "invalid UTF-16LE string in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::NonFiniteFloat {
                type_id,
                instance_id,
            } => write!(
                f,
                "non-finite float in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::OutOfRangeValue {
                type_id,
                instance_id,
                field,
            } => write!(
                f,
                "out-of-range '{field}' in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::CountLimitExceeded {
                type_id,
                instance_id,
                count,
                max,
            } => write!(
                f,
                "count {count} exceeds cap {max} in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
            Self::DuplicateLot { lot_id } => write!(f, "duplicate lot header {lot_id:#018x}"),
            Self::DuplicateLotSubrecord { type_id, lot_id } => write!(
                f,
                "duplicate subrecord type={type_id:#010x} for lot {lot_id:#018x}"
            ),
            Self::OrphanLotSubrecord { type_id, lot_id } => write!(
                f,
                "subrecord type={type_id:#010x} references missing lot {lot_id:#018x}"
            ),
            Self::LotDimensionMismatch {
                lot_id,
                header,
                grid,
            } => write!(
                f,
                "lot {lot_id:#018x} dimension mismatch: header={}x{} vs grid={}x{}",
                header.0, header.1, grid.0, grid.1
            ),
            Self::DuplicateSingletonRecord { type_id } => {
                write!(f, "duplicate singleton record type={type_id:#010x}")
            }
            Self::SectionOutOfBounds {
                type_id,
                instance_id,
            } => write!(
                f,
                "section offset out of bounds in record type={type_id:#010x} instance={instance_id:#018x}"
            ),
        }
    }
}

impl std::error::Error for NhdDecodeError {}

impl From<DbpfError> for NhdDecodeError {
    fn from(err: DbpfError) -> Self {
        Self::Dbpf(err)
    }
}

impl From<SpatialError> for NhdDecodeError {
    fn from(err: SpatialError) -> Self {
        Self::Spatial(err)
    }
}

/// Decoded native world stream header (`0x03E8_0CDC`).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WorldStreamInfo {
    pub stream_version: u8,
    pub engine_tag: String,
    pub content_tag: String,
    pub world_file: String,
    pub world_seed: u64,
}

/// Decoded `Meta.data` save summary record (`0x0000_0007`).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SaveMetaInfo {
    pub version: u32,
    pub world_name: String,
    pub household_name: String,
    pub description: String,
}

/// Decoded aggregate world summary record (`0x06CE_4804`).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct WorldGridSummary {
    pub version: u32,
    pub declared_lot_count: u32,
    pub residential_lot_count: u32,
    pub commercial_lot_count: u32,
    pub household_count: u32,
    pub world_width: u32,
    pub world_depth: u32,
}

/// Decoded room entry inside a lot room summary (`0x04EE_6ABB`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct NhdLotRoom {
    pub room_id: u16,
    pub flags: u32,
}

/// Decoded lot inventory entry combining `0xD063_545B`, `0x04EE_6ABB`, and `0x060E_1826`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NhdLotRecord {
    pub lot_id: u64,
    pub version: u16,
    pub name: String,
    pub address: String,
    pub description: String,
    pub origin_xz_mm: [i32; 2],
    pub elevation_mm: i32,
    pub rotation_millirad: i32,
    pub width_tiles: u16,
    pub depth_tiles: u16,
    pub level_count: u8,
    pub rooms: Vec<NhdLotRoom>,
}

/// Object reference inside a layer registry (`0x03D8_6EA4`) or world object index (`0x9062_0000`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ObjectLayerEntry {
    pub object_guid: ObjectGuid,
    pub flags: u32,
}

/// Decoded object layer registry (`0x03D8_6EA4`).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ObjectLayerRecord {
    pub layer_id: u64,
    pub version: u16,
    pub name: String,
    pub entries: Vec<ObjectLayerEntry>,
}

/// Complete cleanroom world snapshot decoded from a DBPF `.nhd` archive.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NhdWorldSnapshot {
    pub stream_info: Option<WorldStreamInfo>,
    pub save_meta: Option<SaveMetaInfo>,
    pub world_grid: Option<WorldGridSummary>,
    pub lots: BTreeMap<u64, NhdLotRecord>,
    pub layers: Vec<ObjectLayerRecord>,
    pub world_object_index: Vec<ObjectLayerEntry>,
    pub script_object_count: usize,
    pub sim_description_ids: Vec<u64>,
    pub door_portal_state_count: usize,
    pub decoded_record_count: usize,
    pub unrecognized_record_count: usize,
    pub fingerprint: u64,
}

impl NhdWorldSnapshot {
    /// Total room count across all decoded lots.
    #[must_use]
    pub fn total_room_count(&self) -> usize {
        self.lots.values().map(|lot| lot.rooms.len()).sum()
    }

    /// Total object references across all decoded object layer registries.
    #[must_use]
    pub fn total_layer_object_count(&self) -> usize {
        self.layers.iter().map(|layer| layer.entries.len()).sum()
    }

    /// Project decoded lots, terrain elevations, and room cells into [`WorldSpatialStore`].
    pub fn to_spatial_store(&self) -> Result<WorldSpatialStore, NhdDecodeError> {
        let world_terrain_y_mm = self
            .lots
            .values()
            .map(|lot| lot.elevation_mm)
            .min()
            .unwrap_or(0);
        let mut store = WorldSpatialStore::new(world_terrain_y_mm);

        for lot in self.lots.values() {
            let spatial_lot = LotSpatial::new_axis_aligned(
                lot.lot_id,
                lot.origin_xz_mm,
                lot.width_tiles,
                lot.depth_tiles,
                DEFAULT_TILE_SIZE_MM,
                lot.elevation_mm,
            )?;
            store.add_lot(spatial_lot)?;

            let area = usize::from(lot.width_tiles) * usize::from(lot.depth_tiles);
            for (idx, room) in lot.rooms.iter().enumerate() {
                let level_usize = idx / area;
                if level_usize > usize::from(i8::MAX as u8) {
                    break;
                }
                let rem = idx % area;
                let tx = i32::try_from(rem % usize::from(lot.width_tiles)).unwrap_or(0);
                let tz = i32::try_from(rem / usize::from(lot.width_tiles)).unwrap_or(0);
                let level = i8::try_from(level_usize).unwrap_or(0);
                let elev = lot
                    .elevation_mm
                    .saturating_add(i32::from(level).saturating_mul(STORY_HEIGHT_MM));
                let room_i16 = i16::try_from(room.room_id)
                    .ok()
                    .filter(|&r| r >= 0)
                    .unwrap_or(OUTSIDE_ROOM_ID);
                let surface = if level == 0 {
                    FloorSurfaceKind::SolidFloor
                } else {
                    FloorSurfaceKind::UpperStory
                };
                store.set_floor_cell(
                    lot.lot_id,
                    LotLocation {
                        x: tx,
                        z: tz,
                        level,
                    },
                    FloorCell::new(elev, room_i16, surface),
                )?;
            }

            let upper_levels = lot.level_count.min(16);
            for lvl in 1..upper_levels {
                let level = i8::try_from(lvl).unwrap_or(1);
                let loc = LotLocation { x: 0, z: 0, level };
                let has_cell = store
                    .lots
                    .get(&lot.lot_id)
                    .is_some_and(|l| l.cells.contains_key(&loc));
                if !has_cell {
                    let elev = lot
                        .elevation_mm
                        .saturating_add(i32::from(level).saturating_mul(STORY_HEIGHT_MM));
                    store.set_floor_cell(
                        lot.lot_id,
                        loc,
                        FloorCell::new(elev, OUTSIDE_ROOM_ID, FloorSurfaceKind::UpperStory),
                    )?;
                }
            }
        }

        Ok(store)
    }

    /// Serialize this snapshot back into a cleanroom DBPF v2.0 archive via [`DbpfBuilder`].
    #[must_use]
    pub fn to_dbpf_bytes(&self, compress_records: bool) -> Vec<u8> {
        let mut builder = DbpfBuilder::new();
        let add_rec = |b: &mut DbpfBuilder, type_id: u32, group_id: u32, iid: u64, raw: &[u8]| {
            if compress_records {
                b.add_compressed_record(type_id, group_id, iid, raw);
            } else {
                b.add_raw_record(type_id, group_id, iid, raw);
            }
        };

        if let Some(info) = &self.stream_info {
            let payload = encode_world_stream_header(info);
            builder.add_raw_record(TYPE_WORLD_STREAM_HEADER, 1, 1, &payload);
        }
        if let Some(meta) = &self.save_meta {
            let payload = encode_save_meta_data(meta);
            add_rec(&mut builder, TYPE_SAVE_META_DATA, 0, 1, &payload);
        }
        if let Some(grid) = &self.world_grid {
            let payload = encode_world_lot_summary(grid);
            add_rec(&mut builder, TYPE_WORLD_LOT_SUMMARY, 0, 1, &payload);
        }
        for lot in self.lots.values() {
            let hdr_payload = encode_lot_header(lot);
            add_rec(&mut builder, TYPE_LOT_HEADER, 0, lot.lot_id, &hdr_payload);

            let room_payload = encode_lot_room_summary(&lot.rooms);
            add_rec(
                &mut builder,
                TYPE_LOT_ROOM_SUMMARY,
                0,
                lot.lot_id,
                &room_payload,
            );

            let grid_payload =
                encode_lot_level_grid(lot.width_tiles, lot.depth_tiles, lot.level_count);
            add_rec(
                &mut builder,
                TYPE_LOT_LEVEL_GRID,
                0,
                lot.lot_id,
                &grid_payload,
            );
        }
        for layer in &self.layers {
            let payload = encode_object_layer_registry(layer);
            add_rec(
                &mut builder,
                TYPE_OBJECT_LAYER_REGISTRY,
                0,
                layer.layer_id,
                &payload,
            );
        }
        if !self.world_object_index.is_empty() {
            let payload = encode_world_object_index(&self.world_object_index);
            add_rec(&mut builder, TYPE_WORLD_OBJECT_INDEX, 1, 1, &payload);
        }
        if self.script_object_count > 0 {
            let payload = encode_script_object_group_header(self.script_object_count);
            add_rec(&mut builder, TYPE_SCRIPT_OBJECT_GROUP, 0, 1, &payload);
        }
        if self.door_portal_state_count > 0 {
            let payload = encode_door_window_state_header(self.door_portal_state_count);
            add_rec(&mut builder, TYPE_DOOR_WINDOW_STATE, 0, 1, &payload);
        }
        for &sim_id in &self.sim_description_ids {
            let payload = encode_sim_description_stub();
            add_rec(&mut builder, TYPE_SIM_DESCRIPTION, 6, sim_id, &payload);
        }

        builder.build()
    }

    fn compute_fingerprint(&mut self) {
        let mut h = FNV_OFFSET;
        if let Some(info) = &self.stream_info {
            fnv_u8(&mut h, 1);
            fnv_u8(&mut h, info.stream_version);
            fnv_str(&mut h, &info.engine_tag);
            fnv_str(&mut h, &info.content_tag);
            fnv_str(&mut h, &info.world_file);
            fnv_bytes(&mut h, &info.world_seed.to_le_bytes());
        } else {
            fnv_u8(&mut h, 0);
        }
        if let Some(meta) = &self.save_meta {
            fnv_u8(&mut h, 1);
            fnv_bytes(&mut h, &meta.version.to_le_bytes());
            fnv_str(&mut h, &meta.world_name);
            fnv_str(&mut h, &meta.household_name);
            fnv_str(&mut h, &meta.description);
        } else {
            fnv_u8(&mut h, 0);
        }
        if let Some(grid) = &self.world_grid {
            fnv_u8(&mut h, 1);
            fnv_bytes(&mut h, &grid.version.to_le_bytes());
            fnv_bytes(&mut h, &grid.declared_lot_count.to_le_bytes());
            fnv_bytes(&mut h, &grid.residential_lot_count.to_le_bytes());
            fnv_bytes(&mut h, &grid.commercial_lot_count.to_le_bytes());
            fnv_bytes(&mut h, &grid.household_count.to_le_bytes());
            fnv_bytes(&mut h, &grid.world_width.to_le_bytes());
            fnv_bytes(&mut h, &grid.world_depth.to_le_bytes());
        } else {
            fnv_u8(&mut h, 0);
        }

        fnv_bytes(&mut h, &(self.lots.len() as u64).to_le_bytes());
        for lot in self.lots.values() {
            fnv_bytes(&mut h, &lot.lot_id.to_le_bytes());
            fnv_bytes(&mut h, &lot.version.to_le_bytes());
            fnv_str(&mut h, &lot.name);
            fnv_str(&mut h, &lot.address);
            fnv_str(&mut h, &lot.description);
            fnv_bytes(&mut h, &lot.origin_xz_mm[0].to_le_bytes());
            fnv_bytes(&mut h, &lot.origin_xz_mm[1].to_le_bytes());
            fnv_bytes(&mut h, &lot.elevation_mm.to_le_bytes());
            fnv_bytes(&mut h, &lot.rotation_millirad.to_le_bytes());
            fnv_bytes(&mut h, &lot.width_tiles.to_le_bytes());
            fnv_bytes(&mut h, &lot.depth_tiles.to_le_bytes());
            fnv_u8(&mut h, lot.level_count);
            fnv_bytes(&mut h, &(lot.rooms.len() as u64).to_le_bytes());
            for room in &lot.rooms {
                fnv_bytes(&mut h, &room.room_id.to_le_bytes());
                fnv_bytes(&mut h, &room.flags.to_le_bytes());
            }
        }

        fnv_bytes(&mut h, &(self.layers.len() as u64).to_le_bytes());
        for layer in &self.layers {
            fnv_bytes(&mut h, &layer.layer_id.to_le_bytes());
            fnv_bytes(&mut h, &layer.version.to_le_bytes());
            fnv_str(&mut h, &layer.name);
            fnv_bytes(&mut h, &(layer.entries.len() as u64).to_le_bytes());
            for entry in &layer.entries {
                fnv_bytes(&mut h, &entry.object_guid.0.to_le_bytes());
                fnv_bytes(&mut h, &entry.flags.to_le_bytes());
            }
        }

        fnv_bytes(
            &mut h,
            &(self.world_object_index.len() as u64).to_le_bytes(),
        );
        for entry in &self.world_object_index {
            fnv_bytes(&mut h, &entry.object_guid.0.to_le_bytes());
            fnv_bytes(&mut h, &entry.flags.to_le_bytes());
        }

        fnv_bytes(&mut h, &(self.script_object_count as u64).to_le_bytes());
        fnv_bytes(
            &mut h,
            &(self.sim_description_ids.len() as u64).to_le_bytes(),
        );
        for &sim_id in &self.sim_description_ids {
            fnv_bytes(&mut h, &sim_id.to_le_bytes());
        }
        fnv_bytes(
            &mut h,
            &(self.door_portal_state_count as u64).to_le_bytes(),
        );
        self.fingerprint = h;
    }
}

/// Cleanroom decoder from validated [`DbpfArchive`] into [`NhdWorldSnapshot`].
pub struct NhdWorldDecoder;

impl NhdWorldDecoder {
    /// Parse and decode all admitted `.nhd` resource records in `archive`.
    pub fn decode(archive: &DbpfArchive<'_>) -> Result<NhdWorldSnapshot, NhdDecodeError> {
        let mut stream_info: Option<WorldStreamInfo> = None;
        let mut save_meta: Option<SaveMetaInfo> = None;
        let mut world_grid: Option<WorldGridSummary> = None;
        let mut lots: BTreeMap<u64, NhdLotRecord> = BTreeMap::new();
        let mut pending_rooms: BTreeMap<u64, Vec<NhdLotRoom>> = BTreeMap::new();
        let mut pending_grids: BTreeMap<u64, (u16, u16, u8)> = BTreeMap::new();
        let mut layers: Vec<ObjectLayerRecord> = Vec::new();
        let mut world_object_index: Vec<ObjectLayerEntry> = Vec::new();
        let mut seen_world_object_index = false;
        let mut script_object_count = 0usize;
        let mut seen_script_objects = false;
        let mut sim_description_ids: Vec<u64> = Vec::new();
        let mut door_portal_state_count = 0usize;
        let mut seen_door_state = false;
        let mut decoded_record_count = 0usize;
        let mut unrecognized_record_count = 0usize;

        for (idx, entry) in archive.entries().iter().enumerate() {
            match entry.type_id {
                TYPE_WORLD_STREAM_HEADER => {
                    if stream_info.is_some() {
                        return Err(NhdDecodeError::DuplicateSingletonRecord {
                            type_id: entry.type_id,
                        });
                    }
                    let payload = archive.decompress_entry(idx)?;
                    stream_info = Some(decode_world_stream_header(
                        &payload,
                        entry.type_id,
                        entry.instance_id,
                    )?);
                    decoded_record_count += 1;
                }
                TYPE_SAVE_META_DATA => {
                    if save_meta.is_some() {
                        return Err(NhdDecodeError::DuplicateSingletonRecord {
                            type_id: entry.type_id,
                        });
                    }
                    let payload = archive.decompress_entry(idx)?;
                    save_meta = Some(decode_save_meta_data(
                        &payload,
                        entry.type_id,
                        entry.instance_id,
                    )?);
                    decoded_record_count += 1;
                }
                TYPE_WORLD_LOT_SUMMARY => {
                    if world_grid.is_some() {
                        return Err(NhdDecodeError::DuplicateSingletonRecord {
                            type_id: entry.type_id,
                        });
                    }
                    let payload = archive.decompress_entry(idx)?;
                    world_grid = Some(decode_world_lot_summary(
                        &payload,
                        entry.type_id,
                        entry.instance_id,
                    )?);
                    decoded_record_count += 1;
                }
                TYPE_LOT_HEADER => {
                    if lots.len() >= MAX_NHD_LOTS {
                        return Err(NhdDecodeError::CountLimitExceeded {
                            type_id: entry.type_id,
                            instance_id: entry.instance_id,
                            count: lots.len() + 1,
                            max: MAX_NHD_LOTS,
                        });
                    }
                    if lots.contains_key(&entry.instance_id) {
                        return Err(NhdDecodeError::DuplicateLot {
                            lot_id: entry.instance_id,
                        });
                    }
                    let payload = archive.decompress_entry(idx)?;
                    let lot = decode_lot_header(&payload, entry.type_id, entry.instance_id)?;
                    lots.insert(lot.lot_id, lot);
                    decoded_record_count += 1;
                }
                TYPE_LOT_ROOM_SUMMARY => {
                    if pending_rooms.contains_key(&entry.instance_id) {
                        return Err(NhdDecodeError::DuplicateLotSubrecord {
                            type_id: entry.type_id,
                            lot_id: entry.instance_id,
                        });
                    }
                    let payload = archive.decompress_entry(idx)?;
                    let rooms =
                        decode_lot_room_summary(&payload, entry.type_id, entry.instance_id)?;
                    pending_rooms.insert(entry.instance_id, rooms);
                    decoded_record_count += 1;
                }
                TYPE_LOT_LEVEL_GRID => {
                    if pending_grids.contains_key(&entry.instance_id) {
                        return Err(NhdDecodeError::DuplicateLotSubrecord {
                            type_id: entry.type_id,
                            lot_id: entry.instance_id,
                        });
                    }
                    let payload = archive.decompress_entry(idx)?;
                    let grid =
                        decode_lot_level_grid(&payload, entry.type_id, entry.instance_id)?;
                    pending_grids.insert(entry.instance_id, grid);
                    decoded_record_count += 1;
                }
                TYPE_OBJECT_LAYER_REGISTRY => {
                    let payload = archive.decompress_entry(idx)?;
                    layers.push(decode_object_layer_registry(
                        &payload,
                        entry.type_id,
                        entry.instance_id,
                    )?);
                    decoded_record_count += 1;
                }
                TYPE_WORLD_OBJECT_INDEX => {
                    if seen_world_object_index {
                        return Err(NhdDecodeError::DuplicateSingletonRecord {
                            type_id: entry.type_id,
                        });
                    }
                    seen_world_object_index = true;
                    let payload = archive.decompress_entry(idx)?;
                    world_object_index =
                        decode_world_object_index(&payload, entry.type_id, entry.instance_id)?;
                    decoded_record_count += 1;
                }
                TYPE_SCRIPT_OBJECT_GROUP => {
                    if seen_script_objects {
                        return Err(NhdDecodeError::DuplicateSingletonRecord {
                            type_id: entry.type_id,
                        });
                    }
                    seen_script_objects = true;
                    let payload = archive.decompress_entry(idx)?;
                    script_object_count = decode_script_object_group_count(
                        &payload,
                        entry.type_id,
                        entry.instance_id,
                    )?;
                    decoded_record_count += 1;
                }
                TYPE_DOOR_WINDOW_STATE => {
                    if seen_door_state {
                        return Err(NhdDecodeError::DuplicateSingletonRecord {
                            type_id: entry.type_id,
                        });
                    }
                    seen_door_state = true;
                    let payload = archive.decompress_entry(idx)?;
                    door_portal_state_count = decode_door_window_state_count(
                        &payload,
                        entry.type_id,
                        entry.instance_id,
                    )?;
                    decoded_record_count += 1;
                }
                TYPE_SIM_DESCRIPTION => {
                    let payload = archive.decompress_entry(idx)?;
                    validate_sim_description(&payload, entry.type_id, entry.instance_id)?;
                    sim_description_ids.push(entry.instance_id);
                    decoded_record_count += 1;
                }
                _ => {
                    unrecognized_record_count += 1;
                }
            }
        }

        for (lot_id, rooms) in pending_rooms {
            let Some(lot) = lots.get_mut(&lot_id) else {
                return Err(NhdDecodeError::OrphanLotSubrecord {
                    type_id: TYPE_LOT_ROOM_SUMMARY,
                    lot_id,
                });
            };
            lot.rooms = rooms;
        }
        for (lot_id, (grid_w, grid_d, levels)) in pending_grids {
            let Some(lot) = lots.get_mut(&lot_id) else {
                return Err(NhdDecodeError::OrphanLotSubrecord {
                    type_id: TYPE_LOT_LEVEL_GRID,
                    lot_id,
                });
            };
            if (lot.width_tiles, lot.depth_tiles) != (grid_w, grid_d) {
                return Err(NhdDecodeError::LotDimensionMismatch {
                    lot_id,
                    header: (lot.width_tiles, lot.depth_tiles),
                    grid: (grid_w, grid_d),
                });
            }
            lot.level_count = levels;
        }

        sim_description_ids.sort_unstable();
        layers.sort_by_key(|layer| layer.layer_id);

        let mut snapshot = NhdWorldSnapshot {
            stream_info,
            save_meta,
            world_grid,
            lots,
            layers,
            world_object_index,
            script_object_count,
            sim_description_ids,
            door_portal_state_count,
            decoded_record_count,
            unrecognized_record_count,
            fingerprint: 0,
        };
        snapshot.compute_fingerprint();
        Ok(snapshot)
    }
}

struct Cursor<'a> {
    data: &'a [u8],
    pos: usize,
    type_id: u32,
    instance_id: u64,
}

impl<'a> Cursor<'a> {
    fn new(data: &'a [u8], type_id: u32, instance_id: u64) -> Self {
        Self {
            data,
            pos: 0,
            type_id,
            instance_id,
        }
    }

    fn remaining(&self) -> usize {
        self.data.len().saturating_sub(self.pos)
    }

    fn take(&mut self, len: usize) -> Result<&'a [u8], NhdDecodeError> {
        let next = self.pos.checked_add(len).ok_or(NhdDecodeError::TruncatedRecord {
            type_id: self.type_id,
            instance_id: self.instance_id,
            needed: len,
            available: self.remaining(),
        })?;
        let slice = self.data.get(self.pos..next).ok_or(NhdDecodeError::TruncatedRecord {
            type_id: self.type_id,
            instance_id: self.instance_id,
            needed: len,
            available: self.remaining(),
        })?;
        self.pos = next;
        Ok(slice)
    }

    fn read_u8(&mut self) -> Result<u8, NhdDecodeError> {
        Ok(self.take(1)?[0])
    }

    fn read_u16_le(&mut self) -> Result<u16, NhdDecodeError> {
        let b = self.take(2)?;
        Ok(u16::from_le_bytes([b[0], b[1]]))
    }

    fn read_u32_le(&mut self) -> Result<u32, NhdDecodeError> {
        let b = self.take(4)?;
        Ok(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    fn read_u64_le(&mut self) -> Result<u64, NhdDecodeError> {
        let b = self.take(8)?;
        Ok(u64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_f32_le(&mut self) -> Result<f32, NhdDecodeError> {
        let b = self.take(4)?;
        let v = f32::from_le_bytes([b[0], b[1], b[2], b[3]]);
        if !v.is_finite() {
            return Err(NhdDecodeError::NonFiniteFloat {
                type_id: self.type_id,
                instance_id: self.instance_id,
            });
        }
        Ok(v)
    }

    fn read_ascii_len_prefixed(&mut self) -> Result<String, NhdDecodeError> {
        let byte_len = usize::try_from(self.read_u32_le()?).map_err(|_| {
            NhdDecodeError::InvalidStringLength {
                type_id: self.type_id,
                instance_id: self.instance_id,
                len: usize::MAX,
                max: MAX_NHD_STRING_CHARS,
            }
        })?;
        if byte_len > MAX_NHD_STRING_CHARS {
            return Err(NhdDecodeError::InvalidStringLength {
                type_id: self.type_id,
                instance_id: self.instance_id,
                len: byte_len,
                max: MAX_NHD_STRING_CHARS,
            });
        }
        let bytes = self.take(byte_len)?;
        std::str::from_utf8(bytes)
            .map(str::to_owned)
            .map_err(|_| NhdDecodeError::InvalidUtf8 {
                type_id: self.type_id,
                instance_id: self.instance_id,
            })
    }

    fn read_utf16le_len_prefixed(&mut self) -> Result<String, NhdDecodeError> {
        let char_len = usize::try_from(self.read_u32_le()?).map_err(|_| {
            NhdDecodeError::InvalidStringLength {
                type_id: self.type_id,
                instance_id: self.instance_id,
                len: usize::MAX,
                max: MAX_NHD_STRING_CHARS,
            }
        })?;
        if char_len > MAX_NHD_STRING_CHARS {
            return Err(NhdDecodeError::InvalidStringLength {
                type_id: self.type_id,
                instance_id: self.instance_id,
                len: char_len,
                max: MAX_NHD_STRING_CHARS,
            });
        }
        let byte_len = char_len.checked_mul(2).ok_or(NhdDecodeError::InvalidStringLength {
            type_id: self.type_id,
            instance_id: self.instance_id,
            len: char_len,
            max: MAX_NHD_STRING_CHARS,
        })?;
        let bytes = self.take(byte_len)?;
        let mut units = Vec::with_capacity(char_len);
        let (chunks, _) = bytes.as_chunks::<2>();
        for &chunk in chunks {
            units.push(u16::from_le_bytes(chunk));
        }
        String::from_utf16(&units).map_err(|_| NhdDecodeError::InvalidUtf16 {
            type_id: self.type_id,
            instance_id: self.instance_id,
        })
    }
}

fn meters_to_mm(
    val: f32,
    type_id: u32,
    instance_id: u64,
    field: &'static str,
) -> Result<i32, NhdDecodeError> {
    let scaled = (f64::from(val) * 1000.0).round();
    if scaled < f64::from(i32::MIN) || scaled > f64::from(i32::MAX) {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field,
        });
    }
    Ok(scaled as i32)
}

fn decode_world_stream_header(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<WorldStreamInfo, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let stream_version = cur.read_u8()?;
    let magic = cur.take(3)?;
    if magic != b"S3\0" {
        return Err(NhdDecodeError::InvalidMagic {
            type_id,
            instance_id,
        });
    }
    let _field_a = cur.read_u32_le()?;
    let _field_b = cur.read_u8()?;
    let engine_tag = cur.read_ascii_len_prefixed()?;
    let content_tag = cur.read_ascii_len_prefixed()?;
    let world_file = cur.read_utf16le_len_prefixed()?;
    let world_seed = if cur.remaining() >= 8 {
        cur.read_u64_le()?
    } else {
        0
    };
    Ok(WorldStreamInfo {
        stream_version,
        engine_tag,
        content_tag,
        world_file,
        world_seed,
    })
}

fn decode_save_meta_data(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<SaveMetaInfo, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let version = cur.read_u32_le()?;
    let world_name = cur.read_utf16le_len_prefixed()?;
    let household_name = cur.read_utf16le_len_prefixed()?;
    let description = cur.read_utf16le_len_prefixed()?;
    Ok(SaveMetaInfo {
        version,
        world_name,
        household_name,
        description,
    })
}

fn decode_world_lot_summary(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<WorldGridSummary, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let version = cur.read_u32_le()?;
    if version == 0 {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "version",
        });
    }
    let _reserved_a = cur.read_u32_le()?;
    let _reserved_b = cur.read_u32_le()?;
    let declared_lot_count = cur.read_u32_le()?;
    if usize::try_from(declared_lot_count).unwrap_or(usize::MAX) > MAX_NHD_LOTS {
        return Err(NhdDecodeError::CountLimitExceeded {
            type_id,
            instance_id,
            count: declared_lot_count as usize,
            max: MAX_NHD_LOTS,
        });
    }
    let residential_lot_count = cur.read_u32_le()?;
    let commercial_lot_count = cur.read_u32_le()?;
    let household_count = cur.read_u32_le()?;
    let world_width = cur.read_u32_le()?;
    let world_depth = cur.read_u32_le()?;
    if world_width == 0 || world_depth == 0 {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "world_dimensions",
        });
    }
    Ok(WorldGridSummary {
        version,
        declared_lot_count,
        residential_lot_count,
        commercial_lot_count,
        household_count,
        world_width,
        world_depth,
    })
}

fn decode_lot_header(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<NhdLotRecord, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let version = cur.read_u16_le()?;
    if version == 0 {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "version",
        });
    }
    let _guid_block = cur.take(LOT_HEADER_GUID_BLOCK_LEN)?;
    let name = cur.read_utf16le_len_prefixed()?;
    let address = cur.read_utf16le_len_prefixed()?;
    let description = cur.read_utf16le_len_prefixed()?;
    let x_m = cur.read_f32_le()?;
    let y_m = cur.read_f32_le()?;
    let z_m = cur.read_f32_le()?;
    let rot_rad = cur.read_f32_le()?;
    let width_u32 = cur.read_u32_le()?;
    let depth_u32 = cur.read_u32_le()?;

    let width_tiles = u16::try_from(width_u32)
        .ok()
        .filter(|&w| w > 0)
        .ok_or(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "width_tiles",
        })?;
    let depth_tiles = u16::try_from(depth_u32)
        .ok()
        .filter(|&d| d > 0)
        .ok_or(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "depth_tiles",
        })?;

    let x_mm = meters_to_mm(x_m, type_id, instance_id, "origin_x")?;
    let y_mm = meters_to_mm(y_m, type_id, instance_id, "elevation_y")?;
    let z_mm = meters_to_mm(z_m, type_id, instance_id, "origin_z")?;
    let rot_millirad = meters_to_mm(rot_rad, type_id, instance_id, "rotation")?;

    Ok(NhdLotRecord {
        lot_id: instance_id,
        version,
        name,
        address,
        description,
        origin_xz_mm: [x_mm, z_mm],
        elevation_mm: y_mm,
        rotation_millirad: rot_millirad,
        width_tiles,
        depth_tiles,
        level_count: 1,
        rooms: Vec::new(),
    })
}

fn decode_lot_room_summary(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<Vec<NhdLotRoom>, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let _version = cur.read_u32_le()?;
    let room_count = usize::try_from(cur.read_u32_le()?).unwrap_or(usize::MAX);
    if room_count > MAX_ROOMS_PER_LOT {
        return Err(NhdDecodeError::CountLimitExceeded {
            type_id,
            instance_id,
            count: room_count,
            max: MAX_ROOMS_PER_LOT,
        });
    }
    let body_bytes = room_count
        .checked_mul(6)
        .and_then(|n| n.checked_add(12))
        .ok_or(NhdDecodeError::CountLimitExceeded {
            type_id,
            instance_id,
            count: room_count,
            max: MAX_ROOMS_PER_LOT,
        })?;
    if cur.remaining() != body_bytes {
        return Err(NhdDecodeError::TruncatedRecord {
            type_id,
            instance_id,
            needed: body_bytes,
            available: cur.remaining(),
        });
    }
    let mut rooms = Vec::with_capacity(room_count);
    for _ in 0..room_count {
        let room_id = cur.read_u16_le()?;
        let flags = cur.read_u32_le()?;
        rooms.push(NhdLotRoom { room_id, flags });
    }
    let _footer = cur.take(12)?;
    Ok(rooms)
}

fn decode_lot_level_grid(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<(u16, u16, u8), NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let version = cur.read_u32_le()?;
    if version == 0 {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "version",
        });
    }
    let width_u32 = cur.read_u32_le()?;
    let depth_u32 = cur.read_u32_le()?;
    let levels_u32 = cur.read_u32_le()?;
    let width = u16::try_from(width_u32)
        .ok()
        .filter(|&w| w > 0)
        .ok_or(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "width_tiles",
        })?;
    let depth = u16::try_from(depth_u32)
        .ok()
        .filter(|&d| d > 0)
        .ok_or(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "depth_tiles",
        })?;
    if levels_u32 == 0 || levels_u32 > MAX_LOT_LEVELS {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "level_count",
        });
    }
    let levels = u8::try_from(levels_u32).unwrap_or(1);
    Ok((width, depth, levels))
}

fn decode_object_layer_registry(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<ObjectLayerRecord, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let version = cur.read_u16_le()?;
    let name = cur.read_utf16le_len_prefixed()?;
    let entry_count = usize::try_from(cur.read_u32_le()?).unwrap_or(usize::MAX);
    if entry_count > MAX_LAYER_OBJECTS {
        return Err(NhdDecodeError::CountLimitExceeded {
            type_id,
            instance_id,
            count: entry_count,
            max: MAX_LAYER_OBJECTS,
        });
    }
    let body_bytes = entry_count.checked_mul(12).ok_or(NhdDecodeError::CountLimitExceeded {
        type_id,
        instance_id,
        count: entry_count,
        max: MAX_LAYER_OBJECTS,
    })?;
    if cur.remaining() != body_bytes {
        return Err(NhdDecodeError::TruncatedRecord {
            type_id,
            instance_id,
            needed: body_bytes,
            available: cur.remaining(),
        });
    }
    let mut entries = Vec::with_capacity(entry_count);
    for _ in 0..entry_count {
        let guid = ObjectGuid(cur.read_u64_le()?);
        let flags = cur.read_u32_le()?;
        entries.push(ObjectLayerEntry {
            object_guid: guid,
            flags,
        });
    }
    Ok(ObjectLayerRecord {
        layer_id: instance_id,
        version,
        name,
        entries,
    })
}

fn decode_world_object_index(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<Vec<ObjectLayerEntry>, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let _version = cur.read_u32_le()?;
    let entry_count = usize::try_from(cur.read_u32_le()?).unwrap_or(usize::MAX);
    if entry_count > MAX_WORLD_INDEX_OBJECTS {
        return Err(NhdDecodeError::CountLimitExceeded {
            type_id,
            instance_id,
            count: entry_count,
            max: MAX_WORLD_INDEX_OBJECTS,
        });
    }
    let body_bytes = entry_count.checked_mul(12).ok_or(NhdDecodeError::CountLimitExceeded {
        type_id,
        instance_id,
        count: entry_count,
        max: MAX_WORLD_INDEX_OBJECTS,
    })?;
    if cur.remaining() != body_bytes {
        return Err(NhdDecodeError::TruncatedRecord {
            type_id,
            instance_id,
            needed: body_bytes,
            available: cur.remaining(),
        });
    }
    let mut entries = Vec::with_capacity(entry_count);
    for _ in 0..entry_count {
        let guid = ObjectGuid(cur.read_u64_le()?);
        let flags = cur.read_u32_le()?;
        entries.push(ObjectLayerEntry {
            object_guid: guid,
            flags,
        });
    }
    Ok(entries)
}

fn decode_script_object_group_count(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<usize, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let _version = cur.read_u32_le()?;
    let magic = cur.take(4)?;
    if magic != b"OBJS" {
        return Err(NhdDecodeError::InvalidMagic {
            type_id,
            instance_id,
        });
    }
    let obj_count = usize::try_from(cur.read_u32_le()?).unwrap_or(usize::MAX);
    for _ in 0..4 {
        let section_offset = usize::try_from(cur.read_u32_le()?).unwrap_or(usize::MAX);
        if section_offset > payload.len() {
            return Err(NhdDecodeError::SectionOutOfBounds {
                type_id,
                instance_id,
            });
        }
    }
    Ok(obj_count)
}

fn decode_door_window_state_count(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<usize, NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let _version = cur.read_u32_le()?;
    let count = cur.read_u32_le()?;
    if count > MAX_DOOR_RECORDS {
        return Err(NhdDecodeError::CountLimitExceeded {
            type_id,
            instance_id,
            count: count as usize,
            max: MAX_DOOR_RECORDS as usize,
        });
    }
    Ok(count as usize)
}

fn validate_sim_description(
    payload: &[u8],
    type_id: u32,
    instance_id: u64,
) -> Result<(), NhdDecodeError> {
    let mut cur = Cursor::new(payload, type_id, instance_id);
    let ver_major = cur.read_u32_le()?;
    let ver_minor = cur.read_u32_le()?;
    if ver_major == 0 || ver_minor == 0 {
        return Err(NhdDecodeError::OutOfRangeValue {
            type_id,
            instance_id,
            field: "sim_version",
        });
    }
    Ok(())
}

fn write_ascii_len_prefixed(out: &mut Vec<u8>, s: &str) {
    let len = u32::try_from(s.len()).expect("string fits u32");
    out.extend_from_slice(&len.to_le_bytes());
    out.extend_from_slice(s.as_bytes());
}

fn write_utf16le_len_prefixed(out: &mut Vec<u8>, s: &str) {
    let units: Vec<u16> = s.encode_utf16().collect();
    let len = u32::try_from(units.len()).expect("utf16 string fits u32");
    out.extend_from_slice(&len.to_le_bytes());
    for unit in units {
        out.extend_from_slice(&unit.to_le_bytes());
    }
}

fn encode_world_stream_header(info: &WorldStreamInfo) -> Vec<u8> {
    let mut out = Vec::new();
    out.push(info.stream_version);
    out.extend_from_slice(b"S3\0");
    out.extend_from_slice(&4u32.to_le_bytes());
    out.push(4);
    write_ascii_len_prefixed(&mut out, &info.engine_tag);
    write_ascii_len_prefixed(&mut out, &info.content_tag);
    write_utf16le_len_prefixed(&mut out, &info.world_file);
    out.extend_from_slice(&info.world_seed.to_le_bytes());
    out.push(0);
    out
}

fn encode_save_meta_data(meta: &SaveMetaInfo) -> Vec<u8> {
    let mut out = Vec::new();
    out.extend_from_slice(&meta.version.to_le_bytes());
    write_utf16le_len_prefixed(&mut out, &meta.world_name);
    write_utf16le_len_prefixed(&mut out, &meta.household_name);
    write_utf16le_len_prefixed(&mut out, &meta.description);
    out
}

fn encode_world_lot_summary(grid: &WorldGridSummary) -> Vec<u8> {
    let mut out = Vec::with_capacity(36);
    out.extend_from_slice(&grid.version.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&grid.declared_lot_count.to_le_bytes());
    out.extend_from_slice(&grid.residential_lot_count.to_le_bytes());
    out.extend_from_slice(&grid.commercial_lot_count.to_le_bytes());
    out.extend_from_slice(&grid.household_count.to_le_bytes());
    out.extend_from_slice(&grid.world_width.to_le_bytes());
    out.extend_from_slice(&grid.world_depth.to_le_bytes());
    out
}

fn encode_lot_header(lot: &NhdLotRecord) -> Vec<u8> {
    let mut out = Vec::new();
    out.extend_from_slice(&lot.version.to_le_bytes());
    out.extend_from_slice(&[0u8; LOT_HEADER_GUID_BLOCK_LEN]);
    write_utf16le_len_prefixed(&mut out, &lot.name);
    write_utf16le_len_prefixed(&mut out, &lot.address);
    write_utf16le_len_prefixed(&mut out, &lot.description);
    let x_m = (lot.origin_xz_mm[0] as f64 / 1000.0) as f32;
    let y_m = (lot.elevation_mm as f64 / 1000.0) as f32;
    let z_m = (lot.origin_xz_mm[1] as f64 / 1000.0) as f32;
    let rot_rad = (lot.rotation_millirad as f64 / 1000.0) as f32;
    out.extend_from_slice(&x_m.to_le_bytes());
    out.extend_from_slice(&y_m.to_le_bytes());
    out.extend_from_slice(&z_m.to_le_bytes());
    out.extend_from_slice(&rot_rad.to_le_bytes());
    out.extend_from_slice(&u32::from(lot.width_tiles).to_le_bytes());
    out.extend_from_slice(&u32::from(lot.depth_tiles).to_le_bytes());
    out
}

fn encode_lot_room_summary(rooms: &[NhdLotRoom]) -> Vec<u8> {
    let mut out = Vec::with_capacity(20 + rooms.len() * 6);
    out.extend_from_slice(&14u32.to_le_bytes());
    let count = u32::try_from(rooms.len()).expect("room count fits u32");
    out.extend_from_slice(&count.to_le_bytes());
    for room in rooms {
        out.extend_from_slice(&room.room_id.to_le_bytes());
        out.extend_from_slice(&room.flags.to_le_bytes());
    }
    out.extend_from_slice(&[0u8; 12]);
    out
}

fn encode_lot_level_grid(width: u16, depth: u16, levels: u8) -> Vec<u8> {
    let mut out = Vec::with_capacity(16);
    out.extend_from_slice(&1u32.to_le_bytes());
    out.extend_from_slice(&u32::from(width).to_le_bytes());
    out.extend_from_slice(&u32::from(depth).to_le_bytes());
    out.extend_from_slice(&u32::from(levels.max(1)).to_le_bytes());
    out
}

fn encode_object_layer_registry(layer: &ObjectLayerRecord) -> Vec<u8> {
    let mut out = Vec::new();
    out.extend_from_slice(&layer.version.to_le_bytes());
    write_utf16le_len_prefixed(&mut out, &layer.name);
    let count = u32::try_from(layer.entries.len()).expect("layer object count fits u32");
    out.extend_from_slice(&count.to_le_bytes());
    for entry in &layer.entries {
        out.extend_from_slice(&entry.object_guid.0.to_le_bytes());
        out.extend_from_slice(&entry.flags.to_le_bytes());
    }
    out
}

fn encode_world_object_index(entries: &[ObjectLayerEntry]) -> Vec<u8> {
    let mut out = Vec::with_capacity(8 + entries.len() * 12);
    out.extend_from_slice(&2u32.to_le_bytes());
    let count = u32::try_from(entries.len()).expect("world object count fits u32");
    out.extend_from_slice(&count.to_le_bytes());
    for entry in entries {
        out.extend_from_slice(&entry.object_guid.0.to_le_bytes());
        out.extend_from_slice(&entry.flags.to_le_bytes());
    }
    out
}

fn encode_script_object_group_header(object_count: usize) -> Vec<u8> {
    let mut out = Vec::with_capacity(28);
    out.extend_from_slice(&0x0500u32.to_le_bytes());
    out.extend_from_slice(b"OBJS");
    out.extend_from_slice(
        &u32::try_from(object_count)
            .expect("script object count fits u32")
            .to_le_bytes(),
    );
    for _ in 0..4 {
        out.extend_from_slice(&28u32.to_le_bytes());
    }
    out
}

fn encode_door_window_state_header(portal_count: usize) -> Vec<u8> {
    let mut out = Vec::with_capacity(8);
    out.extend_from_slice(&1u32.to_le_bytes());
    out.extend_from_slice(
        &u32::try_from(portal_count)
            .expect("door portal count fits u32")
            .to_le_bytes(),
    );
    out
}

fn encode_sim_description_stub() -> Vec<u8> {
    let mut out = Vec::with_capacity(8);
    out.extend_from_slice(&1u32.to_le_bytes());
    out.extend_from_slice(&1u32.to_le_bytes());
    out
}

fn fnv_u8(h: &mut u64, b: u8) {
    *h ^= u64::from(b);
    *h = h.wrapping_mul(FNV_PRIME);
}

fn fnv_bytes(h: &mut u64, bytes: &[u8]) {
    for &b in bytes {
        fnv_u8(h, b);
    }
}

fn fnv_str(h: &mut u64, s: &str) {
    fnv_bytes(h, &(s.len() as u64).to_le_bytes());
    fnv_bytes(h, s.as_bytes());
}
