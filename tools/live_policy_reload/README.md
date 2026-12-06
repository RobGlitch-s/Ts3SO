# Live policy reload experiment

Standalone development prototype, separate from the live headless server and TS3. Rhai is the pilot evaluator;
the production runtime choice remains open.

The Rust host owns a typed immutable `Snapshot` and validates `Decision { label, sample_every }`. Scripts can add,
change and remove helper functions. They receive the complete unsigned Sim ID as text. There is no game, bridge,
network, filesystem, timing, authority or arbitrary Rust-call API exposed to them. The output is a diagnostic decision,
not a command applied to the game.

```text
cargo test --manifest-path tools/live_policy_reload/Cargo.toml -j 1
cargo run --manifest-path tools/live_policy_reload/Cargo.toml -- tools/live_policy_reload/policy.rhai 400 [CAPTURED_FRONT_DOOR_JSON]
python tools/live_policy_reload/measure.py PATH_TO_LAB_EXE --out PATH_TO_EVIDENCE_JSON
python tools/live_policy_reload/observer.py --snapshot CAPTURED_FRONT_DOOR_JSON
# Opt-in live read-only observation (loopback admin listener only):
python tools/live_policy_reload/observer.py --endpoint 127.0.0.1:34029 --timeout 2 --output .local/live-reload-research/front-door.json
# Bounded observation in one terminal; evaluator reads atomic snapshots in another:
python tools/live_policy_reload/observer.py --endpoint 127.0.0.1:34029 --output .local/live-reload-research/front-door.json --count 400 --interval 0.25
# All-in-one measured live read-only integration, requiring two joined clients:
python tools/live_policy_reload/measure.py PATH_TO_LAB_EXE --endpoint 127.0.0.1:34029 --min-joined-clients 2 --edits 100 --out .local/live-reload-research/script-live-result.json
```

`observer.py` is deliberately separate from the game/client control path. Each capture sends exactly one bounded
`FRONT_DOOR_STATE` read to the numeric loopback admin listener, decodes its JSON response once, preserves the actual
`ok`/`accepted`/`report`, and emits a timestamped diagnostic envelope. `--output` writes UTF-8 without a BOM through
an atomic same-directory replacement, so PowerShell redirection or encoding repair is unnecessary. `--count` is
bounded; the total request deadline includes receive progress, so trickled bytes cannot extend it indefinitely.
Only this read is sent. The Rust lab accepts that JSON as its optional third argument and the Rhai policy produces
the diagnostic decision (`front-door-idle`, `front-door-healthy`, `ack-lag-review`, or `presentation-relay-review`).
Missing/rejected/stale/oversized/malformed live inputs produce `front-door-unavailable` at the host boundary,
even if a custom policy omits its validity check; candidate publication waits for valid input.
No raw capture belongs in source control. The Rust `Snapshot` seam
has matching typed fields (`joined_clients`, `ack_lag_max`, `outbound_drops`, `presentation_history_failures`,
`navigate_requests`, `plans_served`) for the existing Rhai evaluator. Required consumed counters must be unsigned
decimal integers fitting the script's signed i64 range, in their proper totals/client rows; missing fields,
duplicate rows/keys, unmeasured `ack_lag=-1`, overflow and non-integers fail closed. Zero history fields are allowed
to be absent because Rust's actual reporter deliberately omits them at zero. Capture freshness is limited to ten
seconds. The evaluator prints input status, capture SHA-256 and consumed integers beside its own PID/revision.
This connects live Rust's reported inputs to a separate diagnostic evaluator; no policy is loaded into the
production Rust front door, and no evaluated output is applied to gameplay.
The unsigned-ID preservation test uses a synthetic offline fixture; `FRONT_DOOR_STATE` does not contain a Sim ID,
so an observed snapshot explicitly exposes `sim_id="unavailable"` rather than claiming that fixture is a live Sim.

While the host runs, edit `policy.rhai`. It compiles one candidate on a worker thread while the old policy keeps
running, validates the result at a tick boundary, then activates the candidate. Bad syntax, unavailable functions,
an operation-budget violation or an invalid result leaves the old revision active. A later runtime fault rolls back
to the previous revision at the next tick. Persistent policy state is intentionally absent, so this experiment has
no schema migration claim.

