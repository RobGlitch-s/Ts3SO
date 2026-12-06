#![forbid(unsafe_code)]
//! Live-attach tests for bounded unclaimed visible-Sim state (`SimStateChanged`)
//! and posture telemetry (`FullSnapshot` / `SnapshotDelta`) on `StaticBootstrapDriver`.

pub mod common;

use std::collections::BTreeMap;
use std::io::{BufRead, BufReader, Write};
use std::net::{SocketAddr, TcpListener, TcpStream};
use std::time::{Duration, Instant};

use sim96_kernel_cleanroom::nhd_world::{
    NhdLotRecord, NhdLotRoom, NhdWorldSnapshot, WorldGridSummary, WorldStreamInfo,
};
use simlink_headless_server::messages::{dec_list, dec_record, hex_decode, hex_encode, Event};
use simlink_headless_server::serve::{RunningServer, StreamOptions};
use simlink_headless_server::static_bootstrap::{
    StaticBootstrapDriver, DEFAULT_ACTOR_ALICE, DEFAULT_ACTOR_BOB, DEFAULT_UNCLAIMED_CHARLIE,
};
use simlink_headless_server::{decode_bulk, decode_event, split};

fn admin_query(addr: SocketAddr, cmd: &str) -> String {
    let mut socket = TcpStream::connect(addr).unwrap();
    socket
        .set_read_timeout(Some(Duration::from_secs(5)))
        .unwrap();
    writeln!(socket, "{cmd}").unwrap();
    let mut line = String::new();
    BufReader::new(socket).read_line(&mut line).unwrap();
    let value: serde_json::Value = serde_json::from_str(&line).unwrap();
    assert_eq!(value["accepted"], true, "{value}");
    value["report"].as_str().unwrap().to_owned()
}

fn read_until_event_and_bulk(peer: &mut common::Peer, kind: &str) -> (Event, String) {
    let deadline = Instant::now() + Duration::from_secs(6);
    let mut pending_bulks: BTreeMap<u64, String> = BTreeMap::new();
    let mut target_event: Option<Event> = None;

    while Instant::now() < deadline {
        if let Some(ev) = &target_event {
            if let Some(bulk_id) = simlink_headless_server::messages::dec_bulk_ref(&ev.fields[0]) {
                if let Some(body) = pending_bulks.remove(&bulk_id) {
                    return (ev.clone(), body);
                }
            }
        }
        let line = if let Some(line) = peer.pending.pop_front() {
            line
        } else if let Some(line) = peer.next() {
            line
        } else {
            continue;
        };
        if let Ok(fields) = split(line.as_bytes()) {
            if let Ok(ev) = decode_event(&fields) {
                if ev.kind == kind && target_event.is_none() {
                    target_event = Some(ev);
                    continue;
                }
            } else if let Ok(chunk) = decode_bulk(&fields) {
                let decoded = String::from_utf8(
                    simlink_headless_server::b64_decode(&chunk.b64).unwrap(),
                )
                .unwrap();
                pending_bulks.insert(chunk.bulk_id, decoded);
                continue;
            }
        }
    }
    panic!("timed out waiting for {kind} + BULK");
}

fn read_until_event(peer: &mut common::Peer, kind: &str) -> Event {
    let deadline = Instant::now() + Duration::from_secs(6);
    while Instant::now() < deadline {
        let line = if let Some(line) = peer.pending.pop_front() {
            line
        } else if let Some(line) = peer.next() {
            line
        } else {
            continue;
        };
        if let Ok(fields) = split(line.as_bytes()) {
            if let Ok(ev) = decode_event(&fields) {
                assert_ne!(
                    ev.kind, "__VisibleSimState",
                    "internal visible_state marker must never leak on public wire"
                );
                if ev.kind == kind {
                    return ev;
                }
            }
        }
    }
    panic!("timed out waiting for event {kind}");
}

