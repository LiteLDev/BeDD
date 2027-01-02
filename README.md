# Be.D.D.

<img src="https://levimc.org/BeDD/logo.png" alt="" width="128" align="right">

English | [简体中文](README.zh-CN.md)

[![Release](https://img.shields.io/github/v/release/LiteLDev/BeDD)](https://github.com/LiteLDev/BeDD/releases)
[![License](https://img.shields.io/github/license/LiteLDev/BeDD)](COPYING.LESSER)
[![Docs](https://img.shields.io/badge/docs-levimc.org%2FBeDD-blue)](https://levimc.org/BeDD/)

Be.D.D. (Bedrock Deep Dive, after the H.D.D. of Zenless Zone Zero) runs end-to-end tests of
[LeviLamina](https://github.com/LiteLDev/LeviLamina) client mods **in the background**: your script plays
Minecraft Bedrock over a local WebSocket while your mouse, keyboard and windows stay yours, several games at once.
It is a testing toolkit, not a mod for players: `BeDD.exe` (manager window and command line) clones, starts and
shows the games and puts a client-side LeviLamina module into each one for a run.

**Documentation: <https://levimc.org/BeDD/>**

<p align="center"><img src="https://levimc.org/BeDD/showcase/desktop.webp" alt="Three headless Minecraft games react to a test script in the manager window" width="100%"></p>

> [!WARNING]
> A game with Be.D.D. in its `mods\` folder ignores your real mouse and keyboard and shows up only in the manager
> window. Do not leave it in a game you play.

## Install

Run `bedd-windows-x64-setup.exe` from the [releases](https://github.com/LiteLDev/BeDD/releases): per user, no
administrator rights, into `%LOCALAPPDATA%\Programs\BeDD`, `BeDD.exe` on `PATH`, **BeDD** in the Start menu.
`bedd-windows-x64.msi` is the same for silent installs (`msiexec /i bedd-windows-x64.msi /qn`);
`bedd-windows-x64.zip` needs no installer. Each contains:

| | |
|---|---|
| `BeDD/BeDD.exe` | the app: manager window and command line |
| `BeDD/scrcpy-server.jar`, `BeDD/scrcpy-LICENSE.txt` | Android preview server and its license; keep both beside `BeDD.exe` |
| `BeDD/mod/BeDD/` | the default (`1.26.60`) client module `BeDD.exe` puts into a game for a run |
| `BeDD/mod/BeDD-server/` | the default (`1.26.60`) module for a Bedrock Dedicated Server (client and server mode) |
| `BeDD/spec/` | `bedd.asyncapi.yaml`, the WebSocket protocol |

For Android, `bedd_android-<version>-arm64-v8a.levipack` (with its `.sha256` checksum) is the native ARM64
PreLoader module for Android LeviLauncher, downloaded automatically by `BeDD.exe android mod install --download`.

On Windows, BeDD can clone a GDK base from [LeviLauncher](https://github.com/LiteLDev/LeviLauncher) (LL, 1.1 or newer) or a BeDD v2-compatible [CopperGolemLauncher](https://github.com/copper-lamp/CopperGolemLauncher) (CGL). BeDD runs its own clone and leaves the base untouched. Use CGL to debug with different Xbox accounts at the same time.

BeDD supports Minecraft Bedrock **1.26.10**–**1.26.60** (GDK). Prebuilt Windows releases ship the default **1.26.60** (LeviLamina **26.60.x**) module;
**1.26.10**–**1.26.51** can be built from source (`xmake f -y --mc_version=26.40 && xmake -y`) into
`mod/versions/<game>/` or `bin/versions/<game>/` and targeted with `--mc-version <ver>`. Not a lip package, not on
LeviMC Mods; only the test PC needs it.

## Quick start

```
BeDD.exe launch --slot 2 --json
```

Starts the game of slot 2 headless in the manager window without taking the focus, waits until its WebSocket
listens, prints `pid`, `instance`, `url`, `token` and `label` (also in `%LOCALAPPDATA%\BeDD\run\<pid>.json`) and exits; the
game keeps running. `--detach` returns as soon as the process starts, with `url` and `token` null (read them from
that file or `BeDD.exe ps --json` once the game is up).

The shortcut above uses LL, as does the getting-started tutorial. To use CGL, open PowerShell in the matching Windows x64 integration bundle. Have a LeviLamina runtime and BeDD mod matching the base, then sign in to two test accounts in CGL:

```powershell
. .\Use-BeDD.ps1 -Authorize
& $BeDD instance list --bases --source cgl --all
& $BeDD account list --source cgl --json
$base = "base ID"
$first = "first account alias"
$second = "second account alias"
& $BeDD launch --source cgl --base $base --account $first --slot 1 --label player-a --timeout 4m
& $BeDD launch --source cgl --base $base --account $second --slot 2 --label player-b --timeout 4m
& $BeDD ps --all
```

Replace `$base` with a usable base ID and the account variables with the `id` values from the account list, not gamertags. Find the two windows by label in Manager and check their in-game gamertags. Neither launch changes the CGL default account. If an account needs sign-in, sign in again in CGL first. When finished, stop each instance by PID and run `. .\Use-BeDD.ps1 -Revoke`.

Drive the game in this order. A `ui` view gives exact game data in a few hundred characters. Screenshots are
larger, and pixel coordinates can change when the layout shifts.

1. **[bedboo](https://github.com/LiteLDev/bedboo)** (`npm i bedboo`), a mineflayer-style bot on the real client:

   ```js
   import { execFileSync } from 'node:child_process';
   import bedboo from 'bedboo';
   const { url, token } = JSON.parse(execFileSync('BeDD.exe', ['launch', '--slot', '2', '--json']));
   const bot = bedboo.createBot({ transport: 'bedd', bedd: { url, token } });
   bot.once('spawn', () => bot.chat('hello'));
   ```

   Without bedboo, send its ops yourself: `world`, `look`, `input`, `slot`, `action`, `button`, `settings`, `send`, `stack`,
   `timescale`, `join`, `tap`, `dig`. A request `{id, op, ...}` gets `{id, ok:true, ...}` or `{id, ok:false, error, code}`
   once the game has handled it (Node 22+):

   ```js
   const ws = new WebSocket(`${url}?token=${token}`), waiting = new Map(); let id = 0;
   ws.onmessage = (e) => { const m = JSON.parse(e.data); waiting.get(m.id)?.(m); waiting.delete(m.id); };
   const call = (op, args = {}) => new Promise((r) => { waiting.set(++id, r); ws.send(JSON.stringify({ id, op, ...args })); });
   await new Promise((r) => { ws.onopen = r; });
   console.log(await call('ping'), await call('world')); // modes on offer; screen and player
   ```

2. **`ui`** for menus and screens bedboo does not cover. On Windows, `await call('ui')` returns
   `{ok, view, screen, truncated, revision}`, one line per control, `[ref]` on what takes an action:

   ```
   screen start_screen
   - button "Play" [e1]
   - button "Settings" [e2]
   - text "v26.60/LeviLamina-26.60.5"
   under: toast_screen, debug_screen, cubemap_background_screen
   ```

   `await call('ui', { action: 'click', ref: 'e1' })` clicks Play. Windows also supports `setText` and `scroll`;
   Android supports `tap` and `scroll`. On both platforms, `ui` actions and `mouse` also
   accept `{ find: 'Play', role: 'button' }` in place of `ref`. `role` is optional. Matching ignores case and tries
   exact matches before substrings. No match gives `not_found`; `ambiguous` lists `candidates` as Windows lines
   or Android objects with `ref`, `role` and `text`.

   `await call('ui', { since: 'latest' })` compares with this connection's last revision. You can also pass an
   earlier `revision`. A missing or expired revision returns `full: true` with the current view.

   - **Windows** keeps 16 text revisions (`'r12'`, etc.) across connections. `changed` reports whether the view
     changed; `diff` lists changed lines (`+`, `-`, `~`). If the front screen can be read in time, actions return its revision and a diff
     for changes on the same screen, or `view` when the screen changes.
   - **Android** reads return ordered `nodes` and an increasing integer `revision`. Each connection has its own
     refs and keeps 16 revisions. With `since`, `changed` and a `diff` array replace `nodes`; each change has
     `op` (`add`, `remove` or `update`), `ref` and optionally `node`. For `add` and `update`, `index` is the
     zero-based position in the resulting `nodes` array. Comparing across sources or named scenes, or requesting `full: true`,
     returns `full: true` with `nodes`. Verified actions return the unfiltered post-action revision and a `diff`
     on the same screen, or `full: true` with `nodes` for `outcome: 'closed'`.

   For Windows actions and Android reads or actions with over 40 changes, `diff` contains the first 40. The same
   reply includes `truncated: true`, `full: true` and the complete, uncapped `view` or `nodes`. Use that full result.

   `observeMs` limits verification after input (default 150 ms, range 0–5000). Each read fits within the remaining
   time. Verification stops at the deadline or on change; Windows may take one settling read, and Android keeps
   the same source. Check `outcome`: `changed`, `unchanged`, `closed` or `unverified` (zero budget or unreadable UI).
3. **Simulated input**, last resort: `key`, `text`, `mouse`, `raw`, `release`, `flush`, `focus`, `window`,
   `screenshot`.

Send the actions you already know in one request, and let the game tell you when it is ready instead of polling:
`await call('steps', { steps: [{ op: 'ui', action: 'click', find: 'Play' }, { op: 'wait', until: { screen: '/play/all' } }], observe: { ui: {} } })`.

`steps` checks up to 64 steps before starting and stops on the first failure. Delays, actions, waits and
the final `observe` share 60 seconds. On Windows, the input lock covers the whole batch, including `look`
and `input`; reads and standalone waits can still run. A `wait` succeeds only if all conditions hold before
its deadline (`timeoutMs`: default 5000, maximum 60000). On timeout, `last` shows the most recent readings.

```js
await call('steps', {
  steps: [{ op: 'wait', until: { inLevel: true, ticks: 2 }, timeoutMs: 10000 }],
  observe: { world: { fields: ['topScreen', 'tick', 'player.eye.x', 'player.rot'] } }
});
```

`world.fields` and `observe.world.fields` keep the requested nesting. A missing player stays `null`;
unknown fields return `bad_args`. `until.tick` is an absolute threshold and `until.ticks` is relative;
choose one. Windows uses client ticks. Android hybrid uses `levelTick` when present, otherwise native
update count `ticks`. A relative wait starts at the first sample and resets its baseline if the source changes.
The proxy keeps native fields, including `dimension` when available, and maps `screen` to `topScreen`,
`inGame && localPlayer` to `inLevel`, and `pos`, `rot` and `slot` to `player.eye`, `player.rot` and `player.slot`.

Check `ping.features` for `steps`, `wait`, `uiSince`, `uiFind` and `worldFields`. The Android proxy adds
enabled native flags and keeps the original boolean map in `nativeFeatures`. ADB-only targets support
`ui` and `ms` waits. `screen` needs a name or URL, which ADB-only dumps can omit. `world`, `inLevel`
and tick conditions require hybrid mode.

### Inspect, move and dig

Check `ping.features` for `worldTarget`, `inputUntil` and `dig`. Windows clients expose all three
(`gameHooks` required). Android hybrid lists each enabled native capability separately; `hasHeldItem`
covers the selected stack. With an older module, the proxy rejects unadvertised `input.until` and `dig`
with `unsupported`, including in `steps`.

```js
await call('world', { fields: ['player.heldItem', 'player.target'] });
await call('input', { move: { z: 1 }, until: { distance: 3, ticks: 60 }, timeoutMs: 5000 });
await call('dig', { block: { x: 10, y: 64, z: -3 } });
```

- `player.heldItem` is `{name, count}` or `null`. `player.target` is a block (`type`, `x`, `y`, `z`,
  `face`), an entity (`type: "entity"`) or `null`. Windows can include `runtimeId` and `entityType`;
  Android's `entityId` is local. The proxy keeps the raw `target` and maps `type: "none"` to `null`
  under `player`. The same fields work in `steps.observe.world.fields`.
- `input.until` stops at the first match: horizontal `distance`, `position: {x, z, within}` (radius
  defaults to 0.5), or elapsed `ticks`. Omit `ttlMs` and `ttlTicks`. Success returns `reached: true`,
  `moved`, `ticks` and `position`.
- `dig` aims at the requested block or uses the current target. It verifies the hit before pressing
  attack (`refused` on mismatch). Only a change to the original block gives `broken: true`, `block`
  and `ticks`. Moving off an unchanged block gives `refused`.

Both actions share the remaining `steps` budget and take `timeoutMs` (default 10000, maximum 60000).
Expiry returns `timeout`, release or replacement returns `busy`, and leaving the world returns
`not_in_level`. Closing the caller's socket cancels its pending action without releasing a replacement.
Loss of the Android upstream connection returns `upstream_unavailable`.

Protocol: [`spec/bedd.asyncapi.yaml`](spec/bedd.asyncapi.yaml) (AsyncAPI 3.0) and the
[WebSocket reference](https://levimc.org/BeDD/reference/websocket).

## Agents (MCP)

`BeDD.exe agent mcp` is a [Model Context Protocol](https://modelcontextprotocol.io) server on stdio for AI agents
(Claude Code, Cursor, Codex, ...). Register it as a command, e.g. `claude mcp add bedd -- BeDD.exe agent mcp`, or in an
`mcp.json`: `{"mcpServers": {"bedd": {"command": "BeDD.exe", "args": ["agent", "mcp"]}}}`. It drives the running
games with four tools:

| Tool | Does |
|---|---|
| `game` | lists the running games, selects one (pid, instance or label); the only running game is selected by itself |
| `observe` | a world line and the UI of the screen in front: the whole view once, then only what changed; a screenshot (an image) on request |
| `act` | several steps in one call (`click`, `type`, `key`, `move` with `distance`, `look`, `slot`, `dig`, `command`, `wait`, ...), stopping at the first that fails, then what changed |
| `wait` | until a screen, a text shows or is gone, a world, some ticks: one reply instead of observing in a loop |

`--pid`, `--instance` or `--label` pick the game up front. If it disconnects, select again with `game.select`
(numeric PID or string). A session never silently switches games.

Send one JSON-RPC object per line. Call `initialize` with `protocolVersion`, `capabilities` and `clientInfo`
(`name`, `version`), check the negotiated version, then send `notifications/initialized`. Supported versions:
`2025-11-25`, `2025-06-18` and `2024-11-05`. The two newer versions add titles, annotations and `structuredContent`.
`2025-03-26` and JSON-RPC batches are unsupported. `tools/list` gives the accepted schemas. Omit `arguments`
only for `game` or `observe`; otherwise pass an object. `wait` needs a condition (`text` and `gone` are exclusive).

- `observe` supports `fields` with `worldFields`, `role`, `maxNodes`, and compact screenshots. Check `ui.revision`
  and `ui.truncated`; retry with `full:true` or narrow by `find` or `ref`. Android `ref` selects one exact node.
  Android reports native `pos`; `heldItem` needs `hasHeldItem` and `target` needs `worldTarget` (Windows: `worldTarget` for both).
- `act` checks all steps first. Use a ref (`e1`, `json-1`, `ore-2`, `n3`) or a name (`uiFind` on Android).
  Android `type.into` clicks, types at the cursor and optionally presses Enter. `move.to.within` is a positive
  radius (default 0.5). `move` requires `inputUntil` and accepts `timeoutMs` 1–60000; `dig` requires `dig`
  and accepts 100–60000. Older games use sequential steps and polling under one 60-second budget.
  If observation fails, `isError` can be true even with `actionOk:true`. Check `executed` and `completed` before retrying.

## Commands

`BeDD.exe help` lists every command. Every command takes `--json`, prints only its result on stdout and exits
non-zero with a hint on failure. `BeDD.exe ps` lists running games (`--json`: with `url`, `token`);
`BeDD.exe stop --pid <pid>` closes one (`stop <instance>`: the games of an instance).

- **Several games**: `launch --slot 3 --label settings --json` per game; each slot has its own clone and WebSocket.
  Find your game by its `instance` (`ps --json`), never by the name `Minecraft.Windows`. Make test worlds
  single-player (`BeDD.exe world singleplayer <instance> [<world folder>]`): games on one PC share an online sign-in, and multiplayer
  worlds opened at once fail with "An error has occurred" (code "Blaze").
- **Client and server**: `BeDD.exe server init|start|stop s1` runs a Bedrock Dedicated Server with BeDD's server
  module next to the game, whose speed it leads ([modes](https://levimc.org/BeDD/guide/modes)).
- **Manager window**: `BeDD.exe` without arguments (the first `launch` starts it) shows PC games as DWM thumbnails
  (`DwmRegisterThumbnail`) without taking focus. Closing it closes every game in it (it asks first); a game it does not attach within
  30 s, or loses, closes itself. `BeDD.exe manager open|status|stop`.
- **Android (VM and physical devices)**: `BeDD.exe android` drives emulators and devices over ADB with the same
  WebSocket protocol: `android devices`, `android attach`, `android vm setup|list|create|config|auth|start|stop|remove`
  (pure-C# SDK, emulator, and Play Store image setup; no Android Studio or Java), `android mod install [--download]`
  (local build or GitHub Releases), and `android launch --avd <name> --version <ver> --json` (checks Google sign-in,
  syncs the mod and launches LeviLauncher directly).
  - **Preview**: On both emulators and physical devices, `scrcpy-server` v3.3.4 streams H.264 video to BeDD,
    which decodes it with Windows Media Foundation. The Android mod keeps the `screenshot` RPC for one-shot captures.
  - **Emulator visibility**: By default, BeDD starts the emulator with `-no-window` and shows it only in Manager.
    `--headless` also uses `-no-window` and hides the emulator from Manager. Use `--window` to open the emulator's
    own window for maintenance.
- **Harness**:

  ```
  BeDD.exe instance clone --slot 2 --json           # where the clone is (its mods\ and worlds)
  BeDD.exe mod install 1.26.60.05-2                 # the BeDD module; settings: mod config
  BeDD.exe world singleplayer 1.26.60.05-2 <world>  # after restoring your test world
  BeDD.exe launch --slot 2 --json                   # url + token
  BeDD.exe stop 1.26.60.05-2; BeDD.exe mod uninstall 1.26.60.05-2
  ```

  Deploy your own mod into the clone's `mods\` too, and keep `BeDD` out of any "move other mods aside" step.
  [BeetrootSkin](https://github.com/MiracleForest/BeetrootSkin/tree/main/tools/e2e) and
  [AlleviatedBackpacks](https://github.com/MiracleForest/AlleviatedBackpacks/tree/main/tools/e2e) have complete
  harnesses.

Settings (`mods\BeDD\config\config.json` of the clone): [Configuration](https://levimc.org/BeDD/guide/configuration).
The token is the boundary: whoever has it can do what the signed-in player can; it is written only to
`%LOCALAPPDATA%\BeDD\run\<pid>.json`, readable by your user alone.

Building, the protocol internals and contributing: [CONTRIBUTING.md](CONTRIBUTING.md#development).

## License

[LGPL-3.0-or-later](COPYING.LESSER) © LeviMC. GameInput interface layouts follow Microsoft's public `GameInput.h`
(v2); no Microsoft code is included.
