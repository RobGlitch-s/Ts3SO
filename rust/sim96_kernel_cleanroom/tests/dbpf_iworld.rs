#![forbid(unsafe_code)]

use std::collections::BTreeMap;

use sim96_kernel_cleanroom::dbpf::{
    decompress_refpack_record, decompress_refpack_stream, encode_refpack_literals_record,
    DbpfArchive, DbpfBuilder, DbpfError, COMPRESSED_FLAG_NONE, COMPRESSED_FLAG_REFPACK,
    MAX_DECOMPRESSED_RECORD_BYTES, MAX_INDEX_ENTRIES,
};
use sim96_kernel_cleanroom::iworld_spatial::{
    AabbMm, DoorPortal, FloorCell, FloorSurfaceKind, FootprintBox, LotCorners, LotLocation,
    LotSpatial, PlacedObject, SpatialError, SurfaceQuery, WorldSpatialStore, INVALID_ROOM_ID,
    OUTSIDE_ROOM_ID,
};
use sim96_kernel_cleanroom::ObjectGuid;

fn wrap_qfs(flags: u8, usize_bytes: usize, stream: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    out.push(flags);
    out.push(0xFB);
    if flags & 1 != 0 {
        out.extend_from_slice(&(usize_bytes as u32).to_be_bytes());
    } else {
        out.push(((usize_bytes >> 16) & 0xFF) as u8);
        out.push(((usize_bytes >> 8) & 0xFF) as u8);
        out.push((usize_bytes & 0xFF) as u8);
    }
    out.extend_from_slice(stream);
    out
}

#[test]
fn refpack_all_opcode_classes_and_trailing_literals() {
    assert_eq!(decompress_refpack_stream(b"", 64).unwrap(), b"");
    assert_eq!(decompress_refpack_stream(b"\xE0ABCD", 64).unwrap(), b"ABCD");
    assert_eq!(
        decompress_refpack_stream(b"\xE1ABCDEFGH", 64).unwrap(),
        b"ABCDEFGH"
    );

    let payload_112 = vec![b'K'; 112];
    let mut run_112 = vec![0xFB];
    run_112.extend_from_slice(&payload_112);
    assert_eq!(
        decompress_refpack_stream(&run_112, 112).unwrap(),
        payload_112
    );

    // 0xFC..=0xFF: 0..3 trailing literals without premature stop termination.
    assert_eq!(
        decompress_refpack_stream(b"\xE0ABCD\xFC", 64).unwrap(),
        b"ABCD"
    );
    assert_eq!(
        decompress_refpack_stream(b"\xE0ABCD\xFDH", 64).unwrap(),
        b"ABCDH"
    );
    assert_eq!(
        decompress_refpack_stream(b"\xE0ABCD\xFE12", 64).unwrap(),
        b"ABCD12"
    );
    assert_eq!(
        decompress_refpack_stream(b"\xE0ABCD\xFF123", 64).unwrap(),
        b"ABCD123"
    );
    assert_eq!(
        decompress_refpack_stream(b"\xFD\x41\xE0BCDE", 64).unwrap(),
        b"ABCDE"
    );

    // Short, medium, and long copies including overlapping RLE expansion.
    let combined = b"\xE0ABCD\x0C\x02\x80\x00\x09\xC0\x00\x0D\x01\xE0ZZZZ\xFDQ";
    assert_eq!(
        decompress_refpack_stream(combined, 64).unwrap(),
        b"ABCDBCDBCDABCDABCDBCZZZZQ"
    );

    // Long copy with 64K offset bit (0x10) + 512 length bit (0x08).
    let base: Vec<u8> = (0..65_796usize).map(|i| b'A' + (i % 26) as u8).collect();
    let mut long_stream = Vec::new();
    let mut pos = 0usize;
    while pos < base.len() {
        let take = ((base.len() - pos) / 4).min(28);
        long_stream.push(0xE0 + (take as u8 - 1));
        long_stream.extend_from_slice(&base[pos..pos + take * 4]);
        pos += take * 4;
    }
    long_stream.extend_from_slice(b"\xD8\x01\x03\x00");
    let mut expected = base.clone();
    expected.extend_from_slice(&base[..517]);
    let rec = wrap_qfs(0x10, expected.len(), &long_stream);
    assert_eq!(
        decompress_refpack_record(&rec, Some(expected.len())).unwrap(),
        expected
    );

    // 4-byte BE usize header when flags & 1 != 0.
    let rec_u32 = encode_refpack_literals_record(b"HelloWorld!", true);
    assert_eq!(rec_u32[0] & 1, 1);
    assert_eq!(
        decompress_refpack_record(&rec_u32, Some(11)).unwrap(),
        b"HelloWorld!"
    );
}

