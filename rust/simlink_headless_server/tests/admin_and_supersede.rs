#![forbid(unsafe_code)]

mod common;

#[test]
fn public_loopback_has_no_admin_bypass_and_supersede_ends_claims() {
    let server = common::server();
    let mut first = common::Peer::connect(&server);
    let mut rows = Vec::new();
    for (i, verb) in simlink_headless_server::bridge_driver::PUBLIC_VERBS.iter().enumerate() {
        if simlink_headless_server::wire_v1::UNJOINED_ALLOWED.contains(&verb.0) {
            continue;
        }
        let request = format!("CMD|{}|{}|{}|7", i + 1, verb.0, i + 1);
        let reply = first.exchange(&request);
        assert_eq!(reply, format!("ERR|{}|NotJoined|{}|", i + 1, verb.0));
        rows.push(format!("unjoined_loopback\t{request}\t{reply}"));
    }
    assert_eq!(rows.len(), 15);
    assert!(first.exchange("CMD|50|JoinSession|50|7|61|~").starts_with("ACK|50|JoinSession|resume_token="));
    assert!(first.exchange("CMD|51|ClaimSim|51|7|9007199254740993").starts_with("ACK|51|ClaimSim|9007199254740993"));
    let mut other = common::Peer::connect(&server);
    assert!(other.exchange("CMD|1|JoinSession|1|8|62|~").starts_with("ACK|1|JoinSession|resume_token="));
    assert_eq!(other.exchange("CMD|2|ClaimSim|2|8|9007199254740993"), "ERR|2|UnauthorizedClientInsertion|ClaimSim|");
    let mut replacement = common::Peer::connect(&server);
    assert!(replacement.exchange("CMD|1|JoinSession|1|7|61|~").starts_with("ACK|1|JoinSession|resume_token="));
    let superseded = first.exchange("CMD|52|ClaimSim|52|7|9007199254740993");
    assert_eq!(superseded, "ERR|52|Superseded|ClaimSim|");
    rows.push(format!("supersede\tCMD|52|ClaimSim|52|7|9007199254740993\t{superseded}"));
    let reclaimed = other.exchange("CMD|3|ClaimSim|3|8|9007199254740993");
    assert!(reclaimed.starts_with("ACK|3|ClaimSim|9007199254740993"));
    rows.push(format!("claims_released\tCMD|3|ClaimSim|3|8|9007199254740993\t{reclaimed}"));
    rows.push("admin_listener=card58_not_claimed_by_this_gate".into());
    common::artifact("admin_and_supersede.txt", &rows);
    server.shutdown().unwrap();
}

#[test]
fn exchange_skips_async_events_before_reply_and_enforces_wrong_player_and_supersede() {
    let server = common::server();
    let mut first = common::Peer::connect(&server);
    let mut other = common::Peer::connect(&server);

    assert!(first.exchange("CMD|1|JoinSession|1|7|61|~").starts_with("ACK|1|JoinSession|resume_token="));
    assert!(other.exchange("CMD|1|JoinSession|1|8|62|~").starts_with("ACK|1|JoinSession|resume_token="));
    assert!(first.exchange("CMD|2|ClaimSim|2|7|9007199254740993").starts_with("ACK|2|ClaimSim|9007199254740993"));

    // Allow the 10 ms pump to flush async EV| frames onto `other` before `other.exchange` runs.
    std::thread::sleep(std::time::Duration::from_millis(30));
    let other_claim = other.exchange("CMD|2|ClaimSim|2|8|9007199254740994");
    assert!(other_claim.starts_with("ACK|2|ClaimSim|9007199254740994"), "{other_claim}");
    assert!(
        other.pending.iter().any(|line| line.starts_with("EV|")),
        "expected async EV| frames preserved in pending queue, got {:?}",
        other.pending
    );

    // Loopback joined peer cannot act for another player.
    assert_eq!(
        first.exchange("CMD|3|ClaimSim|3|8|9007199254740995"),
        "ERR|3|WrongPlayer|ClaimSim|"
    );

    // Superseding `first` rejects all subsequent verbs on `first` with Superseded.
    let mut replacement = common::Peer::connect(&server);
    assert!(replacement.exchange("CMD|1|JoinSession|1|7|61|~").starts_with("ACK|1|JoinSession|resume_token="));
    for (idx, cmd) in [
        "CMD|4|ClaimSim|4|7|9007199254740993",
        "CMD|5|LeaveSession|5|7",
        "CMD|6|RequestWorld|6|7",
        "CMD|7|JoinSession|7|7|61|~",
    ]
    .iter()
    .enumerate()
    {
        let corr = idx + 4;
        let verb = cmd.split('|').nth(2).unwrap();
        assert_eq!(first.exchange(cmd), format!("ERR|{corr}|Superseded|{verb}|"));
    }

    assert_eq!(
        replacement.exchange("CMD|2|ClaimSim|2|8|9007199254740993"),
        "ERR|2|WrongPlayer|ClaimSim|"
    );
    assert!(other.exchange("CMD|3|ClaimSim|3|8|9007199254740993").starts_with("ACK|3|ClaimSim|9007199254740993"));
    server.shutdown().unwrap();
}
