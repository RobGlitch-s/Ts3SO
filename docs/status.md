# Current status

Sims3Online is experimental software under active development. It is not a finished or
supported multiplayer release.

The repository includes a server-authoritative session model, controller-to-game integration,
client input forwarding, and code for distributing and applying presentation updates.
Automated tests cover portions of the controller, client, and protocol. These implementation
facts do not mean every multiplayer flow or game feature works reliably.

The default operating model uses the host game for shared simulation outcomes. The code also
contains explicit client-native lot-authority and reconciliation support; behavior and save
requirements differ when that mode is enabled.

## Implemented capabilities

- **Host-authoritative session & bridge control:** Server-authoritative session lifecycle,
  controller-to-game shared-memory bridge, client input forwarding, multi-client join/rejoin
  history, and client-side lot-authority reconciliation when enabled.
- **Native sidecar & ring transport:** Cleanroom `SimLink` native sidecar (`v17+` on shared-memory
  layout `v1`), sequence-list exhaustion guard and finished-driver history-liveness filtering,
  bounded native ring ownership in the Rust front door accepting compatible `layout v1` builds
  (`native_version >= 17`) with diagnostic `SACS_RECORDER` pass-through, and automated source +
  CLR Mono safety checks targeting The Sims 3's `.NET 2.0` script runtime.
- **World & presentation sync:** Authoritative weather and lunar state capture/replay,
  vehicle presentation, occupant binding, route stream identity handoff, out-of-world vehicle
  parent escape with dismount facing preservation (`#216`), and stream line clock / transform
  playout with client clock-stall diagnostics (`#217`), backed by automated controller tests and
  live multi-client verification scenarios.
- **Player launcher, documentation & CI:** Player-focused Rust launcher (`sims3online_launcher`)
  with GitHub updater, SHA-256 verification, and local mod compiler (`#219`), updated vertical
  architecture documentation (`#218`), hardened scenario coordinate redaction (`#225`), and
  updated GitHub Actions, Python tooling, and NuGet test dependencies (`#221`, `#222`, `#224`).

## Recent milestones

- `#216`: Escape out-of-world vehicle parents and preserve dismount facing.
- `#217`: Add stream line clock, transform playout, and client clock-stall diagnostics.
- `#218`: Switch README architecture diagram to a vertical layout.
- `#219`: Add player-focused Rust launcher with GitHub updater and local game compiler.
- `#221`, `#222`, `#224`: Refresh GitHub Actions, Python dev/docs tooling, and NuGet dependencies.
- `#225`: Land Card 55 coordinate redaction hardening and date-independent health-suite tests.

## Limitations

- The game and mod setup is manual and requires the user to provide a compatible, legally
  acquired copy of The Sims 3.
- Compatibility with game versions other than the project's tested build is not established.
- Not all interactions, expansions, custom content, or third-party mods have been verified.
- The network protocol has no authentication or encryption; it must not be exposed to untrusted
  networks.
- Joining, persistence, recovery, and multi-client behavior remain under development.
- Presentation coverage is selective; a successful controller test does not establish that a
  live interaction or animation works correctly.

Project behavior changes as code evolves. Check the current source, tagged releases, and issue
tracker before relying on any particular capability.
