#![forbid(unsafe_code)]
//! Deterministic offline end-to-end tests for `--static-bootstrap` mode.

pub mod common;

use std::io::{BufRead, BufReader, Write};
use std::net::{TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::mpsc;
use std::time::{Duration, Instant};

use simlink_headless_server::messages::{dec_list, hex_decode, hex_encode};
use simlink_headless_server::serve::RunningServer;
use simlink_headless_server::static_bootstrap::{StaticBootstrapDriver, DEFAULT_ACTOR_ALICE, DEFAULT_ACTOR_BOB};
use simlink_headless_server::{decode_bulk, decode_event, split};

struct Process(Child);
impl Drop for Process {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

struct TempDir(PathBuf);
impl TempDir {
    fn new(prefix: &str) -> Self {
        let dir = std::env::temp_dir().join(format!("{prefix}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        Self(dir)
    }
}
impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn count_simnav_files(dir: &Path) -> usize {
    let mut count = 0;
    let Ok(entries) = std::fs::read_dir(dir) else {
        return 0;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            count += count_simnav_files(&path);
        } else if path.extension().and_then(|s| s.to_str()) == Some("simnav") {
            count += 1;
        }
    }
    count
}

fn static_server() -> RunningServer {
    RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        Some(TcpListener::bind("127.0.0.1:0").unwrap()),
        || Ok(StaticBootstrapDriver::new()),
        32,
        Default::default(),
    )
    .unwrap()
}

fn read_until_event_kind(peer: &mut common::Peer, kind: &str) -> (String, Vec<String>) {
    if let Some(idx) = peer.pending.iter().position(|line| {
        split(line.as_bytes())
            .and_then(|f| decode_event(&f))
            .is_ok_and(|ev| ev.kind == kind)
    }) {
        let line = peer.pending.remove(idx).unwrap();
        let ev = decode_event(&split(line.as_bytes()).unwrap()).unwrap();
        return (line, ev.fields);
    }
    let mut skipped = std::mem::take(&mut peer.pending);
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline {
        if let Some(line) = peer.next() {
            if let Ok(ev) = split(line.as_bytes()).and_then(|f| decode_event(&f)) {
                if ev.kind == kind {
                    peer.pending = skipped;
                    return (line, ev.fields);
                }
            }
            skipped.push_back(line);
        }
    }
    peer.pending = skipped;
    panic!("timed out waiting for event {kind}; pending={:?}", peer.pending);
}

fn read_bulk_chunk(peer: &mut common::Peer, bulk_id: u64) -> simlink_headless_server::messages::BulkChunk {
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
    panic!("timed out waiting for BULK {bulk_id}; pending={:?}", peer.pending);
}

fn decode_sim_animation(fields: &[String]) -> Vec<String> {
    dec_list(&fields[0])
        .unwrap()
        .into_iter()
        .map(|item| hex_decode(&item).unwrap())
        .collect()
}

fn admin_query(addr: std::net::SocketAddr, cmd: &str) -> String {
    let mut socket = TcpStream::connect(addr).unwrap();
    socket.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
    writeln!(socket, "{cmd}").unwrap();
    let mut line = String::new();
    BufReader::new(socket).read_line(&mut line).unwrap();
    let value: serde_json::Value = serde_json::from_str(&line).unwrap();
    assert_eq!(value["accepted"], true, "{value}");
    value["report"].as_str().unwrap().to_owned()
}

#[test]
fn static_bootstrap_single_client_world_walk_continuity_and_zero_disk_writes() {
    let server = static_server();
    let mut peer = common::Peer::connect(&server);

    // 1. RequestWorld delivers an in-memory WorldFile + BULK without touching disk.
    let world_ack = peer.exchange("CMD|1|RequestWorld|1|7");
    assert_eq!(world_ack, "ACK|1|RequestWorld");
    let (_, world_fields) = read_until_event_kind(&mut peer, "WorldFile");
    assert_eq!(hex_decode(&world_fields[0]).unwrap(), "StaticBootstrap.sims3");
    assert_eq!(&world_fields[1..3], &["0", "1"]);
    let bulk_id = simlink_headless_server::messages::dec_bulk_ref(&world_fields[5]).unwrap();
    let chunk = read_bulk_chunk(&mut peer, bulk_id);
    let meta = String::from_utf8(simlink_headless_server::b64_decode(&chunk.b64).unwrap()).unwrap();
    assert!(meta.contains("mode=static-bootstrap"), "{meta}");

    // 2. JoinSession + SetClientRole + ClaimSim.
    let join_ack = peer.exchange(&format!("CMD|2|JoinSession|2|7|{}|~", hex_encode("AlicePlayer")));
    assert!(join_ack.starts_with("ACK|2|JoinSession|resume_token="), "{join_ack}");
    let (_, snap_fields) = read_until_event_kind(&mut peer, "FullSnapshot");
    let snap_bulk_id = simlink_headless_server::messages::dec_bulk_ref(&snap_fields[0]).unwrap();
    let snap_chunk = read_bulk_chunk(&mut peer, snap_bulk_id);
    let snap_body = String::from_utf8(simlink_headless_server::b64_decode(&snap_chunk.b64).unwrap()).unwrap();
    assert!(snap_body.contains(&hex_encode("Alice")), "{snap_body}");
    assert!(snap_body.contains(&hex_encode("Bob")), "{snap_body}");
    assert_eq!(peer.exchange("CMD|3|SetClientRole|3|7|Server"), "ACK|3|SetClientRole");
    assert_eq!(
        peer.exchange(&format!("CMD|4|ClaimSim|4|7|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|4|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );

    // 3. Multi-room walk: Room 0 cell 0 -> Room 2 cell 5 (crossing 2 doors).
    let walk1 = peer.exchange(&format!("CMD|5|NavigateAStar|5|7|{DEFAULT_ACTOR_ALICE}|5|0"));
    assert!(walk1.starts_with("ACK|5|NavigateAStar|legs=10|"), "{walk1}");
    let (_, anim1_fields) = read_until_event_kind(&mut peer, "SimAnimation");
    let lines1 = decode_sim_animation(&anim1_fields);
    assert_eq!(lines1.len(), 11, "{lines1:?}");
    assert!(lines1[0].starts_with(&format!("0|Rt|5|{DEFAULT_ACTOR_ALICE}|10|")), "{}", lines1[0]);
    let mut saw_door_pt = 0usize;
    for (idx, line) in lines1[1..].iter().enumerate() {
        let inner = line.strip_prefix("0|").unwrap();
        let parts: Vec<_> = inner.split('|').collect();
        assert_eq!(parts.len(), 9, "expected 9-field Vp|rt frame: {inner}");
        assert_eq!((parts[0], parts[1], parts[2]), ("Vp", "rt", "5"));
        assert_eq!(parts[3], DEFAULT_ACTOR_ALICE.to_string());
        assert_eq!(parts[4], idx.to_string());
        if parts[5] == "2147483648" {
            saw_door_pt += 1;
        }
    }
    assert_eq!(saw_door_pt, 2, "expected 2 door Through legs: {lines1:?}");
    assert!(lines1.last().unwrap().ends_with("|1100|0|100"), "{lines1:?}");

    // 4. Consecutive walk continuity: goal-only coordinates [1000, 0, 1000] mm (Room 0 cell 0)
    // must start from Room 2 cell 5's updated authoritative position, NOT from cell 0!
    let walk2 = peer.exchange(&format!("CMD|6|NavigateAStar|6|7|{DEFAULT_ACTOR_ALICE}|1000|0|1000|0"));
    assert!(walk2.starts_with("ACK|6|NavigateAStar|legs=10|"), "{walk2}");
    let (_, anim2_fields) = read_until_event_kind(&mut peer, "SimAnimation");
    let lines2 = decode_sim_animation(&anim2_fields);
    assert_eq!(lines2.len(), 11, "{lines2:?}");
    assert!(lines2[1].ends_with("|900|0|100"), "reverse walk must start at cell 5 -> cell 4: {:?}", lines2[1]);
    assert!(lines2.last().unwrap().ends_with("|100|0|100"), "{lines2:?}");

    // 5. Third walk to the same position produces a 1-leg zero-cost settle, proving pose updated to cell 0.
    let walk3 = peer.exchange(&format!("CMD|7|NavigateAStar|7|7|{DEFAULT_ACTOR_ALICE}|0|0"));
    assert!(walk3.starts_with("ACK|7|NavigateAStar|legs=1|cost_mm=0|"), "{walk3}");

    let state = admin_query(server.admin_addr().unwrap(), "FRONT_DOOR_STATE");
    assert!(state.contains("joins_completed=1"), "{state}");
    assert!(state.contains("tick_drops_during_join=0"), "{state}");
    assert!(state.contains("outbound_drops=0"), "{state}");
    assert!(state.contains("navigate_requests=3|plans_served=3|native_oracle_owned=0"), "{state}");

    server.shutdown().unwrap();
}

#[test]
fn static_bootstrap_two_clients_broadcast_and_ownership_guards() {
    let server = static_server();
    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);

    assert!(c1.exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("P1"))).starts_with("ACK|1|JoinSession|"));
    assert!(c2.exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("P2"))).starts_with("ACK|1|JoinSession|"));
    assert_eq!(c1.exchange("CMD|2|SetClientRole|2|1|Server"), "ACK|2|SetClientRole");
    assert_eq!(c2.exchange("CMD|2|SetClientRole|2|2|Client"), "ACK|2|SetClientRole");
    assert_eq!(
        c1.exchange(&format!("CMD|3|ClaimSim|3|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|3|ClaimSim|3|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_BOB}")
    );

    // Client 2 cannot walk Client 1's Sim.
    assert_eq!(
        c2.exchange(&format!("CMD|4|NavigateAStar|4|2|{DEFAULT_ACTOR_ALICE}|5|0")),
        "ERR|4|UnauthorizedClientInsertion|NavigateAStar|"
    );

    // Client 1's multi-room walk broadcasts identical Rt + Vp|rt frames to BOTH clients.
    let ack = c1.exchange(&format!("CMD|4|NavigateAStar|4|1|{DEFAULT_ACTOR_ALICE}|5|0"));
    assert!(ack.starts_with("ACK|4|NavigateAStar|legs=10|"), "{ack}");
    let (_, f1) = read_until_event_kind(&mut c1, "SimAnimation");
    let (_, f2) = read_until_event_kind(&mut c2, "SimAnimation");
    let anim1 = decode_sim_animation(&f1);
    let anim2 = decode_sim_animation(&f2);
    assert_eq!(anim1, anim2);
    assert_eq!(anim1.len(), 11);
    assert!(anim1[0].starts_with(&format!("0|Rt|4|{DEFAULT_ACTOR_ALICE}|10|")));

    // Custom dynamic wire actor ID can also be claimed and walked.
    let custom_sim: u64 = 9_007_199_254_740_993;
    assert_eq!(
        c2.exchange(&format!("CMD|5|ClaimSim|5|2|{custom_sim}")),
        format!("ACK|5|ClaimSim|{custom_sim}")
    );
    let custom_ack = c2.exchange(&format!("CMD|6|NavigateAStar|6|2|{custom_sim}|3|0"));
    assert!(custom_ack.starts_with("ACK|6|NavigateAStar|legs=6|"), "{custom_ack}");
    let (_, cf1) = read_until_event_kind(&mut c1, "SimAnimation");
    let (_, cf2) = read_until_event_kind(&mut c2, "SimAnimation");
    assert_eq!(decode_sim_animation(&cf1), decode_sim_animation(&cf2));

    server.shutdown().unwrap();
}

#[test]
fn static_bootstrap_refuses_ts3w_only_verbs_fail_closed() {
    let server = static_server();
    let mut peer = common::Peer::connect(&server);
    assert!(peer.exchange("CMD|1|JoinSession|1|7|616c696365|~").starts_with("ACK|1|JoinSession|"));

    let unsupported = [
        ("QueueInteraction", "(1001;476f48657265;~;~;[])"),
        ("CancelInteraction", "1001|1"),
        ("LeaveConversation", "1001"),
        ("AnswerDialog", "1|1001|~"),
        ("SetActiveSim", "1001"),
        ("RequestSimDescription", "1001"),
        ("SetGameSpeed", "Normal"),
        ("SetWorldTime", "(1;12;0)"),
        ("SaveGame", "73617665"),
        ("SubmitLotExport", "78"),
    ];
    for (idx, (verb, args)) in unsupported.iter().enumerate() {
        let corr = idx as u64 + 2;
        let reply = peer.exchange(&format!("CMD|{corr}|{verb}|{corr}|7|{args}"));
        assert_eq!(
            reply,
            format!("ERR|{corr}|StaticBootstrapUnsupported|{verb}|"),
            "unexpected reply for {verb}: {reply}"
        );
    }

    let unknown_corr = unsupported.len() as u64 + 2;
    let unknown = peer.exchange(&format!("CMD|{unknown_corr}|UnknownVerb|{unknown_corr}|7"));
    assert_eq!(unknown, format!("ERR|{unknown_corr}|bad_line|UnknownVerb|"));

    server.shutdown().unwrap();
}

#[test]
fn static_bootstrap_cli_binary_runs_walk_with_zero_simnav_writes() {
    let temp = TempDir::new("demo-sb01-cli");
    assert_eq!(count_simnav_files(&temp.0), 0);

    let mut child = Process(
        Command::new(env!("CARGO_BIN_EXE_simlink_headless_server"))
            .current_dir(&temp.0)
            .args([
                "--public", "127.0.0.1:0",
                "--admin", "127.0.0.1:0",
                "--serve",
                "--static-bootstrap",
            ])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .unwrap(),
    );

    let stdout = child.0.stdout.take().unwrap();
    let (tx, rx) = mpsc::channel();
    let reader = std::thread::spawn(move || {
        for line in BufReader::new(stdout).lines() {
            if tx.send(Some(line.unwrap())).is_err() {
                return;
            }
        }
        let _ = tx.send(None);
    });

    let mut public_addr = None;
    loop {
        let line = rx
            .recv_timeout(Duration::from_secs(10))
            .expect("startup output")
            .expect("binary exited before serving");
        if let Some(rest) = line.strip_prefix("simlink_headless_server: public listener bound to ") {
            public_addr = Some(rest.split_whitespace().next().unwrap().to_owned());
        }
        if line.contains(": serving ") {
            break;
        }
    }
    let addr: std::net::SocketAddr = public_addr.expect("public addr").parse().unwrap();

    let mut peer = common::Peer::connect_to(addr);
    assert_eq!(peer.exchange("CMD|1|RequestWorld|1|7"), "ACK|1|RequestWorld");
    assert!(peer.exchange("CMD|2|JoinSession|2|7|616c696365|~").starts_with("ACK|2|JoinSession|"));
    assert_eq!(
        peer.exchange(&format!("CMD|3|ClaimSim|3|7|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    let walk = peer.exchange(&format!("CMD|4|NavigateAStar|4|7|{DEFAULT_ACTOR_ALICE}|5|0"));
    assert!(walk.starts_with("ACK|4|NavigateAStar|legs=10|"), "{walk}");
    let (_, fields) = read_until_event_kind(&mut peer, "SimAnimation");
    let anim = decode_sim_animation(&fields);
    assert!(anim[0].starts_with(&format!("0|Rt|4|{DEFAULT_ACTOR_ALICE}|10|")));

    child.0.stdin.take().unwrap().write_all(b"QUIT\n").unwrap();
    while rx
        .recv_timeout(Duration::from_secs(10))
        .expect("stdout EOF after QUIT")
        .is_some()
    {}
    reader.join().unwrap();
    assert!(child.0.wait().unwrap().success());

    let mut stderr = String::new();
    std::io::Read::read_to_string(&mut child.0.stderr.take().unwrap(), &mut stderr).unwrap();
    let report = stderr
        .lines()
        .find(|line| line.starts_with("serve_report|QUIT|"))
        .expect("QUIT report");
    for expected in [
        "joins_completed=1",
        "tick_drops_during_join=0",
        "outbound_drops=0",
        "navigate_requests=1",
        "plans_served=1",
        "native_oracle_owned=0",
    ] {
        assert!(report.contains(expected), "missing {expected} in {report}");
    }
    assert_eq!(count_simnav_files(&temp.0), 0, "no .simnav files may be written to disk");
}

#[test]
fn static_bootstrap_two_sims_simultaneous_doorway_coordination_and_pose_advancement() {
    let server = static_server();
    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);

    assert!(c1.exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("Alice"))).starts_with("ACK|1|JoinSession|"));
    assert!(c2.exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("Bob"))).starts_with("ACK|1|JoinSession|"));
    assert_eq!(c1.exchange("CMD|2|SetClientRole|2|1|Server"), "ACK|2|SetClientRole");
    assert_eq!(c2.exchange("CMD|2|SetClientRole|2|2|Client"), "ACK|2|SetClientRole");
    assert_eq!(c1.exchange(&format!("CMD|3|ClaimSim|3|1|{DEFAULT_ACTOR_ALICE}")), format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_ALICE}"));
    assert_eq!(c2.exchange(&format!("CMD|3|ClaimSim|3|2|{DEFAULT_ACTOR_BOB}")), format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_BOB}"));

    assert_eq!(c1.exchange("CMD|4|SetWalkExecutionMode|4|1|ManualStep"), "ACK|4|SetWalkExecutionMode|ManualStep");

    // Start two simultaneous walks crossing Door 7001: Alice cell 0 -> cell 5, Bob cell 1 -> cell 4.
    assert!(c1.exchange(&format!("CMD|5|NavigateAStar|5|1|{DEFAULT_ACTOR_ALICE}|5|0")).starts_with("ACK|5|NavigateAStar|legs=10|"));
    assert!(c2.exchange(&format!("CMD|4|NavigateAStar|4|2|{DEFAULT_ACTOR_BOB}|4|0")).starts_with("ACK|4|NavigateAStar|legs=8|"));

    // Neither Sim teleported to goal at NavigateAStar time; both are active at their starting cells.
    assert_eq!(
        c1.exchange(&format!("CMD|6|QuerySimPose|6|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|6|QuerySimPose|{DEFAULT_ACTOR_ALICE}|1000|0|1000|100|0|0|active=1")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|5|QuerySimPose|5|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|5|QuerySimPose|{DEFAULT_ACTOR_BOB}|3000|0|1000|100|0|0|active=1")
    );

    // Tick 1: Alice cell 0 -> cell 1, Bob Approaches Door 7001 (center 4000 mm, destination cell 2 -> room 1).
    assert_eq!(c1.exchange("CMD|7|AdvanceWalkTicks|7|1|1"), "ACK|7|AdvanceWalkTicks|ticks=1|active=2|yields=0");
    assert_eq!(
        c1.exchange(&format!("CMD|8|QuerySimPose|8|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|8|QuerySimPose|{DEFAULT_ACTOR_ALICE}|3000|0|1000|100|0|0|active=1")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|6|QuerySimPose|6|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|6|QuerySimPose|{DEFAULT_ACTOR_BOB}|4000|0|1000|100|1|0|active=1")
    );

    // Tick 2: Alice Approaches Door 7001, Bob reserves Door 7001 and crosses Through.
    assert_eq!(c1.exchange("CMD|9|AdvanceWalkTicks|9|1|1"), "ACK|9|AdvanceWalkTicks|ticks=1|active=2|yields=0");
    let (_, res_bob) = read_until_event_kind(&mut c1, "PortalReserved");
    assert_eq!(res_bob[0], DEFAULT_ACTOR_BOB.to_string());
    assert_eq!(res_bob[1], "7001");

    // Tick 3: Alice tries Through Door 7001 while Bob still holds it -> deterministic yield!
    // Bob completes Exit Door 7001 on the same tick and releases Door 7001.
    assert_eq!(c1.exchange("CMD|10|AdvanceWalkTicks|10|1|1"), "ACK|10|AdvanceWalkTicks|ticks=1|active=2|yields=1");
    let (_, yield_ev) = read_until_event_kind(&mut c1, "WalkYielded");
    assert_eq!(yield_ev[0], DEFAULT_ACTOR_ALICE.to_string());
    assert_eq!(yield_ev[1], DEFAULT_ACTOR_BOB.to_string());
    assert_eq!(yield_ev[2], "7001");
    let (_, rel_bob) = read_until_event_kind(&mut c1, "PortalReleased");
    assert_eq!(rel_bob[0], DEFAULT_ACTOR_BOB.to_string());
    assert_eq!(rel_bob[1], "7001");
    // Alice held position at the Door 7001 threshold while yielding.
    assert_eq!(
        c1.exchange(&format!("CMD|11|QuerySimPose|11|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|11|QuerySimPose|{DEFAULT_ACTOR_ALICE}|4000|0|1000|100|1|0|active=1")
    );

    // Tick 4: Alice acquires Door 7001 and crosses Through.
    assert_eq!(c1.exchange("CMD|12|AdvanceWalkTicks|12|1|1"), "ACK|12|AdvanceWalkTicks|ticks=1|active=2|yields=1");
    let (_, res_alice) = read_until_event_kind(&mut c1, "PortalReserved");
    assert_eq!(res_alice[0], DEFAULT_ACTOR_ALICE.to_string());
    assert_eq!(res_alice[1], "7001");

    // Finish both walks.
    assert_eq!(c1.exchange("CMD|13|AdvanceWalkTicks|13|1|10"), "ACK|13|AdvanceWalkTicks|ticks=10|active=0|yields=1");
    assert_eq!(
        c1.exchange(&format!("CMD|14|QuerySimPose|14|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|14|QuerySimPose|{DEFAULT_ACTOR_ALICE}|11000|0|1000|100|2|0|active=0")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|7|QuerySimPose|7|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|7|QuerySimPose|{DEFAULT_ACTOR_BOB}|9000|0|1000|100|2|0|active=0")
    );

    let state = admin_query(server.admin_addr().unwrap(), "FRONT_DOOR_STATE");
    assert!(state.contains("active_walks=0|portal_yields=1"), "{state}");
    server.shutdown().unwrap();
}

#[test]
fn static_bootstrap_external_portal_slot_claim_blocks_walk_until_released() {
    let server = static_server();
    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);

    assert!(c1.exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("Alice"))).starts_with("ACK|1|JoinSession|"));
    assert!(c2.exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("Bob"))).starts_with("ACK|1|JoinSession|"));
    assert_eq!(c1.exchange(&format!("CMD|2|ClaimSim|2|1|{DEFAULT_ACTOR_ALICE}")), format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_ALICE}"));
    assert_eq!(c2.exchange(&format!("CMD|2|ClaimSim|2|2|{DEFAULT_ACTOR_BOB}")), format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_BOB}"));

    // Bob reserves Door 7001 slot 1 externally.
    let claim = c2.exchange(&format!("CMD|3|RouteSlotClaim|3|2|{DEFAULT_ACTOR_BOB}|7001|1|1"));
    assert!(claim.starts_with(&format!("ACK|3|RouteSlotClaim|{DEFAULT_ACTOR_BOB}|7001|1|")), "{claim}");

    // Alice tries to claim the same slot and is refused SlotAlreadyReserved.
    let conflict = c1.exchange(&format!("CMD|3|RouteSlotClaim|3|1|{DEFAULT_ACTOR_ALICE}|7001|1|1"));
    assert!(conflict.starts_with("ERR|3|SlotAlreadyReserved|RouteSlotClaim|"), "{conflict}");

    // Alice walks in Immediate mode: she advances up to Door 7001 center and yields without teleporting!
    assert!(c1.exchange(&format!("CMD|4|NavigateAStar|4|1|{DEFAULT_ACTOR_ALICE}|5|0")).starts_with("ACK|4|NavigateAStar|legs=10|"));
    let (_, yield_ev) = read_until_event_kind(&mut c1, "WalkYielded");
    assert_eq!(yield_ev[0], DEFAULT_ACTOR_ALICE.to_string());
    assert_eq!(yield_ev[1], DEFAULT_ACTOR_BOB.to_string());
    assert_eq!(yield_ev[2], "7001");
    assert_eq!(
        c1.exchange(&format!("CMD|5|QuerySimPose|5|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|5|QuerySimPose|{DEFAULT_ACTOR_ALICE}|4000|0|1000|100|1|0|active=1")
    );

    // Bob releases slot 1; Alice completes automatically to cell 5!
    let release = c2.exchange(&format!("CMD|4|RouteSlotRelease|4|2|{DEFAULT_ACTOR_BOB}|7001|1|1"));
    assert!(release.starts_with(&format!("ACK|4|RouteSlotRelease|{DEFAULT_ACTOR_BOB}|7001|1|")), "{release}");
    let (_, done_ev) = read_until_event_kind(&mut c1, "WalkCompleted");
    assert_eq!(done_ev[0], DEFAULT_ACTOR_ALICE.to_string());
    assert_eq!(done_ev[1], "5");
    assert_eq!(
        c1.exchange(&format!("CMD|6|QuerySimPose|6|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|6|QuerySimPose|{DEFAULT_ACTOR_ALICE}|11000|0|1000|100|2|0|active=0")
    );

    server.shutdown().unwrap();
}

#[test]
fn static_bootstrap_stepped_mode_advances_two_sims_on_pump_ticks() {
    let server = static_server();
    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);

    assert!(c1.exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("Alice"))).starts_with("ACK|1|JoinSession|"));
    assert!(c2.exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("Bob"))).starts_with("ACK|1|JoinSession|"));
    assert_eq!(c1.exchange(&format!("CMD|2|ClaimSim|2|1|{DEFAULT_ACTOR_ALICE}")), format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_ALICE}"));
    assert_eq!(c2.exchange(&format!("CMD|2|ClaimSim|2|2|{DEFAULT_ACTOR_BOB}")), format!("ACK|2|ClaimSim|{DEFAULT_ACTOR_BOB}"));
    assert_eq!(c1.exchange("CMD|3|SetWalkExecutionMode|3|1|Stepped"), "ACK|3|SetWalkExecutionMode|Stepped");

    assert!(c1.exchange(&format!("CMD|4|NavigateAStar|4|1|{DEFAULT_ACTOR_ALICE}|5|0")).starts_with("ACK|4|NavigateAStar|legs=10|"));
    assert!(c2.exchange(&format!("CMD|3|NavigateAStar|3|2|{DEFAULT_ACTOR_BOB}|4|0")).starts_with("ACK|3|NavigateAStar|legs=8|"));

    let mut completed = Vec::new();
    while completed.len() < 2 {
        let (_, fields) = read_until_event_kind(&mut c1, "WalkCompleted");
        completed.push(fields[0].clone());
    }
    completed.sort();
    assert_eq!(
        completed,
        vec![DEFAULT_ACTOR_ALICE.to_string(), DEFAULT_ACTOR_BOB.to_string()]
    );
    assert_eq!(
        c1.exchange(&format!("CMD|5|QuerySimPose|5|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|5|QuerySimPose|{DEFAULT_ACTOR_ALICE}|11000|0|1000|100|2|0|active=0")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|4|QuerySimPose|4|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|4|QuerySimPose|{DEFAULT_ACTOR_BOB}|9000|0|1000|100|2|0|active=0")
    );
    server.shutdown().unwrap();
}

