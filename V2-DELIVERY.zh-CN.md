# BeDD v2 本地开发版（v0.6.0 / Android 0.2.0）

当前工作区已推进至宿主 **`0.6.0`**、Android 原生模组 **`0.2.0`**（桥接标识 `android-bridge-0.2.0`）、协议 `2`。下文前半部分保留了 `local/v2-deploy` 从 `9a2a1c6` 到 `efe59a1`（导入自 `cf03a69`）的**历史交付背景**，并已按后续提交（`314a80a`、`ba02fb1`、`687d9f5`）及当前代码校准。未发布到远端，也未向设备部署；PC 游戏内扩展未重新打包。

## 使用与破坏性变更

完整解压运行包，保留 `BeDD.exe` 旁的 `scrcpy-server.jar`、`scrcpy-LICENSE.txt` 和 `mod/android/` 目录。现有实例优先使用独立的测试目录。下面的检查不会启动游戏。

```powershell
.\BeDD.exe version --json
.\BeDD.exe manager status --json
.\BeDD.exe stop --all --dry-run --json
```

| 影响范围 | 以前 | 当前 `v0.6.0` 行为与迁移方法 |
| --- | --- | --- |
| 批量停止 BED-6 | `stop --all --yes` 可以关闭所有标签，包括真机 | 先用 `stop --all --label smoke --dry-run --json` 核对目标。按标签停止用 `stop --all --label smoke --yes`，区分大小写。跨标签需显式加 `--force` 代替 `--label`。两者均默认跳过真机，确需包含时另加 `--include-devices`。`--yes` 只免确认。单 PID、实例名和 `manager stop` 不受此过滤保护，后者仍会关闭该 Manager 的全部游戏。目标停止额外校验陈旧登记与 PID 复用。 |
| CLI 输出 BED-4 | 公共 JSON 输出器生成多行文本 | `--json` 经公共输出器返回单行 JSON，包括 `android vm start`。字段保持兼容。按整行或整个文档解析，勿依赖缩进。 |
| Manager 预览 BED-10 | 依赖设备类型与窗口状态；历史开发期曾支持 `BDFR` 二进制流 | 模拟器与真机统一由 `scrcpy-server` v3.3.4 推送 H.264 视频流，BeDD 使用 Windows Media Foundation（`CLSID_CMSH264DecoderMFT`）解码并将 NV12 转换为 BGRA32。已移除 `op:"stream"`、`BDFR`、GLES 3.0 triple-PBO 异步回读和 `MiniJpeg`；Android 模组保留单次 `screenshot` RPC（ADB `screencap` 或原生 EGL）及数据包 `tap`。PC 继续使用 DWM 缩略图（`DwmRegisterThumbnail`）。 |
| 模拟器显示模式 | 通过模拟器窗口控制预览（旧版提供 `--window`） | `android vm start` 与 `android launch` 现始终以 `-no-window` 启动，**已移除 `--window` 参数**，默认仅在 BeDD Manager 中显示。`--headless` 同样使用 `-no-window`，但会跳过启动 Manager 并设置 `HideFromManager` 在 Manager 中隐藏该会话。交互式 Google 登录请使用 `android vm auth --auto-window`（临时带窗口重启，验证后切回 `-no-window`）。 |
| 窗口状态与 FPS BED-12 | 依靠互斥锁和窗口推断，隐藏可能被当作关闭 | `manager status --json` 兼容 `running`，另看 `state` 和 `previews[]`（`stopped`、`starting`、`running`、`hidden`、`stopping`），按同一登录会话和 `BEDD_HOME` 查询。`previews[].fps` 统计的是**已绘制帧代数（painted-generation FPS）**（`Game.cs` 的 `RecordPaintedFrame` / `SamplePreview`，按 `>= 500 ms` 窗口累计去重后的 `FrameSeq` 绘制次数，并非解码帧率），在空闲、断连、隐藏或切换预览模式时重置为 `null`。DWM 的 `fps` 为 `null`，顶层 `previewFps` 是目标值。 |
| Android 代理 BED-13 | 拉起前先清旧，后台代理可能持续存在 | `ProxyRegistration.cs` 在同一 Windows 登录会话（`Paths.SessionId`）和设备序列号下**跨 `BEDD_HOME` 共享登记索引**进行去重，标签不同也会替换。新代理监听并完成原子文件发布后才请求旧代理退出；重连与关闭时校验 `_ownedForward` 归属后再执行 `adb forward --remove`，并限制清理等待时间。后台 `launch`/`attach` 无客户端连续 15 分钟后只关闭代理，保留游戏和 VM；前台 `android proxy` 无此空闲期限。 |
| Android 输入 BED-1、2、3 | 队满删除较早事件，Ctrl 被忽略，数字发送物理键 | 支持 `down`/`up` 和 `button`。先提供坐标或 `move`，再发左键按下和抬起。每批最多 512 项。遇到 `input_busy` 退避后重发整批，`batch_too_large` 先拆批，`invalid_arg` 先修正。GUI 分批重试。数字含小键盘按文本输入，游戏物理快捷键可用直接 `key` 操作。Ctrl 组合键需要系统支持 `input keycombination`。Ctrl 加左 Alt 仍释放控制。屏幕旋转时按视口/屏幕方向差异校正缩放（`AndroidProxyServer.cs`）。 |
| 协议错误码（`0.6.0` / Android `0.2.0`） | `unknown_op` 未写入 AsyncAPI 错误枚举 | `spec/bedd.asyncapi.yaml` 已将版本升至 `0.6.0` 并补入 `unknown_op`：**Windows 宿主代理**（`android-bridge-0.2.0`）对已退役或未知操作（如已移除的 `op:"stream"`，即使连接的是旧版模组）返回 `code: "unknown_op"`；**直连 Android 原生 RPC**（`BeddRpc.cpp`）对未识别操作回退为 `code: "unsupported"`（`"unsupported op on android"`）。Windows 游戏端模组未知操作仍仅返回 `error` 文本而不带 `code`。 |
| 隐私 BED-5 | 诊断行可能直接包含邮箱 | 宿主进度、警告、错误、Manager 日志、前台监控日志和服务端控制台日志会掩盖邮箱。机器数据和连接 token 保留。模拟器原始输出、游戏文件、外部 logcat 以及第三方采集文件仍需单独脱敏。 |