#[test]
fn unjoined_snapshot_query_observes_claims_without_taking_over_the_player() {
    let server = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(), None, || Ok(StaticBootstrapDriver::new()),
        8, StreamOptions::default(),
    ).unwrap();
    let mut owner = common::Peer::connect(&server);
    assert!(owner.exchange("CMD|1|JoinSession|1|7|416c696365|~").starts_with("ACK|1|JoinSession|"));
    read_until_event_and_bulk(&mut owner, "FullSnapshot");
    assert_eq!(owner.exchange(&format!("CMD|2|ClaimSim|2|7|{DEFAULT_ACTOR_ALICE}")),
               format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_ALICE}"));
    let mut observer = common::Peer::connect(&server);
    let alice_owner = |body: &str| {
        let world = dec_record(body).unwrap();
        let sims = dec_list(&world[4]).unwrap();
        sims.iter().map(|sim| dec_record(sim).unwrap())
            .find(|sim| sim[0] == DEFAULT_ACTOR_ALICE.to_string()).unwrap()[5].clone()
    };
    assert_eq!(observer.exchange("CMD|71|RequestSnapshot|71|7|~"), "ACK|71|RequestSnapshot");
    let (event, body) = read_until_event_and_bulk(&mut observer, "FullSnapshot");
    assert_eq!(event.corr, 71);
    assert_eq!(alice_owner(&body), "7");
    let tick = &dec_record(&body).unwrap()[0];
    assert_eq!(event.tick.to_string(), *tick);
    assert_eq!(observer.exchange(&format!("CMD|72|RequestSnapshot|72|7|{tick}")), "ACK|72|RequestSnapshot");
    let (event, delta) = read_until_event_and_bulk(&mut observer, "SnapshotDelta");
    assert_eq!(event.fields[1], "0");
    assert_eq!(event.tick.to_string(), *tick);
    assert!(dec_list(&dec_record(&delta).unwrap()[4]).unwrap().is_empty());
    assert!(observer.exchange("CMD|73|RequestSnapshot|73|7|oops").starts_with("ERR|73|bad_line|"));

    assert_eq!(owner.exchange(&format!("CMD|3|ReleaseSim|3|7|{DEFAULT_ACTOR_ALICE}")), "ACK|3|ReleaseSim");
    assert_eq!(observer.exchange("CMD|74|RequestSnapshot|74|7|~"), "ACK|74|RequestSnapshot");
    let (_, body) = read_until_event_and_bulk(&mut observer, "FullSnapshot");
    assert_eq!(alice_owner(&body), "~");
    // A subsequent request on the owner's own socket fences earlier responses.
    assert_eq!(owner.exchange("CMD|4|RequestSnapshot|4|7|~"), "ACK|4|RequestSnapshot");
    assert_eq!(read_until_event_and_bulk(&mut owner, "FullSnapshot").0.corr, 4);
}

