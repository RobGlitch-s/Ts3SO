# SimLink

SimLink is an optional native sidecar used by Sims3Online for local communication between a game
process and its controller. It is an experimental component, not a standalone application or
player-facing feature.

The sidecar is built from the source in this directory. It requires a compatible development
toolchain and a locally installed, legally acquired copy of The Sims 3 to test in-game. Game
files and the ASI loader are not included in this repository.

SimLink is optional; the main controller and client projects can be built and their tests run
without building the sidecar. See the [project documentation](../docs/index.md) and the
[testing guide](../docs/testing.md) for the supported development workflow.

Native version 17 retains version 16's guarded finished-machine predicate and exposes the existing read-only
actor-state snapshot selector (`SacsWalkerRead(handle, -1)`). The shared-memory layout stays at version 1. The
recorder uses observed current graph states to initialize save-loaded drivers whose history contains no state call;
older sidecars report the selector unavailable. Native version, installed binary hash and a live state/clip comparison
are required evidence for this path. GC, chunk-reserve and on-screen settings retain their existing defaults.