#[test]
fn static_bootstrap_public_wildcard_bind_prints_warning_and_accepts_client() {
    let temp = TempDir::new("demo-sb01-wildcard");
    let mut child = Process(
        Command::new(env!("CARGO_BIN_EXE_simlink_headless_server"))
            .current_dir(&temp.0)
            .args([
                "--public", "0.0.0.0:0",
                "--admin", "127.0.0.1:0",
                "--serve",
                "--static-bootstrap",
            ])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .unwrap(),
    );

    let stdout = child.0.stdout.take().unwrap();
    let (tx, rx) = mpsc::channel();
    let reader = std::thread::spawn(move || {
        for line in BufReader::new(stdout).lines() {
            if tx.send(Some(line.unwrap())).is_err() {
                return;
            }
        }
        let _ = tx.send(None);
    });

    let mut saw_warning = false;
    let mut public_addr = None;
    let mut admin_addr = None;
    loop {
        let line = rx
            .recv_timeout(Duration::from_secs(10))
            .expect("startup output")
            .expect("binary exited before serving");
        if line.contains("WARNING: the public client listener accepts connections from other machines") {
            saw_warning = true;
        }
        if let Some(rest) = line.strip_prefix("simlink_headless_server: public listener bound to ") {
            public_addr = Some(rest.split_whitespace().next().unwrap().to_owned());
        }
        if let Some(rest) = line.strip_prefix("simlink_headless_server: admin listener bound to ") {
            admin_addr = Some(rest.split_whitespace().next().unwrap().to_owned());
        }
        if line.contains(": serving ") {
            break;
        }
    }
    assert!(saw_warning, "missing exposure warning for 0.0.0.0 bind");
    let bound_public: std::net::SocketAddr = public_addr.expect("public addr").parse().unwrap();
    assert!(bound_public.ip().is_unspecified(), "expected 0.0.0.0 bind, got {bound_public}");
    let dial_public = std::net::SocketAddr::new(
        std::net::IpAddr::V4(std::net::Ipv4Addr::LOCALHOST),
        bound_public.port(),
    );
    let bound_admin: std::net::SocketAddr = admin_addr.expect("admin addr").parse().unwrap();
    assert!(bound_admin.ip().is_loopback(), "admin must remain loopback: {bound_admin}");

    let mut peer = common::Peer::connect_to(dial_public);
    assert_eq!(peer.exchange("CMD|1|RequestWorld|1|7"), "ACK|1|RequestWorld");
    assert!(peer.exchange("CMD|2|JoinSession|2|7|616c696365|~").starts_with("ACK|2|JoinSession|"));
    assert_eq!(
        peer.exchange(&format!("CMD|3|ClaimSim|3|7|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    let walk = peer.exchange(&format!("CMD|4|NavigateAStar|4|7|{DEFAULT_ACTOR_ALICE}|5|0"));
    assert!(walk.starts_with("ACK|4|NavigateAStar|legs=10|"), "{walk}");
    let state = admin_query(bound_admin, "FRONT_DOOR_STATE");
    assert!(state.contains("joins_completed=1"), "{state}");
    assert!(state.contains("plans_served=1"), "{state}");
    assert!(state.contains("tick_drops_during_join=0"), "{state}");
    assert!(state.contains("native_oracle_owned=0"), "{state}");

    child.0.stdin.take().unwrap().write_all(b"QUIT\n").unwrap();
    while rx
        .recv_timeout(Duration::from_secs(10))
        .expect("stdout EOF after QUIT")
        .is_some()
    {}
    reader.join().unwrap();
    assert!(child.0.wait().unwrap().success());
    assert_eq!(count_simnav_files(&temp.0), 0);
}
