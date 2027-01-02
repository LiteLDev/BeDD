# Be.D.D.

<img src="https://levimc.org/BeDD/logo.png" alt="" width="128" align="right">

[English](README.md) | 简体中文

[![Release](https://img.shields.io/github/v/release/LiteLDev/BeDD)](https://github.com/LiteLDev/BeDD/releases)
[![License](https://img.shields.io/github/license/LiteLDev/BeDD)](COPYING.LESSER)
[![Docs](https://img.shields.io/badge/%E6%96%87%E6%A1%A3-levimc.org%2Fzh--Hans%2FBeDD-blue)](https://levimc.org/zh-Hans/BeDD/)

Be.D.D.（Bedrock Deep Dive，得名自《绝区零》的 H.D.D.）让 [LeviLamina](https://github.com/LiteLDev/LeviLamina)
客户端模组的端到端测试**在后台跑**：脚本通过本机 WebSocket 玩 Minecraft 基岩版，你的鼠标、键盘和窗口照常归你用，
还能同时开多个游戏。它是测试工具，不是给玩家的模组：`BeDD.exe`（管理窗口和命令行）负责克隆、启动和显示游戏，并在每次运行时
往每个游戏里放一个客户端 LeviLamina 模块。

**文档：<https://levimc.org/zh-Hans/BeDD/>**

<p align="center"><img src="https://levimc.org/BeDD/showcase/desktop.webp" alt="管理窗口里的三个无头 Minecraft 游戏跟着测试脚本动" width="100%"></p>

> [!WARNING]
> `mods\` 目录里有 Be.D.D. 的游戏不理会你真实的鼠标和键盘，只显示在管理窗口里。别把它留在你平时玩的游戏里。

## 安装

从 [Releases](https://github.com/LiteLDev/BeDD/releases) 运行 `bedd-windows-x64-setup.exe`：按用户安装，不需要管理员权限，
装到 `%LOCALAPPDATA%\Programs\BeDD`，`BeDD.exe` 加进 `PATH`，开始菜单加 **BeDD**。`bedd-windows-x64.msi` 内容相同，
用于静默安装（`msiexec /i bedd-windows-x64.msi /qn`）；`bedd-windows-x64.zip` 不用安装。每个都包含：

| | |
|---|---|
| `BeDD/BeDD.exe` | 应用本身：管理窗口和命令行 |
| `BeDD/scrcpy-server.jar`、`BeDD/scrcpy-LICENSE.txt` | Android 预览服务端及其许可证，两个文件都要与 `BeDD.exe` 放在同一目录 |
| `BeDD/mod/BeDD/` | `BeDD.exe` 每次运行时放进游戏的默认（`1.26.60`）客户端模块 |
| `BeDD/mod/BeDD-server/` | 基岩版专用服务器用的默认（`1.26.60`）模块（客户端与服务端模式） |
| `BeDD/spec/` | `bedd.asyncapi.yaml`，WebSocket 协议 |

Android 端另行发布 `bedd_android-<version>-arm64-v8a.levipack`（附 `.sha256` 校验文件），即 Android
LeviLauncher 的原生 ARM64 PreLoader 模块，可通过 `BeDD.exe android mod install --download` 自动下载。

Windows 版 BeDD 支持从 [LeviLauncher](https://github.com/LiteLDev/LeviLauncher)（LL，1.1 或更新版本）或兼容 BeDD v2 的 [CopperGolemLauncher](https://github.com/copper-lamp/CopperGolemLauncher)（CGL）选择 GDK 基座。BeDD 在自己的克隆中运行游戏，不改写基座。需要让不同 Xbox 账号同时进入游戏做调试时，选 CGL。

BeDD 支持基岩版 **1.26.10**–**1.26.60**（GDK）。 预编译 Windows 发行版内置默认
**1.26.60**（LeviLamina **26.60.x**）模块；**1.26.10**–**1.26.51** 可从源码构建
（`xmake f -y --mc_version=26.40 && xmake -y`）到 `mod/versions/<game>/` 或 `bin/versions/<game>/`，并通过
`--mc-version <ver>` 指定。不是 lip 包，不在 LeviMC 模组上架；只有测试机需要它。

## 快速上手

```
BeDD.exe launch --slot 2 --json
```

在管理窗口里无头启动 2 号槽位的游戏，不抢焦点；等 WebSocket 开始监听，输出 `pid`、`instance`、`url`、`token` 和 `label`
（也写在 `%LOCALAPPDATA%\BeDD\run\<pid>.json`）后退出；游戏继续运行。`--detach` 在进程一启动就返回，`url` 和 `token` 为 null
（游戏起来后从该文件或 `BeDD.exe ps --json` 读取）。

上面的简写使用 LL，这也是官网入门教程里的启动器。若用 CGL，在配套 Windows x64 联调包中打开 PowerShell，准备与基座同版本的 LeviLamina 运行库和 BeDD 模组。在 CGL 里登录两个测试账号后运行：

```powershell
. .\Use-BeDD.ps1 -Authorize
& $BeDD instance list --bases --source cgl --all
& $BeDD account list --source cgl --json
$base = "基座 ID"
$first = "账号 A 的别名"
$second = "账号 B 的别名"
& $BeDD launch --source cgl --base $base --account $first --slot 1 --label player-a --timeout 4m
& $BeDD launch --source cgl --base $base --account $second --slot 2 --label player-b --timeout 4m
& $BeDD ps --all
```

把 `$base` 换成 `usable: true` 的基座 ID，两个账号变量填账号列表返回的 `id`（别名，不是玩家名）。在 Manager 里用标签找到两个窗口，分别核对游戏内玩家名。两次启动不会切换 CGL 的默认账号。账号显示需要重登时，先回 CGL 补登录。用完可按 PID 停止对应实例，再运行 `. .\Use-BeDD.ps1 -Revoke` 撤销授权。

按这个顺序驱动游戏。一个 `ui` 视图只需几百个字符就能给出准确的游戏数据。截图更大，而且界面布局一变，原来的像素坐标就可能失效。

1. **[bedboo](https://github.com/LiteLDev/bedboo)**（`npm i bedboo`），在真实客户端上运行的 mineflayer 风格机器人：

   ```js
   import { execFileSync } from 'node:child_process';
   import bedboo from 'bedboo';
   const { url, token } = JSON.parse(execFileSync('BeDD.exe', ['launch', '--slot', '2', '--json']));
   const bot = bedboo.createBot({ transport: 'bedd', bedd: { url, token } });
   bot.once('spawn', () => bot.chat('hello'));
   ```

   不用 bedboo 时自己发它的操作：`world`、`look`、`input`、`slot`、`action`、`button`、`settings`、`send`、`stack`、
   `timescale`、`join`、`tap`、`dig`。请求 `{id, op, ...}` 在游戏处理完后得到 `{id, ok:true, ...}` 或
   `{id, ok:false, error, code}`（Node 22+）：

   ```js
   const ws = new WebSocket(`${url}?token=${token}`), waiting = new Map(); let id = 0;
   ws.onmessage = (e) => { const m = JSON.parse(e.data); waiting.get(m.id)?.(m); waiting.delete(m.id); };
   const call = (op, args = {}) => new Promise((r) => { waiting.set(++id, r); ws.send(JSON.stringify({ id, op, ...args })); });
   await new Promise((r) => { ws.onopen = r; });
   console.log(await call('ping'), await call('world')); // modes on offer; screen and player
   ```

2. **`ui`**，用于 bedboo 覆盖不到的菜单和界面。在 Windows 上，`await call('ui')` 返回
   `{ok, view, screen, truncated, revision}`，每个控件一行，能执行动作的带 `[ref]`：

   ```
   screen start_screen
   - button "Play" [e1]
   - button "Settings" [e2]
   - text "v26.60/LeviLamina-26.60.5"
   under: toast_screen, debug_screen, cubemap_background_screen
   ```

   `await call('ui', { action: 'click', ref: 'e1' })` 点击 Play。Windows 还支持 `setText` 和 `scroll`，Android 还支持
   `tap` 和 `scroll`。两端的 `ui` 动作和 `mouse` 都可用 `{ find: 'Play', role: 'button' }` 代替 `ref`，其中 `role` 可选。
   匹配时忽略大小写，先尝试完全匹配，无结果时再查子串。无匹配返回 `not_found`，多个匹配返回 `ambiguous`，
   `candidates` 在 Windows 上列出控件文本行，在 Android 上列出带 `ref`、`role` 和 `text` 的对象。

   `await call('ui', { since: 'latest' })` 与本连接上一次返回的版本比较。也可传入之前的 `revision`。
   指定版本不存在或已过期时，返回 `full: true` 和当前视图。

   - **Windows** 的所有连接共保留最近 16 个文本版本（如 `'r12'`）。`changed` 表示视图是否有变化，`diff` 逐行
     列出变化（`+`、`-`、`~`）。动作在时限内读到前台界面后返回其版本；同一界面内的变化用 `diff` 表示，切换界面则返回 `view`。
   - **Android** 读取时返回有序的 `nodes` 和单调递增的整数 `revision`。各连接的 `ref` 相互隔离，各自保留最近 16 个版本。
     指定 `since` 后，通常返回 `changed` 和 `diff` 数组，省略 `nodes`。每项包含 `op`（`add`、`remove` 或 `update`）、
     `ref` 和可选的 `node`。`add`、`update` 还包含 `index`，表示节点在变更后的 `nodes` 数组中的位置，从 0 开始。
     比较的来源或场景名不同，或请求 `full: true` 时，返回 `full: true` 和 `nodes`。验证成功的动作返回操作后未经过滤的视图版本，
     同一界面返回 `diff`，`outcome: 'closed'` 时返回 `full: true` 和 `nodes`。

   Windows 动作、Android 读取或动作的变化超过 40 项时，`diff` 只列前 40 项。同一回复带有 `truncated: true`、
   `full: true` 和完整、未截断的 `view` 或 `nodes`，直接使用这份完整结果即可。

   `observeMs` 限定输入后的验证时间（默认 150 毫秒，范围 0–5000）。每次读取都受剩余时间限制，检测到变化或到期
   即停止。Windows 可在期限内再读一次，等待界面稳定；Android 始终读取同一来源。`outcome` 为 `changed`、
   `unchanged`、`closed` 或 `unverified`（时间设为 0 或无法读取界面）。
3. **模拟输入**，最后手段：`key`、`text`、`mouse`、`raw`、`release`、`flush`、`focus`、`window`、`screenshot`。

已知的动作放进一个请求里一起发送，并让游戏在就绪时回复，而不是轮询：
`await call('steps', { steps: [{ op: 'ui', action: 'click', find: 'Play' }, { op: 'wait', until: { screen: '/play/all' } }], observe: { ui: {} } })`。

`steps` 执行前先检查所有步骤（最多 64 步），遇到失败即停止。步骤间延迟、动作、等待和最后的 `observe`
共用 60 秒。Windows 在整个批次内持有输入锁，`look` 和 `input` 也受此锁约束；读取和单独的 `wait` 仍可并行。
`wait` 要求所有条件在截止前同时成立（`timeoutMs` 默认 5000，最大 60000），超时后可在 `last` 查看最近读到的状态。

```js
await call('steps', {
  steps: [{ op: 'wait', until: { inLevel: true, ticks: 2 }, timeoutMs: 10000 }],
  observe: { world: { fields: ['topScreen', 'tick', 'player.eye.x', 'player.rot'] } }
});
```

`world.fields` 与 `observe.world.fields` 保留所选字段的嵌套结构。没有玩家时 `player` 保持为 `null`，
未知字段返回 `bad_args`。`until.tick` 指定绝对数值，`until.ticks` 指定增量，二者互斥。Windows 使用客户端刻数。
Android 混合模式优先使用 `levelTick`，仅在缺少该字段时使用原生更新计数 `ticks`。相对等待以第一次采样为基准，
计数来源变化时重新取基准。代理保留原生字段（包括可用时的 `dimension`），将 `screen` 映射为 `topScreen`，
将 `inGame && localPlayer` 映射为 `inLevel`，将 `pos`、`rot`、`slot` 分别映射为 `player.eye`、`player.rot`、`player.slot`。

可通过 `ping.features` 检查 `steps`、`wait`、`uiSince`、`uiFind` 和 `worldFields`。Android 代理还会加入已启用的
原生能力名，并在 `nativeFeatures` 中保留原始布尔值表。纯 ADB 模式支持 `ui` 和 `ms`；`screen` 需要界面名或 URL，
纯 ADB 读取时可能拿不到这两项。
`world`、`inLevel` 和刻数条件需要混合模式。

### 查看手持物与准星目标、移动和挖掘

在 `ping.features` 中检查 `worldTarget`、`inputUntil` 和 `dig`。Windows 客户端列出这三项（需开启
`gameHooks`）。Android 混合模式按原生模块实际启用的能力逐项列出，`hasHeldItem` 表示可读取手持物。
旧版模块未声明 `inputUntil` 或 `dig` 时，代理对相应请求返回 `unsupported`，在 `steps` 中也一样。

```js
await call('world', { fields: ['player.heldItem', 'player.target'] });
await call('input', { move: { z: 1 }, until: { distance: 3, ticks: 60 }, timeoutMs: 5000 });
await call('dig', { block: { x: 10, y: 64, z: -3 } });
```

- `player.heldItem` 为 `{name, count}` 或 `null`。`player.target` 为方块（`type`、`x`、`y`、`z`、`face`）、
  实体（`type: "entity"`）或 `null`。Windows 可能返回 `runtimeId` 和 `entityType`；Android 的 `entityId`
  是本地标识。代理保留原始 `target`，将 `type: "none"` 在 `player.target` 下映射为 `null`。
  `steps.observe.world.fields` 也可以选择这些字段。
- `input.until` 满足任一条件即停止：水平距离 `distance`、进入 `position: {x, z, within}` 指定的范围
  （默认半径 0.5 格）或经过 `ticks` 刻。不要同时指定 `ttlMs` 或 `ttlTicks`。成功时返回 `reached: true`、
  `moved`、`ticks` 和 `position`。
- `dig` 先瞄准指定方块，省略 `block` 时使用当前准星目标。按下攻击键前会核对命中结果，目标不符时返回
  `refused`。只有原方块发生变化才返回 `broken: true`、`block` 和 `ticks`。方块未变而准星移开时返回 `refused`。

两种操作都受 `steps` 剩余时间和 `timeoutMs`（默认 10000，最多 60000）限制。超时返回 `timeout`，
提前释放或被替换返回 `busy`，离开世界返回 `not_in_level`。调用方断开连接时只取消自己尚未完成的操作，
不会释放后来替换它的输入。Android 上游连接中断时代理返回 `upstream_unavailable`。

协议：[`spec/bedd.asyncapi.yaml`](spec/bedd.asyncapi.yaml)（AsyncAPI 3.0）和
[WebSocket 参考](https://levimc.org/zh-Hans/BeDD/reference/websocket)。

## AI Agent（MCP）

`BeDD.exe agent mcp` 是一个基于 stdio 的 [Model Context Protocol](https://modelcontextprotocol.io) 服务器，供 AI Agent（Claude
Code、Cursor、Codex 等）使用。把它注册为命令，例如 `claude mcp add bedd -- BeDD.exe agent mcp`，或写进 `mcp.json`：
`{"mcpServers": {"bedd": {"command": "BeDD.exe", "args": ["agent", "mcp"]}}}`。它用四个工具驱动运行中的游戏：

| 工具 | 作用 |
|---|---|
| `game` | 列出运行中的游戏，按 pid、实例或标签选择一个；只有一个游戏时自动选中 |
| `observe` | 一行世界状态和最前面界面的 UI：第一次返回完整视图，之后只返回变化；按需返回截图（图片） |
| `act` | 一次调用执行多个步骤（`click`、`type`、`key`、带 `distance` 的 `move`、`look`、`slot`、`dig`、`command`、`wait` 等），遇到第一个失败的步骤即停止，然后返回变化 |
| `wait` | 等到某个界面、某段文字出现或消失、进入世界、经过若干 tick：一次回复，代替循环观察 |

`--pid`、`--instance` 或 `--label` 可以预先指定游戏。断开后需通过 `game.select`（数字 PID 或字符串）重新选择，会话不会自动切换到其他游戏。

每行发送一个 JSON-RPC 对象。先调用 `initialize`，传入 `protocolVersion`、`capabilities` 和 `clientInfo`（`name`、`version`），
确认协商版本后发送 `notifications/initialized`。支持 `2025-11-25`、`2025-06-18`、`2024-11-05`，前两个版本提供标题、
注解和 `structuredContent`。不支持 `2025-03-26` 和 JSON-RPC 批请求。用 `tools/list` 查看参数结构；`arguments` 必须是对象，
仅 `game` 和 `observe` 允许省略。`wait` 至少需要一个条件，`text` 和 `gone` 互斥。

- `observe` 支持 `fields`（需要 `worldFields`）、`role`、`maxNodes` 和压缩截图。查看 `ui.revision` 和 `ui.truncated`，
  截断时可用 `full:true` 重读或用 `find`、`ref` 缩小范围。Android 的 `ref` 精确匹配单个节点，世界坐标显示为原生 `pos`。
  Android 的 `heldItem`、`target` 分别需要 `hasHeldItem`、`worldTarget`；Windows 两者均需要 `worldTarget`。
- `act` 先检查全部步骤。可使用引用（`e1`、`json-1`、`ore-2`、`n3`）或名称（Android 需要 `uiFind`）。Android 的 `type.into`
  会先点击，再从光标处输入，可选回车。`move.to.within` 为正半径，默认 0.5。`move` 需要 `inputUntil`，`timeoutMs` 范围为
  1–60000；`dig` 需要 `dig`，范围为 100–60000。旧版本逐步执行和轮询共用 60 秒预算。观察失败时可能同时返回 `isError:true`
  和 `actionOk:true`，重试前请检查 `executed` 和 `completed`，避免重复操作。

## 命令

`BeDD.exe help` 列出所有命令。每个命令都支持 `--json`，stdout 只输出结果，失败时以非零退出并给出提示。`BeDD.exe ps`
列出运行中的游戏（`--json`：带 `url`、`token`）；`BeDD.exe stop --pid <pid>` 关掉一个（`stop <instance>`：关掉某个实例的游戏）。

- **多开**：每个游戏一条 `launch --slot 3 --label settings --json`；每个槽位有自己的克隆和 WebSocket。按 `instance`
  （`ps --json`）找自己的游戏，从不按名字 `Minecraft.Windows`。把测试存档设成单人（`BeDD.exe world singleplayer <instance> [<world folder>]`）：
  同一台电脑上的游戏共用一个联机登录，同时打开多个多人存档会报"发生错误"（代码 "Blaze"）。
- **客户端与服务端**：`BeDD.exe server init|start|stop s1` 在游戏旁运行装有 BeDD 服务端模块的基岩版专用服务器，
  游戏速度以它为准（[世界模式](https://levimc.org/zh-Hans/BeDD/guide/modes)）。
- **管理窗口**：不带参数的 `BeDD.exe`（第一次 `launch` 会启动它）通过 DWM 缩略图（`DwmRegisterThumbnail`）显示 PC 游戏，不抢焦点。关掉它会关掉里面所有游戏
  （先确认）；30 秒内没被它接管或失去它的游戏会自行关闭。`BeDD.exe manager open|status|stop`。
- **Android（模拟器与真机）**：`BeDD.exe android` 通过 ADB 以同一套 WebSocket 协议驱动模拟器和真机：
  `android devices`、`android attach`、`android vm setup|list|create|config|auth|start|stop|remove`
  （纯 C# 下载 SDK、模拟器与 Play Store 镜像，无需 Android Studio 或 Java）、`android mod install [--download]`
  （本地构建或 GitHub Releases），以及 `android launch --avd <name> --version <ver> --json`
  （校验 Google 登录、同步模组、直启 LeviLauncher 实例）。
  - **预览**：模拟器与真机统一由 `scrcpy-server` v3.3.4 推送 H.264 视频流，BeDD 使用 Windows Media Foundation 解码。
    Android 模组保留 `screenshot` RPC，用于单次截图。
  - **模拟器显示模式**：默认以 `-no-window` 启动，只在 BeDD 管理窗口中显示。`--headless` 同样使用 `-no-window`，
    并在管理窗口中隐藏该模拟器。维护时显式指定 `--window` 打开模拟器自己的窗口。
- **测试框架**：

  ```
  BeDD.exe instance clone --slot 2 --json           # where the clone is (its mods\ and worlds)
  BeDD.exe mod install 1.26.60.05-2                 # the BeDD module; settings: mod config
  BeDD.exe world singleplayer 1.26.60.05-2 <world>  # after restoring your test world
  BeDD.exe launch --slot 2 --json                   # url + token
  BeDD.exe stop 1.26.60.05-2; BeDD.exe mod uninstall 1.26.60.05-2
  ```

  你自己的模组也部署进克隆的 `mods\`，并让任何"把其他模组挪开"的步骤跳过 `BeDD`。
  [BeetrootSkin](https://github.com/MiracleForest/BeetrootSkin/tree/main/tools/e2e) 和
  [AlleviatedBackpacks](https://github.com/MiracleForest/AlleviatedBackpacks/tree/main/tools/e2e) 有完整的测试框架。

设置（克隆的 `mods\BeDD\config\config.json`）：[配置](https://levimc.org/zh-Hans/BeDD/guide/configuration)。
令牌就是边界：持有它的人能做登录玩家能做的一切；它只写进 `%LOCALAPPDATA%\BeDD\run\<pid>.json`，只有你的用户能读。

构建、协议内部原理和贡献：[CONTRIBUTING.md](CONTRIBUTING.md#development)。

## 许可证

[LGPL-3.0-or-later](COPYING.LESSER) © LeviMC。GameInput 接口布局参照微软公开的 `GameInput.h`（v2），不包含任何微软代码。
