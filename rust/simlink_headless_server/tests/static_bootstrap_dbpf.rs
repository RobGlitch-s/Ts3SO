#![forbid(unsafe_code)]
//! Offline tests for `--world-dbpf <path>` and `StaticBootstrapDriver::from_dbpf_*`.

pub mod common;

use std::collections::BTreeMap;
use std::io::Write;
use std::net::TcpListener;
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

use sim96_kernel_cleanroom::dbpf::{DbpfBuilder, DbpfError, MAX_DECOMPRESSED_RECORD_BYTES};
use sim96_kernel_cleanroom::iworld_spatial::LotCorners;
use sim96_kernel_cleanroom::nhd_world::{
    NhdDecodeError, NhdLotRecord, NhdLotRoom, NhdWorldSnapshot, ObjectLayerEntry,
    ObjectLayerRecord, WorldGridSummary, WorldStreamInfo, TYPE_WORLD_STREAM_HEADER,
};
use sim96_kernel_cleanroom::ObjectGuid;
use simlink_headless_server::messages::{hex_encode, Command as WireCommand};
use simlink_headless_server::serve::RunningServer;
use simlink_headless_server::static_bootstrap::{
    DbpfBootstrapError, StaticBootstrapDriver, DEFAULT_ACTOR_ALICE,
};
use simlink_headless_server::{decode_bulk, decode_event, split, ConnId, GameDriver};