#[test]
fn dbpf_builder_roundtrip_and_summary() {
    let mut builder = DbpfBuilder::new().with_minor_version(1);
    builder.add_raw_record(0x03E8_0CDC, 1, 0x0001_0002_0003_0004, b"RAW_HDR!");
    let comp_payload = vec![0x5A; 130];
    builder.add_compressed_record(0x0166_1233, 2, 0x9999_8888_7777_6666, &comp_payload);

    let archive_bytes = builder.build();
    let archive = DbpfArchive::parse(&archive_bytes).expect("valid synthetic DBPF");
    assert_eq!(archive.header().major_version, 2);
    assert_eq!(archive.header().minor_version, 1);
    assert_eq!(archive.entries().len(), 2);
    assert_eq!(archive.entries()[0].compressed_flag, COMPRESSED_FLAG_NONE);
    assert_eq!(archive.entries()[1].compressed_flag, COMPRESSED_FLAG_REFPACK);
    assert_eq!(
        archive.entries()[0].instance_id,
        0x0001_0002_0003_0004
    );

    archive.verify_all_records().expect("all records verify");
    assert_eq!(archive.decompress_entry(0).unwrap(), b"RAW_HDR!");
    assert_eq!(archive.decompress_entry(1).unwrap(), comp_payload);

    let (found_idx, _) = archive
        .find(0x0166_1233, 2, 0x9999_8888_7777_6666)
        .expect("TGI lookup");
    assert_eq!(found_idx, 1);

    let summary = archive.summary();
    assert_eq!(summary.entry_count, 2);
    assert_eq!(summary.raw_count, 1);
    assert_eq!(summary.compressed_count, 1);
    assert_eq!(summary.total_uncompressed_bytes, 8 + 130);
}

#[test]
fn dbpf_hoisted_index_flags_parse_cleanly() {
    // Construct a DBPF v2.0 archive with index_flags = 0x07 (shared type, group, instance_hi).
    let payload = b"HOISTED!";
    let index_offset = 96usize + payload.len();
    // 4B flags + 3*4B shared fields + 1 * 20B entry = 36 bytes.
    let index_size = 36usize;
    let mut data = vec![0u8; index_offset + index_size];
    data[0..4].copy_from_slice(b"DBPF");
    data[0x04..0x08].copy_from_slice(&2u32.to_le_bytes());
    data[0x24..0x28].copy_from_slice(&1u32.to_le_bytes());
    data[0x2C..0x30].copy_from_slice(&(index_size as u32).to_le_bytes());
    data[0x3C..0x40].copy_from_slice(&3u32.to_le_bytes());
    data[0x40..0x44].copy_from_slice(&(index_offset as u32).to_le_bytes());
    data[96..96 + payload.len()].copy_from_slice(payload);

    data[index_offset..index_offset + 4].copy_from_slice(&7u32.to_le_bytes());
    data[index_offset + 4..index_offset + 8].copy_from_slice(&0xAABB_CCDDu32.to_le_bytes());
    data[index_offset + 8..index_offset + 12].copy_from_slice(&0x1122_3344u32.to_le_bytes());
    data[index_offset + 12..index_offset + 16].copy_from_slice(&0x5566_7788u32.to_le_bytes());
    let e = index_offset + 16;
    data[e..e + 4].copy_from_slice(&0x99AA_BBCCu32.to_le_bytes());
    data[e + 4..e + 8].copy_from_slice(&96u32.to_le_bytes());
    data[e + 8..e + 12].copy_from_slice(&((payload.len() as u32) | 0x8000_0000).to_le_bytes());
    data[e + 12..e + 16].copy_from_slice(&(payload.len() as u32).to_le_bytes());
    data[e + 16..e + 18].copy_from_slice(&COMPRESSED_FLAG_NONE.to_le_bytes());
    data[e + 18..e + 20].copy_from_slice(&1u16.to_le_bytes());

    let archive = DbpfArchive::parse(&data).unwrap();
    assert_eq!(archive.entries()[0].type_id, 0xAABB_CCDD);
    assert_eq!(archive.entries()[0].group_id, 0x1122_3344);
    assert_eq!(archive.entries()[0].instance_id, 0x5566_7788_99AA_BBCC);
    assert_eq!(archive.decompress_entry(0).unwrap(), payload);
}

