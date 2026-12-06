# Local tester kit

This is private test tooling, not a public player distribution. Do not send a kit until
the maintainer approves its contents and dependencies. Private testing and building a
fork locally do not establish IP clearance.

## Before installing

- Supply your own licensed Steam copy of The Sims 3, patch 1.67, on 64-bit Windows.
  The installer requires the exact `TS3W.exe` SHA-256
  `10b2423e2368e161774462b0ef1960231ad0af298d564a7bb6a6e78c5e880609`.
  Other game builds and the Steam launch path are not established by this kit's historical
  direct-TS3W checks. Do not bypass the game-version check.
- Use a disposable Sims 3 profile, not a valuable personal save. Start the game once to
  its main menu, quit, and back up your profile before installing. The installer targets
  the Sims 3 profiles it finds under Documents (including redirected Documents).
- Ask the host for the private session endpoint, your player number, numeric Sim ID,
  and wire mode (`json` or `line`). Do not guess these values.
- The client listener has no tester authentication or transport encryption. Use only a
  host-approved private network/VPN restricted to the selected participants. Do not
  forward the port to the Internet or expose bridge-admin ports. A private IP alone
  does not restrict who can join.

## Connect the private network (Tailscale)

The host runs the game server on their own PC and reaches you over Tailscale, a private
VPN. Set it up once, before your first join:

1. Install Tailscale for Windows from https://tailscale.com/download and sign in.
2. Accept the host's invite: they share their PC with you, or add you to their tailnet.
   Use the account the host invited.
3. In the Tailscale menu (system tray), check that the host's PC is listed and connected,
   and note its `100.x.y.z` address. The host gives you the full endpoint (address and port).
4. Check that you can reach it, in PowerShell (use the host's address and port):

   ```powershell
   Test-NetConnection 100.101.102.103 -Port 34019
   ```

   `TcpTestSucceeded : True` means the network is ready. If it says `False`, check that
   Tailscale is connected on both PCs and that the host's server is running.

Keep Tailscale connected while you play. Do not use port forwarding or a public address.

## Install and join

Unpack the complete kit, retain this folder, and close The Sims 3. Double-click
`install.cmd`. The controller includes its own .NET runtime. If the kit contains
`build-fork.cmd`, run it next: it uses your own game files to build the gameplay fork.
Do not obtain game executables, extracted assemblies, saves or fork packages from the host.
If installation stops, follow the recovery instructions below before retrying.

Start Steam and sign in. Run the installed join script with the values supplied by the
host, for example (replace all four example values):

```powershell
& "$env:LOCALAPPDATA\SimsOnline\join.ps1" -Server "100.101.102.103:34019" -Player 2 -Sim "12345" -Wire line
```

Server, Sim and player are remembered; wire mode is **not** remembered. Supply `-Wire line`
on every line-mode join; the desktop shortcut defaults to JSON. Leave the join window
open while playing. Close the game to end the session.

The host must compare the kit's `manifest.json` with the server's actual mod, SimLink,
fork and controller builds before play. The line handshake checks public protocol and
environment declarations, **not** this complete build set; JSON has no equivalent early
build check. A successful connection is not proof of compatibility.

## Roll back, including a failed install

Close The Sims 3. Keep `installed.json` and all adjacent `*.simsonline-backup` files.
The installer journals each game/profile change before copying, so a later failure can
be undone with the recovery scripts already copied into the install folder:

```powershell
& "$env:LOCALAPPDATA\SimsOnline\uninstall.ps1" -KeepInstall
```

This restores replaced files, removes added files, and leaves pre-existing identical
files alone. Completed recovery entries are removed, so a stopped uninstall can be
retried. If an original backup is missing, uninstall stops before removing anything;
restore that backup with the host's help, rather than deleting the recovery record.
After successful recovery and any diagnostics review, run `uninstall.ps1` without
`-KeepInstall` to remove the controller folder and logs. Saves and set-aside
`scriptCache.simsonline-aside-*` files are left in the profile.

## Report a problem privately

Run the installed `collect-logs.cmd` before removing the controller folder. It creates
a desktop ZIP containing the manifest, config, recent controller logs/state and game
crash reports, including the newest memory dump if present. It does not upload anything.
**Inspect and sanitize the archive before sharing:** paths, endpoint addresses, game
state and memory dumps can contain private information. Do not post raw logs or dumps
on Discord or public issues. Send only the reviewed minimum through the agreed private
channel, with OS, kit ID, scenario and the last confirmed join stage.
