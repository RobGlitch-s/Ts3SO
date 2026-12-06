#![forbid(unsafe_code)]

use std::collections::BTreeMap;

use sim96_kernel_cleanroom::dbpf::{DbpfArchive, DbpfBuilder};
use sim96_kernel_cleanroom::iworld_spatial::{
    FloorSurfaceKind, LotCorners, LotLocation, SurfaceQuery, OUTSIDE_ROOM_ID,
};
use sim96_kernel_cleanroom::nhd_world::{
    NhdDecodeError, NhdLotRecord, NhdLotRoom, NhdWorldDecoder, NhdWorldSnapshot,
    ObjectLayerEntry, ObjectLayerRecord, SaveMetaInfo, WorldGridSummary, WorldStreamInfo,
    MAX_NHD_STRING_CHARS, MAX_ROOMS_PER_LOT, TYPE_DOOR_WINDOW_STATE, TYPE_LOT_HEADER,
    TYPE_LOT_LEVEL_GRID, TYPE_LOT_ROOM_SUMMARY, TYPE_OBJECT_LAYER_REGISTRY, TYPE_SAVE_META_DATA,
    TYPE_SCRIPT_OBJECT_GROUP, TYPE_SIM_DESCRIPTION, TYPE_WORLD_LOT_SUMMARY,
    TYPE_WORLD_OBJECT_INDEX, TYPE_WORLD_STREAM_HEADER,
};
use sim96_kernel_cleanroom::ObjectGuid;

fn synthetic_snapshot() -> NhdWorldSnapshot {
    let mut lots = BTreeMap::new();
    lots.insert(
        0x1000_0000_0000_0001,
        NhdLotRecord {
            lot_id: 0x1000_0000_0000_0001,
            version: 69,
            name: "CleanroomMeadow".into(),
            address: "100 Grid Lane".into(),
            description: "Synthetic residential lot".into(),
            origin_xz_mm: [120_000, 240_000],
            elevation_mm: 42_500,
            rotation_millirad: 1_571,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 3,
            rooms: vec![
                NhdLotRoom {
                    room_id: 1,
                    flags: 0x10,
                },
                NhdLotRoom {
                    room_id: 2,
                    flags: 0x20,
                },
                NhdLotRoom {
                    room_id: 3,
                    flags: 0x30,
                },
            ],
        },
    );
    lots.insert(
        0x1000_0000_0000_0002,
        NhdLotRecord {
            lot_id: 0x1000_0000_0000_0002,
            version: 69,
            name: "CleanroomPlaza".into(),
            address: "200 Grid Plaza".into(),
            description: "Synthetic open park lot".into(),
            origin_xz_mm: [500_000, 600_000],
            elevation_mm: 35_000,
            rotation_millirad: 0,
            width_tiles: 40,
            depth_tiles: 40,
            level_count: 1,
            rooms: Vec::new(),
        },
    );

    let raw_bytes = NhdWorldSnapshot {
        stream_info: Some(WorldStreamInfo {
            stream_version: 1,
            engine_tag: "0.Cleanroom-1.0.0".into(),
            content_tag: "1.Fixture.1".into(),
            world_file: "CleanroomValley.world".into(),
            world_seed: 0xDEAD_BEEF_CAFE_BABE,
        }),
        save_meta: Some(SaveMetaInfo {
            version: 3,
            world_name: "CleanroomValley".into(),
            household_name: "TestHousehold".into(),
            description: "Synthetic save metadata".into(),
        }),
        world_grid: Some(WorldGridSummary {
            version: 1,
            declared_lot_count: 2,
            residential_lot_count: 1,
            commercial_lot_count: 1,
            household_count: 1,
            world_width: 1024,
            world_depth: 1024,
        }),
        lots,
        layers: vec![ObjectLayerRecord {
            layer_id: 0xABCD_0001,
            version: 4,
            name: "DefaultLayer".into(),
            entries: vec![
                ObjectLayerEntry {
                    object_guid: ObjectGuid(9001),
                    flags: 1,
                },
                ObjectLayerEntry {
                    object_guid: ObjectGuid(9002),
                    flags: 2,
                },
            ],
        }],
        world_object_index: vec![ObjectLayerEntry {
            object_guid: ObjectGuid(9001),
            flags: 2,
        }],
        script_object_count: 17,
        sim_description_ids: vec![101, 102, 103],
        door_portal_state_count: 4,
        decoded_record_count: 14,
        unrecognized_record_count: 0,
        fingerprint: 0,
    }
    .to_dbpf_bytes(false);

    let archive = DbpfArchive::parse(&raw_bytes).expect("parse synthetic nhd");
    NhdWorldDecoder::decode(&archive).expect("decode synthetic nhd")
}

