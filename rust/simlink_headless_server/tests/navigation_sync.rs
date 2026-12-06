#![forbid(unsafe_code)]
//! Fixture-free Card 55 sync receipt checks, runnable in the clean-room export.

use std::{cell::RefCell, rc::Rc};

use simlink_bridge::{text, verbs::BridgeCommand};
use simlink_headless_server::{
    bridge_driver::{BridgeEndpoint, BridgeGameDriver},
    messages::Command,
    ConnId, DriverError, GameDriver,
};

#[derive(Default)]
struct State {
    corrupt: Option<&'static str>,
    fail_index: usize,
    disconnected: bool,
    staged: usize,
    active: usize,
    pages: Vec<Vec<String>>,
}

struct Endpoint(Rc<RefCell<State>>);

fn upper_hex(text: &str) -> String {
    text.bytes().map(|b| format!("{b:02X}")).collect()
}

impl BridgeEndpoint for Endpoint {
    fn connected(&self) -> bool { !self.0.borrow().disconnected }

    fn command(&mut self, command: &BridgeCommand) -> Result<Vec<String>, DriverError> {
        let mut state = self.0.borrow_mut();
        match command {
            BridgeCommand::RequestSnapshot { corr, .. } => {
                Ok(vec![format!("SNAPSHOT|{}|1|57|53|Normal|0|0", corr.to_n())])
            }
            BridgeCommand::SacsRecorder { corr, args } => {
                if args[0] == "rust-route-on" {
                    return Ok(vec![format!("AUTONOMY_PROBE|{}|ok|{}", corr.to_n(), text::encode_text("rust-route-on=accepted"))]);
                }
                assert_eq!(args[0], "rust-navigation-sync");
                state.pages.push(args[1..].to_vec());
                let (epoch, index, count, page) = (&args[1], &args[2], &args[3], &args[4]);
                let page_entries = if page == "none" { 0 } else { page.split(',').count() };
                let idx: usize = index.parse().unwrap();
                let total_pages: usize = count.parse().unwrap();
                // The mod's contract: index 0 resets staging, the last page commits atomically.
                if idx == 0 { state.staged = 0; }
                state.staged += page_entries;
                if idx + 1 == total_pages { state.active = state.staged; }
                let mut body = format!(
                    "rust-navigation-sync=accepted;epoch={epoch};index={index};count={count};entries={page_entries};active={}",
                    state.active
                );
                let corrupt = if idx == state.fail_index { state.corrupt.take() } else { None };
                if let Some(kind) = corrupt {
                    body = match kind {
                        "epoch" => body.replacen(&format!("epoch={epoch}"), "epoch=999", 1),
                        "index" => body.replacen(&format!("index={index};"), "index=999;", 1),
                        "count" => body.replacen(&format!("count={count};"), "count=999;", 1),
                        "entries" => body.replacen(&format!("entries={page_entries};"), "entries=999;", 1),
                        "active" => format!("{};active={}", body.rsplit_once(";active=").unwrap().0, state.active + 1),
                        "operation" => body.replace("rust-navigation-sync", "rust-route-on"),
                        "suffix" => format!("{body};extra=1"),
                        "hex" => return Ok(vec![format!("AUTONOMY_PROBE|{}|ok|GG", corr.to_n())]),
                        "lowercase" => return Ok(vec![format!("AUTONOMY_PROBE|{}|ok|{}",
                            corr.to_n(), upper_hex(&body).to_ascii_lowercase())]),
                        "trailing" => return Ok(vec![format!("AUTONOMY_PROBE|{}|ok|{}00",
                            corr.to_n(), upper_hex(&body))]),
                        "correlation" => {
                            return Ok(vec![format!("AUTONOMY_PROBE|00000000000000000000000000000000|ok|{}", text::encode_text(&body))]);
                        }
                        "status" => {
                            return Ok(vec![format!("AUTONOMY_PROBE|{}|refused|{}", corr.to_n(), text::encode_text(&body))]);
                        }
                        "kind" => {
                            return Ok(vec![format!("OK|{}|ok|{}", corr.to_n(), text::encode_text(&body))]);
                        }
                        other => panic!("unknown corruption {other}"),
                    };
                }
                Ok(vec![format!("AUTONOMY_PROBE|{}|ok|{}", corr.to_n(), upper_hex(&body))])
            }
            _ => {
                let encoded = simlink_bridge::verbs::encode(command).unwrap();
                let corr = encoded.split('|').nth(1).unwrap();
                Ok(vec![format!("OK|{corr}")])
            }
        }
    }

    fn events(&mut self) -> Result<Vec<Vec<u8>>, DriverError> { Ok(Vec::new()) }
}