struct Process(Child);
impl Drop for Process {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

struct TempFile(PathBuf);
impl TempFile {
    fn new(name: &str, bytes: &[u8]) -> Self {
        let path = std::env::temp_dir().join(format!("w4b-dbpf-{}-{name}", std::process::id()));
        std::fs::write(&path, bytes).expect("write temp dbpf");
        Self(path)
    }
}
impl Drop for TempFile {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

fn synthetic_world_dbpf() -> Vec<u8> {
    let mut lots = BTreeMap::new();
    lots.insert(
        501,
        NhdLotRecord {
            lot_id: 501,
            version: 69,
            name: "BootstrapLotA".into(),
            address: "10 Cleanroom Rd".into(),
            description: "Synthetic lot A".into(),
            origin_xz_mm: [100_000, 200_000],
            elevation_mm: 40_000,
            rotation_millirad: 0,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 2,
            rooms: vec![
                NhdLotRoom { room_id: 1, flags: 1 },
                NhdLotRoom { room_id: 2, flags: 2 },
            ],
        },
    );
    lots.insert(
        502,
        NhdLotRecord {
            lot_id: 502,
            version: 69,
            name: "BootstrapLotB".into(),
            address: "20 Cleanroom Rd".into(),
            description: "Synthetic lot B".into(),
            origin_xz_mm: [300_000, 400_000],
            elevation_mm: 36_000,
            rotation_millirad: 0,
            width_tiles: 20,
            depth_tiles: 20,
            level_count: 1,
            rooms: vec![NhdLotRoom { room_id: 3, flags: 1 }],
        },
    );
    NhdWorldSnapshot {
        stream_info: Some(WorldStreamInfo {
            stream_version: 1,
            engine_tag: "0.Cleanroom-1.0".into(),
            content_tag: "1.Test.1".into(),
            world_file: "CleanroomBootstrap.world".into(),
            world_seed: 0x1234_5678_9ABC_DEF0,
        }),
        save_meta: None,
        world_grid: Some(WorldGridSummary {
            version: 1,
            declared_lot_count: 2,
            residential_lot_count: 1,
            commercial_lot_count: 1,
            household_count: 1,
            world_width: 512,
            world_depth: 512,
        }),
        lots,
        layers: vec![ObjectLayerRecord {
            layer_id: 1,
            version: 4,
            name: "WorldObjects".into(),
            entries: vec![ObjectLayerEntry {
                object_guid: ObjectGuid(8801),
                flags: 1,
            }],
        }],
        world_object_index: Vec::new(),
        script_object_count: 11,
        sim_description_ids: vec![7001, 7002],
        door_portal_state_count: 2,
        decoded_record_count: 0,
        unrecognized_record_count: 0,
        fingerprint: 0,
    }
    .to_dbpf_bytes(true)
}

fn request_world_meta(driver: &mut StaticBootstrapDriver) -> String {
    let reply = driver
        .adjudicate_for(
            ConnId(1),
            &WireCommand {
                corr: 1,
                command_id: 1,
                player_id: 1,
                verb: "RequestWorld".into(),
                args: Vec::new(),
            },
        )
        .unwrap();
    assert!(String::from_utf8_lossy(&reply).starts_with("ACK|1|RequestWorld"));
    let events = driver.take_pending_events();
    assert_eq!(events.len(), 1);
    let b64 = events[0].event.fields.last().unwrap();
    let decoded = simlink_headless_server::b64_decode(b64).unwrap();
    String::from_utf8(decoded).unwrap()
}

fn read_until_event_kind(peer: &mut common::Peer, kind: &str) -> Vec<String> {
    if let Some(idx) = peer.pending.iter().position(|line| {
        split(line.as_bytes())
            .and_then(|f| decode_event(&f))
            .is_ok_and(|ev| ev.kind == kind)
    }) {
        let line = peer.pending.remove(idx).unwrap();
        return decode_event(&split(line.as_bytes()).unwrap())
            .unwrap()
            .fields;
    }
    let mut skipped = std::mem::take(&mut peer.pending);
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline {
        if let Some(line) = peer.next() {
            if let Ok(ev) = split(line.as_bytes()).and_then(|f| decode_event(&f)) {
                if ev.kind == kind {
                    peer.pending = skipped;
                    return ev.fields;
                }
            }
            skipped.push_back(line);
        }
    }
    peer.pending = skipped;
    panic!("timed out waiting for event {kind}");
}

fn read_bulk_chunk(
    peer: &mut common::Peer,
    bulk_id: u64,
) -> simlink_headless_server::messages::BulkChunk {
    if let Some(idx) = peer.pending.iter().position(|line| {
        split(line.as_bytes())
            .and_then(|f| decode_bulk(&f))
            .is_ok_and(|chunk| chunk.bulk_id == bulk_id)
    }) {
        let line = peer.pending.remove(idx).unwrap();
        return decode_bulk(&split(line.as_bytes()).unwrap()).unwrap();
    }
    let mut skipped = std::mem::take(&mut peer.pending);
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline {
        if let Some(line) = peer.next() {
            if let Ok(chunk) = split(line.as_bytes()).and_then(|f| decode_bulk(&f)) {
                if chunk.bulk_id == bulk_id {
                    peer.pending = skipped;
                    return chunk;
                }
            }
            skipped.push_back(line);
        }
    }
    peer.pending = skipped;
    panic!("timed out waiting for BULK {bulk_id}");
}

#[test]
fn default_static_bootstrap_stays_byte_identical_and_dbpf_mode_loads() {
    let mut default_a = StaticBootstrapDriver::new();
    let default_b = StaticBootstrapDriver::new();
    assert!(default_a.dbpf_summary().is_none());
    assert!(default_a.nhd_snapshot().is_none());
    assert_eq!(default_a.routing_state(), default_b.routing_state());
    assert_eq!(
        request_world_meta(&mut default_a),
        "mode=static-bootstrap;lot=100;rooms=3;cells=6;portals=5\n"
    );

    let dbpf_bytes = synthetic_world_dbpf();
    let mut dbpf_driver = StaticBootstrapDriver::from_dbpf_bytes(&dbpf_bytes).unwrap();
    let summary = dbpf_driver.dbpf_summary().expect("dbpf summary present");
    assert!(summary.entry_count >= 10);
    assert!(summary.compressed_count >= 1);
    assert!(summary.raw_count >= 1);

    let nhd = dbpf_driver.nhd_snapshot().expect("nhd snapshot present");
    assert_eq!(nhd.lots.len(), 2);
    assert_eq!(nhd.total_room_count(), 3);
    assert_eq!(nhd.sim_description_ids, vec![7001, 7002]);
    assert_eq!(nhd.script_object_count, 11);

    assert_eq!(dbpf_driver.spatial().lots.len(), 2);
    assert_eq!(
        dbpf_driver.spatial().lot_corners(501),
        Some(LotCorners::from_rect_mm(
            100_000, 200_000, 130_000, 220_000, 40_000
        ))
    );
    assert_eq!(
        dbpf_driver
            .spatial()
            .get_room_id_at_pos_on_lot(501, 101_500, 40_000, 200_500, 100),
        2
    );

    let meta = request_world_meta(&mut dbpf_driver);
    assert!(meta.contains("dbpf_entries="), "{meta}");
    assert!(
        meta.contains("nhd_lots=2;nhd_rooms=3;nhd_sims=2;nhd_script_objects=11;nhd_fingerprint="),
        "{meta}"
    );

    // Non-NHD DBPF package (zero recognized lot records) falls back to static-nav spatial store.
    let mut non_nhd = DbpfBuilder::new();
    non_nhd.add_raw_record(0x00B2_D882, 0, 1, b"DDS_PLACEHOLDER");
    let non_nhd_driver = StaticBootstrapDriver::from_dbpf_bytes(&non_nhd.build()).unwrap();
    assert_eq!(non_nhd_driver.spatial().lots.len(), 1);
    assert_eq!(non_nhd_driver.spatial().doors.len(), 2);
}

#[test]
fn from_dbpf_fails_closed_on_missing_corrupt_or_zip_bomb() {
    let missing = PathBuf::from("nonexistent_w4b_world_archive.nhd");
    assert!(matches!(
        StaticBootstrapDriver::from_dbpf_file(&missing),
        Err(DbpfBootstrapError::Io(_))
    ));

    assert!(matches!(
        StaticBootstrapDriver::from_dbpf_bytes(b"BAD!"),
        Err(DbpfBootstrapError::Dbpf(DbpfError::HeaderTooShort { .. }))
    ));

    let mut builder = DbpfBuilder::new();
    builder.add_prebuilt_compressed_record(0x0166_1233, 1, 1, 16, b"\x10\xFB\x00\x00\x10\xE0AB");
    let corrupt_bytes = builder.build();
    assert!(matches!(
        StaticBootstrapDriver::from_dbpf_bytes(&corrupt_bytes),
        Err(DbpfBootstrapError::Dbpf(DbpfError::TruncatedRefPackStream))
    ));

    let mut bad_nhd_builder = DbpfBuilder::new();
    bad_nhd_builder.add_raw_record(TYPE_WORLD_STREAM_HEADER, 1, 1, b"\x01BAD!");
    let bad_nhd_bytes = bad_nhd_builder.build();
    assert!(matches!(
        StaticBootstrapDriver::from_dbpf_bytes(&bad_nhd_bytes),
        Err(DbpfBootstrapError::NhdDecode(NhdDecodeError::InvalidMagic {
            type_id: TYPE_WORLD_STREAM_HEADER,
            ..
        }))
    ));

    let mut bomb_builder = DbpfBuilder::new();
    bomb_builder.add_prebuilt_compressed_record(
        0x0166_1233,
        1,
        1,
        MAX_DECOMPRESSED_RECORD_BYTES + 1,
        b"\x10\xFB\x00\x00\x04\xE0ABCD",
    );
    let bomb_bytes = bomb_builder.build();
    assert!(matches!(
        StaticBootstrapDriver::from_dbpf_bytes(&bomb_bytes),
        Err(DbpfBootstrapError::Dbpf(
            DbpfError::DecompressedSizeLimitExceeded { .. }
        ))
    ));
}

#[test]
fn cli_world_dbpf_validates_fails_closed_and_serves_walk() {
    let bin = env!("CARGO_BIN_EXE_simlink_headless_server");
    let temp = TempFile::new("valid.nhd", &synthetic_world_dbpf());

    // Standalone --world-dbpf inspection exits 0 and emits no unknown-flag warning.
    let out = Command::new(bin)
        .args(["--world-dbpf", temp.0.to_str().unwrap()])
        .output()
        .expect("run cli");
    let stdout = String::from_utf8_lossy(&out.stdout);
    let stderr = String::from_utf8_lossy(&out.stderr);
    assert!(out.status.success(), "stdout={stdout}\nstderr={stderr}");
    assert!(stdout.contains("world-dbpf validated"), "stdout={stdout}");
    assert!(stdout.contains("nhd_lots=2"), "stdout={stdout}");
    assert!(stdout.contains("nhd_rooms=3"), "stdout={stdout}");
    assert!(stdout.contains("nhd_sims=2"), "stdout={stdout}");
    assert!(stdout.contains("nav_cross_lot="), "stdout={stdout}");
    assert!(stdout.contains("simnav_hash="), "stdout={stdout}");
    assert!(
        !stderr.contains("ignoring unrecognized argument"),
        "stderr={stderr}"
    );

    // Invalid DBPF fails closed with non-zero exit.
    let bad = TempFile::new("bad.nhd", b"NOT_A_DBPF");
    let bad_out = Command::new(bin)
        .args(["--world-dbpf", bad.0.to_str().unwrap()])
        .output()
        .expect("run bad cli");
    assert!(!bad_out.status.success());

    // Missing file fails closed with non-zero exit.
    let missing_out = Command::new(bin)
        .args(["--world-dbpf", "does_not_exist_w4b.nhd"])
        .output()
        .expect("run missing cli");
    assert!(!missing_out.status.success());

    // Full resident `--static-bootstrap --world-dbpf <path>` TCP session walk.
    let mut child = Command::new(bin)
        .args([
            "--static-bootstrap",
            "--world-dbpf",
            temp.0.to_str().unwrap(),
            "--public",
            "127.0.0.1:0",
            "--admin",
            "127.0.0.1:0",
        ])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .expect("spawn server");

    let mut stdin = child.stdin.take().unwrap();
    let stdout_pipe = child.stdout.take().unwrap();
    let _proc = Process(child);

    let mut lines = std::io::BufReader::new(stdout_pipe);
    let mut serve_addr = None;
    let mut line = String::new();
    while lines.read_line_compat(&mut line) {
        if let Some(rest) = line.trim().strip_prefix("simlink_headless_server: serving ") {
            serve_addr = Some(rest.to_string());
            break;
        }
        line.clear();
    }
    let addr = serve_addr.expect("server printed serving address");

    let mut peer = common::Peer::connect_to(addr.parse().unwrap());
    assert_eq!(peer.exchange("CMD|1|RequestWorld|1|7"), "ACK|1|RequestWorld");
    let world_fields = read_until_event_kind(&mut peer, "WorldFile");
    let bulk_id = simlink_headless_server::messages::dec_bulk_ref(&world_fields[5]).unwrap();
    let chunk = read_bulk_chunk(&mut peer, bulk_id);
    let meta = String::from_utf8(simlink_headless_server::b64_decode(&chunk.b64).unwrap()).unwrap();
    assert!(meta.contains("dbpf_entries="), "{meta}");
    assert!(meta.contains("nhd_lots=2;"), "{meta}");
    assert!(meta.contains("nhd_nav_lots=2;"), "{meta}");
    assert!(meta.contains("nav_targets="), "{meta}");

    let join_ack = peer.exchange(&format!(
        "CMD|2|JoinSession|2|7|{}|~",
        hex_encode("dbpf-player")
    ));
    assert!(
        join_ack.starts_with("ACK|2|JoinSession|resume_token="),
        "{join_ack}"
    );
    assert_eq!(
        peer.exchange("CMD|3|SetClientRole|3|7|Server"),
        "ACK|3|SetClientRole"
    );
    assert_eq!(
        peer.exchange(&format!("CMD|4|ClaimSim|4|7|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|4|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    // Walk from Lot 501 Room 1 (cell 0) across Lot 501->World->Lot 502 Room 3 (cell 3).
    let nav_reply = peer.exchange(&format!(
        "CMD|5|NavigateAStar|5|7|{DEFAULT_ACTOR_ALICE}|3|0"
    ));
    assert!(
        nav_reply.starts_with("ACK|5|NavigateAStar|legs="),
        "unexpected nav reply: {nav_reply}"
    );
    let pose_502 = peer.exchange(&format!("CMD|6|QuerySimPose|6|7|{DEFAULT_ACTOR_ALICE}"));
    assert_eq!(
        pose_502,
        format!("ACK|6|QuerySimPose|{DEFAULT_ACTOR_ALICE}|310000|36000|410000|502|3|0|active=0")
    );
    let return_reply = peer.exchange(&format!(
        "CMD|7|NavigateAStar|7|7|{DEFAULT_ACTOR_ALICE}|107500|40000|210000|0"
    ));
    assert!(
        return_reply.starts_with("ACK|7|NavigateAStar|legs="),
        "unexpected return reply: {return_reply}"
    );
    let pose_501 = peer.exchange(&format!("CMD|8|QuerySimPose|8|7|{DEFAULT_ACTOR_ALICE}"));
    assert_eq!(
        pose_501,
        format!("ACK|8|QuerySimPose|{DEFAULT_ACTOR_ALICE}|107500|40000|210000|501|1|0|active=0")
    );

    let _ = writeln!(stdin, "QUIT");
    let _ = stdin.flush();
    let temp_path = temp.0.clone();
    let _ = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        None,
        move || StaticBootstrapDriver::from_dbpf_file(&temp_path).map_err(std::io::Error::other),
        4,
        Default::default(),
    )
    .unwrap();
}

trait ReadLineCompat {
    fn read_line_compat(&mut self, buf: &mut String) -> bool;
}

impl<R: std::io::BufRead> ReadLineCompat for R {
    fn read_line_compat(&mut self, buf: &mut String) -> bool {
        matches!(self.read_line(buf), Ok(n) if n > 0)
    }
}
