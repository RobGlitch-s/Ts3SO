# `simlink_headless_server`

This experimental Rust server is under active development and is not a supported
multiplayer release. The project's public system overview and protocol are documented
in the [architecture](../../docs/architecture.md) and [protocol](../../docs/protocol.md)
guides. Read the [security notes](../../docs/security.md) before running any server
component on a network.

## Static-bootstrap offline walk demo

Run the server without `TS3W.exe` or a shared-memory bridge using an in-memory
multi-room `SIMNAV01` floorplan:

```bash
cargo run --manifest-path rust/simlink_headless_server/Cargo.toml --locked --no-default-features -- --public 127.0.0.1:0 --admin 127.0.0.1:0 --serve --static-bootstrap
```

Or run the one-command end-to-end walk runner:

```bash
python scripts/demo_headless_walk.py
```