#[test]
fn dbpf_and_refpack_fail_closed_on_malformed_and_zip_bomb_inputs() {
    assert_eq!(
        DbpfArchive::parse(b"DBPF").unwrap_err(),
        DbpfError::HeaderTooShort { actual: 4 }
    );
    let mut bad_magic = vec![0u8; 96];
    bad_magic[0..4].copy_from_slice(b"NOPE");
    assert_eq!(DbpfArchive::parse(&bad_magic).unwrap_err(), DbpfError::BadMagic);

    let mut bad_ver = vec![0u8; 96];
    bad_ver[0..4].copy_from_slice(b"DBPF");
    bad_ver[0x04..0x08].copy_from_slice(&1u32.to_le_bytes());
    assert_eq!(
        DbpfArchive::parse(&bad_ver).unwrap_err(),
        DbpfError::UnsupportedVersion { major: 1, minor: 0 }
    );

    let mut huge_count = vec![0u8; 96];
    huge_count[0..4].copy_from_slice(b"DBPF");
    huge_count[0x04..0x08].copy_from_slice(&2u32.to_le_bytes());
    huge_count[0x24..0x28].copy_from_slice(&((MAX_INDEX_ENTRIES as u32) + 1).to_le_bytes());
    assert_eq!(
        DbpfArchive::parse(&huge_count).unwrap_err(),
        DbpfError::IndexCountExceeded {
            count: (MAX_INDEX_ENTRIES as u32) + 1,
            max: MAX_INDEX_ENTRIES
        }
    );

    // Anti-zip-bomb: RefPack header claiming > MAX_DECOMPRESSED_RECORD_BYTES.
    let bomb_hdr = wrap_qfs(0x11, MAX_DECOMPRESSED_RECORD_BYTES + 1, b"");
    assert_eq!(
        decompress_refpack_record(&bomb_hdr, None).unwrap_err(),
        DbpfError::DecompressedSizeLimitExceeded {
            size: MAX_DECOMPRESSED_RECORD_BYTES + 1,
            max: MAX_DECOMPRESSED_RECORD_BYTES,
        }
    );

    // Anti-zip-bomb: stream attempts to expand beyond declared usize_bytes (4).
    let mut overflow_stream = Vec::from(b"\xE0ABCD".as_slice());
    overflow_stream.extend_from_slice(b"\xE0EFGH");
    let overflow_rec = wrap_qfs(0x10, 4, &overflow_stream);
    assert_eq!(
        decompress_refpack_record(&overflow_rec, Some(4)).unwrap_err(),
        DbpfError::DecompressedSizeOverflow { limit: 4 }
    );

    // Back-reference underflow.
    let bad_backref = wrap_qfs(0x10, 8, b"\x00\x05");
    assert_eq!(
        decompress_refpack_record(&bad_backref, Some(8)).unwrap_err(),
        DbpfError::InvalidBackReference
    );

    // Truncated opcode stream.
    let trunc = wrap_qfs(0x10, 4, b"\xE0AB");
    assert_eq!(
        decompress_refpack_record(&trunc, Some(4)).unwrap_err(),
        DbpfError::TruncatedRefPackStream
    );

    // Archive entry overlapping the index table must fail closed.
    let mut builder = DbpfBuilder::new();
    builder.add_raw_record(1, 2, 3, b"ABCD");
    let mut corrupt_archive = builder.build();
    // Rewrite entry offset (at index_offset + 4 + 16) to point into the index itself.
    let idx_off = u32::from_le_bytes(corrupt_archive[0x40..0x44].try_into().unwrap()) as usize;
    corrupt_archive[idx_off + 20..idx_off + 24].copy_from_slice(&(idx_off as u32).to_le_bytes());
    assert_eq!(
        DbpfArchive::parse(&corrupt_archive).unwrap_err(),
        DbpfError::EntryOutOfBounds { index: 0 }
    );
}