fn command(corr: u64, player: i32, verb: &str, args: &[&str]) -> Command {
    Command {
        corr,
        command_id: corr,
        player_id: player,
        verb: verb.into(),
        args: args.iter().map(|s| (*s).into()).collect(),
    }
}

fn new_driver() -> (BridgeGameDriver<Endpoint>, Rc<RefCell<State>>) {
    let state = Rc::new(RefCell::new(State::default()));
    let mut driver = BridgeGameDriver::new(Endpoint(Rc::clone(&state)));
    driver.configure_rust_switches(true, false, true);
    (driver, state)
}

fn claim(driver: &mut BridgeGameDriver<Endpoint>, i: u64) -> Result<(), DriverError> {
    let (conn, player) = (100 + i, -(i as i32) - 1);
    let actor = (0x1000_0000_0000_0000u64 + i).to_string();
    let join = driver.adjudicate_for(ConnId(conn), &command(2 * i + 1, player, "JoinSession", &["74657374", "~"]))?;
    assert!(join.starts_with(b"ACK|"));
    let claim = driver.adjudicate_for(ConnId(conn), &command(2 * i + 2, player, "ClaimSim", &[&actor]))?;
    assert!(claim.starts_with(b"ACK|"), "{}", String::from_utf8_lossy(&claim));
    Ok(())
}

fn claim_many(driver: &mut BridgeGameDriver<Endpoint>, n: u64) {
    for i in 0..n { claim(driver, i).unwrap(); }
}

#[test]
fn sync_rejects_mismatched_receipts_and_retries_page_zero_without_announcing() {
    for corrupt in ["epoch", "index", "count", "entries", "active", "operation", "suffix",
        "hex", "lowercase", "trailing", "correlation", "status", "kind"] {
        let state = Rc::new(RefCell::new(State { corrupt: Some(corrupt), ..State::default() }));
        let mut driver = BridgeGameDriver::new(Endpoint(Rc::clone(&state)));
        driver.configure_rust_switches(true, false, true);

        let error = driver.poll_routed_events().expect_err(corrupt);
        assert!(error.0.contains("private bridge delivery refused"), "{corrupt}: {error}");
        assert_eq!(driver.take_epoch_announcement(), None, "{corrupt}: refused sync announced an epoch");
        assert!(driver.take_pending_events().is_empty(), "{corrupt}: refused sync emitted events");
        assert_eq!(state.borrow().pages, [vec!["1", "0", "1", "none"]], "{corrupt}");

        // An uncertain receipt does not commit nav_synced; retry the same epoch from page zero.
        assert!(driver.poll_routed_events().unwrap().is_empty(), "{corrupt}");
        assert_eq!(state.borrow().pages, [vec!["1", "0", "1", "none"], vec!["1", "0", "1", "none"]], "{corrupt}");
        assert_eq!(driver.take_epoch_announcement(), Some(1), "{corrupt}");
        driver.announced(1);
        let events = driver.poll_routed_events().unwrap();
        assert_eq!(events.len(), 1, "{corrupt}: one accepted epoch event");
        assert_eq!(events[0].event.kind, "SimAnimation");
        assert_eq!(events[0].event.corr, 0);
        assert_eq!(simlink_headless_server::messages::dec_list(&events[0].event.fields[0]).unwrap(), ["307c4e657c31"]);
        assert_eq!(state.borrow().pages.len(), 2, "{corrupt}: committed sync repeated");
        assert_eq!(driver.take_epoch_announcement(), None);
        assert!(driver.poll_routed_events().unwrap().is_empty());
    }
}

#[test]
fn multipage_sync_parses_non_final_pages_and_restarts_from_page_zero_after_later_failure() {
    use simlink_bridge::text::encode_text;

    let state = Rc::new(RefCell::new(State { fail_index: 1, corrupt: None, ..State::default() }));
    let mut driver = BridgeGameDriver::new(Endpoint(Rc::clone(&state)));
    // Register 1 joined session and 320 claimed Sims before enabling nav_sync so sync sees >= 3 pages.
    let join = Command {
        corr: 1, command_id: 1, player_id: 7,
        verb: "JoinSession".into(), args: vec![encode_text("Fixture"), "~".into()],
    };
    assert!(driver.adjudicate_for(ConnId(1), &join).unwrap().starts_with(b"ACK|"));
    for i in 0..320u64 {
        let corr = 2 + i;
        let cmd = Command {
            corr, command_id: corr, player_id: 7,
            verb: "ClaimSim".into(), args: vec![(u64::MAX - i).to_string()],
        };
        assert!(driver.adjudicate_for(ConnId(1), &cmd).unwrap().starts_with(b"ACK|"));
    }
    let _ = driver.take_pending_events();

    state.borrow_mut().corrupt = Some("epoch");
    driver.configure_rust_switches(true, false, true);
    let error = driver.poll_routed_events().expect_err("page 1 mismatch must abort sync");
    assert!(error.0.contains("private bridge delivery refused"), "{error}");
    assert_eq!(driver.take_epoch_announcement(), None);
    let sent_before: Vec<_> = state.borrow().pages.iter().map(|p| (p[1].clone(), p[2].clone())).collect();
    let total_pages: usize = sent_before[0].1.parse().unwrap();
    assert!(total_pages >= 3, "expected >= 3 pages for non-final parsing coverage, got {total_pages}");
    assert_eq!(sent_before, vec![
        ("0".into(), total_pages.to_string()),
        ("1".into(), total_pages.to_string()),
    ]);

    state.borrow_mut().pages.clear();
    assert!(driver.poll_routed_events().unwrap().is_empty());
    let sent_retry: Vec<_> = state.borrow().pages.iter().map(|p| p[1].clone()).collect();
    let expected: Vec<_> = (0..total_pages).map(|i| i.to_string()).collect();
    assert_eq!(sent_retry, expected, "retry after page 1 failure must restart from index 0");
    assert_eq!(driver.take_epoch_announcement(), Some(1));
    assert_eq!(state.borrow().active, 320);
}