The host prints PID, tick, revision, decisions and activation/rejection/rollback counters. Native Rust changes still
compile; script changes require no new host binary or process. The raw Rhai engine registers only the snapshot's
read-only getters, with source, operation, call-depth, collection and output bounds. These are development resource
controls, not a complete hostile-code security boundary.

Python regression command: `python -m unittest discover -s tools/live_policy_reload -p test_observer.py -v`.
Tests cover helper add/remove, rejected syntax, infinite loops, invalid output, absent wall-clock functions,
read-only input, rollback after activation, full unsigned IDs and repeatable decisions. The measurement tool retains
every output row, checks contiguous ticks and one process identity, and verifies the unchanged host binary hash.
In live mode it periodically captures `FRONT_DOOR_STATE`, matches every valid evaluator input SHA and consumed
integer to its retained capture, demonstrates helper addition/removal, rejects bad script candidates, and proves
runtime rollback. It also injects three malformed copies of live captures into the evaluator's private snapshot
file, requires each exact SHA to produce unavailable input, and restores real read-only observation. It never
sends these modified copies to the server. `--min-joined-clients 2` rejects a zero-client substitute for a two-client
demonstration. For intentional idle/single-client diagnostic experiments, choose the explicit lower minimum.
Run builds only in an available CPU window; do not interfere with a live game validation's quiet claim.

## Initial Windows measurement

On 2026-11-13, Rust 1.99.1/MSVC x64 debug builds passed all four initial unit tests. A standalone 100-edit run added/removed helper
functions in one unchanged process/binary, with 214 contiguous output ticks, three rejected candidates and one
successful rollback after activation. Edit-to-observed activation was 112.7 ms median, 129.5 ms p95 and 141.8 ms maximum
using the lab's 50 ms tick sleep. This passes the functional reload checks; the research experiment's proposed
sub-100 ms p95 performance target was not met. Timing includes file detection, worker compilation, next-tick publication,
and pipe observation on a Windows host running the game stack. There is no measured live-server performance claim.

The first dependency build plus tests took 98 seconds with two build jobs; the subsequent executable build took six
seconds. Script edits during measurement invoked no Rust compiler or replacement process. This is a reloadable
diagnostic decision seam; it has not changed any live simulation, networking, authority, or bridge behavior.

Primary API references: [raw engine](https://rhai.rs/book/engine/raw.html),
[execution budget](https://rhai.rs/book/safety/max-operations.html),
[thread safety](https://docs.rs/rhai/latest/rhai/struct.Engine.html#thread-safety).

## Verified live diagnostic-input run

The rebuilt lab passed 8 Rust tests and the observer passed 10 Python regressions. After the driver's full timed
acceptance ended on 2026-11-13, an explicitly bounded read-only slot proved 100 helper add/remove edits in evaluator
PID `25388` with an unchanged binary hash and 217 contiguous ticks (`0..216`, final host elapsed 11.66 seconds).
The measurement retained 42 real `FRONT_DOOR_STATE` captures and three intentionally malformed private copies.
Each valid capture had two actual client rows despite the cumulative join counter being three; consumed integers
and capture SHA-256 matched the evaluator rows. Observed ack lag ranged 0..61; outbound/history failures and
navigate/plans counters were zero. These are observations of reported counters, not additional gameplay acceptance.

All three malformed copies failed unavailable; three invalid scripts retained the previous revision; a later
runtime fault rolled back successfully. Activation latency was 107.47 ms median, 109.13 ms p95 and 113.80 ms maximum.
The proposed sub-100 ms p95 target remains unmet. No host recompilation or process replacement occurred during
script edits. The evaluator and observer exited before the driver's final player input/captures.

Local evidence (intentionally excluded from source control):
`.local/live-reload-research/current-live-100-edits.json`, plus `current-live-measure.log` and
`current-lab-tests.log`/`.err`. Binary SHA-256:
`c42856f2275e071302df097aa081c7be1526fdeb0b34483e095b1748d2d33455`.
The evaluator `tick` is its own iteration counter; it is not a TS3 simulation tick.