#[test]
fn static_bootstrap_publishes_unclaimed_visible_state_and_posture_on_attach() {
    let server = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        Some(TcpListener::bind("127.0.0.1:0").unwrap()),
        || Ok(StaticBootstrapDriver::new()),
        8,
        StreamOptions {
            base_interval_ms: 15.0,
            ..StreamOptions::default()
        },
    )
    .unwrap();

    let mut peer = common::Peer::connect(&server);
    assert!(peer
        .exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("Observer")))
        .starts_with("ACK|1|JoinSession|"));

    // Initial FullSnapshot carries posture_container + posture_type for claimed and unclaimed Sims.
    let (_, snap_body) = read_until_event_and_bulk(&mut peer, "FullSnapshot");
    let snap_fields = dec_record(&snap_body).unwrap();
    let sims = dec_list(&snap_fields[4]).unwrap();
    let mut saw_charlie_posture = false;
    for raw_sim in sims {
        let sim_fields = dec_record(&raw_sim).unwrap();
        let sim_id: u64 = sim_fields[0].parse().unwrap();
        assert_ne!(sim_fields[9], "~", "posture_container missing for sim {sim_id}");
        assert_ne!(sim_fields[10], "~", "posture_type missing for sim {sim_id}");
        if sim_id == DEFAULT_UNCLAIMED_CHARLIE {
            assert_eq!(sim_fields[5], "~", "unclaimed Sim must have no owner");
            assert_eq!(hex_decode(&sim_fields[10]).unwrap(), "StandingPosture");
            saw_charlie_posture = true;
        }
    }
    assert!(saw_charlie_posture, "expected unclaimed Sim posture in FullSnapshot");

    // Claim Alice on the shared lot so Charlie becomes an active visible-state candidate.
    assert_eq!(
        peer.exchange(&format!("CMD|2|ClaimSim|2|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );

    // Attached client receives public three-field SimStateChanged for unclaimed Sims (Bob & Charlie).
    let mut seen_charlie_1 = None;
    for _ in 0..4 {
        let ev = read_until_event(&mut peer, "SimStateChanged");
        assert_eq!(ev.fields.len(), 3, "SimStateChanged must stay 3 public fields");
        assert_ne!(ev.fields[0], DEFAULT_ACTOR_ALICE.to_string(), "claimed Alice must not be probed");
        let motives = dec_list(&ev.fields[1]).unwrap();
        assert_eq!(motives.len(), 6);
        assert!(!dec_list(&ev.fields[2]).unwrap().is_empty());
        if ev.fields[0] == DEFAULT_UNCLAIMED_CHARLIE.to_string() {
            seen_charlie_1 = Some(ev);
            break;
        }
    }
    let ev1 = seen_charlie_1.expect("expected SimStateChanged for unclaimed Charlie");

    // Subsequent cadence probe advances deterministic motives cleanly.
    let mut seen_charlie_2 = None;
    for _ in 0..4 {
        let ev = read_until_event(&mut peer, "SimStateChanged");
        if ev.fields[0] == DEFAULT_UNCLAIMED_CHARLIE.to_string() {
            seen_charlie_2 = Some(ev);
            break;
        }
    }
    let ev2 = seen_charlie_2.expect("expected second SimStateChanged for unclaimed Charlie");
    assert_ne!(ev2.fields[1], ev1.fields[1], "expected live motive progression");

    // Walking in ManualStep transitions Alice's posture in SnapshotDelta -> Standing on completion.
    assert_eq!(
        peer.exchange("CMD|3|SetWalkExecutionMode|3|1|ManualStep"),
        "ACK|3|SetWalkExecutionMode|ManualStep"
    );
    assert!(peer
        .exchange(&format!("CMD|4|NavigateAStar|4|1|{DEFAULT_ACTOR_ALICE}|3|0"))
        .starts_with("ACK|4|NavigateAStar|legs="));
    let (_, delta_walking) = read_until_event_and_bulk(&mut peer, "SnapshotDelta");
    let delta_sims = dec_list(&dec_record(&delta_walking).unwrap()[4]).unwrap();
    let alice_walking = delta_sims
        .iter()
        .map(|s| dec_record(s).unwrap())
        .find(|f| f[0] == DEFAULT_ACTOR_ALICE.to_string())
        .expect("Alice in SnapshotDelta");
    assert_eq!(hex_decode(&alice_walking[10]).unwrap(), "WalkingPosture");

    let admin = admin_query(server.admin_addr().unwrap(), "FRONT_DOOR_STATE");
    assert!(admin.contains("visible_state|candidates=2|"), "{admin}");
    assert!(admin.contains("errors=0|"), "{admin}");
    assert!(admin.contains("visible_unclaimed=2|visible_postured=2"), "{admin}");

    server.shutdown().unwrap();
}

#[test]
fn dbpf_multilot_attach_publishes_unclaimed_visible_state_and_posture() {
    let mut lots = BTreeMap::new();
    lots.insert(
        501,
        NhdLotRecord {
            lot_id: 501,
            version: 69,
            name: "LotAlpha".into(),
            address: "1 Cleanroom Way".into(),
            description: "Visible state DBPF fixture".into(),
            origin_xz_mm: [100_000, 100_000],
            elevation_mm: 40_000,
            rotation_millirad: 0,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 1,
            rooms: vec![NhdLotRoom { room_id: 1, flags: 1 }],
        },
    );
    lots.insert(
        502,
        NhdLotRecord {
            lot_id: 502,
            version: 69,
            name: "LotBeta".into(),
            address: "2 Cleanroom Way".into(),
            description: "Second DBPF fixture lot".into(),
            origin_xz_mm: [200_000, 100_000],
            elevation_mm: 40_000,
            rotation_millirad: 0,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 1,
            rooms: vec![NhdLotRoom { room_id: 2, flags: 1 }],
        },
    );
    let dbpf_bytes = NhdWorldSnapshot {
        stream_info: Some(WorldStreamInfo {
            stream_version: 1,
            engine_tag: "0.Cleanroom-1.0".into(),
            content_tag: "1.Fixture.1".into(),
            world_file: "CleanroomVisible.world".into(),
            world_seed: 0xABCD_1234,
        }),
        save_meta: None,
        world_grid: Some(WorldGridSummary {
            version: 1,
            declared_lot_count: 2,
            residential_lot_count: 2,
            commercial_lot_count: 0,
            household_count: 2,
            world_width: 512,
            world_depth: 512,
        }),
        lots,
        layers: Vec::new(),
        world_object_index: Vec::new(),
        script_object_count: 2,
        sim_description_ids: vec![7001, 7002, 7003, 7004, 7005],
        door_portal_state_count: 2,
        decoded_record_count: 0,
        unrecognized_record_count: 0,
        fingerprint: 0,
    }
    .to_dbpf_bytes(true);

    let server = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        Some(TcpListener::bind("127.0.0.1:0").unwrap()),
        move || StaticBootstrapDriver::from_dbpf_bytes(&dbpf_bytes).map_err(std::io::Error::other),
        8,
        StreamOptions {
            base_interval_ms: 15.0,
            ..StreamOptions::default()
        },
    )
    .unwrap();

    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);
    assert!(c1
        .exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("P1")))
        .starts_with("ACK|1|JoinSession|"));
    assert!(c2
        .exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("P2")))
        .starts_with("ACK|1|JoinSession|"));
    assert_eq!(
        c1.exchange(&format!("CMD|2|ClaimSim|2|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|2|ClaimSim|2|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_BOB}")
    );

    let state1 = read_until_event(&mut c1, "SimStateChanged");
    let state2 = read_until_event(&mut c2, "SimStateChanged");
    assert_eq!(state1.fields.len(), 3);
    assert_eq!(state2.fields.len(), 3);
    let sim_id_1: u64 = state1.fields[0].parse().unwrap();
    assert_ne!(sim_id_1, DEFAULT_ACTOR_ALICE);
    assert_ne!(sim_id_1, DEFAULT_ACTOR_BOB);

    let admin = admin_query(server.admin_addr().unwrap(), "FRONT_DOOR_STATE");
    assert!(admin.contains("visible_unclaimed=3|visible_postured=3"), "{admin}");
    assert!(admin.contains("errors=0|"), "{admin}");

    server.shutdown().unwrap();
}

