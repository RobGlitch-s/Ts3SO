//! Strict bounded diagnostics input; malformed or stale data is unavailable.
use crate::Snapshot;
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::io::Read;
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

pub const MAX_CAPTURE: usize = 262_144;
pub const MAX_REPORT: usize = 65_536;
#[derive(Deserialize)]
struct Capture {
    #[serde(rename = "FRONT_DOOR_STATE")]
    front_door: Report,
    captured_unix_ms: u64,
}
#[derive(Deserialize)]
struct Report {
    ok: bool,
    accepted: bool,
    report: String,
}

fn integer(value: &str) -> Result<i64, String> {
    if value.is_empty() || !value.bytes().all(|byte| byte.is_ascii_digit()) {
        return Err("counter_not_unsigned_integer".into());
    }
    value.parse().map_err(|_| "counter_out_of_range".into())
}
fn row<'a>(fields: impl Iterator<Item = &'a str>) -> Result<HashMap<&'a str, &'a str>, String> {
    let mut values = HashMap::new();
    for field in fields {
        let (key, value) = field.split_once('=').ok_or("malformed_report_field")?;
        if key.is_empty() || values.insert(key, value).is_some() {
            return Err("duplicate_report_field".into());
        }
    }
    Ok(values)
}

pub fn parse(bytes: &[u8], tick: i64, now_ms: u64) -> Result<Snapshot, String> {
    if bytes.len() > MAX_CAPTURE {
        return Err("capture_too_large".into());
    }
    let capture: Capture = serde_json::from_slice(bytes).map_err(|_| "invalid_capture_json")?;
    if capture.captured_unix_ms > now_ms.saturating_add(1_000)
        || now_ms.saturating_sub(capture.captured_unix_ms) > 10_000
    {
        return Err("stale_capture".into());
    }
    if !capture.front_door.ok || !capture.front_door.accepted {
        return Err("admin_read_rejected".into());
    }
    let report = capture.front_door.report;
    if report.len() > MAX_REPORT {
        return Err("report_too_large".into());
    }
    let mut snapshot = Snapshot::empty(tick);
    // FRONT_DOOR_STATE has no Sim ID. Do not present the offline ID fixture as live data.
    snapshot.sim_id = "unavailable".into();
    let mut clients = HashSet::new();
    let mut totals = None;
    for line in report.lines() {
        let mut parts = line.split('|');
        match parts.next() {
            Some("client") => {
                let id = parts.next().ok_or("missing_client_identity")?;
                integer(id)?;
                if !clients.insert(id) {
                    return Err("duplicate_client".into());
                }
                let values = row(parts)?;
                let ack = integer(values.get("ack_lag").ok_or("missing_ack_lag")?)?;
                snapshot.ack_lag_max = snapshot.ack_lag_max.max(ack);
            }
            Some("totals") if totals.is_none() => totals = Some(row(parts)?),
            _ => return Err("unknown_or_duplicate_report_row".into()),
        }
    }
    let totals = totals.ok_or("missing_totals")?;
    let required = |key| integer(totals.get(key).ok_or("missing_required_counter")?);
    required("joins_completed")?;
    snapshot.outbound_drops = required("outbound_drops")?;
    snapshot.navigate_requests = required("navigate_requests")?;
    snapshot.plans_served = required("plans_served")?;
    // Rust's live reporter intentionally omits these two fields when both are zero.
    snapshot.presentation_history_failures = integer(
        totals
            .get("presentation_history_failures")
            .copied()
            .unwrap_or("0"),
    )?;
    let pending = integer(
        totals
            .get("presentation_history_pending")
            .copied()
            .unwrap_or("0"),
    )?;
    if pending > 1 {
        return Err("invalid_history_pending".into());
    }
    snapshot.joined_clients = clients.len().try_into().map_err(|_| "too_many_clients")?;
    snapshot.stats_available = true;
    snapshot.capture_revision = format!("{:x}", Sha256::digest(bytes));
    Ok(snapshot)
}

pub fn read(path: &Path, tick: i64) -> (Result<Snapshot, String>, String) {
    let mut bytes = Vec::new();
    let mut revision = "none".to_owned();
    let result = (|| {
        std::fs::File::open(path)
            .map_err(|_| "capture_open_failed")?
            .take((MAX_CAPTURE + 1) as u64)
            .read_to_end(&mut bytes)
            .map_err(|_| "capture_read_failed")?;
        revision = format!("{:x}", Sha256::digest(&bytes));
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|_| "invalid_host_clock")?
            .as_millis();
        parse(
            &bytes,
            tick,
            now.try_into().map_err(|_| "host_clock_out_of_range")?,
        )
    })();
    (result, revision)
}

#[cfg(test)]
mod tests {
    use super::*;
    const REPORT: &str = "client|7|ack_lag=4|queue=0\ntotals|joins_completed=99|outbound_drops=0|navigate_requests=2|plans_served=2";
    fn envelope(report: &str) -> Vec<u8> {
        serde_json::to_vec(&serde_json::json!({"FRONT_DOOR_STATE": {"ok":true,"accepted":true,"report":report},"captured_unix_ms":1000})).unwrap()
    }
    #[test]
    fn valid_live_shape_includes_omitted_zero_history() {
        let got = parse(&envelope(REPORT), 1, 1000).unwrap();
        assert!(got.stats_available);
        assert_eq!(
            (
                got.joined_clients,
                got.ack_lag_max,
                got.navigate_requests,
                got.plans_served
            ),
            (1, 4, 2, 2)
        );
        assert_eq!(got.presentation_history_failures, 0);
        assert_eq!(got.sim_id, "unavailable");
    }
    #[test]
    fn malformed_and_wrong_scope_never_become_healthy() {
        for report in [
            REPORT.replace("outbound_drops=0", "outbound_drops=oops"),
            REPORT.replace("outbound_drops=0", "outbound_drops=-1"),
            REPORT.replace("outbound_drops=0", "outbound_drops=9223372036854775808"),
            REPORT.replace("ack_lag=4", "ack_lag=-1"),
            REPORT.replace("|outbound_drops=0", ""),
            REPORT
                .replace("queue=0", "queue=0|outbound_drops=0")
                .replace(
                    "totals|joins_completed=99|outbound_drops=0",
                    "totals|joins_completed=99",
                ),
            format!("{REPORT}\ntotals|outbound_drops=0"),
            REPORT.replace("outbound_drops=0", "outbound_drops=0|outbound_drops=1"),
            REPORT.replace(
                "plans_served=2",
                "plans_served=2|presentation_history_failures=bad",
            ),
        ] {
            assert!(parse(&envelope(&report), 1, 1000).is_err(), "{report}");
        }
    }
    #[test]
    fn bounds_status_age_and_json_are_checked() {
        assert!(parse(&envelope(REPORT), 1, 11001).is_err());
        assert!(parse(&vec![0; MAX_CAPTURE + 1], 1, 1000).is_err());
        assert!(parse(b"not-json", 1, 1000).is_err());
        let mut value: serde_json::Value = serde_json::from_slice(&envelope(REPORT)).unwrap();
        value["FRONT_DOOR_STATE"]["accepted"] = false.into();
        assert!(parse(&serde_json::to_vec(&value).unwrap(), 1, 1000).is_err());
    }
}