## 文件与本地提交

下列宿主路径以 `app/BeDD/` 为起点，测试位于 `app/BeDD.Tests/`。前六行对应历史导入批次（`9a2a1c6`–`efe59a1`），后三行为后续提交：

| 问题 / 阶段 | 提交 | 改动文件和要点 |
| --- | --- | --- |
| BED-13（历史交付） | 96b27c5、fa5a704（导入为 efe59a1） | `Cli/AndroidSessionCommands.cs`、`Core/{AndroidProxyServer,ProxyRegistration,Discovery,Launcher}.cs`。按目录及序列号串行登记，校验 PID 和进程启动时间，旧代理走带认证的 proxyOnly，取消按旧 PID 强杀。未连接时探测从 2 秒退避至 30 秒，连通后跳过扫描。启动阶段独立退避到 4 秒。 |
| BED-10、12（历史交付） | 2442ece、fa5a704（导入为 efe59a1） | `Cli/ManagerCommands.cs`、`Gui/{Game,GameMonitor,ManagerApp,ManagerInstance,ManagerWindow}.cs`、`Core/Launcher.cs`。原子更新独立状态文件，检测过期进程，规范子进程主目录。PC 的 `src/Manager.cpp` 和 `src/Pipe.cpp` 仍提供 hwnd。 |
| BED-1、2、3（历史交付） | e0c59c9、d93df1b（导入为 efe59a1） | `Core/AndroidProxyServer.cs`、`Gui/InputForwarder.cs`。串行处理同一连接的输入，批次入队前检查容量，保留按下和抬起顺序，修饰键复位和字符去重。 |
| BED-4、5、6（历史交付） | 85e552b、e754bc1、d93df1b（导入为 efe59a1） | `Cli/{AndroidVmCommands,Ctx,DevCommands,Dispatcher,ProcessCommands}.cs`、`Core/{Diagnostics,Servers,AndroidProxyServer}.cs`、`Gui/ManagerLog.cs`。统一输出、停止范围和脱敏。 |
| 9a2a1c6 加固（历史交付） | 9a2a1c6、aa66e20（导入为 efe59a1） | `android/BeddAndroidMod.cpp`、`android/BeddGameOps.{h,cpp}`、`android/GameAnchors.{h,cpp}`、`android/InitWorker.h`、`android/InitWorkerTest.h`、`android/BeddSelftestMain.cpp`。异步 `gameOps` 初始化缓解启用 ANR，串行启停，初始化异常返回 `initialization_failed`，分阶段检查取消，回收线程再清理，停服时不持有回调需要的锁。 |
| v2 安全性与契约加固 | 314a80a | `Cli/ProcessCommands.cs`、`Core/{AdbClient,AndroidProxyServer,Discovery,Paths,ProxyRegistration}.cs`、`Gui/{Game,GameMonitor,ManagerWindow}.cs`、`spec/bedd.asyncapi.yaml`。追踪 `_ownedForward` 归属并限制重连/关机清理；`Game.cs` 改为统计已绘制帧代数 FPS 并支持状态重置；跨 `BEDD_HOME` 共享代理登记索引去重；校验 `manager input` 批次与方向适配；防范陈旧登记和 PID 复用导致的误停。 |
| 无窗口默认与可见性 | ba02fb1 | `Cli/{AndroidSessionCommands,AndroidVmCommands}.cs`、`Core/{AndroidProxyServer,AndroidVmManager,Discovery}.cs`、`Gui/{GameMonitor,ManagerInstance}.cs`。默认以 `-no-window` 启动模拟器并移除 `--window`；增加 `HideFromManager` 支持 `--headless` 隐藏会话。 |
| scrcpy 预览替换与清理 | 687d9f5（当前工作区 v0.6.0 加固） | `app/BeDD/Gui/{ScrcpyPreview,ScrcpyProtocol,ScrcpySession,MfH264Decoder,MfNative,Nv12Converter}.cs`、`app/BeDD/Core/AdbClient.cs`、`app/BeDD/ThirdParty/`、`android/{BeddAndroidMod,BeddRpc,PosixWsServer}.cpp`、`packaging/wix/Package/Package.wxs`、`tests/installer/installer.test.mjs`、`spec/bedd.asyncapi.yaml`。接入 `scrcpy-server` v3.3.4 与 Media Foundation H.264 解码，移除 `BDFR`/`MiniJpeg`/`op:"stream"` 及旧解码器。当前工作区将 `ScrcpySession` 启动改为默认 `15s` 可配置超时（`DefaultStartupTimeout`）与 `50–250ms` 指数退避（无 40 次上限，响应 `CancellationToken`），在 `ScrcpyPreviewSession` 增加握手至首帧的默认 `10s` 可配置超时（`DefaultFirstFrameTimeout`，首帧到达后解除以保持静态画面不断连），`Cleanup()` 移除本地端口前通过 `AdbClient.IsUniqueForward` 校验 `adb forward` 唯一归属（跳过重分配、重复或无法校验的转发），并在 `installer.test.mjs` 的 `assertInstalled()` 中校验 `scrcpy-server.jar` 与 `scrcpy-LICENSE.txt`。 |