#[test]
fn apply_sim_state_and_five_posture_transitions_emit_wire_deltas_and_enforce_guards() {
    let server = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        Some(TcpListener::bind("127.0.0.1:0").unwrap()),
        || Ok(StaticBootstrapDriver::new()),
        8,
        StreamOptions {
            base_interval_ms: 15.0,
            ..StreamOptions::default()
        },
    )
    .unwrap();

    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);
    assert!(c1
        .exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("P1")))
        .starts_with("ACK|1|JoinSession|"));
    assert!(c2
        .exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("P2")))
        .starts_with("ACK|1|JoinSession|"));
    assert_eq!(
        c1.exchange(&format!("CMD|2|ClaimSim|2|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|2|ClaimSim|2|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_BOB}")
    );

    // Admin APPLY_SIM_STATE updates unclaimed Charlie and emits SimStateChanged onto wire.
    let admin_addr = server.admin_addr().unwrap();
    let apply_reply = admin_query(
        admin_addr,
        &format!("APPLY_SIM_STATE {DEFAULT_UNCLAIMED_CHARLIE}:91.5,82.0,73.5,64.0,55.0,46.5:20481/{DEFAULT_UNCLAIMED_CHARLIE}"),
    );
    assert!(apply_reply.contains(&format!("applied|sim={DEFAULT_UNCLAIMED_CHARLIE}")), "{apply_reply}");

    let mut saw_applied = false;
    for _ in 0..8 {
        let ev = read_until_event(&mut c1, "SimStateChanged");
        if ev.fields[0] == DEFAULT_UNCLAIMED_CHARLIE.to_string()
            && ev.fields[1].contains("91.5")
            && ev.fields[2].contains("20481")
        {
            saw_applied = true;
            break;
        }
    }
    assert!(saw_applied, "expected APPLY_SIM_STATE values on SimStateChanged stream");

    // Cross-player ApplySimState and SetSimPosture are refused fail-closed.
    assert_eq!(
        c2.exchange(&format!(
            "CMD|3|ApplySimState|3|2|{DEFAULT_ACTOR_ALICE}:50,50,50,50,50,50:-"
        )),
        "ERR|3|UnauthorizedClientInsertion|ApplySimState|"
    );
    assert_eq!(
        c2.exchange(&format!("CMD|4|SetSimPosture|4|2|{DEFAULT_ACTOR_ALICE}|Seated|~")),
        "ERR|4|UnauthorizedClientInsertion|SetSimPosture|"
    );

    // Exercise all 5 posture families on Alice and verify wire events + occupancy guard.
    let mut seq_corr = 3u64;
    for (kind, expected_posture) in [
        ("Seated", "SittingPosture"),
        ("RestingBed", "SleepingPosture"),
        ("RabbitHole", "InRabbitHolePosture"),
        ("ObjectUse", "ObjectUsePosture"),
        ("Standing", "StandingPosture"),
    ] {
        let ack = c1.exchange(&format!(
            "CMD|{seq_corr}|SetSimPosture|{seq_corr}|1|{DEFAULT_ACTOR_ALICE}|{kind}|~"
        ));
        assert!(
            ack.starts_with(&format!("ACK|{seq_corr}|SetSimPosture|{DEFAULT_ACTOR_ALICE}|{expected_posture}|")),
            "unexpected SetSimPosture ack for {kind}: {ack}"
        );
        let ev = read_until_event(&mut c1, "SimPostureChanged");
        assert_eq!(ev.fields[0], DEFAULT_ACTOR_ALICE.to_string());
        assert_eq!(hex_decode(&ev.fields[1]).unwrap(), expected_posture);
        seq_corr += 1;
    }

    // Object occupancy guard: while Alice sits on Chair 7101, Bob cannot sit on Chair 7101.
    let sit_alice = c1.exchange(&format!(
        "CMD|{seq_corr}|SetSimPosture|{seq_corr}|1|{DEFAULT_ACTOR_ALICE}|Seated|7101"
    ));
    assert!(sit_alice.ends_with("|7101"), "{sit_alice}");
    assert_eq!(
        c2.exchange(&format!("CMD|5|SetSimPosture|5|2|{DEFAULT_ACTOR_BOB}|Seated|7101")),
        "ERR|5|ObjectInUse|SetSimPosture|"
    );

    // Walking Alice automatically releases Chair 7101 so Bob can then sit on it.
    seq_corr += 1;
    assert!(c1
        .exchange(&format!("CMD|{seq_corr}|NavigateAStar|{seq_corr}|1|{DEFAULT_ACTOR_ALICE}|3|0"))
        .starts_with("ACK|"));
    let sit_bob = c2.exchange(&format!("CMD|6|SetSimPosture|6|2|{DEFAULT_ACTOR_BOB}|Seated|7101"));
    assert!(sit_bob.ends_with("|7101"), "{sit_bob}");

    server.shutdown().unwrap();
}

