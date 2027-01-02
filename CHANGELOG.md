# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.6.1] - 2027-01-02

### Breaking

- Android `screenshot` no longer writes to `path`. Save the decoded `data` on the caller. Both platforms send the image once by default; pass `compact: false` to also get the duplicate `base64` field.
- `screenshot` accepts only `png` or `jpeg`, integer `quality` (1–100) and integer `maxWidth` (0–1000000000). Android uses the Windows defaults (JPEG, quality 80, at most 960 px wide).

### Added

- Windows launches from compatible CopperGolemLauncher builds, with per-instance Xbox account selection for multi-account testing.
- Android `screenshot` takes `format`, `quality`, `maxWidth` and `region` (pixels or fractions), as on Windows, and reports the crop in `region`.
- Windows and Android `ui` actions report `outcome`: `changed`, `unchanged`, `closed` (the target's screen left) or `unverified` (verification was skipped or the UI could not be read again).
- `ui` reads accept `since` with a prior `revision` or `"latest"` for this connection. Windows text reads use `"r<n>"` revisions and line diffs (`+`, `-`, `~`).
- Android `ui` reads use increasing integer revisions and return `changed` with a `diff` of `add`, `remove` and `update` operations on node refs. `add` and `update` include the zero-based `index` in the resulting `nodes`. Each connection has its own refs and keeps 16 revisions. A missing revision, source change or explicit `full: true` returns the full ordered `nodes`.
- `ui` actions and `mouse` accept `find` with an optional `role`. Both platforms try case-insensitive exact matches before substrings. `ambiguous` lists `candidates` as Windows lines or Android objects with `ref`, `role` and `text`; no match gives `not_found`.
- When the front screen can be read in time, `ui` actions return its `revision` and a `diff` for same-screen changes. Android uses the unfiltered view and returns `full: true` with `nodes` on `closed`. Over 40 changes, Windows actions and Android reads and actions include the first 40 changes, `truncated: true`, `full: true` and the complete uncapped `view` or `nodes`.
- Windows and Android proxy `steps` checks up to 64 steps before executing them in order and stops on the first failure. Delays, actions, waits and final `observe` reads share a 60-second deadline. Windows holds the input lock throughout, including for `look` and `input`, while independent reads and waits can proceed.
- `wait` checks `screen`, `ui` text presence or absence, minimum `ms`, `inLevel`, and either absolute `tick` or relative `ticks`. Reads and sleeps share the timeout; late matches cannot succeed. Android world and tick checks require hybrid mode. Windows uses client ticks; Android uses `levelTick` when present and native update count `ticks` otherwise.
- `world.fields` and `steps.observe.world.fields` select nested fields such as `player.eye.x`. Android hybrid adds `topScreen`, `inLevel`, `tick` and `player` aliases while preserving the native snapshot, including `dimension` and `levelTick` when available.
- `ping.features` lists `steps`, `wait`, `uiSince`, `uiFind` and, on Windows clients and connected Android hybrid proxies, `worldFields`. The proxy merges enabled native flags and preserves the native boolean map in `nativeFeatures`.
- Windows and Android hybrid expose `player.heldItem` (selected stack) and `player.target` (block and face, entity or `null`) in `world`, `world.fields` and `steps.observe.world.fields`. Android keeps the raw hit result alongside the normalized player fields.
- `input.until` moves until the first `distance`, `position` with `within`, or `ticks` condition matches and reports `reached`, `moved`, `ticks` and `position`.
- `dig` checks the targeted block before pressing attack, refuses an obstructed or missing target, and reports `broken: true` only after the original block changes.
- `input.until` and `dig` also work in `steps`. Both respect the remaining deadline, distinguish `timeout`, `busy` and `not_in_level`, and release only their own input on disconnect. Android hybrid checks native `worldTarget`, `inputUntil` and `dig` flags in `ping.features`; unadvertised actions return `unsupported`.
- `BeDD.exe agent mcp` exposes `game`, `observe`, `act` and `wait` over stdio after `initialize` and `notifications/initialized`. Supports `2025-11-25`, `2025-06-18` and `2024-11-05`; the two newer versions include titles, annotations and structured results.
- MCP validates complete action lists against the published input schemas, reports observation errors separately from completed actions, and supports Android world snapshots, UI refs and targeted typing. Older games use local diffs, sequential steps and polling.

### Changed

- `observeMs` now caps verification after input (default 150 ms, range 0–5000; zero gives `unverified`). Each read is bounded by the remaining time. Both platforms stop on change or at the deadline. Windows may take one settling read; Android rereads the same source.

### Fixed

- Android retries malformed EGL captures via ADB and returns `unavailable` if an explicit screenshot transformation fails.
- `{op:"ui", format:"json", find}` now returns matches and their ancestors on Windows and Android JSON UI. It searches text, name and string values case-insensitively.
- A `ui` action whose result could not be read answered `changed: true`; it now answers `changed: false` with `outcome: "unverified"`.
- The WebSocket spec gave `screenshot` the wrong defaults (`format` is `jpeg`, `quality` 80, `maxWidth` 0 means full size).

## [0.6.0] - 2026-12-30

### Breaking

- **Retired `op:"stream"` and binary `BDFR` frame streaming** (`687d9f5`): removed `op:"stream"`, GLES 3.0 triple-PBO async readback, and `MiniJpeg` from the Android native mod (`0.2.0`) and Android proxy (`android-bridge-0.2.0`), along with the legacy `PngDecoder` and `WicImageDecoder` decoders in Manager. The Windows-hosted Android proxy rejects `op:"stream"` with `code: "unknown_op"` (even when connected to a legacy Android mod that still supports it). One-shot `op:"screenshot"` (ADB `screencap` or native EGL) and packet `op:"tap"` remain available.
- **Scoped bulk `BeDD.exe stop --all`** (`efe59a1`, `314a80a`): requires `--label <name>` (case-sensitive) or `--force` for cross-label stops, and skips physical Android devices unless `--include-devices` is passed. `--yes` only skips confirmation.
- **Windowless-by-default Android emulators** (`ba02fb1`): `android vm start` and `android launch` always start emulators with `-no-window` and no longer accept `--window`. `--headless` also runs with `-no-window`, skips launching Manager, and hides the session from Manager (`HideFromManager`). Use `android vm auth --auto-window` to temporarily restart a windowless VM with a window for interactive Google sign-in and switch back to `-no-window` afterwards.

### Added

- **`scrcpy-server` v3.3.4 H.264 preview** (`687d9f5`): unified Android preview path for both emulators and physical devices using `scrcpy-server` v3.3.4 (Apache-2.0), Windows Media Foundation decoding (`CLSID_CMSH264DecoderMFT`), and NV12-to-BGRA32 conversion wired through `ScrcpyPreviewSession` in Manager. Packages `scrcpy-server.jar` and `scrcpy-LICENSE.txt` beside `BeDD.exe` (build output, staging workflow, WiX installer, and `assertInstalled()` checks in `tests/installer/installer.test.mjs`).
- **Android `InitWorker` lifecycle helper and self-test** (`efe59a1`): adds cooperative cancellation (`InitWorker.h`) and `--test-init` coverage in `bedd_android_selftest`.
- **Cross-home Android proxy registry and Manager visibility state** (`efe59a1`, `314a80a`, `ba02fb1`): tracks active proxies across `BEDD_HOME` directories by login session and device serial (`ProxyRegistration.cs`), adds `HideFromManager` discovery metadata, and reports `state` and `previews[]` in `manager status --json`.

### Changed

- Bumped host version to `0.6.0`, Android native mod to `0.2.0` (`android/manifest.json`, `android/BeddRpc.h`), and Android proxy bridge version to `android-bridge-0.2.0`.
- `android launch`, `android attach`, and `android proxy` now discover the native mod by default unless you pass `--remote-port` or `--auto-discover=false`.
- Standardized CLI `--json` output via the shared emitter as single-line JSON and masked email addresses in host, Manager, and server diagnostic logs (`efe59a1`).
- Hardened `ScrcpySession` startup and cleanup (`687d9f5`, updated for `0.6.0`): configurable `15s` default cold-start deadline (`DefaultStartupTimeout`) with `50–250ms` exponential backoff (no 40-attempt cap), shell-exit detection, and `CancellationToken` support; configurable `10s` default pre-first-frame stall deadline (`DefaultFirstFrameTimeout`) in `ScrcpyPreviewSession` guarding handshake-to-first-decoded-frame and disarmed once the first frame arrives so idle screens stay connected; and deterministic cleanup of sockets, shell process, remote JAR, and `adb forward` ports only after verifying unique forward ownership via `AdbClient.IsUniqueForward` (never removing reassigned, duplicate, or unverifiable forwards).

### Fixed

- Fixed Android mod enable ANR by running `gameOps` initialization asynchronously with serialized start/stop and cooperative cancellation (`9a2a1c6`, `efe59a1`).
- Hardened targeted and bulk `stop` safety against stale registrations and PID reuse (`efe59a1`, `314a80a`).
- Hardened Android proxy lifecycle, ADB forward ownership tracking (`_ownedForward` verification before removal on reconnect/shutdown), bounded reconnect/shutdown cleanup, and cross-home deduplication by session and serial (`efe59a1`, `314a80a`).
- Fixed Android `manager input` batch validation and contract (`invalid_arg`, `input_busy`, `batch_too_large`, explicit button/modifier handling, and rotation-aware viewport scaling) (`efe59a1`, `314a80a`).
- Fixed Manager preview FPS reporting to count painted frame generations (`Game.RecordPaintedFrame` / `SamplePreview`) and reset when idle, disconnected, hidden, or switching preview modes (`314a80a`).
- Documented `unknown_op` in `spec/bedd.asyncapi.yaml`, distinguishing the Windows bridge (`unknown_op`) from direct Android native RPC (`BeddRpc.cpp`, which falls back to `unsupported`).

## [0.5.0] - 2026-12-06

### Added

- **Multi-version support for Minecraft Bedrock 1.26.10–1.26.60**:
  - `xmake.lua` accepts `--mc_version=26.10|26.20|26.32|26.40|26.51|26.60` (default `26.60`, preserving `xmake-requires.lock`) and `--ll_version=<ver>`, staging versioned outputs under `bin/versions/1.<mc_version>/{BeDD,BeDD-server}` while adapting C++ SDK differences across versions via `src/VersionCompat.h`.
  - `BeDD.exe` recognizes all supported LeviLauncher base versions (`1.26.10`–`1.26.60`), adds `--mc-version` (and `--base` on `launch`, `--ll-version` on `server init`), reports `supportedVersions` in `version --json`, and resolves version-matched `BeDD` / `BeDD-server` builds under `mod/versions/<game>/` and `bin/versions/<game>/` without mixing DLLs across game lines.
  - Added an `IGameRuntime` / `WindowsGdkRuntime` abstraction seam in `app/BeDD/Core/GameRuntime.cs` for future runtime backends.
- **Android support (emulator VMs and physical devices):**
  - Native ARM64 Android BeDD mod (`android/`, LeviLauncher PreLoader) with dynamic runtime symbol/anchor resolution across Minecraft Bedrock 1.26.10–1.26.66+, PC-parity WebSocket RPC (`world`, `look`, `input`, `slot`, `action`, `button`, `settings`, `send`, `stack`, `timescale`, `join`, `tap`, `ui` for OreUI and JSON UI, `screenshot`, `stream`), GLES 3.0 triple-PBO `BDFR` JPEG push streaming, and zlib PNG capture.
  - `BeDD.exe android` CLI (`devices`, `pair`, `connect`, `disconnect`, `vm setup|list|create|config|auth|start|stop|remove`, `mod install`, `launch`, `attach`, `proxy`) with pure-C# zero-Java SDK/ADB auto-setup, mandatory Google Play account pre-flight auth gating (temporary window reveal and re-cloak), direct LeviLauncher `LAUNCH_INSTANCE_SHORTCUT` instance launch, and PC-parity Android mod deployment/update.
  - Dual-path Manager preview and `BeDD.exe manager open`: off-screen cloaked `DwmRegisterThumbnail` preview for Android VMs, Windows WIC hardware-decoded `BDFR` binary JPEG push streaming (30–60 FPS) for `--headless` VMs and physical devices with legacy PNG polling fallback, and graceful `BeDD.exe stop` support for Android proxy endpoints.

### Changed

- The documentation moved to the levimc.org repository ([`docs/BeDD/`](https://github.com/LiteLDev/liteldev.github.io/tree/main/docs/BeDD)); this repository no longer builds a docs site. English stays at <https://levimc.org/BeDD/>, Chinese moves to <https://levimc.org/zh-Hans/BeDD/>.

### Fixed

- Isolate child process stdout, stderr, and console handles in `Launcher.Start` so `BeDD.exe launch --json` output is not corrupted and parent pipes close cleanly.
- Window subclassing now dispatches synthetic messages from the head of the `GWLP_WNDPROC` chain (so mods that subclass the window after Be.D.D., such as ImGui overlays, still observe synthetic input), seeds `gOrigProc` before installing `subclassProc`, and leaves the chain intact in pass-through mode on shutdown when another mod sits ahead of Be.D.D.
- `Audio.cpp` now hooks `FMOD::System::close` and `FMOD::System::release` to untrack closed or destroyed FMOD systems, preventing stale `master` channel group pointers on later audio toggles.
- `op: "key"` now validates `vk` (integer `1..254`, non-mouse-button) consistently with manager input forwarding.

## [0.4.0] - 2026-11-15

A breaking release: Be.D.D. becomes one app, `BeDD.exe`, and the game speaks WebSocket only. The PowerShell client, the named pipes and the setup scripts are gone.

### Breaking

- **The transport is a WebSocket, and the only one.** The mod serves `ws://127.0.0.1:<port>/v1` instead of `\\.\pipe\<pipeName>`, `\\.\pipe\<pipeName>-tap` and the manager pipe. A client needs the token from the game's discovery file. Requests, replies and op names are the same JSON as before, one message each instead of one line each.
- **No PowerShell left.** `BeDD.psm1`, `harness-shim.ps1`, `Start-BeDDGame.ps1`, `BeDDManager.ps1`, `BeDDSetup.psm1`, `Initialize-BeDD.ps1`, `clone-instance.ps1`, `Start-BeDDServer.ps1`, `tools/build.ps1`, `tools/dev.ps1` and the showcase scripts are removed; `BeDD.exe` and Node scripts replace them.
- **Clones live under `%LOCALAPPDATA%\BeDD\instances\<gameVersion>-<slot>`**, slot 1 included, and the LeviLauncher instance is never written to. Clones next to the instance (`versions\<base>-hi<N>`) are no longer made or used.
- **Release asset `bedd-windows-x64.zip`** (`BeDD/BeDD.exe`, `BeDD/mod/BeDD/`, `BeDD/mod/BeDD-server/`, `BeDD/spec/`) replaces `bedd-client-windows-x64.zip` and `bedd-server-windows-x64.zip`.
- **Needs LeviLauncher 1.1 or newer**, whose command line BeDD uses to find the instance.
- Config keys `pipeName`, `pipeInstances` and `managerScript` are gone (ignored if present); the feature keys `gameHooks`, `tap`, `allowSend` and `allowStack` now default to `true`.

**Migrating from the PowerShell API.** Launch and set up with `BeDD.exe`, then send the same ops over the WebSocket:

| Before | Now |
|---|---|
| `Initialize-BeDD.ps1 -Slot 2`, `clone-instance.ps1 -Slot 2` | `BeDD.exe instance clone --slot 2` (or let `launch` do it) |
| `Start-BeDDGame.ps1 -Slot 2 -Label x` | `BeDD.exe launch --slot 2 --label x --json` (prints `url` and `token`) |
| `Install-BeDDMod` / `Uninstall-BeDDMod` | `BeDD.exe mod install` / `mod uninstall`, `mod config` for the keys |
| `Set-WorldSinglePlayer <dir>` | `BeDD.exe world singleplayer <dir>` |
| `Connect-BeDD -PipeName p` | open `url` with the `token` (`BeDD.exe ps --json`, or `%LOCALAPPDATA%\BeDD\run\<pid>.json`) |
| `Send-BeDDKey E`, `Get-BeDDWorld`, … | `{"id":1,"op":"key","key":"E"}`, `{"id":2,"op":"world"}`, …: the ops the cmdlets sent |
| `Save-BeDDScreenshot` | the `screenshot` op (base64 PNG or JPEG) |
| `BeDDManager.ps1 -List` / `-Shutdown` | `BeDD.exe ps` / `BeDD.exe manager stop` |
| `Initialize-BeDDServer`, `Start-BeDDServer.ps1 [-Stop]` | `BeDD.exe server init`, `server start`, `server stop` |
| `tools/build.ps1`, `tools/dev.ps1` | `xmake` and `dotnet publish` ([building](https://levimc.org/BeDD/reference/building)), `BeDD.exe dev` |
| `Register-BeDDNative` (harness C# input classes) | none: drive the game over the WebSocket from the harness |

The entries below that name PowerShell scripts or pipes describe changes made before the switch; their scripts are replaced as in this table.

### Changed

- **LeviLamina 26.60.7.**
- `gameHooks`, `tap`, `allowSend`, `allowStack` and the new `ui` default to `true`: every mode works out of the box, and the token is the boundary. A key set to `false` still answers `code:"disabled"`.
- The manager window is part of `BeDD.exe` instead of a PowerShell script, and finds games through their discovery files. A game waits 30 s for it (90 s before).
- The showcase recording and encoding scripts are Node scripts.
- **Minecraft 1.26.60 and LeviLamina 26.60** (client 1.26.60.05, BDS 1.26.60.06); 1.26.51 is no longer supported. The setup scripts look for and install those versions, and the tap's `HELLO` reports `game:"1.26.60.05"` and protocol 2225. The game no longer exports several functions BeDD used, so:
  - `slot` and `action` press the keys of the default key map (hotbar `1`..`9`; drop Q, dropAll Ctrl+Q, inventory E, pause Escape) instead of calling `ClientInputCallbacks::handle*`; `perspective` still calls its callback. `slot` replies `via` keys or none (already held), and `action pause` is refused with `busy` while a screen is open, like the other actions (Escape would close the screen).
  - A failed `join` no longer replies `reason`.
  - The game joins servers over NetherNet only (a RakNet server fails with "Terracotta"), so `Initialize-BeDDServer -Transport` defaults to `nethernet`, and a server kept on loopback publishes `127.0.0.1:<port>` as its UDP address (`server-udp-ports`). With `loopbackOnly`, the game now also binds its sockets for an interface's own address to loopback (NetherNet binds one per interface; not with `allowHosts`), and a dual-stack socket goes to `::ffff:127.0.0.1` rather than `::1`, which reached no IPv4 server. Joins to a BDS on the PC work again.
  - `join` answers the two new prompts in its way, with the keys a player would press: "Online play is not rated" (Proceed, then it connects again) and "Trust this server?" for the server it joins (Trust and Join).
  - A server's mods are in `mods\` with LeviLamina 26.60 (`plugins\` before): `Initialize-BeDDServer` installs the BeDD server module to `mods\BeDD-server`, and `Get-BeDDServer` looks there.
  - The tap follows the client's server link through its NetworkSystem's open connection, takes clientbound packets from the connection's batched peer, and finds `LoopbackPacketSender::sendTo` and `sendBroadcast(except)` in the sender's vtable.
  - `timescale` (client and server) runs its server-thread work from a `Minecraft::update` hook instead of `ServerInstance::queueForServerThread`.
- Be.D.D. is a standalone testing toolkit, no longer a mod package: `tooth.json` is gone, so it is neither a lip package nor listed on LeviMC Mods. Install it from the release zip. It has its own documentation at <https://levimc.org/BeDD/> (`docs/`).
- **A BeDD game runs one way only: headless, inside the manager window.** There are no input modes any more (the debug modes under Added are about where the world runs, not about how the game is shown). Loading the mod always shields the game from the real mouse and keyboard and keeps its window a tool window off screen (no taskbar button, not in Alt+Tab, never on screen); the manager window is the only place a game shows up. A game that finds no manager window starts one (new config key `managerScript`, the path of `BeDDManager.ps1`, which `Install-BeDDMod` writes), and a game that no manager links within 90 s, or that loses the link for good, closes itself (logged). Without `config.json` the mod still runs headless, with the defaults.
- `Start-BeDDGame.ps1` refuses an instance without `mods\BeDD\BeDD.dll` and throws when the manager window does not start, and so does the harness shim's `Start-Game` when the manager window does not start. `tools/dev.ps1` starts the manager window and the game shows up there. `tools/showcase/record.ps1` records the games in a manager window of its own (`BEDD_MANAGER_PIPE`), laid out next to the terminal.

### Added

- **`sendAllow: "*"`**: `send` takes every packet id except the ones the client sends itself (login, handshakes, resource pack response, tick_sync, inventory_transaction, animate, respawn, show_credits, player_skin, subclient_login, set_local_player_as_initialized, network_stack_latency, client cache, player_auth_input, item_stack_request, emote_list, subchunk_request, request_network_settings, serverbound_loading_screen). The probe spells the ids out in `allow` (bedboo reads it as before) and adds `allowAll`. Lets bedboo's `_client.write` send any other packet, as headless bedboo can.
- **`allowHosts: ["*"]`** (`mod config --world-mode Remote --server-host '*'`): `join` resolves an off-PC host and lets the game reach it from then on, so one game joins any number of servers without a restart; other off-PC hosts stay refused. Until the first join, outgoing UDP sockets take the default route. The `join` probe reports `allowHosts` (what the game may reach) and `anyHost`.
- **Control a game in the manager window, as in a virtual machine.** Click a game's picture: the window's keyboard and mouse go to that game (keys, typed characters, pointer, buttons including the side buttons, wheel, and relative movement for the camera), the pointer stays inside the picture (hidden while the game holds the mouse in a world), and the Windows key, Alt+Tab, Alt+Esc and Ctrl+Esc go to the game too. **Ctrl+Left Alt** gives them back (VMware's release keys: Minecraft binds no Ctrl+Alt chord, and AltGr, Ctrl+Right Alt, still types), as does anything that takes the focus from the window. Alt+F4 closes neither the window nor the game meanwhile, and the IME is off so W, A, S, D never start a composition. The caption turns blue and the status reads `controlled`; the tile's menu has **Control this game** too. Over the WebSocket this is the new `manager` action `input` (`events`: `key`, `char`, `move`, `raw`, `button`, `wheel`, `release`; only from the attached manager connection, nothing waits). `ping` and `state` report `grabbed` (the game holds the mouse).
- **Play a game's sound on this PC**: the tile's menu has **Play its sound on this PC** (a check mark; the status adds `sound on`), per game. The game is silent again when unchecked or when the manager window goes away. Over the WebSocket: the `manager` action `audio` (`on` true|false; only from the attached manager connection); the `manager` reply, `ping` and `state` report `audio`.
- **The rest of headless bedboo in bedd mode**: `action swing` (`hand` main|off) swings the arm with no attack (the client sends animate itself; `bot.swingArm`); the new `settings` op (`renderDistance` in chunks, config `gameHooks`, listed in `ping.modes.bedboo`) sets the client's render distance for every renderer and has the client request that chunk radius (`bot.setSettings({ viewDistance })`); `join {host: null}` leaves the world back to the menus (`bot.quit()`); `sendAllow` now defaults to `[9, 77, 78, 97]`, adding command_block_update and book_edit, which the client sends from its own command block and book screens (`bot.setCommandBlock`, `bot.writeBook`, `bot.signBook`).
- **Windows installers** (WiX Toolset 7): `bedd-windows-x64-setup.exe` and the MSI inside it, `bedd-windows-x64.msi`. Per user, no administrator rights: `%LOCALAPPDATA%\Programs\BeDD`, `BeDD.exe` on the user's `PATH`, **BeDD** in the Start menu (the manager window). An upgrade closes the manager window through the Restart Manager instead of waiting for a reboot; uninstalling keeps `%LOCALAPPDATA%\BeDD`. `bedd-windows-x64.zip` stays for use without an installer.
- **`launch` keeps a clone's mod current**: it installs the mod that comes with `BeDD.exe` into a clone that has none, and replaces the clone's mod when it differs (after an upgrade, or a new build in a checkout), keeping its `config.json`. `--keep-mod` starts the clone with the mod it has.
- **No console flash**: opened from Explorer or the Start menu on Windows 11 24H2 or later, `BeDD.exe` gets no console window (its manifest asks for `consoleAllocationPolicy` `detached`); from a terminal it still is a command line.
- **`BeDD.exe`**, one NativeAOT app (C#, .NET 10, no runtime to install). Double-clicked, it is the manager window; with arguments, a command line in LeviLauncher's style, `BeDD.exe <noun> <verb> [--json]`: `instance list|show|clone|refresh|remove|path`, `mod install|uninstall|config`, `world singleplayer`, `launch`, `ps`, `stop`, `server init|start|stop|list|remove`, `manager status|stop`, `dev` and `version`. stdout carries only the result, `--json` prints one JSON document, and errors come with an exit code and a runnable hint.
- **WebSocket transport.** 127.0.0.1 only, port from config `wsPort` (default 0: any free port), path `/v1`; a random token per start (`Authorization: Bearer` or `?token=`); requests with an `Origin` header refused unless config `allowOrigins` lists it; up to `wsMaxClients` connections (default 8); a connection that goes releases the keys and mouse buttons it holds and its open-ended `button` holds (`click`, `holdTicks` and `releaseOn` holds, and the `input` override, run to their end). The mod announces itself in `%LOCALAPPDATA%\BeDD\run\<pid>.json` (`url`, `token`, `instance`, `label`, …; `BEDD_HOME` moves the folder). Specified in `spec/bedd.asyncapi.yaml` (AsyncAPI 3.0), documented on the [WebSocket reference](https://levimc.org/BeDD/reference/websocket).
- **Three operation modes, all on at once.** `ping` reports `protocol: 2`, `defaultMode: "bedboo"` and the ops of each mode: `bedboo` (semantic ops, the default for scripts and agents), `ui` and `input` (simulated keyboard and mouse, the last resort).
- **UI tree** (`ui` op, config `ui`; [#21](https://github.com/LiteLDev/BeDD/issues/21)), built for agents that pay per token: the screen in front as one line per control (`- button "Play" [e1]`), a few hundred characters per screen (the title screen: 519 instead of 20,569), alike lines folded (`x153 [in e49]`), capped at `maxNodes` lines. Look closer on demand: `find` (matching lines), `ref` (one control's subtree), `ref` + `detail` (every field), `format:"json"` (the whole tree as objects, for programs). JSON UI and Ore UI screens alike: an Ore UI page's DOM is mapped to the same roles. `click`, `setText` and `scroll` on a `ref`, and `mouse` with a `ref`; a ref names one control while its screen lives, across reads and connections (no snapshot ids). An action answers `changed`, the target's line, the screen in front, and that screen's view when another one came to the front. Codes `stale_ref` (with look-alike `candidates`), `occluded`, `not_ready`, `unsupported`. The `oreui` op gives the raw DOM of the Ore UI view.
- **`screenshot` op**: the game's picture as base64 PNG or JPEG, scaled to `maxWidth` (960 by default), optionally a region, while the window is covered.
- **`tap subscribe`**: the tap is a stream of binary WebSocket messages on the game's socket, one frame each, same framing and markers as before.
- **`manager` and `close` ops**: the manager window attaches to each game over its WebSocket. Config `manager` (default `true`): a game that no manager attaches within 30 s, or that loses it, closes itself; `false` keeps the game hidden and running without one (CI).
- Hardlinked clones per slot under `%LOCALAPPDATA%\BeDD\instances` (copies across volumes), refreshed when the LeviLauncher instance changes, found through `LeviLauncher.exe instance list --json` (`BEDD_LEVILAUNCHER`). Games start without taking the focus (`CreateProcessW`, `SW_SHOWNOACTIVATE`).
- bedboo's `transport: 'bedd'` connects over the WebSocket.
- **Server target** for the client+server debug mode: `--target_type=server` (`tools/build.ps1 -TargetType server`) builds `bin\BeDD-server\`, a mod for a Bedrock Dedicated Server with LeviLamina (release asset `bedd-server-windows-x64.zip`; the client zip is unchanged). It serves `\\.\pipe\BeDD-Server` (config `pipeName`) with `ping`, `state`, `server` (tick, measured TPS, players, port), `timescale` (probe; `scale` 0.05..20 and/or `paused`, run on the server thread and broadcast to every player as LevelEvent 3007, 0 while paused, and to each player who joins; BeDD on the client follows the speed and the pause) and `command` (runs a command as the console, returns its output). Config `timeScale` sets the speed once the server has started. Its `loopbackOnly` (default on) keeps the server on loopback, IPv4 and IPv6 ports, LAN discovery and NetherNet included, so it raises no Windows Firewall prompt.
- **Debug modes**, about where the world runs (config `mode`; `Start-BeDDGame.ps1 -Mode`, `Install-BeDDMod -Mode`, `Set-BeDDMode`; reported by `state` and `join`): `ClientOnly` (default, a local world, as before), `ClientServer` (a dedicated server with BeDD on this PC, joined over loopback) and `Remote` (a server without BeDD at `-ServerHost`, possibly off the PC). Remote mode writes the server into the new config key `allowHosts`: `loopbackOnly` then lets the game query that host and reach it over UDP from an implicitly bound socket (no firewall prompt), keeps listeners on loopback and refuses datagrams to any other host off the PC (`state` `stats.sendsRefused`). Without `allowHosts` the network hooks behave as before.
- **`join` op** (`Join-BeDDServer -Host -Port [-Wait] [-TimeoutMs]`): the client joins a server by address through the game's own external-server join, from the title screen or from inside a world (left first); it replies once the connection started, or with `wait` once the client is in the level, failed (`join_failed`) or timed out. Without `host` it reports the current connection (none, local world, remote host:port).
- `BEDD_MANAGER_PIPE` (or `BeDDManager.ps1 -PipeName`) names another manager window than the session's, for scripts and games alike, e.g. one of its own for a recording.
- Setup for a new PC: `Initialize-BeDD.ps1` and `BeDDSetup.psm1` (`Initialize-BeDDInstance`, `Get-BeDDInstance`, …) find the LeviLauncher instance of Minecraft 1.26.51 and set up whatever is missing: LeviLauncher (downloaded from its releases when not installed), LeviLamina (installed with lip, which is downloaded with its .NET runtime), LeviLauncher's loader in the game exe, and clones. Only the game install itself is left to a person: LeviLauncher opens and the script waits for it. `Start-BeDDGame.ps1`, `clone-instance.ps1` and `tools/dev.ps1` run the same setup, and the harness shim exports it. Overrides: `BEDD_INSTANCE`, `BEDD_VERSIONS_DIR`, `BEDD_LAUNCHER_DATA`, `BEDD_LEVILAUNCHER`, `BEDD_LIP`.
- `Start-BeDDGame.ps1 -Slot N`; `-Instance` is optional (the instance BeDD finds).
- `tools/build.ps1`: builds with xmake, installing xmake, LLVM and the Visual Studio C++ build tools with winget when missing.
- Ops for [bedboo](https://github.com/LiteLDev/bedboo)'s transport `bedd`, which drives this client with bedboo's mineflayer API. Each is off by default and answers `code:"disabled"` (naming its config key) while off; CONTRIBUTING.md has the protocol and the table of which packets the client owns:
  - **Tap** (config `tap`): `\\.\pipe\<pipeName>-tap` streams every game packet the client receives and an echo of the ones it sends, with `HELLO`/`LINK_UP`/`LINK_DOWN`/replay markers, on a remote server and (config `tapLoopback`, default on with `tap`) in singleplayer and LAN-host worlds, where packets are re-serialized and LAN guests' traffic is left out. A join journal (`tapJournalMiB`, default 128) replays a compacted copy of the session since `start_game` to a reader that attaches late, every sub-chunk included. While the tap is on the client asks servers not to use its blob cache, so every sub-chunk arrives with its data. The `tap` op and `state` (`hooks`, `stats.journal`, `stats.tapLoopback`) report it.
  - **Game ops** (config `gameHooks`), run on the client thread: `world` (screen, mouse grab, menu, the player's pose), `look` (absolute yaw/pitch), `input` (walk, jump, sneak, sprint through `ClientInputUpdateSystem`, whatever the key bindings, with a dead-man TTL), `slot`, `action` (drop, drop all, inventory, perspective, pause) and `button` (attack/use/pick released by game ticks or when the targeted block breaks). BeDD.psm1: `Get-BeDDWorld`, `Set-BeDDLook`, `Set-BeDDInput`, `Set-BeDDSlot`, `Invoke-BeDDAction`, `Set-BeDDButton`.
  - **`send`** (config `allowSend`, ids in `sendAllow`, default text and command_request): the local player sends a packet a script serialized; login, inventory_transaction, player_auth_input and item_stack_request are always refused. `Send-BeDDPacket`.
  - **`stack`** (config `allowStack`): the local player sends an item_stack_request a script serialized, with its request ids renamed to client ids (the reply maps them back), and asks the server for the whole inventory once a request is accepted so the game shows the result. `view:true` reports what the client shows. `Send-BeDDStack`.
- **Game speed** (`timescale` op, `Get-BeDDTimeScale`, `Set-BeDDTimeScale [-Scale] [-Paused]`, config `timeScale`): a world this game hosts runs at 0.05..20 times normal speed, the client and its local server together, or pauses; the reply comes once both sides apply it and reports the ticks per second measured on each (a local world reaches 400 at 20). Entering a world applies `timeScale` (default 1) and leaving one resets the client. On a remote server a change answers `code:"remote"`; on a server running BeDD the server leads (it sends level event 3007 SimTimeScale, which the client applies) and a change answers `code:"server_led"`. `Install-BeDDMod -TimeScale` and `tools/dev.ps1 -TimeScale` write the key.
- Several scripts can use a game's control pipe at once (config `pipeInstances`, default 4; `1` = one at a time as before). Window input is serialized between them, `state` reports `clients`, and a client that disconnects (or dies) has what it still holds released: its keys and mouse buttons, its `button` holds and its `input` override, and nothing another client holds. Mod code can tag per-client state with `currentPipeClient()`.
- Ops follow the game speed: "in a world" means a client tick within 20 measured tick intervals (at least 1 s, as before at 20 TPS), and `slot`, `action`, `button`, `look`, `send` and `stack` without `timeoutMs` wait longer by as much as the client ticks slower than 20 a second (explicit `timeoutMs` values stand). `input` can take `ttlTicks` instead of `ttlMs`: the override lasts that many client ticks at any speed (probe: `ticksLeft`); `Set-BeDDInput -TtlTicks`. `Set-BeDDLook`, `Send-BeDDPacket` and `Send-BeDDStack` send `timeoutMs` only when `-TimeoutMs` is given.
- Client + server mode, setup side: `Initialize-BeDDServer` (`BeDDSetup.psm1`) sets up a Bedrock Dedicated Server 1.26.51 with LeviLamina in `%LOCALAPPDATA%\BeDD\servers\<name>` (`BEDD_SERVERS_DIR`): lip installs LeviLamina's server package into an empty folder, which brings the official BDS with it. It writes `server.properties` from parameters (ports default to the first free pair from 19140/19141, offline mode, creative, cheats on) and installs the BeDD server module from `-ModuleDir` into `plugins\BeDD-server` with its `config.json` (`pipeName` default `BeDD-Server-<name>`, `timeScale`, `trace`). Idempotent, no prompts. `Start-BeDDServer.ps1` runs it with no window, its console in `logs\console.log`, waits for it and for BeDD's pipe, and returns `Process`, `PipeName`, `Port`, `Dir`, `LogPath`; `-Command` types into its console, `-Stop` stops it (`stop`, killed after a timeout). It refuses to start a server without the BeDD server module or with its `loopbackOnly` off (the module binds the server to 127.0.0.1, so Windows Firewall never asks on the desktop) unless `-AllowFirewallPrompt`; servers use the `raknet` transport, which `Join-BeDDServer` joins (BDS 1.26.51 logs that players need NetherNet; they do not), and listen on 127.0.0.1 with no LAN visibility, and a server whose module LeviLamina fails to load is stopped before it opens its network. `Get-BeDDServer` reports one. `Connect-BeDD` accepts a server's ping (no window). Docs: [Client and server modes](https://levimc.org/BeDD/guide/modes).

### Removed

- The PowerShell client and every script (see *Breaking*), the control pipe, the tap pipe and the manager pipe, `BEDD_MANAGER_PIPE`, and the config keys `pipeName`, `pipeInstances` and `managerScript`.
- The `bedd-client-windows-x64.zip` and `bedd-server-windows-x64.zip` release assets.
- Background mode as a switch, and every way to run a BeDD game with its own window: config `background`, `placement` and `manager` (0.4.0 brings back a `manager` key with another meaning, under *Added*); `Start-BeDDGame.ps1 -NoManager` and `BEDD_MANAGER`; `Install-BeDDMod -Placement` and `-NoManager`; `Set-BeDDBackground` and the pipe op `background`; `Set-BeDDWindow -Placement` and the `placement` field of the `window` op; Ctrl+Shift+F12; `tools/dev.ps1 -Placement` and `-NoBackground`.
- Taking a game over from the manager window: the "take over with my mouse and keyboard" and "hand back" menu items, `BeDDManager.ps1 -Game <pid> -Action show|hide` (only `close` is left) and the manager link ops `show` and `hide`. `ping`/`state` no longer report `background` and `takenOver`, nor the manager's `hello` and `list`.

### Fixed

- A game could stall for good in `enable()` and never announce its endpoint, most often with several games starting at once (about one launch in eight with three at a time; [#14](https://github.com/LiteLDev/BeDD/issues/14)): the hooking code allocates while the other threads are paused, and a thread paused inside `RtlAllocateHeap` or `RtlFreeHeap` left the heap's low-fragmentation front end busy, which locking the heap does not cover. A hook batch now walks every paused thread's stack and, while one is in a heap function, resumes them all and pauses again a moment later.
- A one-shot caller (send `button click`, close the connection) got `ok:true` and nothing happened: the closing connection released the button before the game saw it held. A `click`, a `holdTicks` hold and a `releaseOn` hold now run to their end (a `releaseOn` hold at most 1200 ticks after its connection closed), and the `input` override to its `ttlMs`/`ttlTicks`.
- `launch` from a checkout replaced a mod installed with `mod install --from <dir>` by the checkout's `bin\BeDD` without a word. `--from` now pins the instance to that folder (`mods\BeDD\source.pin`): `launch` keeps the mod current with it, and warns and leaves the mod alone when the folder has no build any more; an install without `--from` ends the pin.
- **A BeDD game is silent unless the user turns its sound on in the manager window**: config `mute` is ignored (`false` only logs a warning). A headless game is heard by nobody on purpose, and harnesses that wrote `"mute": false` played every game's sounds on the user's speakers. The game keeps its audio output (its master channel group is muted), so it has a silent entry in the Windows volume mixer: FMOD picks the output once, at init, and a game started on the NOSOUND output could never be heard.
- Nothing worked on a PC that differs from the author's: the scripts expected LeviLauncher at `Desktop\LeviLauncher.exe`, its instances in `%APPDATA%\levilauncher.exe\versions` (LeviLauncher's data folder setting was ignored), an instance named `1.26.51.01`, and ffmpeg in one user's winget folder. An instance never started from LeviLauncher also silently ran without its data isolation, since only LeviLauncher adds its loader to the game exe.
- An existing clone kept stale game files after its base instance was updated (`clone-instance.ps1` now refreshes them).
- `tools/dev.ps1` closed every Minecraft on the PC, including other runs' games; it only closes its own instance's now.

## [0.3.1] - 2026-10-30

### Changed

- The package is listed as Be.D.D. (`tooth.json` `info.name`), on LeviMC Mods too.

## [0.3.0] - 2026-10-30

### Changed

- **Renamed to Be.D.D. (Bedrock Deep Dive), after the H.D.D. of Zenless Zone Zero.** The repository is `LiteLDev/BeDD` and the lip package `github.com/LiteLDev/BeDD`; everything else follows, with no aliases for the old names:
  - mod folder and DLL `mods\BeDD\BeDD.dll`, build output `bin\BeDD\`, release asset `bedd-client-windows-x64.zip`;
  - control pipe `\\.\pipe\BeDD` (config `pipeName` default) and manager pipe `\\.\pipe\BeDD-Manager-<session id>`;
  - client `BeDD.psm1` with `Connect-BeDD`, `Disconnect-BeDD`, `Test-BeDD`, `Invoke-BeDD`, `Clear-BeDDInput` and `*-BeDD*` for every other `*-Headless*` cmdlet (`Send-BeDDKey`, `Get-BeDDState`, …); `Start-BeDDGame.ps1`, `BeDDManager.ps1`;
  - harness shim `Install-BeDDMod`, `Uninstall-BeDDMod`, `Register-BeDDNative`;
  - environment variables `BEDD_LABEL`, `BEDD_MANAGER`, `BEDD_PIPE`, `BEDD_RETURN_FOCUS`; harnesses use `BEDD_DIR` in place of `LEVI_HEADLESS_INPUT_DIR`.

### Added

- Config `mute` (default `true`): in background mode the game is silent. The mod hides focus loss from the game, so it never paused its audio, and headless games played menu music and sounds on the user's speakers. Taking a game over makes it audible again; `state` reports `audio`.

### Fixed

- A console window flashed on the desktop at every game start: LeviLamina starts its crash logger, `CrashLogger.exe`, as a console program, and the game has no console to give it. `Install-BeDDMod` and `Start-BeDDGame.ps1` (for background games) switch the instance's LeviLamina to its built-in crash logger (`modules.crashLogger.builtin`).

## [0.2.0] - 2026-10-29

### Added

- The manager window (`HeadlessManager.ps1`): one per logon session, started by the first `Start-HeadlessGame.ps1` (or the shim's `Start-Game`) and reused by every later run. Every headless game shows up there as a live picture instead of as a window of its own (off screen, no taskbar button, not in Alt+Tab), labelled with the project and worktree that started it. Closing the manager closes all its games (also when it is killed); right-click a game to take it over with the real mouse and keyboard, hand it back, open its log or close it. `-List`, `-Game <pid> -Action show|hide|close` and `-Shutdown` do the same from scripts. Config `manager` (default `true`), `Start-HeadlessGame.ps1 -Label/-NoManager`, `Install-HeadlessInputMod -NoManager`, `LEVI_HEADLESS_MANAGER=0`.
- `ping` and `state` report `managed` and `takenOver`.
- `state` reports `serverQueriesRefused`, and GameInput statistics report `virtualReadings`.

### Fixed

- A game could take the foreground for a moment when it started (with background mode on): the "focus gained" messages the mod sends activated the window when the game had been started from the user's foreground app (a terminal, an agent). They no longer activate it, and the user32 hooks are in place before the game creates its window.
- `enable()` could still hang for good while installing the hooks, most often with several games starting at once: a thread stopped by the hook pause while holding the process heap lock blocked the hooking code. The heap stays locked while the threads are paused now.
- Virtual clicks, wheel and camera were lost while nobody touched the real mouse (unattended runs stayed on the title screen with Play highlighted): GameInput has no mouse reading until the device reports input. The game now gets a virtual reading of the device instead.
- With `loopbackOnly`, a game could join a "LAN world" instead of the test world and hang at "Connecting to multiplayer game" (~97%): game servers queried through a proxy on the PC were listed as LAN worlds ahead of the test world. Game servers outside the PC are no longer queried.
- With `loopbackOnly`, outgoing TCP connections (WinHTTP) were bound to loopback and reached the internet only through a proxy on the PC. They are left alone now.
- `loopbackOnly` stays in force after the game is handed back (`Set-HeadlessBackground $false`, Ctrl+Shift+F12): sockets opened afterwards raised the firewall prompt.

## [0.1.3] - 2026-10-24

### Added

- A logo, and a recording of three games driven at once in the background, in the [LeviMC Mods gallery](https://levimc.org/mods/github.com/LiteLDev/BeDD/?tab=gallery).

### Changed

- The README is rewritten for people writing test scripts. How it works inside, the pipe protocol and build notes moved to [CONTRIBUTING.md](CONTRIBUTING.md).

## [0.1.2] - 2026-10-23

### Added

- Loopback-only sockets (`loopbackOnly`, on by default): in background mode `bind()` to 0.0.0.0/:: is turned into a loopback bind, so a new game instance (a new exe path) no longer raises the Windows Firewall "allow access" prompt that stopped unattended runs. Outgoing connections (local servers, the internet) are unaffected; nothing outside the PC can reach a test game. `state` reports `loopbackRebinds`.

- Safety net in the `Start-Game` wrapper: worlds of the instance written in the last 15 minutes (the test world a harness just restored) are made single-player before the game starts, so a harness that forgot `Set-WorldSinglePlayer` no longer breaks other projects' parallel runs with "Blaze". Older worlds are never touched.

## [0.1.1] - 2026-10-23

### Added

- Exclusive signaling lock also waits until no `Minecraft.Windows` process is left, so games started outside the lock cannot break online-multiplayer runs.
- Machine-wide signaling lock in `harness-shim.ps1`: every headless game holds it shared from `Start-Game` to `Stop-Game`; runs that join a server over NetherNet set `$script:ExclusiveSignaling = $true` and get the machine to themselves (each game's sign-in to the signaling service knocks out the previous one).

### Fixed

- Virtual mouse clicks, wheel notches and camera moves arrived once per mouse device (twice on a PC with two mice): the virtual state now goes to one device and the others report idle.
- `enable()` could hang while installing the hooks: all hooks of a batch are now installed during a single thread pause, and nothing is logged while threads are paused.

## [0.1.0] - 2026-10-22

### Added

- Control pipe (`\.\pipe\<pipeName>`, JSON lines) with `ping`, `state`, `key`, `text`, `mouse`, `raw`, `release`, `focus`, `window`, `background` and `flush`; input ops reply once the game thread has processed the input.
- Keyboard, text and pointer position dispatched through the game's own window procedure (subclassed window).
- Virtual GDK GameInput mouse (v2 `IGameInputReading` hooks): buttons, wheel and camera in menus and in the world; the real mouse and keyboard no longer reach a background game.
- Background mode: focus-loss messages swallowed (no pause), real client-area input swallowed, `ClipCursor`/`SetCursorPos`/`GetCursorPos`/`GetAsyncKeyState`/`GetKeyState`/`GetKeyboardState`/`GetForegroundWindow`/... report a virtual state, window activation hooks keep the game out of the foreground. Ctrl+Shift+F12 on the real keyboard turns it off.
- PowerShell client `HeadlessInput.psm1` (input, screenshots via `PrintWindow`, per-instance pipes).
- `harness-shim.ps1`: drop-in replacement of the usual LeviLauncher harness helpers, plus redirects for harness C# input classes and `Set-WorldSinglePlayer` (parallel instances share one signaling-service ID and knock each other out of multiplayer worlds: "An error has occurred", code "Blaze").
- `Start-HeadlessGame.ps1` (start an instance without activating it) and `clone-instance.ps1` (cheap clone instances for parallel games).
- Trace mode: message, API-hook and GameInput statistics, and every input event that reaches the game, marked synthetic or real.

[Unreleased]: https://github.com/LiteLDev/BeDD/compare/v0.6.1...HEAD
[0.6.1]: https://github.com/LiteLDev/BeDD/compare/v0.6.0...v0.6.1
[0.6.0]: https://github.com/LiteLDev/BeDD/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/LiteLDev/BeDD/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/LiteLDev/BeDD/compare/v0.3.1...v0.4.0
[0.3.1]: https://github.com/LiteLDev/BeDD/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/LiteLDev/BeDD/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/LiteLDev/BeDD/compare/v0.1.3...v0.2.0
[0.1.3]: https://github.com/LiteLDev/BeDD/compare/v0.1.2...v0.1.3
[0.1.2]: https://github.com/LiteLDev/BeDD/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/LiteLDev/BeDD/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/LiteLDev/BeDD/releases/tag/v0.1.0
