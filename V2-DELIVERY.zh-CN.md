# BeDD v2 本地开发版

基线为 `local/v2-deploy` 的 `9a2a1c6`。本次提供 Windows x64 宿主和 Android arm64-v8a 模组，沿用宿主 0.5.0、Android 0.1.0 和协议 2。用 Git 提交号和校验文件区分本次构建。没有发布到远端，也没有向设备部署。PC 游戏内扩展未重新打包。

## 使用与破坏性变更

完整解压运行包，保留 `BeDD.exe` 旁的 `scrcpy-server.jar`、`scrcpy-LICENSE.txt` 和 `mod/android/` 目录。现有实例优先使用独立的测试目录。下面的检查不会启动游戏。

```powershell
.\BeDD.exe version --json
.\BeDD.exe manager status --json
.\BeDD.exe stop --all --dry-run --json
```

| 影响范围 | 以前 | 本次行为和迁移方法 |
| --- | --- | --- |
| 批量停止 BED-6 | `stop --all --yes` 可以关闭所有标签，包括真机 | 先用 `stop --all --label smoke --dry-run --json` 核对目标。按标签停止用 `stop --all --label smoke --yes`，区分大小写。跨标签需显式加 `--force` 代替 `--label`。两者均默认跳过真机，确需包含时另加 `--include-devices`。`--yes` 只免确认。单 PID、实例名和 `manager stop` 不受此过滤保护，后者仍会关闭该 Manager 的全部游戏。 |
| CLI 输出 BED-4 | 公共 JSON 输出器生成多行文本 | `--json` 经公共输出器返回单行 JSON，包括 `android vm start`。字段保持兼容。按整行或整个文档解析，勿依赖缩进。 |
| Manager 预览 BED-10 | Android 预览方式取决于设备类型和窗口状态 | 模拟器与真机统一由 `scrcpy-server` v3.3.4 推送 H.264 视频流，BeDD 使用 Windows Media Foundation 解码。Android 模组保留 `screenshot` RPC，用于单次截图。PC 继续使用 DWM 缩略图（`DwmRegisterThumbnail`）。 |
| 模拟器显示模式 | 通过模拟器窗口控制预览 | 默认以 `-no-window` 启动，只在 BeDD Manager 中显示。`--headless` 同样使用 `-no-window`，并在 Manager 中隐藏该模拟器。维护时显式指定 `--window` 打开模拟器自己的窗口。 |
| 窗口状态 BED-12 | 依靠互斥锁和窗口推断，隐藏可能被当作关闭 | `manager status --json` 兼容 `running`，另看 `state` 和 `previews[]`。状态包括 stopped、starting、running、hidden、stopping。按同一个登录会话和 BEDD_HOME 查询。每秒采集解码帧数，DWM 的 fps 为 null。顶层 previewFps 是目标值。 |
| Android 代理 BED-13 | 拉起前先清旧，后台代理可能持续存在 | 同一 BEDD_HOME 和设备序列号只保留新登记的代理，标签不同也会替换。新代理监听并完成原子文件发布后才请求旧代理退出。后台 launch/attach 无客户端连续 15 分钟后只关闭代理，保留游戏和 VM。长时间空闲的脚本应保持连接或重新 attach。前台 android proxy 没有此空闲期限。 |
| Android 输入 BED-1、2、3 | 队满删除较早事件，Ctrl 被忽略，数字发送物理键 | 支持 down/up 和 button。先提供坐标或 move，再发左键按下和抬起。每批最多 512 项。遇到 input_busy 退避后重发整批，batch_too_large 先拆批，invalid_arg 先修正。GUI 分批重试。数字含小键盘按文本输入，游戏物理快捷键可用直接 key 操作。Ctrl 组合键需要系统支持 input keycombination。Ctrl 加左 Alt 仍释放控制。 |
| 隐私 BED-5 | 诊断行可能直接包含邮箱 | 宿主进度、警告、错误、Manager 日志、前台监控日志和服务端控制台日志会掩盖邮箱。机器数据和连接 token 保留。模拟器原始输出、游戏文件、外部 logcat 以及第三方采集文件仍需单独脱敏。 |

## 文件与本地提交

下列宿主路径以 `app/BeDD/` 为起点，测试位于 `app/BeDD.Tests/`。