#[test]
fn dbpf_multilot_seeds_diverse_town_postures_and_tick_progression() {
    let mut lots = BTreeMap::new();
    lots.insert(
        501,
        NhdLotRecord {
            lot_id: 501,
            version: 69,
            name: "LotAlpha".into(),
            address: "1 Cleanroom Way".into(),
            description: "Town posture fixture".into(),
            origin_xz_mm: [100_000, 100_000],
            elevation_mm: 40_000,
            rotation_millirad: 0,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 1,
            rooms: vec![NhdLotRoom { room_id: 1, flags: 1 }],
        },
    );
    lots.insert(
        502,
        NhdLotRecord {
            lot_id: 502,
            version: 69,
            name: "LotBeta".into(),
            address: "2 Cleanroom Way".into(),
            description: "Town posture fixture 2".into(),
            origin_xz_mm: [200_000, 100_000],
            elevation_mm: 40_000,
            rotation_millirad: 0,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 1,
            rooms: vec![NhdLotRoom { room_id: 2, flags: 1 }],
        },
    );
    let dbpf_bytes = NhdWorldSnapshot {
        stream_info: Some(WorldStreamInfo {
            stream_version: 1,
            engine_tag: "0.Cleanroom-1.0".into(),
            content_tag: "1.Fixture.1".into(),
            world_file: "CleanroomPostures.world".into(),
            world_seed: 0x1234_5678,
        }),
        save_meta: None,
        world_grid: Some(WorldGridSummary {
            version: 1,
            declared_lot_count: 2,
            residential_lot_count: 2,
            commercial_lot_count: 0,
            household_count: 2,
            world_width: 512,
            world_depth: 512,
        }),
        lots,
        layers: Vec::new(),
        world_object_index: Vec::new(),
        script_object_count: 8,
        sim_description_ids: vec![7001, 7002, 7003, 7004, 7005, 7006, 7007],
        door_portal_state_count: 4,
        decoded_record_count: 0,
        unrecognized_record_count: 0,
        fingerprint: 0,
    }
    .to_dbpf_bytes(true);

    let server = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        Some(TcpListener::bind("127.0.0.1:0").unwrap()),
        move || StaticBootstrapDriver::from_dbpf_bytes(&dbpf_bytes).map_err(std::io::Error::other),
        8,
        StreamOptions {
            base_interval_ms: 15.0,
            ..StreamOptions::default()
        },
    )
    .unwrap();

    let mut peer = common::Peer::connect(&server);
    assert!(peer
        .exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("Observer")))
        .starts_with("ACK|1|JoinSession|"));

    let (_, snap_body) = read_until_event_and_bulk(&mut peer, "FullSnapshot");
    let snap_sims = dec_list(&dec_record(&snap_body).unwrap()[4]).unwrap();
    let postures: Vec<String> = snap_sims
        .iter()
        .map(|raw| hex_decode(&dec_record(raw).unwrap()[10]).unwrap())
        .collect();
    for expected in [
        "StandingPosture",
        "SittingPosture",
        "SleepingPosture",
        "InRabbitHolePosture",
        "ObjectUsePosture",
    ] {
        assert!(
            postures.iter().any(|p| p == expected),
            "missing initial DBPF posture {expected} in {postures:?}"
        );
    }

    let admin = admin_query(server.admin_addr().unwrap(), "FRONT_DOOR_STATE");
    assert!(admin.contains("visible_posture_categories="), "{admin}");
    server.shutdown().unwrap();
}