#[test]
fn dbpf_and_refpack_fuzz_never_panics() {
    let mut builder = DbpfBuilder::new();
    builder.add_raw_record(10, 20, 30, b"seed-raw");
    builder.add_compressed_record(11, 21, 31, b"seed-compressed-payload-0123456789");
    let baseline = builder.build();

    let mut state = 0x9E37_79B9_7F4A_7C15u64;
    let mut next_u64 = || -> u64 {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        state
    };

    for i in 0..500usize {
        let mut mutated = baseline.clone();
        let flips = 1 + (next_u64() as usize % 5);
        for _ in 0..flips {
            let pos = next_u64() as usize % mutated.len();
            mutated[pos] ^= (next_u64() as u8) | 1;
        }
        if i % 7 == 0 {
            let cut = next_u64() as usize % mutated.len();
            mutated.truncate(cut);
        }
        if let Ok(archive) = DbpfArchive::parse(&mutated) {
            let _ = archive.verify_all_records();
        }
        let stream_len = (next_u64() as usize % 48) + 1;
        let mut stream = Vec::with_capacity(stream_len);
        for _ in 0..stream_len {
            stream.push(next_u64() as u8);
        }
        let _ = decompress_refpack_stream(&stream, 256);
    }
}

#[test]
fn iworld_spatial_elevation_distinguishes_terrain_deck_platform_and_stories() {
    let mut store = WorldSpatialStore::new(59_000);
    let mut lot = LotSpatial::new_axis_aligned(100, [10_000, 20_000], 10, 10, 1_000, 60_500).unwrap();
    // Sloped terrain tile at (1, 1) -> 60.8m
    lot.terrain_overrides_mm.insert((1, 1), 60_800);
    // Deck foundation at (2, 2, level 0) -> 60.5m + 0.68m = 61.18m
    lot.cells.insert(
        LotLocation { x: 2, z: 2, level: 0 },
        FloorCell::new(61_180, 1, FloorSurfaceKind::DeckFoundation),
    );
    // Platform at (3, 2, level 0) -> 60.5m + 0.40m = 60.90m
    lot.cells.insert(
        LotLocation { x: 3, z: 2, level: 0 },
        FloorCell::new(60_900, 1, FloorSurfaceKind::Platform),
    );
    // Upper story at (2, 2, level 1) -> 64.18m
    lot.cells.insert(
        LotLocation { x: 2, z: 2, level: 1 },
        FloorCell::new(64_180, 2, FloorSurfaceKind::UpperStory),
    );
    store.add_lot(lot).unwrap();

    // Off-lot terrain height vs on-lot terrain height vs level height.
    assert_eq!(store.get_terrain_height_mm(0, 0), 59_000);
    assert_eq!(store.get_terrain_height_mm(12_500, 22_500), 60_500);
    assert_eq!(store.get_terrain_height_mm(11_500, 21_500), 60_800);

    // GetLevelHeight returns deck / platform / upper story, whereas GetTerrainHeight stays 60_500.
    assert_eq!(store.get_level_height_mm(12_500, 22_500, 0), Some(61_180));
    assert_eq!(store.get_level_height_mm(12_500, 22_500, 1), Some(64_180));
    assert_eq!(store.get_level_height_mm(13_500, 22_500, 0), Some(60_900));
    assert_eq!(store.get_level_height_mm(11_500, 21_500, 1), None);

    // Surface classification checks.
    assert!(store.is_deck_foundation_at_lot_loc(100, 12_500, 22_500, 0));
    assert!(!store.is_deck_foundation_at_lot_loc(100, 13_500, 22_500, 0));
    assert!(store.is_on_platform(13_500, 60_900, 22_500, 100));
    assert!(!store.is_on_platform(12_500, 61_180, 22_500, 100));
    assert!(store.has_solid_floor(100, LotLocation { x: 2, z: 2, level: 0 }));
    assert!(!store.has_solid_floor(100, LotLocation { x: 1, z: 1, level: 0 }));

    // GetLotLocationAtFloor resolves deck vs upper story by Y coordinate.
    assert_eq!(
        store.get_lot_location_at_floor(12_500, 61_180, 22_500, 200),
        Some((100, LotLocation { x: 2, z: 2, level: 0 }))
    );
    assert_eq!(
        store.get_lot_location_at_floor(12_500, 64_180, 22_500, 200),
        Some((100, LotLocation { x: 2, z: 2, level: 1 }))
    );
    assert_eq!(
        store.get_room_id_at_pos_on_lot(100, 12_500, 64_180, 22_500, 200),
        2
    );
    assert_eq!(
        store.get_room_id_at_pos_on_lot(100, 11_500, 60_800, 21_500, 200),
        OUTSIDE_ROOM_ID
    );
    assert_eq!(
        store.get_room_id_at_pos_on_lot(100, 999_999, 60_000, 999_999, 200),
        INVALID_ROOM_ID
    );

    // Explicit SurfaceQuery differentiates elevated structures from bare terrain and ungrounded y=0.
    assert!(matches!(
        store.query_surface_at(12_500, 61_180, 22_500, 200),
        SurfaceQuery::ElevatedOrSolidSurface {
            surface: FloorSurfaceKind::DeckFoundation,
            surface_y_mm: 61_180,
            terrain_y_mm: 60_500,
            ..
        }
    ));
    assert!(matches!(
        store.query_surface_at(12_500, 0, 22_500, 200),
        SurfaceQuery::Ungrounded {
            terrain_y_mm: 60_500,
            nearest_surface_y_mm: Some(61_180),
        }
    ));
    assert_eq!(
        store.query_surface_at(11_500, 60_800, 21_500, 200),
        SurfaceQuery::BareTerrain {
            terrain_y_mm: 60_800,
            lot_id: Some(100),
        }
    );

    assert_eq!(
        store.lot_corners(100),
        Some(LotCorners::from_rect_mm(10_000, 20_000, 20_000, 30_000, 60_500))
    );
}