没有新增游戏符号或缺失签名。BED-7、8、9、11 是外部背景项，未改动。未修改外部调用脚本。

## 历史验证记录（efe59a1 / 314a80a 交付阶段）

以下记录源自先前本地交付与 `314a80a` 提交说明；本次文档更新未重新执行构建、测试或设备部署：

- `efe59a1` 阶段：.NET SDK 10.0.405，`dotnet test app/BeDD.slnx --no-restore -c Release` 通过 248 项；`PublishAot=true` 发布 `win-x64` 可执行文件并完成空 Manager、14 并发不同标签代理去重及模拟 ADB `attach` 验证。
- `314a80a` 阶段：提交记录显示 `BEDD_MOD_DIR` 未设置下通过 288/288 测试。
- Android 构建（`efe59a1` 阶段）：NDK r27c、CMake、Ninja 编译 `bedd_android`、`bedd_android_selftest`、`bedd_android_levipack` 成功；MSVC 宿主 `testInitWorker()` 连续通过 10 轮。ARM64 可执行文件已交叉编译，未在 Android 上执行。PC 扩展未改动，未运行 xmake。

## 设备补测与风险

1. 在 Android arm64 上执行 `bedd_android_selftest --test-init`，预期退出码 0。实际加载 `0.2.0` 模组，反复启停并在初始化中卸载。取消是协作式的，正在执行的单个扫描或外部调用仍需返回，无法保证硬性退出时限。
2. 使用测试 AVD 跨不同 `BEDD_HOME` 重复 `launch`/`attach`，观察代理数量、`adb forward` 归属清理和 logd CPU，再模拟脚本中断、原生端点断开及恢复。旧代理退役为异步请求，短时可能有两个登记文件。无登记文件或无法通过认证的旧版代理不会被强杀。
3. 分别检查默认（`-no-window` + Manager 可见）、`--headless`（`-no-window` + Manager 隐藏）以及 `android vm auth --auto-window` 临时窗口模式下的可见性。核对模拟器和真机的 `scrcpy` H.264 预览、单次 `screenshot` RPC 以及 PC 的 DWM 缩略图，对照 `manager status --json` 中的 `previews[].mode` 及已绘制 FPS 采样值（空闲/隐藏应重置为 `null`）。
4. 确认客户端/脚本遇到已退役的 `op:"stream"` 时正确区分代理侧 `unknown_op` 与直连原生 RPC 侧 `unsupported`。
5. 在游戏和编辑器各测 Ctrl+A、数字、小键盘、Shift+数字及快速逐帧点击，并覆盖横竖屏切换场景。队列保证主机侧的顺序和容量反馈，实际系统输入支持、暂停菜单是否仍被触发及游戏是否逐帧消费需在目标版本确认。
6. 在独立测试目录混合不同标签的 PC、VM 和真机，先 dry-run 对照 PID，再仅停止测试标签。标签用于选择范围，不能证明调用者的所有权。
