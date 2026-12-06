//! Offline reload experiment. No game, network, filesystem or authority API is exposed to scripts.
use rhai::{Array, Engine, ImmutableString, Scope, AST, INT};
use sha2::{Digest, Sha256};
use std::sync::mpsc::{self, Receiver, TryRecvError};
pub mod capture;

pub const MAX_SOURCE: usize = 65_536;

#[derive(Clone)]
pub struct Snapshot {
    pub capture_revision: String,
    pub tick: INT,
    // TS3 IDs exceed signed i64. Preserve their complete decimal representation at the script seam.
    pub sim_id: String,
    pub joined_clients: INT,
    pub ack_lag_max: INT,
    pub outbound_drops: INT,
    pub presentation_history_failures: INT,
    pub navigate_requests: INT,
    pub plans_served: INT,
    pub stats_available: bool,
}
impl Snapshot {
    pub fn empty(tick: INT) -> Self {
        Self {
            capture_revision: "none".into(),
            tick,
            sim_id: "18446744073709551615".into(),
            joined_clients: 0,
            ack_lag_max: 0,
            outbound_drops: 0,
            presentation_history_failures: 0,
            navigate_requests: 0,
            plans_served: 0,
            stats_available: false,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Decision {
    pub label: String,
    pub sample_every: INT,
}

#[derive(Clone)]
struct Candidate {
    ast: AST,
    revision: String,
}

fn engine() -> Engine {
    // Raw engine omits standard packages. The host registers only typed snapshot getters.
    let mut engine = Engine::new_raw();
    engine.set_max_operations(5_000);
    engine.set_max_call_levels(16);
    engine.set_max_expr_depths(32, 32);
    engine.set_max_functions(32);
    engine.set_max_variables(64);
    engine.set_max_string_size(256);
    engine.set_max_array_size(16);
    engine.set_max_map_size(8);
    engine.set_optimization_level(rhai::OptimizationLevel::None);
    engine.register_type_with_name::<Snapshot>("Snapshot");
    engine.register_get("tick", |snapshot: &mut Snapshot| snapshot.tick);
    engine.register_get("sim_id", |snapshot: &mut Snapshot| snapshot.sim_id.clone());
    engine.register_get("joined_clients", |s: &mut Snapshot| s.joined_clients);
    engine.register_get("ack_lag_max", |s: &mut Snapshot| s.ack_lag_max);
    engine.register_get("outbound_drops", |s: &mut Snapshot| s.outbound_drops);
    engine.register_get("presentation_history_failures", |s: &mut Snapshot| {
        s.presentation_history_failures
    });
    engine.register_get("navigate_requests", |s: &mut Snapshot| s.navigate_requests);
    engine.register_get("plans_served", |s: &mut Snapshot| s.plans_served);
    engine.register_get("stats_available", |s: &mut Snapshot| s.stats_available);
    engine
}

fn compile(source: &str) -> Result<Candidate, String> {
    if source.len() > MAX_SOURCE {
        return Err("source exceeds the bounded developer-script size".into());
    }
    let ast = engine()
        .compile(source)
        .map_err(|error| error.to_string())?;
    Ok(Candidate {
        ast,
        revision: format!("{:x}", Sha256::digest(source.as_bytes())),
    })
}

fn evaluate(
    engine: &Engine,
    candidate: &Candidate,
    snapshot: &Snapshot,
) -> Result<Decision, String> {
    let values: Array = engine
        .call_fn(
            &mut Scope::new(),
            &candidate.ast,
            "policy",
            (snapshot.clone(),),
        )
        .map_err(|error| error.to_string())?;
    if values.len() != 2 {
        return Err("policy must return [label, sample_every]".into());
    }
    let label = values[0]
        .clone()
        .try_cast::<ImmutableString>()
        .ok_or("label must be a string")?
        .to_string();
    let sample_every = values[1]
        .clone()
        .try_cast::<INT>()
        .ok_or("sample_every must be an integer")?;
    if label.is_empty()
        || label.len() > 128
        || label.chars().any(|ch| ch.is_control() || ch == '|')
        || !(1..=120).contains(&sample_every)
    {
        return Err("policy output exceeds the typed decision bounds".into());
    }
    Ok(Decision {
        label,
        sample_every,
    })
}

pub struct Host {
    engine: Engine,
    active: Candidate,
    previous: Option<Candidate>,
    pending: Option<Receiver<Result<Candidate, String>>>,
    pub activated: u64,
    pub rejected: u64,
    pub rolled_back: u64,
    pub last_event: String,
}

impl Host {
    pub fn new(source: &str) -> Result<Self, String> {
        let active = compile(source)?;
        let engine = engine();
        evaluate(
            &engine,
            &active,
            &Snapshot {
                capture_revision: "none".into(),
                tick: 0,
                sim_id: "0".into(),
                joined_clients: 0,
                ack_lag_max: 0,
                outbound_drops: 0,
                presentation_history_failures: 0,
                navigate_requests: 0,
                plans_served: 0,
                stats_available: true,
            },
        )?;
        Ok(Self {
            engine,
            active,
            previous: None,
            pending: None,
            activated: 0,
            rejected: 0,
            rolled_back: 0,
            last_event: "initial".into(),
        })
    }

    pub fn revision(&self) -> &str {
        &self.active.revision
    }
    pub fn pending(&self) -> bool {
        self.pending.is_some()
    }

    pub fn propose(&mut self, source: String) -> Result<(), String> {
        if self.pending.is_some() {
            return Err("candidate compilation already in progress".into());
        }
        if source.len() > MAX_SOURCE {
            return Err("source exceeds limit".into());
        }
        let (sender, receiver) = mpsc::sync_channel(1);
        std::thread::spawn(move || {
            let _ = sender.send(compile(&source));
        });
        self.pending = Some(receiver);
        Ok(())
    }

    // Sole publication boundary: validation and swapping happen before evaluating this tick's decision.
    pub fn tick_observed(&mut self, snapshot: &Snapshot) -> Result<Decision, String> {
        // Input validity is a host boundary: even a policy that forgets its guard
        // cannot label malformed/stale live diagnostics healthy.
        if !snapshot.stats_available {
            return Ok(Decision {
                label: "front-door-unavailable".into(),
                sample_every: 1,
            });
        }
        self.tick(snapshot)
    }

    pub fn tick(&mut self, snapshot: &Snapshot) -> Result<Decision, String> {
        if let Some(receiver) = &self.pending {
            match receiver.try_recv() {
                Ok(result) => {
                    self.pending = None;
                    match result.and_then(|candidate| {
                        evaluate(&self.engine, &candidate, snapshot)?;
                        Ok(candidate)
                    }) {
                        Ok(candidate) => {
                            self.previous = Some(std::mem::replace(&mut self.active, candidate));
                            self.activated += 1;
                            self.last_event = "activated".into();
                        }
                        Err(error) => {
                            self.rejected += 1;
                            self.last_event = format!("rejected:{error}");
                        }
                    }
                }
                Err(TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.rejected += 1;
                    self.last_event = "rejected:compiler worker disconnected".into();
                }
                Err(TryRecvError::Empty) => {}
            }
        }
        match evaluate(&self.engine, &self.active, snapshot) {
            Ok(decision) => Ok(decision),
            Err(error) => {
                let Some(previous) = self.previous.take() else {
                    return Err(error);
                };
                self.active = previous;
                self.rolled_back += 1;
                self.last_event = format!("rolled-back:{error}");
                evaluate(&self.engine, &self.active, snapshot)
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};
    const BASE: &str = "fn policy(s) { [\"baseline\", 1] }";
    fn input(tick: INT) -> Snapshot {
        Snapshot {
            capture_revision: "none".into(),
            tick,
            sim_id: u64::MAX.to_string(),
            joined_clients: 0,
            ack_lag_max: 0,
            outbound_drops: 0,
            presentation_history_failures: 0,
            navigate_requests: 0,
            plans_served: 0,
            stats_available: true,
        }
    }
    fn settle(host: &mut Host, tick: INT) -> Decision {
        let deadline = Instant::now() + Duration::from_secs(5);
        loop {
            let decision = host.tick(&input(tick)).unwrap();
            if !host.pending() {
                return decision;
            }
            assert!(Instant::now() < deadline);
            std::thread::yield_now();
        }
    }

    #[test]
    fn adding_and_removing_helpers_requires_no_host_restart() {
        let mut host = Host::new(BASE).unwrap();
        host.propose("fn extra() { \"changed\" } fn policy(s) { [extra(), 2] }".into())
            .unwrap();
        assert_eq!(settle(&mut host, 1).label, "changed");
        host.propose(BASE.into()).unwrap();
        assert_eq!(settle(&mut host, 2).label, "baseline");
        assert_eq!(host.activated, 2);
    }

    #[test]
    fn bad_syntax_loop_or_output_keeps_previous_revision() {
        let mut host = Host::new(BASE).unwrap();
        let revision = host.revision().to_owned();
        for source in [
            "fn policy(",
            "fn policy(s) { loop {} }",
            "fn policy(s) { [\"bad\", 0] }",
            "fn policy(s) { [timestamp(), 1] }",
            "fn policy(s) { s.tick = 99; [\"mutated\", 1] }",
        ] {
            host.propose(source.into()).unwrap();
            assert_eq!(settle(&mut host, 1).label, "baseline");
            assert_eq!(host.revision(), revision);
        }
        assert_eq!(host.rejected, 5);
    }

    #[test]
    fn later_runtime_failure_rolls_back_at_the_tick_boundary() {
        let mut host = Host::new(BASE).unwrap();
        host.propose("fn policy(s) { if s.tick == 2 { throw \"fault\"; } [\"new\", 1] }".into())
            .unwrap();
        assert_eq!(settle(&mut host, 1).label, "new");
        assert_eq!(host.tick(&input(2)).unwrap().label, "baseline");
        assert_eq!(host.rolled_back, 1);
    }

    #[test]
    fn exact_unsigned_ids_and_repeatable_inputs_cross_the_typed_seam() {
        let source = "fn policy(s) { [s.sim_id, s.tick % 3 + 1] }";
        let mut left = Host::new(source).unwrap();
        let mut right = Host::new(source).unwrap();
        for tick in 0..100 {
            assert_eq!(
                left.tick(&input(tick)).unwrap(),
                right.tick(&input(tick)).unwrap()
            );
        }
        assert_eq!(left.tick(&input(0)).unwrap().label, "18446744073709551615");
    }

    #[test]
    fn unavailable_observations_fail_closed_even_when_policy_ignores_validity() {
        let mut host = Host::new("fn policy(s) { [\"front-door-healthy\", 1] }").unwrap();
        assert_eq!(
            host.tick_observed(&Snapshot::empty(0)).unwrap().label,
            "front-door-unavailable"
        );
        assert_eq!(
            host.tick_observed(&input(1)).unwrap().label,
            "front-door-healthy"
        );
    }
}
