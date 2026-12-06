// Edit functions or add/remove helpers while the Rust lab keeps running.
fn label_for(snapshot) {
    if !snapshot.stats_available { "front-door-unavailable" }
    else if snapshot.joined_clients == 0 { "front-door-idle" }
    else if snapshot.presentation_history_failures > 0 || snapshot.outbound_drops > 0 { "presentation-relay-review" }
    else if snapshot.ack_lag_max > 120 { "ack-lag-review" }
    else { "front-door-healthy" }
}

fn policy(snapshot) {
    [label_for(snapshot), 1]
}