#[test]
fn iworld_room_graph_locks_footprints_and_fingerprint() {
    let mut store = WorldSpatialStore::new(0);
    let lot = LotSpatial::new_axis_aligned(100, [0, 0], 10, 10, 1_000, 0).unwrap();
    store.add_lot(lot).unwrap();

    let door_a = ObjectGuid(7001);
    let door_b = ObjectGuid(7002);
    store
        .add_door(DoorPortal {
            door_id: door_a,
            lot_id: 100,
            room_a: 0,
            room_b: 1,
            level_a: 0,
            level_b: 0,
            lock_key: 0,
            locked: false,
        })
        .unwrap();
    store
        .add_door(DoorPortal {
            door_id: door_b,
            lot_id: 100,
            room_a: 1,
            room_b: 2,
            level_a: 0,
            level_b: 0,
            lock_key: 42,
            locked: true,
        })
        .unwrap();

    assert_eq!(store.get_door_rooms(door_a), Some([0, 1]));
    assert_eq!(store.get_connected_rooms(100, 0, 0, &[]), vec![1]);
    assert_eq!(store.get_connected_rooms(100, 0, 0, &[42]), vec![1, 2]);

    let hash_locked = store.fingerprint();
    store.set_portal_lock_status(door_b, false, 42).unwrap();
    assert_eq!(store.get_connected_rooms(100, 0, 0, &[]), vec![1, 2]);
    let hash_unlocked = store.fingerprint();
    assert_ne!(hash_locked, hash_unlocked);

    assert_eq!(
        store.set_portal_lock_status(ObjectGuid(9999), true, 1).unwrap_err(),
        SpatialError::UnknownDoor {
            door_id: ObjectGuid(9999)
        }
    );

    // Object placement + togglable footprint boxes.
    let fp_hash = 0x1234_5678u32;
    let table_box = AabbMm::new([2_000, 0, 2_000], [3_000, 1_000, 3_000]).unwrap();
    let mut footprints = BTreeMap::new();
    footprints.insert(
        fp_hash,
        FootprintBox {
            name_hash: fp_hash,
            bounds_mm: table_box,
            level: 0,
            enabled: true,
        },
    );
    let table = ObjectGuid(5001);
    store
        .place_object(PlacedObject {
            guid: table,
            lot_id: 100,
            position_mm: [2_500, 0, 2_500],
            bounds_mm: table_box,
            footprints,
        })
        .unwrap();

    assert_eq!(
        store.object_get_footprint_extents(table, fp_hash),
        Some(([2_000, 2_000], [3_000, 3_000], 0))
    );
    assert!(store.object_is_footprint_enabled(table, fp_hash));

    let chair = ObjectGuid(5002);
    let chair_box = AabbMm::new([2_200, 0, 2_200], [2_800, 900, 2_800]).unwrap();
    let res_blocked = store.test_object_placement(Some(chair), chair_box, Some(100), &[]);
    assert!(!res_blocked.valid);
    assert_eq!(res_blocked.blocking_objects, vec![table]);

    // Ignoring blocking object or disabling its footprint allows placement.
    let res_ignored = store.test_object_placement(Some(chair), chair_box, Some(100), &[table]);
    assert!(res_ignored.valid);

    assert!(store.object_enable_footprint(table, fp_hash, false));
    assert!(!store.object_is_footprint_enabled(table, fp_hash));
    assert!(
        store
            .test_object_placement(Some(chair), chair_box, Some(100), &[])
            .valid
    );

    // Re-enable footprint and place chair to test TestIfObjectsIntersect.
    assert!(store.object_enable_footprint(table, fp_hash, true));
    store
        .place_object(PlacedObject {
            guid: chair,
            lot_id: 100,
            position_mm: [2_500, 0, 2_500],
            bounds_mm: chair_box,
            footprints: BTreeMap::new(),
        })
        .unwrap();
    assert!(store.test_if_objects_intersect(table, chair));
    assert!(store.object_enable_footprint(table, fp_hash, false));
    assert!(!store.test_if_objects_intersect(table, chair));

    // Out-of-lot placement fails.
    let outside_box = AabbMm::new([12_000, 0, 12_000], [13_000, 500, 13_000]).unwrap();
    let res_out = store.test_object_placement(None, outside_box, Some(100), &[]);
    assert!(!res_out.valid);
    assert!(res_out.out_of_lot_bounds);

    // Fingerprint determinism.
    assert_eq!(store.fingerprint(), store.clone().fingerprint());
}