#[test]
fn nhd_world_roundtrip_and_spatial_projection() {
    let snap = synthetic_snapshot();
    assert_eq!(snap.lots.len(), 2);
    assert_eq!(snap.total_room_count(), 3);
    assert_eq!(snap.total_layer_object_count(), 2);
    assert_eq!(snap.script_object_count, 17);
    assert_eq!(snap.sim_description_ids, vec![101, 102, 103]);
    assert_eq!(snap.door_portal_state_count, 4);
    assert_eq!(snap.world_grid.as_ref().unwrap().world_width, 1024);
    assert_eq!(
        snap.stream_info.as_ref().unwrap().world_file,
        "CleanroomValley.world"
    );
    assert_eq!(
        snap.save_meta.as_ref().unwrap().world_name,
        "CleanroomValley"
    );

    // Roundtrip through both raw and RefPack-compressed DBPF archives.
    for compress in [false, true] {
        let bytes = snap.to_dbpf_bytes(compress);
        let archive = DbpfArchive::parse(&bytes).expect("parse roundtrip DBPF");
        archive.verify_all_records().expect("verify RefPack records");
        let decoded = NhdWorldDecoder::decode(&archive).expect("decode roundtrip NHD");
        assert_eq!(decoded, snap, "compress={compress}");
        assert_eq!(decoded.fingerprint, snap.fingerprint);
    }

    // Project into WorldSpatialStore and verify elevation, rooms, bounds, and determinism.
    let store = snap.to_spatial_store().expect("project to WorldSpatialStore");
    assert_eq!(store.world_terrain_y_mm, 35_000);
    assert_eq!(store.lots.len(), 2);

    let lot1_id = 0x1000_0000_0000_0001;
    let lot2_id = 0x1000_0000_0000_0002;
    assert_eq!(
        store.lot_corners(lot1_id),
        Some(LotCorners::from_rect_mm(
            120_000, 240_000, 150_000, 260_000, 42_500
        ))
    );
    assert_eq!(
        store.lot_corners(lot2_id),
        Some(LotCorners::from_rect_mm(
            500_000, 600_000, 540_000, 640_000, 35_000
        ))
    );

    // Lot 1 has 3 solid-floor rooms on level 0 plus 2 upper story cells (level 1 & 2).
    assert!(store.has_solid_floor(lot1_id, LotLocation { x: 0, z: 0, level: 0 }));
    assert!(store.has_solid_floor(lot1_id, LotLocation { x: 2, z: 0, level: 0 }));
    assert_eq!(
        store.get_room_id_at_pos_on_lot(lot1_id, 121_500, 42_500, 240_500, 100),
        2
    );
    assert_eq!(store.get_level_height_mm(120_500, 240_500, 1), Some(45_500));
    assert_eq!(store.get_level_height_mm(120_500, 240_500, 2), Some(48_500));
    assert!(matches!(
        store.query_surface_at(120_500, 45_500, 240_500, 100),
        SurfaceQuery::ElevatedOrSolidSurface {
            surface: FloorSurfaceKind::UpperStory,
            surface_y_mm: 45_500,
            terrain_y_mm: 42_500,
            ..
        }
    ));

    // Lot 2 is bare terrain with 0 rooms.
    assert!(!store.has_solid_floor(lot2_id, LotLocation { x: 0, z: 0, level: 0 }));
    assert_eq!(
        store.get_room_id_at_pos_on_lot(lot2_id, 505_000, 35_000, 605_000, 100),
        OUTSIDE_ROOM_ID
    );
    assert_eq!(
        store.query_surface_at(505_000, 35_000, 605_000, 100),
        SurfaceQuery::BareTerrain {
            terrain_y_mm: 35_000,
            lot_id: Some(lot2_id),
        }
    );

    assert_eq!(store.fingerprint(), snap.to_spatial_store().unwrap().fingerprint());
}