#[test]
fn multi_page_sync_is_accepted_with_active_carried_to_the_final_page() {
    let (mut driver, state) = new_driver();
    driver.poll_routed_events().unwrap();
    claim_many(&mut driver, 260);
    let state = state.borrow();
    let last = state.pages.last().unwrap();
    let count: usize = last[2].parse().unwrap();
    assert!(count >= 3, "260 claims must need three pages, got {count}");
    assert_eq!(last[1].parse::<usize>().unwrap() + 1, count, "the last push ends on its final page");
    assert_eq!(state.active, 260, "the final page commits the whole table");
}

#[test]
fn multi_page_sync_refuses_receipt_drift_and_restarts_at_page_zero() {
    // Page 0 learns `active`, page 1 is intermediate, page 2 is final.
    for (page, kind) in [(1, "active"), (2, "active"), (1, "lowercase"), (2, "trailing"), (1, "index"), (2, "count")] {
        let (mut driver, state) = new_driver();
        driver.poll_routed_events().unwrap();
        claim_many(&mut driver, 259);
        let before = state.borrow().pages.len();
        {
            let mut st = state.borrow_mut();
            st.fail_index = page;
            st.corrupt = Some(kind);
        }
        // A session change pushes the table again; the receiver mis-answers one page. The
        // driver logs the refusal and the command that caused it still succeeds.
        let join = driver.adjudicate_for(ConnId(9000), &command(900, -9000, "JoinSession", &["74657374", "~"])).unwrap();
        assert!(join.starts_with(b"ACK|"));
        assert!(state.borrow().corrupt.is_none(), "{page}/{kind}: tampered page was never sent");
        let sent: Vec<_> = state.borrow().pages[before..].iter().map(|p| p[1].clone()).collect();
        let want: Vec<_> = (0..=page).map(|i| i.to_string()).collect();
        assert_eq!(sent, want, "{page}/{kind}: a refused page must stop the push");
        // The next pump retries the same epoch from page zero and, with an honest receiver, commits.
        let retry_start = state.borrow().pages.len();
        driver.poll_routed_events().unwrap();
        let retried: Vec<_> = state.borrow().pages[retry_start..].iter().map(|p| (p[0].clone(), p[1].clone())).collect();
        assert_eq!(retried.first(), Some(&("1".to_owned(), "0".to_owned())), "{page}/{kind}: retry must restart at page zero");
        assert_eq!(retried.len(), 3, "{page}/{kind}: retry pushes every page");
        assert_eq!(state.borrow().active, 259, "{page}/{kind}: retry commits the whole table");
    }
}

#[test]
fn a_dropped_bridge_detaches_and_the_next_sync_bumps_the_epoch() {
    let (mut driver, state) = new_driver();
    driver.poll_routed_events().unwrap();
    assert_eq!(state.borrow().pages, [vec!["1", "0", "1", "none"]]);
    // Down: nothing is pushed, the attachment is dropped.
    state.borrow_mut().disconnected = true;
    driver.poll_routed_events().unwrap();
    driver.poll_routed_events().unwrap();
    assert_eq!(state.borrow().pages.len(), 1);
    // Back up: one bump, one sync, from page zero, in the new epoch.
    state.borrow_mut().disconnected = false;
    driver.poll_routed_events().unwrap();
    driver.poll_routed_events().unwrap();
    assert_eq!(state.borrow().pages, [vec!["1", "0", "1", "none"], vec!["2", "0", "1", "none"]]);
    driver.poll_routed_events().unwrap();
    assert_eq!(state.borrow().pages.len(), 2, "a quiet pump never re-pushes");
}
