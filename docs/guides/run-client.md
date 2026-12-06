# Run clients

A client can exercise the public session protocol without a local game, or mirror server events into an attached client game. Those are different validation levels: a successful socket join does not prove the local mirror applied a baseline.

## Boot a development client

With a local server already ready and both controllers already built:

```powershell
python scripts/stackctl.py boot-client
python scripts/stackctl.py status --strict
```

`boot-client` starts the first mirrored client and polls readiness. `boot-client2` and `boot-client3` start additional roles where their local profiles and isolation are configured. `stackctl` gives each role separate run files and bridge endpoints; on Windows, it uses Sandboxie box settings, while Linux client roles use separate Wine prefixes. Confirm the local isolation before launching multiple games; do not point two processes at one mutable profile.

The [first live session](first-live-session.md) shows how to prebuild both controllers, launch the mirror with a disposable save, and verify baseline application. Building the client while the server is running can hit a Windows executable lock.

Leaving out `--build` reuses the managed controller. The launcher can still run `make-mod.ps1` when workspace mod sources differ from the installed copy. After installing a matching mod package yourself, add `--skip-mod-sync` to launch with that package.

The direct controller supports protocol-only mode by default. `--enable-mirror` enables event application, while a game-backed mirror also needs a game executable and save. `--client-world-from-server` requests the server's world; this additionally needs the correct local Saves directory.

## Join progression

```mermaid
sequenceDiagram
  participant C as Client controller
  participant S as Public server listener
  participant G as Local game (optional)
  opt Game-backed client host
    C->>G: Start or attach bridge host
    opt World requested from server
      C->>S: Separate RequestWorld bootstrap connection
      S-->>C: World file chunks
    end
    C->>G: Load selected/bootstrap save (unless already attached)
  end
  C->>S: Connect live session and declare player role
  S-->>C: Session response and initial events
  opt Local mirror enabled
    S-->>C: Snapshot and event stream
    C->>G: Apply mirror events
  end
```

`SimsOnline.Client/Program.cs` starts the owned host and loads its save before the live
session's `tcp.ConnectAsync`. Fetching a server world uses a separate bootstrap connection;
it is not the later live receive loop. An attach-to-existing host skips the save load.
Record the last confirmed stage: local host ready (when used), transport connected,
player joined, baseline received, and mirror applied. For logs, capture both sides
around the same join attempt. The server may reject a join or command even when transport succeeds.

### Hold client2 between a downloaded checkpoint and gameplay Join

For a cold client2 checkpoint replay experiment, prebuild the updated client controller or install a build slot containing it. Use a running server and a stopped client2. The hold begins after the game loads the downloaded save and opens its local admin listener. It expires after 120 seconds by default. `--client2-checkpoint-gate-timeout-s` accepts 1–600 seconds.

```powershell
$env:SIMSONLINE_WORLD_FROM_SERVER = '1'
$gate = Join-Path (Resolve-Path '.omo/run') ('c2-checkpoint-' + [guid]::NewGuid().ToString('N'))
python scripts/stackctl.py launch-client2 --client2-checkpoint-gate-dir $gate
if ($LASTEXITCODE) { throw 'client2 launch failed' }
$limit = [DateTime]::UtcNow.AddMinutes(10)
while (!(Test-Path -LiteralPath "$gate/held.json")) {
    if ([DateTime]::UtcNow -ge $limit) { throw 'No checkpoint receipt within 10 minutes. Inspect .omo/run/client2.log and client2.log.err.' }
    Start-Sleep -Milliseconds 250
}
$held = Get-Content -Raw -LiteralPath "$gate/held.json" | ConvertFrom-Json
$held | Format-List
$c2 = if ($env:SIMSONLINE_CLIENT2_BRIDGECTL) { $env:SIMSONLINE_CLIENT2_BRIDGECTL } else { '127.0.0.1:34031' }
python scripts/bridgectl.py --endpoint $c2 --json DIAG_STATE
```

Use a new directory name with an existing parent for each run. The receipt identifies the controller and game PIDs, player, checkpoint folder, original RequestWorld command, UTC hold time and token. On Linux/Wine, set `SIMSONLINE_CLIENT_SAVES_DIR` to client2's isolated Saves directory. For a departure replay check, resolve the candidate on the held client using `DIAG_RESOLVE <objectId>`, induce the departure on the server and capture its event on the already joined client. Then release this exact checkpoint.

```powershell
python scripts/stackctl.py release-client2-checkpoint --client2-checkpoint-gate-dir $gate --gate-token $held.token
if ($LASTEXITCODE) { throw 'The checkpoint release request failed' }
```

The controller writes its final disposition to `outcome.json`. A timeout, cancellation or native game exit ends startup before gameplay Join. After a release, verify `session_joined` and baseline receipt in `.omo/run/client2.log`, then repeat the candidate probe on client2. `boot-client2` accepts the same gate options and waits for the released receipt and ordinary readiness. Run the release from a second shell when using that verb.

## Multiple clients

Assign distinct player IDs and isolated game processes/profiles. Use `stackctl boot-client2` or `boot-client3` rather than launching a second controller with copied state files. Check each role's player identity and bridge endpoint. A two-client test is only valid if both joins are visible on the same intended server.

## Common failures

| Symptom | Likely boundary |
|---|---|
| Connection refused | Server listener, endpoint, or network reachability. |
| Joined but no baseline | Server synchronization, wire mode, or snapshot decode. |
| Baseline received but no local change | Mirror is disabled or local host bridge failed. |
| Second client controls the wrong game | Process/profile/role mapping is incorrect. |
| Join succeeds but player action is rejected | Server ownership, allowed command, or world precondition. |

## Related pages

[Client options](client-options.md) | [Run a server](run-server.md) | [Scenario catalog](scenario-catalog.md) | [Reattach workflow](reattach-workflow.md) | [Tester kit](tester-kit.md)