fn decode_single_raw(type_id: u32, instance_id: u64, payload: &[u8]) -> Result<NhdWorldSnapshot, NhdDecodeError> {
    let mut b = DbpfBuilder::new();
    b.add_raw_record(type_id, 0, instance_id, payload);
    let bytes = b.build();
    let archive = DbpfArchive::parse(&bytes).unwrap();
    NhdWorldDecoder::decode(&archive)
}

#[test]
fn nhd_decoder_fails_closed_on_corrupt_truncated_oversized_and_inconsistent_records() {
    // 1. Invalid magic in world stream header (0x03E8_0CDC).
    assert!(matches!(
        decode_single_raw(TYPE_WORLD_STREAM_HEADER, 1, b"\x01NOPE"),
        Err(NhdDecodeError::InvalidMagic {
            type_id: TYPE_WORLD_STREAM_HEADER,
            ..
        })
    ));

    // 2. Non-finite float (NaN) in lot header (0xD063_545B).
    let mut lot_nan = vec![69u8, 0];
    lot_nan.extend_from_slice(&[0u8; 24]);
    lot_nan.extend_from_slice(&0u32.to_le_bytes());
    lot_nan.extend_from_slice(&0u32.to_le_bytes());
    lot_nan.extend_from_slice(&0u32.to_le_bytes());
    lot_nan.extend_from_slice(&f32::NAN.to_le_bytes());
    lot_nan.extend_from_slice(&0.0f32.to_le_bytes());
    lot_nan.extend_from_slice(&0.0f32.to_le_bytes());
    lot_nan.extend_from_slice(&0.0f32.to_le_bytes());
    lot_nan.extend_from_slice(&20u32.to_le_bytes());
    lot_nan.extend_from_slice(&20u32.to_le_bytes());
    assert!(matches!(
        decode_single_raw(TYPE_LOT_HEADER, 1, &lot_nan),
        Err(NhdDecodeError::NonFiniteFloat {
            type_id: TYPE_LOT_HEADER,
            ..
        })
    ));

    // 3. Invalid UTF-16 surrogate pair in SaveMeta (0x0000_0007).
    let mut bad_utf16 = Vec::new();
    bad_utf16.extend_from_slice(&3u32.to_le_bytes());
    bad_utf16.extend_from_slice(&1u32.to_le_bytes());
    bad_utf16.extend_from_slice(&0xD800u16.to_le_bytes());
    assert!(matches!(
        decode_single_raw(TYPE_SAVE_META_DATA, 1, &bad_utf16),
        Err(NhdDecodeError::InvalidUtf16 {
            type_id: TYPE_SAVE_META_DATA,
            ..
        })
    ));

    // 4. Oversized string length exceeding MAX_NHD_STRING_CHARS.
    let mut huge_str = Vec::new();
    huge_str.extend_from_slice(&1u16.to_le_bytes());
    huge_str.extend_from_slice(&((MAX_NHD_STRING_CHARS as u32) + 1).to_le_bytes());
    assert!(matches!(
        decode_single_raw(TYPE_OBJECT_LAYER_REGISTRY, 1, &huge_str),
        Err(NhdDecodeError::InvalidStringLength {
            type_id: TYPE_OBJECT_LAYER_REGISTRY,
            ..
        })
    ));

    // 5. Oversized room count exceeding MAX_ROOMS_PER_LOT.
    let mut huge_rooms = Vec::new();
    huge_rooms.extend_from_slice(&14u32.to_le_bytes());
    huge_rooms.extend_from_slice(&((MAX_ROOMS_PER_LOT as u32) + 1).to_le_bytes());
    assert!(matches!(
        decode_single_raw(TYPE_LOT_ROOM_SUMMARY, 1, &huge_rooms),
        Err(NhdDecodeError::CountLimitExceeded {
            type_id: TYPE_LOT_ROOM_SUMMARY,
            ..
        })
    ));

    // 6. Out-of-bounds OBJS section offset in 0x06B9_81ED.
    let mut bad_objs = Vec::new();
    bad_objs.extend_from_slice(&0x500u32.to_le_bytes());
    bad_objs.extend_from_slice(b"OBJS");
    bad_objs.extend_from_slice(&1u32.to_le_bytes());
    bad_objs.extend_from_slice(&9999u32.to_le_bytes());
    bad_objs.extend_from_slice(&28u32.to_le_bytes());
    bad_objs.extend_from_slice(&28u32.to_le_bytes());
    bad_objs.extend_from_slice(&28u32.to_le_bytes());
    assert!(matches!(
        decode_single_raw(TYPE_SCRIPT_OBJECT_GROUP, 1, &bad_objs),
        Err(NhdDecodeError::SectionOutOfBounds {
            type_id: TYPE_SCRIPT_OBJECT_GROUP,
            ..
        })
    ));

    // 7. Lot header vs level grid dimension mismatch.
    let mut grid = Vec::new();
    grid.extend_from_slice(&1u32.to_le_bytes());
    grid.extend_from_slice(&15u32.to_le_bytes());
    grid.extend_from_slice(&15u32.to_le_bytes());
    grid.extend_from_slice(&2u32.to_le_bytes());
    let mut b = DbpfBuilder::new();
    let mut lot_buf = Vec::new();
    lot_buf.extend_from_slice(&69u16.to_le_bytes());
    lot_buf.extend_from_slice(&[0u8; 24]);
    for _ in 0..3 {
        lot_buf.extend_from_slice(&0u32.to_le_bytes());
    }
    lot_buf.extend_from_slice(&10.0f32.to_le_bytes());
    lot_buf.extend_from_slice(&0.0f32.to_le_bytes());
    lot_buf.extend_from_slice(&10.0f32.to_le_bytes());
    lot_buf.extend_from_slice(&0.0f32.to_le_bytes());
    lot_buf.extend_from_slice(&30u32.to_le_bytes());
    lot_buf.extend_from_slice(&20u32.to_le_bytes());
    b.add_raw_record(TYPE_LOT_HEADER, 0, 999, &lot_buf);
    b.add_raw_record(TYPE_LOT_LEVEL_GRID, 0, 999, &grid);
    let bytes = b.build();
    let archive = DbpfArchive::parse(&bytes).unwrap();
    assert!(matches!(
        NhdWorldDecoder::decode(&archive),
        Err(NhdDecodeError::LotDimensionMismatch { lot_id: 999, .. })
    ));

    // 8. Truncated world summary / door state / sim / world object index.
    for (tid, payload) in [
        (TYPE_WORLD_LOT_SUMMARY, b"\x01\x00\x00\x00".as_slice()),
        (TYPE_DOOR_WINDOW_STATE, b"\x01\x00\x00\x00".as_slice()),
        (TYPE_SIM_DESCRIPTION, b"\x01\x00\x00\x00".as_slice()),
        (TYPE_WORLD_OBJECT_INDEX, b"\x02\x00\x00\x00\x01\x00\x00\x00".as_slice()),
    ] {
        assert!(
            matches!(
                decode_single_raw(tid, 1, payload),
                Err(NhdDecodeError::TruncatedRecord { .. })
            ),
            "expected TruncatedRecord for {tid:#010x}"
        );
    }
}