| 问题 | 提交 | 改动文件和要点 |
| --- | --- | --- |
| BED-13 | 96b27c5、fa5a704 | `Cli/AndroidSessionCommands.cs`、`Core/{AndroidProxyServer,ProxyRegistration,Discovery,Launcher}.cs`。按目录及序列号串行登记，校验 PID 和进程启动时间，旧代理走带认证的 proxyOnly，取消按旧 PID 强杀。未连接时探测从 2 秒退避至 30 秒，连通后跳过扫描。启动阶段独立退避到 4 秒。 |
| BED-10、12 | 2442ece、fa5a704 | `Cli/ManagerCommands.cs`、`Gui/{Game,GameMonitor,ManagerApp,ManagerInstance,ManagerWindow}.cs`、`Core/Launcher.cs`。原子更新独立状态文件，检测过期进程，规范子进程主目录。PC 的 `src/Manager.cpp` 和 `src/Pipe.cpp` 仍提供 hwnd。 |
| BED-1、2、3 | e0c59c9、d93df1b | `Core/AndroidProxyServer.cs`、`Gui/InputForwarder.cs`。串行处理同一连接的输入，批次入队前检查容量，保留按下和抬起顺序，修饰键复位和字符去重。 |
| BED-4、5、6 | 85e552b、e754bc1、d93df1b | `Cli/{AndroidVmCommands,Ctx,DevCommands,Dispatcher,ProcessCommands}.cs`、`Core/{Diagnostics,Servers,AndroidProxyServer}.cs`、`Gui/ManagerLog.cs`。统一输出、停止范围和脱敏。 |
| 9a2a1c6 加固 | aa66e20 | `android/BeddAndroidMod.cpp`、`android/BeddGameOps.{h,cpp}`、`android/GameAnchors.{h,cpp}`、`android/InitWorker.h`、`android/InitWorkerTest.h`、`android/BeddSelftestMain.cpp`。串行启停，初始化异常返回 initialization_failed，分阶段检查取消，回收线程再清理，停服时不持有回调需要的锁。 |
| 宿主回归 | 以上相关提交 | `AndroidTests.cs`、`DispatcherTests.cs`、`LaunchTests.cs`、`ManagerTests.cs`。覆盖代理、输入、预览、CLI、主目录和会话状态。 |

没有新增游戏符号或缺失签名。BED-7、8、9、11 是外部背景项，本次未改动。未修改外部调用脚本。

## 验证记录

- .NET SDK 10.0.405，`dotnet restore app/BeDD.slnx`，`dotnet test app/BeDD.slnx --no-restore -c Release`。xUnit v3 通过 248 项，失败和跳过均为 0，保留 TreatWarningsAsErrors。早期两轮各有一个临时目录清理失败，已给清理添加有限重试，最终全部通过。
- `dotnet publish app/BeDD/BeDD.csproj -c Release -r win-x64 -p:PublishAot=true` 成功。实际运行发布的 EXE，绝对和相对 BEDD_HOME 各测试一次，空 Manager 重复 open 得到相同 PID，status 为 running，停止后为 stopped。
- 两轮隔离测试，每轮用虚构设备序列号同时启动 14 个不同标签的真实代理进程，每轮剩 1 个端点及 1 个进程。默认批量预览跳过真机类型，显式包含后列出 1 个，按 PID 关闭后登记文件为 0。另用只响应 devices 的模拟 ADB 验证 attach 失败保留旧代理，成功后仅剩新代理。
- 使用 NDK r27c、CMake、Ninja 和仓库指定的 preloader 提交。中文路径曾使 NDK 链接器无法启动，改用临时 ASCII 路径映射。配置使用 `cmake -S android -B build-android -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_TOOLCHAIN_FILE=<NDK>/build/cmake/android.toolchain.cmake -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-26 -DFETCHCONTENT_SOURCE_DIR_PRELOADER_ANDROID=<preloader源码目录>`。NDK 工具链发出 CMake 兼容性弃用提示。执行 `cmake --build build-android --target bedd_android bedd_android_selftest bedd_android_levipack -j 8` 成功。包内的 manifest 和共享库均已检查。
- 以 MSVC `/std:c++20 /EHsc /W4 /WX` 编译直接调用 `testInitWorker()` 的宿主测试，连续通过 10 轮，每轮包含 32 次取消和重复启停，以及抛异常、自身请求停止、再次成功启动。ARM64 可执行文件已交叉编译，未在 Android 上执行。PC 扩展未改动，未运行 xmake。

## 设备补测与风险

1. 在 Android arm64 上执行 `bedd_android_selftest --test-init`，预期退出码 0。实际加载模组，反复启停并在初始化中卸载。取消是协作式的，正在执行的单个扫描或外部调用仍需返回，无法保证硬性退出时限。
2. 使用测试 AVD 重复 launch/attach，观察代理数量和 logd CPU，再模拟脚本中断、原生端点断开及恢复。旧代理退役为异步请求，短时可能有两个登记文件。无登记文件或无法通过认证的旧版代理不会被强杀。探测退避可能增加重连等待，实际 logd、ANR 和回放超时改善程度尚未验证。
3. 分别检查模拟器默认、`--headless`、`--window` 三种模式下的窗口可见性。核对模拟器和真机的 H.264 预览、单次 `screenshot` RPC 以及 PC 的 DWM 缩略图，对照 `manager status --json` 中的模式及采样值。无游戏环境，未验证 DWM 帧率或真机推流吞吐。
4. 在游戏和编辑器各测 Ctrl+A、数字、小键盘、Shift+数字及快速逐帧点击。队列保证主机侧的顺序和容量反馈，实际系统输入支持、暂停菜单是否仍被触发及游戏是否逐帧消费需在目标版本确认。
5. 在独立测试目录混合不同标签的 PC、VM 和真机，先 dry-run 对照 PID，再仅停止测试标签。标签用于选择范围，不能证明调用者的所有权。
