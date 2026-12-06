use simsonline_live_policy_lab::{Host, Snapshot, MAX_SOURCE};
use std::io::Read;
use std::path::Path;
use std::time::{Duration, Instant};

fn bounded_source(path: &Path) -> Result<String, String> {
    let mut bytes = Vec::new();
    std::fs::File::open(path)
        .map_err(|error| error.to_string())?
        .take((MAX_SOURCE + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(|error| error.to_string())?;
    if bytes.len() > MAX_SOURCE {
        return Err("source exceeds limit".into());
    }
    String::from_utf8(bytes).map_err(|error| error.to_string())
}

fn main() -> Result<(), String> {
    let args: Vec<_> = std::env::args().collect();
    let path = Path::new(
        args.get(1)
            .ok_or("usage: simsonline-live-policy-lab POLICY [TICKS] [CAPTURE_JSON]")?,
    );
    let ticks = args
        .get(2)
        .map_or(Ok(100), |value| value.parse::<i64>())
        .map_err(|error| error.to_string())?;
    if !(1..=100000).contains(&ticks) || args.len() > 4 {
        return Err("ticks must be 1..100000; unexpected arguments".into());
    }
    let snapshot_path = args.get(3).map(Path::new);
    let mut observed = bounded_source(path)?;
    let mut host = Host::new(&observed)?;
    let start = Instant::now();
    for tick in 0..ticks {
        if let Ok(source) = bounded_source(path) {
            if source != observed && !host.pending() {
                host.propose(source.clone())?;
                observed = source;
            }
        }
        let (snapshot, input_status) = match snapshot_path {
            Some(path) => {
                let (result, revision) = simsonline_live_policy_lab::capture::read(path, tick);
                match result {
                    Ok(snapshot) => (snapshot, "valid".to_owned()),
                    Err(error) => {
                        let mut snapshot = Snapshot::empty(tick);
                        snapshot.capture_revision = revision;
                        (snapshot, error)
                    }
                }
            }
            None => (Snapshot::empty(tick), "no_capture".to_owned()),
        };
        let decision = if snapshot_path.is_some() {
            host.tick_observed(&snapshot)?
        } else {
            host.tick(&snapshot)?
        };
        println!("pid={}|tick={tick}|ms={}|revision={}|label={}|sample_every={}|activated={}|rejected={}|rollback={}|input_status={input_status}|stats_available={}|joined_clients={}|ack_lag_max={}|outbound_drops={}|presentation_history_failures={}|navigate_requests={}|plans_served={}|input_revision={}",
            std::process::id(), start.elapsed().as_millis(), host.revision(), decision.label, decision.sample_every,
             host.activated, host.rejected, host.rolled_back, snapshot.stats_available, snapshot.joined_clients,
             snapshot.ack_lag_max, snapshot.outbound_drops, snapshot.presentation_history_failures,
             snapshot.navigate_requests, snapshot.plans_served,snapshot.capture_revision);
        std::thread::sleep(Duration::from_millis(50));
    }
    Ok(())
}