#[test]
fn nhd_decoder_fuzz_never_panics() {
    let baseline = synthetic_snapshot().to_dbpf_bytes(true);
    let mut state = 0x517C_C1B7_2722_0A95u64;
    let mut next_u64 = || -> u64 {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        state
    };

    for i in 0..400usize {
        let mut mutated = baseline.clone();
        let flips = 1 + (next_u64() as usize % 6);
        for _ in 0..flips {
            let pos = next_u64() as usize % mutated.len();
            mutated[pos] ^= (next_u64() as u8) | 1;
        }
        if i % 9 == 0 {
            let cut = next_u64() as usize % mutated.len();
            mutated.truncate(cut);
        }
        if let Ok(archive) = DbpfArchive::parse(&mutated) {
            if let Ok(snap) = NhdWorldDecoder::decode(&archive) {
                let _ = snap.to_spatial_store();
            }
        }
    }
}

#[test]
fn nhd_decoder_scales_cleanly_to_92_lots_and_341_rooms() {
    let mut lots = BTreeMap::new();
    let mut total_rooms = 0usize;
    for idx in 0..92u64 {
        let rooms_here = if idx < 65 { 4 } else { 3 };
        let rooms = (1..=rooms_here)
            .map(|r| NhdLotRoom {
                room_id: r,
                flags: u32::from(r),
            })
            .collect();
        total_rooms += usize::from(rooms_here);
        let lot_id = 0x2000_0000_0000_0000 + idx;
        lots.insert(
            lot_id,
            NhdLotRecord {
                lot_id,
                version: 69,
                name: format!("ScaleLot{idx:02}"),
                address: format!("{idx} Scale Way"),
                description: "Synthetic 92-lot scale fixture".into(),
                origin_xz_mm: [(idx as i32 % 10) * 80_000, (idx as i32 / 10) * 80_000],
                elevation_mm: 30_000 + (idx as i32 % 5) * 1_500,
                rotation_millirad: ((idx as i32) % 4) * 1_571,
                width_tiles: 30,
                depth_tiles: 20,
                level_count: if idx % 6 == 0 { 2 } else { 1 },
                rooms,
            },
        );
    }
    assert_eq!(total_rooms, 341);

    let snap = NhdWorldSnapshot {
        stream_info: Some(WorldStreamInfo {
            stream_version: 1,
            engine_tag: "0.Cleanroom-1.0".into(),
            content_tag: "1.Scale.1".into(),
            world_file: "CleanroomScale92.world".into(),
            world_seed: 0x92_0000_0341,
        }),
        save_meta: None,
        world_grid: Some(WorldGridSummary {
            version: 1,
            declared_lot_count: 92,
            residential_lot_count: 63,
            commercial_lot_count: 29,
            household_count: 26,
            world_width: 2048,
            world_depth: 2048,
        }),
        lots,
        layers: Vec::new(),
        world_object_index: Vec::new(),
        script_object_count: 1883,
        sim_description_ids: (1000..1066).collect(),
        door_portal_state_count: 200,
        decoded_record_count: 0,
        unrecognized_record_count: 0,
        fingerprint: 0,
    };

    let bytes = snap.to_dbpf_bytes(true);
    let archive = DbpfArchive::parse(&bytes).unwrap();
    archive.verify_all_records().unwrap();
    let decoded = NhdWorldDecoder::decode(&archive).unwrap();
    assert_eq!(decoded.lots.len(), 92);
    assert_eq!(decoded.total_room_count(), 341);
    assert_eq!(decoded.sim_description_ids.len(), 66);

    let spatial = decoded.to_spatial_store().unwrap();
    assert_eq!(spatial.lots.len(), 92);
}
