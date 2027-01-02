using System.Drawing;
using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using BeDD.Cli;
using BeDD.Core;
using BeDD.Gui;

namespace BeDD.Tests;

public sealed class AndroidTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bedd-android-tests-" + Guid.NewGuid().ToString("N"));

    public AndroidTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        for (int attempt = 0; Directory.Exists(_dir); attempt++)
        {
            try { Directory.Delete(_dir, recursive: true); break; }
            catch (IOException) when (attempt < 5) { Thread.Sleep(50); }
        }
    }

    // Minimal valid 2x3 PNG header (8-byte signature + IHDR chunk length/type/width/height).
    private static byte[] FakePngBytes(int width, int height)
    {
        byte[] data = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        data[11] = 13;
        data[12] = (byte)'I';
        data[13] = (byte)'H';
        data[14] = (byte)'D';
        data[15] = (byte)'R';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(20, 4), height);
        return data;
    }

    private sealed class MockAdbClient : IAdbClient
    {
        public List<AdbDevice> Devices { get; set; } =
        [
            new AdbDevice("emulator-5554", "device", "Pixel_8", "sdk_gphone64", "emu64xa"),
        ];
        public List<string> ShellCommands { get; } = [];
        public List<(string Serial, int LocalPort, int RemotePort)> Forwards { get; } = [];
        public List<(string Serial, int LocalPort)> RemovedForwards { get; } = [];
        public List<AdbForward> Mappings { get; } = [];
        public bool FailListForwards { get; set; }
        public bool FailRemoveForward { get; set; }
        public int ListForwardCalls { get; private set; }
        private int _nextPort = 55123;
        public List<string> KilledEmulators { get; } = [];
        public List<(string Serial, string Package)> ForceStoppedApps { get; } = [];
        public List<(string Serial, string Package)> StartedApps { get; } = [];
        public List<(string Serial, string LocalPath, string RemotePath, byte[] Content)> PushedFiles { get; } = [];
        public Dictionary<string, byte[]> RemoteFiles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RemoteDirectories { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RunningPackages { get; } = new(StringComparer.Ordinal);
        public HashSet<string> InstalledPackages { get; } = new(StringComparer.Ordinal);
        public Func<string, (int ExitCode, string Stdout, string Stderr)?>? CustomShell { get; set; }
        public bool AutoApplyPushToRemoteFiles { get; set; } = true;
        public Dictionary<string, string> Props { get; } = new(StringComparer.Ordinal);
        public int ForwardReturnPort { get; set; }
        public byte[] ScreenshotBytes { get; set; } = FakePngBytes(1080, 2400);
        public string UiDumpXml { get; set; } = "";
        public NativeModEndpoint? DiscoveredEndpoint { get; set; }
        public Func<string, IAndroidInputSession?>? InputSessionFactory { get; set; }
        public (int Width, int Height) PhysicalScreenSize { get; set; } = (1080, 2400);
        public (int Width, int Height)? OverrideScreenSize { get; set; }
        public Func<string, (int Width, int Height)>? CustomDisplaySize { get; set; }

        public List<AdbDevice> ListDevices() => [.. Devices];

        public List<AdbForward> ListForwards()
        {
            ListForwardCalls++;
            if (FailListForwards)
                throw new IOException("forward listing failed");
            return [.. Mappings];
        }

        public int Forward(string serial, int localPort, int remotePort)
        {
            int chosen = localPort;
            if (chosen == 0)
            {
                chosen = ForwardReturnPort;
                if (chosen == 0)
                {
                    while (Mappings.Any(f => f.LocalPort == _nextPort))
                        _nextPort++;
                    chosen = _nextPort++;
                }
                if (Mappings.Any(f => f.LocalPort == chosen))
                    throw new InvalidOperationException("ephemeral listener already occupied");
            }
            Mappings.Add(new AdbForward(serial, chosen, $"tcp:{remotePort}"));
            Forwards.Add((serial, chosen, remotePort));
            return chosen;
        }

        public void RemoveForward(string serial, int localPort)
        {
            RemovedForwards.Add((serial, localPort));
            if (FailRemoveForward)
                throw new IOException("forward removal failed");
            Mappings.RemoveAll(f => f.LocalPort == localPort);
        }

        public (int ExitCode, string Stdout, string Stderr) Shell(string serial, string args, int timeoutMs = 15000)
        {
            ShellCommands.Add(args);
            if (CustomShell?.Invoke(args) is { } custom)
                return custom;
            if (args.StartsWith("pm path ", StringComparison.Ordinal))
            {
                string pkg = args["pm path ".Length..].Trim();
                return InstalledPackages.Contains(pkg)
                    ? (0, $"package:/data/app/{pkg}/base.apk\n", "")
                    : (1, "", "");
            }
            if (args == "wm size")
            {
                string phys = $"Physical size: {PhysicalScreenSize.Width}x{PhysicalScreenSize.Height}\n";
                if (OverrideScreenSize is { } ov)
                    return (0, phys + $"Override size: {ov.Width}x{ov.Height}\n", "");
                return (0, phys, "");
            }
            if (args == "wm size reset")
            {
                OverrideScreenSize = null;
                return (0, "", "");
            }
            if (args.StartsWith("wm size ", StringComparison.Ordinal))
            {
                string dims = args["wm size ".Length..].Trim();
                int xIdx = dims.IndexOf('x');
                if (xIdx > 0 &&
                    int.TryParse(dims[..xIdx], out int w) &&
                    int.TryParse(dims[(xIdx + 1)..], out int h))
                {
                    OverrideScreenSize = (w, h);
                }
                return (0, "", "");
            }
            if (args.StartsWith("dumpsys window", StringComparison.Ordinal))
                return (0, "  mCurrentFocus=Window{a1b2c3 u0 com.mojang.minecraftpe/com.mojang.minecraftpe.MainActivity}\n", "");
            if (args.StartsWith("uiautomator dump", StringComparison.Ordinal))
                return (0, UiDumpXml, "");
            if (args.StartsWith("getprop ", StringComparison.Ordinal))
            {
                string key = args["getprop ".Length..].Trim();
                return (0, Props.TryGetValue(key, out string? v) ? v + "\n" : "", "");
            }
            if (args.StartsWith("pidof ", StringComparison.Ordinal))
            {
                string pkg = args["pidof ".Length..].Trim();
                return RunningPackages.Contains(pkg) ? (0, "4242\n", "") : (1, "", "");
            }
            if (args.StartsWith("mkdir -p ", StringComparison.Ordinal))
            {
                foreach (string dir in ParseShellArgs(args["mkdir -p ".Length..]))
                    RemoteDirectories.Add(dir.TrimEnd('/'));
                return (0, "", "");
            }
            if (args.StartsWith("ls -1 ", StringComparison.Ordinal))
            {
                string rest = StripStderrRedirect(args["ls -1 ".Length..]);
                string dir = ParseShellArgs(rest).FirstOrDefault()?.TrimEnd('/') ?? "";
                string prefix = dir + "/";
                var children = new SortedSet<string>(StringComparer.Ordinal);
                foreach (string d in RemoteDirectories)
                {
                    if (d.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        string sub = d[prefix.Length..];
                        int slash = sub.IndexOf('/');
                        string name = slash >= 0 ? sub[..slash] : sub;
                        if (name.Length > 0)
                            children.Add(name);
                    }
                }
                foreach (string f in RemoteFiles.Keys)
                {
                    if (f.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        string sub = f[prefix.Length..];
                        int slash = sub.IndexOf('/');
                        if (slash > 0)
                            children.Add(sub[..slash]);
                    }
                }
                if (children.Count == 0 && !RemoteDirectories.Contains(dir))
                    return (1, "", "No such file or directory");
                return (0, string.Join("\n", children) + (children.Count > 0 ? "\n" : ""), "");
            }
            if (args.StartsWith("sha256sum ", StringComparison.Ordinal))
            {
                string rest = StripStderrRedirect(args["sha256sum ".Length..]);
                var sb = new StringBuilder();
                bool anyMissing = false;
                foreach (string path in ParseShellArgs(rest))
                {
                    if (RemoteFiles.TryGetValue(path, out byte[]? content))
                    {
                        string hex = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                        sb.Append(hex).Append("  ").Append(path).Append('\n');
                    }
                    else
                    {
                        anyMissing = true;
                    }
                }
                return (anyMissing ? 1 : 0, sb.ToString(), "");
            }
            if (args.StartsWith("cat ", StringComparison.Ordinal))
            {
                string rest = StripStderrRedirect(args["cat ".Length..]);
                string path = ParseShellArgs(rest).FirstOrDefault() ?? "";
                if (RemoteFiles.TryGetValue(path, out byte[]? content))
                    return (0, Encoding.UTF8.GetString(content), "");
                return (1, "", "No such file or directory");
            }
            return (0, "", "");
        }

        public void Push(string serial, string localPath, string remotePath)
        {
            byte[] content = File.ReadAllBytes(localPath);
            PushedFiles.Add((serial, localPath, remotePath, content));
            if (AutoApplyPushToRemoteFiles)
            {
                int slash = remotePath.LastIndexOf('/');
                if (slash > 0)
                    RemoteDirectories.Add(remotePath[..slash]);
                RemoteFiles[remotePath] = content;
            }
        }

        private static string StripStderrRedirect(string s)
        {
            int idx = s.IndexOf("2>/dev/null", StringComparison.Ordinal);
            return idx >= 0 ? s[..idx].Trim() : s.Trim();
        }

        private static List<string> ParseShellArgs(string input)
        {
            var result = new List<string>();
            var sb = new StringBuilder();
            bool inToken = false;
            int i = 0;
            while (i < input.Length)
            {
                char c = input[i];
                if (char.IsWhiteSpace(c))
                {
                    if (inToken)
                    {
                        result.Add(sb.ToString());
                        sb.Clear();
                        inToken = false;
                    }
                    i++;
                    continue;
                }
                inToken = true;
                if (c == '\'')
                {
                    i++;
                    while (i < input.Length && input[i] != '\'')
                        sb.Append(input[i++]);
                    if (i < input.Length)
                        i++;
                }
                else if (c == '\\' && i + 1 < input.Length)
                {
                    sb.Append(input[i + 1]);
                    i += 2;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            if (inToken)
                result.Add(sb.ToString());
            return result;
        }

        public byte[] ExecOutBytes(string serial, string args, int timeoutMs = 30000)
        {
            ShellCommands.Add("exec-out:" + args);
            return ScreenshotBytes;
        }

        public (int Width, int Height) GetScreenSize(string serial) => OverrideScreenSize ?? PhysicalScreenSize;

        public (int Width, int Height) TryGetDisplaySize(string serial) =>
            CustomDisplaySize?.Invoke(serial) ?? GetScreenSize(serial);

        public void EmuKill(string serial) => KilledEmulators.Add(serial);

        public void StartApp(string serial, string packageName)
        {
            StartedApps.Add((serial, packageName));
            Shell(serial, $"monkey -p {packageName} -c android.intent.category.LAUNCHER 1", 15000);
        }

        public void ForceStopApp(string serial, string packageName) =>
            ForceStoppedApps.Add((serial, packageName));

        public NativeModEndpoint? DiscoverNativeEndpoint(string serial) => DiscoveredEndpoint;

        public IAndroidInputSession? OpenInputSession(string serial) => InputSessionFactory?.Invoke(serial);
    }

    private sealed class FakeAndroidInputSession : IAndroidInputSession
    {
        private readonly object _lock = new();
        private readonly List<string> _commands = [];
        private readonly SemaphoreSlim _signal = new(0);

        public bool SupportsMotionEvent { get; set; } = true;
        public bool SupportsMouseScroll { get; set; } = true;
        public bool SupportsKeyCombination { get; init; } = true;
        public bool Disposed { get; private set; }
        public ManualResetEventSlim? Gate { get; init; }

        public bool TryExecute(string command, int timeoutMs = 2500)
        {
            Gate?.Wait(TimeSpan.FromSeconds(5));
            lock (_lock)
                _commands.Add(command);
            _signal.Release();
            return SupportsKeyCombination || !command.StartsWith("cmd input keycombination ", StringComparison.Ordinal);
        }

        public string[] SnapshotCommands()
        {
            lock (_lock)
                return [.. _commands];
        }

        public async Task<string[]> WaitForCommandsAsync(int expectedCount, TimeSpan timeout, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                lock (_lock)
                {
                    if (_commands.Count >= expectedCount)
                        return [.. _commands];
                }
                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    lock (_lock)
                        Assert.Fail($"Timed out waiting for {expectedCount} input commands; got {_commands.Count}: [{string.Join(", ", _commands)}]");
                }
                await _signal.WaitAsync(remaining, ct);
            }
        }

        public void Dispose()
        {
            Disposed = true;
            _signal.Dispose();
        }
    }

    [Fact]
    public void ParsesAdbDevicesOutput()
    {
        const string sample = """
            * daemon not running; starting now at tcp:5037
            * daemon started successfully
            List of devices attached
            emulator-5554          device product:sdk_gphone64_x86_64 model:Pixel_8 device:emu64xa transport_id:1
            R5CR123456A            unauthorized usb:1-1 transport_id:2
            192.168.1.5:5555       offline

            """;

        var devices = AdbClient.ParseDevicesOutput(sample);

        Assert.Equal(3, devices.Count);
        Assert.Equal("emulator-5554", devices[0].Serial);
        Assert.Equal("device", devices[0].State);
        Assert.Equal("Pixel_8", devices[0].Model);
        Assert.Equal("sdk_gphone64_x86_64", devices[0].Product);
        Assert.Equal("emu64xa", devices[0].Device);

        Assert.Equal("R5CR123456A", devices[1].Serial);
        Assert.Equal("unauthorized", devices[1].State);
        Assert.Equal("", devices[1].Model);

        Assert.Equal("192.168.1.5:5555", devices[2].Serial);
        Assert.Equal("offline", devices[2].State);
    }

    [Fact]
    public void ClassifiesAdbDeviceModeAndTransport()
    {
        var emu = new AdbDevice("emulator-5554", "device", "Pixel_8", "sdk", "emu64xa");
        Assert.True(emu.IsEmulator);
        Assert.Equal("vm", emu.TargetMode);
        Assert.Equal("emulator", emu.Transport);

        var usb = new AdbDevice("R5CR123456", "device", "SM_S918B", "dm3q", "dm3q");
        Assert.False(usb.IsEmulator);
        Assert.Equal("device", usb.TargetMode);
        Assert.Equal("usb", usb.Transport);

        var tcp = new AdbDevice("192.168.1.50:5555", "device", "Pixel_9", "tokay", "tokay");
        Assert.False(tcp.IsEmulator);
        Assert.Equal("device", tcp.TargetMode);
        Assert.Equal("tcpip", tcp.Transport);
    }

    [Fact]
    public void ParsesLogcatAndRunFileNativeEndpoints()
    {
        const string logcat = """
            12-03 10:00:01.000  1111  1112 I BeDD    : BEDD_ENDPOINT {"port":19130,"token":"oldtok","pid":1111,"runtime":"android"}
            12-03 10:01:02.000  2222  2223 I BeDD    : BEDD_ENDPOINT {"port":19131,"token":"livetok","pid":2222,"runtime":"android-levi"}
            12-03 10:02:03.000  3333  3334 I BeDD    : BEDD_ENDPOINT {"port":19132,"token":"closedtok","pid":3333,"runtime":"android"}
            12-03 10:02:09.000  3333  3334 I BeDD    : BEDD_ENDPOINT_CLOSED {"pid":3333}
            12-03 10:03:00.000  4444  4445 I BeDD    : BEDD_ENDPOINT {"port":19133,"token":"deadtok","pid":4444,"runtime":"android"}
            """;

        // 4444 is dead, 3333 was closed -> should resolve to 2222 (port 19131).
        var ep = AdbClient.ParseLogcatEndpoint(logcat, pid => pid is 1111 or 2222);
        Assert.NotNull(ep);
        Assert.Equal(19131, ep.Port);
        Assert.Equal("livetok", ep.Token);
        Assert.Equal(2222, ep.Pid);
        Assert.Equal("logcat", ep.Source);
        Assert.Equal("android-levi", ep.Runtime);

        // If 2222 is also dead, falls back to older live PID 1111.
        var older = AdbClient.ParseLogcatEndpoint(logcat, pid => pid == 1111);
        Assert.NotNull(older);
        Assert.Equal(19130, older.Port);
        Assert.Equal(1111, older.Pid);

        // If no PIDs are alive, returns null.
        Assert.Null(AdbClient.ParseLogcatEndpoint(logcat, _ => false));

        // ParseRunFileEndpoint supports port directly or extracted from url.
        var fromPort = AdbClient.ParseRunFileEndpoint(
            """{"port":19140,"token":"abc123","pid":5555,"runtime":"android"}""",
            "/data/local/tmp/bedd_run.json");
        Assert.NotNull(fromPort);
        Assert.Equal(19140, fromPort.Port);
        Assert.Equal("abc123", fromPort.Token);
        Assert.Equal(5555, fromPort.Pid);
        Assert.Equal("/data/local/tmp/bedd_run.json", fromPort.Source);

        var fromUrl = AdbClient.ParseRunFileEndpoint(
            """{"url":"ws://127.0.0.1:19141/v1","token":"xyz","pid":6666}""",
            "/sdcard/Android/media/org.levimc.launcher/bedd_run.json");
        Assert.NotNull(fromUrl);
        Assert.Equal(19141, fromUrl.Port);
        Assert.Equal("xyz", fromUrl.Token);
        Assert.Equal(6666, fromUrl.Pid);

        Assert.Null(AdbClient.ParseRunFileEndpoint("{not json", "bad"));
        Assert.Null(AdbClient.ParseRunFileEndpoint("""{"port":0}""", "bad"));
    }

    [Fact]
    public void VmManagerScansSelectsCreatesListsRemovesAvdsAndAllocatesPorts()
    {
        string sdkDir = Path.Combine(_dir, "sdk");
        string avdHome = Path.Combine(_dir, "avd");

        string img34Gapis = Path.Combine(sdkDir, "system-images", "android-34", "google_apis", "x86_64");
        string img35Gapis = Path.Combine(sdkDir, "system-images", "android-35", "google_apis", "x86_64");
        string img35Play = Path.Combine(sdkDir, "system-images", "android-35", "google_apis_playstore", "x86_64");
        string img35Arm = Path.Combine(sdkDir, "system-images", "android-35", "google_apis", "arm64-v8a");
        foreach (string p in new[] { img34Gapis, img35Gapis, img35Play, img35Arm })
        {
            Directory.CreateDirectory(p);
            File.WriteAllText(Path.Combine(p, "source.properties"), "Pkg.Revision=1\n");
        }

        var images = AndroidVmManager.ScanSystemImages(sdkDir);
        Assert.Equal(4, images.Count);

        // Default prefers highest API + x86_64 + google_apis (non-playstore)
        var defImg = AndroidVmManager.SelectSystemImage(images, apiLevel: 0, playStore: false);
        Assert.NotNull(defImg);
        Assert.Equal(35, defImg.ApiLevel);
        Assert.Equal("google_apis", defImg.Tag);
        Assert.Equal("x86_64", defImg.Abi);

        // playStore: true prefers google_apis_playstore
        var playImg = AndroidVmManager.SelectSystemImage(images, apiLevel: 0, playStore: true);
        Assert.NotNull(playImg);
        Assert.Equal(35, playImg.ApiLevel);
        Assert.Equal("google_apis_playstore", playImg.Tag);

        // Explicit API filter
        var api34 = AndroidVmManager.SelectSystemImage(images, apiLevel: 34, playStore: false);
        Assert.NotNull(api34);
        Assert.Equal(34, api34.ApiLevel);

        // IsValidAvdName
        Assert.True(AndroidVmManager.IsValidAvdName("mc_test-1.0"));
        Assert.False(AndroidVmManager.IsValidAvdName(""));
        Assert.False(AndroidVmManager.IsValidAvdName("."));
        Assert.False(AndroidVmManager.IsValidAvdName(".."));
        Assert.False(AndroidVmManager.IsValidAvdName("bad/name"));
        Assert.False(AndroidVmManager.IsValidAvdName("bad name"));

        // AllocateConsolePort skips occupied emulator serials and returns an even port in 5554..5680
        var existing = new[]
        {
            new AdbDevice("emulator-5554", "device", "", "", ""),
            new AdbDevice("emulator-5556", "device", "", "", ""),
            new AdbDevice("R5CR123456", "device", "", "", ""),
        };
        int allocated = AndroidVmManager.AllocateConsolePort(existing);
        Assert.True(allocated >= 5558 && allocated <= 5680 && allocated % 2 == 0);

        // CreateAvd + ListAvds + RemoveAvd in temp avdHome
        var adb = new MockAdbClient { Devices = [] };
        var mgr = new AndroidVmManager(adb, sdkPath: sdkDir, avdHome: avdHome);

        var created = mgr.CreateAvd(new AndroidVmCreateOptions("bedd-vm-1", ApiLevel: 35, PlayStore: true, Width: 1280, Height: 720, RamMb: 4096, DiskMb: 4096, Cores: 4));
        Assert.Equal("bedd-vm-1", created.Name);
        Assert.Equal(35, created.ApiLevel);
        Assert.Equal("google_apis_playstore", created.Tag);
        Assert.True(File.Exists(created.IniPath));
        Assert.True(File.Exists(Path.Combine(created.AvdDir, "config.ini")));

        var listed = mgr.ListAvds();
        var item = Assert.Single(listed);
        Assert.Equal("bedd-vm-1", item.Name);
        Assert.Equal(35, item.ApiLevel);
        Assert.Equal("google_apis_playstore", item.Tag);
        Assert.Equal("x86_64", item.Abi);
        Assert.Equal(1280, item.Width);
        Assert.Equal(720, item.Height);
        Assert.Equal(4096, item.RamMb);
        Assert.Null(item.RunningSerial);

        mgr.RemoveAvd("bedd-vm-1");
        Assert.Empty(mgr.ListAvds());
        Assert.False(File.Exists(created.IniPath));
        Assert.False(Directory.Exists(created.AvdDir));
    }

    [Fact]
    public void ParsesUiAutomatorXmlAndHandlesUiViewAndClickOverWebSocket()
    {
        const string sampleXml = """
            <?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
            <hierarchy rotation="0">
              <node index="0" text="" resource-id="" class="android.widget.FrameLayout" content-desc="" clickable="false" visible-to-user="true" bounds="[0,0][1280,720]">
                <node index="0" text="Play" resource-id="com.example:id/play_btn" class="android.widget.Button" content-desc="Play game" clickable="true" visible-to-user="true" bounds="[100,200][300,280]" />
                <node index="1" text="Hidden" resource-id="com.example:id/hidden" class="android.widget.TextView" content-desc="" clickable="true" visible-to-user="false" bounds="[10,10][50,50]" />
                <node index="2" text="Settings" resource-id="" class="android.widget.TextView" content-desc="" clickable="false" visible-to-user="true" bounds="[400,500][600,560]" />
              </node>
            </hierarchy>
            """;

        var parsed = AndroidProxyServer.ParseUiAutomatorXml(sampleXml);
        Assert.Equal(2, parsed.Count);
        var n0 = (JsonObject)parsed[0]!;
        Assert.Equal("n0", (string?)n0["ref"]);
        Assert.Equal("Play", (string?)n0["text"]);
        Assert.Equal("com.example:id/play_btn", (string?)n0["resourceId"]);
        Assert.True((bool?)n0["clickable"]);
        Assert.Equal(200, (int?)n0["center"]![0]);
        Assert.Equal(240, (int?)n0["center"]![1]);

        var n1 = (JsonObject)parsed[1]!;
        Assert.Equal("n1", (string?)n1["ref"]);
        Assert.Equal("Settings", (string?)n1["text"]);
        Assert.Equal(500, (int?)n1["center"]![0]);
        Assert.Equal(530, (int?)n1["center"]![1]);
    }

    [Fact]
    public async Task ProxyServerUiViewAndClickByRefOverLoopbackWebSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient
        {
            UiDumpXml = """
                <?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
                <hierarchy rotation="0">
                  <node text="Launch" resource-id="org.levimc.launcher:id/launch" class="android.widget.Button" content-desc="" clickable="true" visible-to-user="true" bounds="[200,300][400,380]" />
                </hierarchy>
                """,
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var view = await client.CallAsync(new JsonObject { ["op"] = "ui", ["action"] = "view" }, Wait, ct);
        Assert.True(GameClient.IsOk(view));
        Assert.Equal("uiautomator", (string?)view["source"]);
        Assert.Equal(1, (int?)view["count"]);
        var node = (JsonObject)view["nodes"]![0]!;
        Assert.Equal("n0", (string?)node["ref"]);
        Assert.Equal("Launch", (string?)node["text"]);

        var click = await client.CallAsync(new JsonObject { ["op"] = "ui", ["action"] = "click", ["ref"] = "n0" }, Wait, ct);
        Assert.True(GameClient.IsOk(click));
        Assert.Equal(300, (int?)click["x"]);
        Assert.Equal(340, (int?)click["y"]);
        Assert.Contains("input tap 300 340", adb.ShellCommands);
        Assert.Equal("unchanged", (string?)click["outcome"]);
        Assert.False((bool?)click["changed"]);

        var byText = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "tap", ["text"] = "Launch", ["observeMs"] = 200,
        }, Wait, ct);
        Assert.Equal("unchanged", (string?)byText["outcome"]);

        adb.UiDumpXml = adb.UiDumpXml.Replace("Launch", "Resume", StringComparison.Ordinal);
        foreach (string expected in new[] { "changed", "unchanged" })
        {
            var repeated = await client.CallAsync(new JsonObject
            {
                ["op"] = "ui", ["action"] = "click", ["ref"] = "n0", ["observeMs"] = 200,
            }, Wait, ct);
            Assert.Equal(expected, (string?)repeated["outcome"]);
            Assert.Equal(expected == "changed", (bool?)repeated["changed"]);
        }

        adb.UiDumpXml = "<hierarchy>";
        var malformed = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "scroll", ["ref"] = "n0", ["observeMs"] = 200,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(malformed));
        Assert.Equal("unverified", (string?)malformed["outcome"]);
        Assert.False((bool?)malformed["changed"]);

        adb.UiDumpXml = "<hierarchy/>";
        var closed = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "tap", ["ref"] = "n0", ["observeMs"] = 200,
        }, Wait, ct);
        Assert.Equal("closed", (string?)closed["outcome"]);
        Assert.True((bool?)closed["changed"]);

        var missing = await client.CallAsync(new JsonObject { ["op"] = "ui", ["action"] = "click", ["ref"] = "n0" }, Wait, ct);
        Assert.False(GameClient.IsOk(missing));
        Assert.Equal("not_found", (string?)missing["code"]);
    }

    [Fact]
    public async Task IdleProxyKeepsConnectedClientsAndRetiresWithoutStoppingDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb, ReplaceExisting = true,
            IdleTimeout = TimeSpan.FromMilliseconds(350), StopVmOnClose = true, StopAppOnClose = "test.pkg",
        });
        await server.StartAsync(ct);
        var ep = Assert.Single(Discovery.List(runDir: _dir));
        Assert.False(Discovery.MatchesProcess(ep with { ProcessStartUtcTicks = 1 }));
        await using (var client = await GameClient.ConnectAsync(ep, Wait, ct))
        {
            await Task.Delay(800, ct);
            Assert.True(GameClient.IsOk(await client.CallAsync("ping", Wait, ct)));
            Assert.Throws<IOException>(() => ProxyRegistration.Publish(_dir, server.Serial, () => throw new IOException()));
            Assert.Equal(ep, Assert.Single(Discovery.List(runDir: _dir)));
        }
        await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);
        Assert.Empty(Discovery.List(runDir: _dir));
        Assert.Empty(adb.KilledEmulators);
        Assert.Empty(adb.ForceStoppedApps);
    }

    [Fact]
    public async Task ProxyRegistrationsSerializeConcurrentWriters()
    {
        int active = 0;
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            ProxyRegistration.Publish(_dir, i % 2 == 0 ? "device" : "DEVICE", () =>
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                Thread.Sleep(5);
                Interlocked.Decrement(ref active);
            }), TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task ProxyServerVmModeStopsVmOnCloseAndUsesAvdInstanceName()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            TargetMode = "vm",
            AvdName = "mc-test",
            StopVmOnClose = true,
            StopAppOnClose = "org.levimc.launcher",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        Assert.NotNull(server.Endpoint);
        Assert.Equal("android-vm:mc-test@emulator-5554", server.Endpoint.Instance);
        Assert.Equal("vm", server.TargetMode);
        Assert.True(Launcher.IsBeDDProcess(server.Endpoint));

        await using var client = await GameClient.ConnectAsync(server.Endpoint, Wait, ct);
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal("vm", (string?)ping["targetMode"]);
        Assert.Equal("mc-test", (string?)ping["avd"]);

        var close = await client.CallAsync("close", Wait, ct);
        Assert.True(GameClient.IsOk(close));
        await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);

        Assert.Contains("emulator-5554", adb.KilledEmulators);
        Assert.Contains(("emulator-5554", "org.levimc.launcher"), adb.ForceStoppedApps);
    }

    [Fact]
    public async Task ProxyServerDeviceModeAutoDiscoverUpgradesToHybridOrFallsBackToAdb()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Device mode with AutoDiscover + native endpoint available -> upgrades to hybrid mode.
        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ping" => new JsonObject { ["ok"] = true, ["protocol"] = 2, ["kind"] = "client", ["nativeMod"] = true },
            _ => new JsonObject { ["ok"] = true },
        });
        var adbWithNative = new MockAdbClient
        {
            Devices = [new AdbDevice("R5CR123456", "device", "Galaxy", "dm3q", "dm3q")],
            ForwardReturnPort = upstream.Port,
            DiscoveredEndpoint = new NativeModEndpoint(19135, upstream.Token, 4321, "logcat", "android"),
        };
        await using (var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "R5CR123456",
            TargetMode = "device",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adbWithNative,
        }))
        {
            await server.StartAsync(ct);
            Assert.NotNull(server.Endpoint);
            Assert.Equal("android-device:R5CR123456", server.Endpoint.Instance);
            Assert.Equal("device", server.TargetMode);
            Assert.Equal("hybrid", server.BridgeMode);
            Assert.Equal("logcat", server.DiscoverySource);
            Assert.True(server.UpstreamConnected);

            await using var client = await GameClient.ConnectAsync(server.Endpoint, Wait, ct);
            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            Assert.Equal("device", (string?)ping["targetMode"]);
            Assert.Equal("hybrid", (string?)ping["bridgeMode"]);
            Assert.Equal("logcat", (string?)ping["discoverySource"]);
            Assert.True((bool?)ping["nativeMod"]);
        }

        // 2. Device mode with AutoDiscover + no native endpoint -> falls back cleanly to adb mode.
        var adbNoNative = new MockAdbClient
        {
            Devices = [new AdbDevice("192.168.1.50:5555", "device", "Pixel", "tokay", "tokay")],
            DiscoveredEndpoint = null,
        };
        await using (var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "192.168.1.50:5555",
            TargetMode = "device",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adbNoNative,
        }))
        {
            await server.StartAsync(ct);
            Assert.NotNull(server.Endpoint);
            Assert.Equal("android-device:192.168.1.50:5555", server.Endpoint.Instance);
            Assert.Equal("device", server.TargetMode);
            Assert.Equal("adb", server.BridgeMode);
            Assert.False(server.UpstreamConnected);

            await using var client = await GameClient.ConnectAsync(server.Endpoint, Wait, ct);
            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            Assert.Equal("device", (string?)ping["targetMode"]);
            Assert.Equal("adb", (string?)ping["bridgeMode"]);
        }
    }

    [Fact]
    public void RegistryResolvesThreeWordAndroidCommandsAndAliases()
    {
        var (vmCreate, w1) = Registry.Find(["android", "vm", "create", "demo"]);
        Assert.NotNull(vmCreate);
        Assert.Equal("android vm create", vmCreate.Path);
        Assert.Equal(3, w1);

        var (vmLs, w2) = Registry.Find(["android", "vm", "ls"]);
        Assert.NotNull(vmLs);
        Assert.Equal("android vm list", vmLs.Path);
        Assert.Equal(3, w2);

        var (vmRm, w3) = Registry.Find(["android", "vm", "rm", "demo"]);
        Assert.NotNull(vmRm);
        Assert.Equal("android vm remove", vmRm.Path);
        Assert.Equal(3, w3);

        var (modInstall, w4) = Registry.Find(["android", "mod", "install"]);
        Assert.NotNull(modInstall);
        Assert.Equal("android mod install", modInstall.Path);
        Assert.Equal(3, w4);

        // 2-word alias still resolves cleanly, and 3-word alias ("rm") does not leak to 2-word level.
        var (devLs, w5) = Registry.Find(["android", "ls"]);
        Assert.NotNull(devLs);
        Assert.Equal("android devices", devLs.Path);
        Assert.Equal(2, w5);

        var (leakedRm, _) = Registry.Find(["android", "rm"]);
        Assert.Null(leakedRm);
    }

    [Fact]
    public void ResolveOnlineDeviceFiltersAndValidatesMode()
    {
        var adb = new MockAdbClient
        {
            Devices =
            [
                new AdbDevice("emulator-5554", "device", "Pixel_8", "sdk", "emu64xa"),
                new AdbDevice("R5CR123456", "device", "Galaxy", "dm3q", "dm3q"),
            ],
        };

        // auto with both emulator and physical device requires --serial
        Assert.Throws<CliError>(() => AndroidCommands.ResolveOnlineDevice(adb, null, AndroidTargetMode.Auto));

        // vm filters to emulator-5554
        var vmTarget = AndroidCommands.ResolveOnlineDevice(adb, null, AndroidTargetMode.Vm);
        Assert.Equal("emulator-5554", vmTarget.Serial);

        // device filters to R5CR123456
        var devTarget = AndroidCommands.ResolveOnlineDevice(adb, null, AndroidTargetMode.Device);
        Assert.Equal("R5CR123456", devTarget.Serial);

        // explicit mismatched mode + serial throws Usage
        Assert.Throws<CliError>(() => AndroidCommands.ResolveOnlineDevice(adb, "R5CR123456", AndroidTargetMode.Vm));
        Assert.Throws<CliError>(() => AndroidCommands.ResolveOnlineDevice(adb, "emulator-5554", AndroidTargetMode.Device));
    }

    [Fact]
    public void ParsesScreenSizePreferringOverride()
    {
        Assert.Equal((720, 1600), AdbClient.ParseScreenSize("Physical size: 1080x2400\nOverride size: 720x1600\n"));
        Assert.Equal((1080, 2400), AdbClient.ParseScreenSize("Physical size: 1080x2400\n"));
        Assert.Equal((0, 0), AdbClient.ParseScreenSize("unexpected"));
    }

    [Fact]
    public void EscapesAdbInputText()
    {
        Assert.Equal(@"hello%sworld\!", AdbClient.EscapeInputText("hello world!"));
        Assert.Equal(@"a\$b\&c\;d", AdbClient.EscapeInputText("a$b&c;d"));
    }

    [Fact]
    public async Task ProxyServerRejectsOriginAndBadAuthAndAcceptsQueryToken()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            Label = "unit",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        // 1. Origin header must be rejected with HTTP 403.
        string originResp = await SendRawHandshakeAsync(server.Port,
            $"GET /v1 HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\nOrigin: http://evil.example\r\n" +
            $"Authorization: Bearer {server.Token}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", ct);
        Assert.StartsWith("HTTP/1.1 403", originResp);

        // 2. Wrong token must be rejected with HTTP 401.
        string unauthResp = await SendRawHandshakeAsync(server.Port,
            $"GET /v1 HTTP/1.1\r\nHost: 127.0.0.1:{server.Port}\r\n" +
            "Authorization: Bearer deadbeef\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n", ct);
        Assert.StartsWith("HTTP/1.1 401", unauthResp);

        // 3. ?token= query parameter must upgrade and answer ping.
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        await ws.ConnectAsync(new Uri($"{server.Url}?token={server.Token}"), ct);
        byte[] pingReq = Encoding.UTF8.GetBytes("""{"id":7,"op":"ping"}""");
        await ws.SendAsync(pingReq, WebSocketMessageType.Text, true, ct);
        var buf = new byte[4096];
        var recv = await ws.ReceiveAsync(buf, ct);
        var pong = (JsonObject)JsonNode.Parse(buf.AsSpan(0, recv.Count))!;
        Assert.Equal(7, (int?)pong["id"]);
        Assert.True((bool?)pong["ok"]);
        Assert.Equal("android", (string?)pong["platform"]);
        Assert.Equal("adb", (string?)pong["bridgeMode"]);
    }

    [Fact]
    public async Task HiddenAndroidProxyRemainsDiscoverableButManagerSkipsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = new MockAdbClient(), HideFromManager = true,
        });
        await server.StartAsync(ct);

        using var monitor = new GameMonitor(_dir, useJobs: false);
        monitor.Scan();
        Assert.Empty(monitor.Snapshot());
        Assert.Equal(0, ManagerInstance.CountGames(_dir));
        var ep = Assert.Single(Discovery.List(runDir: _dir));
        Assert.Equal("client", ep.Kind);
        Assert.True(ep.HideFromManager);
        Assert.True(Launcher.IsBeDDProcess(ep));
        await using var client = await GameClient.ConnectAsync(ep, Wait, ct);
        Assert.True(GameClient.IsOk(await client.CallAsync("ping", Wait, ct)));
    }

    [Fact]
    public async Task ProxyServerAdbOnlyLoopbackOpsAndCloseLifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            Label = "smoke",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        // Discovery file exists and matches schema.
        var discovered = Discovery.List(runDir: _dir);
        var ep = Assert.Single(discovered);
        Assert.Equal(2, ep.Protocol);
        Assert.Equal("client", ep.Kind);
        Assert.False(ep.HideFromManager);
        Assert.Equal(1, ManagerInstance.CountGames(_dir));
        Assert.Equal("android-vm:emulator-5554", ep.Instance);
        Assert.Equal("", ep.InstanceDir);
        Assert.Equal(AndroidProxyServer.BridgeVersion, ep.ModVersion);
        Assert.True(Launcher.IsBeDDProcess(ep));

        await using var client = await GameClient.ConnectAsync(ep, Wait, ct);

        // ping
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal("android", (string?)ping["platform"]);
        Assert.Equal("emulator-5554", (string?)ping["serial"]);
        Assert.Equal("vm", (string?)ping["targetMode"]);
        Assert.Equal(0L, (long?)ping["hwnd"]);
        Assert.Equal("frame", (string?)ping["previewMode"]);
        Assert.Equal("adb", (string?)ping["bridgeMode"]);
        Assert.Equal("input", (string?)ping["defaultMode"]);

        // state
        var state = await client.CallAsync("state", Wait, ct);
        Assert.True(GameClient.IsOk(state));
        Assert.Equal(1080, (int?)state["width"]);
        Assert.Equal(2400, (int?)state["height"]);
        Assert.Contains("com.mojang.minecraftpe", (string?)state["focus"]);

        var shotMem = await client.CallAsync(new JsonObject { ["op"] = "screenshot" }, Wait, ct);
        Assert.True(GameClient.IsOk(shotMem));
        Assert.Equal(1080, (int?)shotMem["width"]);
        Assert.Equal(2400, (int?)shotMem["height"]);
        Assert.Equal("png", (string?)shotMem["format"]);
        Assert.Equal(Convert.ToBase64String(adb.ScreenshotBytes), (string?)shotMem["data"]);
        Assert.False(shotMem.ContainsKey("base64"));

        // mouse, key, text
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["x"] = 100, ["y"] = 200 }, Wait, ct)));
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["x"] = 110, ["y"] = 210, ["holdMs"] = 0 }, Wait, ct)));
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["x"] = 120, ["y"] = 220, ["holdMs"] = 180 }, Wait, ct)));
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "swipe", ["x"] = 10, ["y"] = 20, ["x2"] = 30, ["y2"] = 40, ["durationMs"] = 250 }, Wait, ct)));
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "key", ["key"] = "HOME" }, Wait, ct)));
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "text", ["text"] = "hi there" }, Wait, ct)));

        Assert.Contains("input swipe 100 200 100 200 120", adb.ShellCommands);
        Assert.Contains("input tap 110 210", adb.ShellCommands);
        Assert.Contains("input swipe 120 220 120 220 180", adb.ShellCommands);
        Assert.Contains("input swipe 10 20 30 40 250", adb.ShellCommands);
        Assert.Contains("input keyevent 3", adb.ShellCommands);
        Assert.Contains("input text hi%sthere", adb.ShellCommands);

        // close -> replies ok:true, exits server, deletes discovery file.
        var close = await client.CallAsync("close", Wait, ct);
        Assert.True(GameClient.IsOk(close));
        await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);
        Assert.Empty(Discovery.List(runDir: _dir));
    }

    [Fact]
    public void ParsesForwardTargetsWithoutCollapsingNonTcpOrDuplicateListeners()
    {
        var forwards = AdbClient.ParseForwardsOutput(
            "* daemon started successfully *\r\n" +
            "emulator-5554  tcp:40123\ttcp:19135\r\n" +
            "other tcp:40123 localabstract:socket\n" +
            "other tcp:40124 jdwp:19135\n" +
            "invalid tcp:70000 tcp:42\ninvalid tcp:-1 tcp:1\n");
        Assert.Collection(forwards,
            f =>
            {
                Assert.Equal(new AdbForward("emulator-5554", 40123, "tcp:19135"), f);
                Assert.Equal(19135, f.RemotePort);
            },
            f =>
            {
                Assert.Equal(new AdbForward("other", 40123, "localabstract:socket"), f);
                Assert.Null(f.RemotePort);
            },
            f => Assert.Equal(new AdbForward("other", 40124, "jdwp:19135"), f));
    }

    private static async Task WaitForUpstreamAsync(AndroidProxyServer server, bool connected, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Wait);
        while (server.UpstreamConnected != connected)
            await Task.Delay(10, timeout.Token);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("other-device")]
    [InlineData("non-tcp")]
    [InlineData("ambiguous")]
    [InlineData("listing-failed")]
    public async Task ExplicitRemotePortReconnectSkipsUnverifiedListener(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var original = new FakeGameServer(_ => new JsonObject { ["ok"] = true });
        await using var replacement = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "replacement", Token = original.Token, RunDir = Path.Combine(_dir, "replacement"), Adb = new MockAdbClient(),
        });
        await replacement.StartAsync(ct);
        var adb = new MockAdbClient { ForwardReturnPort = original.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "device", RemotePort = 19135, RemoteToken = original.Token, RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Assert.True(GameClient.IsOk(await client.CallAsync("custom", Wait, ct)));
        Assert.Equal(0, adb.ListForwardCalls);

        var owned = Assert.Single(adb.Mappings);
        switch (change)
        {
            case "missing": adb.Mappings.Clear(); break;
            case "changed": adb.Mappings[0] = owned with { Remote = "tcp:19136" }; break;
            case "other-device": adb.Mappings[0] = owned with { Serial = "DEVICE" }; break;
            case "non-tcp": adb.Mappings[0] = owned with { Remote = "jdwp:19135" }; break;
            case "ambiguous": adb.Mappings.Add(owned with { Serial = "other" }); break;
            case "listing-failed": adb.FailListForwards = true; break;
        }
        adb.Mappings.Add(owned with { LocalPort = 1234 }); // Another proxy to the same remote.
        var preserved = adb.Mappings.ToArray();
        adb.ForwardReturnPort = replacement.Port;
        await original.CloseAllAsync();
        await WaitForUpstreamAsync(server, false, ct);

        var reply = await client.CallAsync("ping", Wait, ct);
        Assert.True((bool?)reply["upstreamConnected"]);
        Assert.Equal(replacement.Port, server.ForwardedLocalPort);
        Assert.Equal(1, Volatile.Read(ref original.Connections));
        Assert.Empty(adb.RemovedForwards);
        Assert.Equal(1, adb.ListForwardCalls);
        adb.FailListForwards = false;
        await server.StopAsync().WaitAsync(Wait, ct);
        Assert.Equal(("device", replacement.Port), Assert.Single(adb.RemovedForwards));
        Assert.Equal(preserved, adb.Mappings);
    }

    [Fact]
    public async Task VerifiedForwardIsReusedOnceAcrossConcurrentReconnects()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(_ => new JsonObject { ["ok"] = true });
        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "device", RemotePort = 19135, RemoteToken = upstream.Token, RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Assert.True(GameClient.IsOk(await client.CallAsync("custom", Wait, ct)));
        await upstream.CloseAllAsync();
        await WaitForUpstreamAsync(server, false, ct);
        var results = await Task.WhenAll(client.CallAsync("custom", Wait, ct), client.CallAsync("custom", Wait, ct));
        Assert.All(results, reply => Assert.True(GameClient.IsOk(reply)));
        Assert.Equal(2, Volatile.Read(ref upstream.Connections));
        Assert.Single(adb.Forwards);
        Assert.Equal(1, adb.ListForwardCalls);
        Assert.Empty(adb.RemovedForwards);
    }

    [Fact]
    public async Task AutoDiscoveryReleasesPreviousRemoteAndConnectsToNewEndpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var first = new FakeGameServer(_ => new JsonObject { ["ok"] = true });
        await using var next = new FakeGameServer(_ => new JsonObject { ["ok"] = true });
        var adb = new MockAdbClient
        {
            ForwardReturnPort = first.Port,
            DiscoveredEndpoint = new NativeModEndpoint(19135, first.Token, 1, "logcat", "android"),
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "device", AutoDiscover = true, RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Assert.True(GameClient.IsOk(await client.CallAsync("custom", Wait, ct)));
        adb.ForwardReturnPort = next.Port;
        adb.DiscoveredEndpoint = new NativeModEndpoint(19136, next.Token, 2, "runfile", "android");
        await first.CloseAllAsync();
        await WaitForUpstreamAsync(server, false, ct);
        await WaitForUpstreamAsync(server, true, ct);
        Assert.Equal(("device", first.Port), Assert.Single(adb.RemovedForwards));
        Assert.Equal(new AdbForward("device", next.Port, "tcp:19136"), Assert.Single(adb.Mappings));
        Assert.Equal("runfile", server.DiscoverySource);
        Assert.True(GameClient.IsOk(await client.CallAsync("custom", Wait, ct)));
    }

    [Fact]
    public async Task FailedReconnectRetriesOnceReleasesBothVerifiedListenersAndCanRecover()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var original = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "initial", RunDir = Path.Combine(_dir, "initial"), Adb = new MockAdbClient(),
        });
        await original.StartAsync(ct);
        await using var rejected = new FakeGameServer(_ => null); // Deliberately different token.
        var adb = new MockAdbClient { ForwardReturnPort = original.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "device", RemotePort = 19135, RemoteToken = original.Token, RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Assert.True(server.UpstreamConnected);
        await original.StopAsync().WaitAsync(Wait, ct);
        await WaitForUpstreamAsync(server, false, ct);
        adb.ForwardReturnPort = rejected.Port;
        var reply = await client.CallAsync("custom", Wait, ct);
        Assert.Equal("upstream_unavailable", (string?)reply["code"]);
        Assert.Equal(0, server.ForwardedLocalPort);
        Assert.Empty(adb.Mappings);
        Assert.Collection(adb.RemovedForwards,
            f => Assert.Equal(("device", original.Port), f),
            f => Assert.Equal(("device", rejected.Port), f));
        Assert.Equal(3, adb.ListForwardCalls); // Preflight plus a fresh check before each removal.

        await using var recovered = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "recovered", Token = original.Token, RunDir = Path.Combine(_dir, "recovered"), Adb = new MockAdbClient(),
        });
        await recovered.StartAsync(ct);
        adb.ForwardReturnPort = recovered.Port;
        Assert.True((bool?)(await client.CallAsync("ping", Wait, ct))["upstreamConnected"]);
        Assert.Equal(recovered.Port, server.ForwardedLocalPort);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("remove")]
    [InlineData("changed")]
    [InlineData("ambiguous")]
    public async Task ShutdownClearsOwnershipAndDiscoveryEvenIfForwardCannotBeRemoved(string failure)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(_ => null);
        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "device", RemotePort = 19135, RemoteToken = upstream.Token, RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        string path = server.DiscoveryFile!;
        var owned = Assert.Single(adb.Mappings);
        switch (failure)
        {
            case "list": adb.FailListForwards = true; break;
            case "remove": adb.FailRemoveForward = true; break;
            case "changed": adb.Mappings[0] = owned with { Remote = "tcp:19136" }; break;
            case "ambiguous": adb.Mappings.Add(owned); break;
        }
        var preserved = adb.Mappings.ToArray();
        await server.StopAsync().WaitAsync(Wait, ct);
        await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);
        Assert.False(File.Exists(path));
        Assert.Equal(0, server.ForwardedLocalPort);
        Assert.Equal(preserved, adb.Mappings);
        if (failure == "remove")
            Assert.Single(adb.RemovedForwards);
        else
            Assert.Empty(adb.RemovedForwards);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentShutdownSendsNormalCloseAndBoundsClientDrain(bool acknowledge)
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb, StopVmOnClose = true,
        });
        await server.StartAsync(ct);
        string path = server.DiscoveryFile!;
        using var partial = new TcpClient();
        await partial.ConnectAsync("127.0.0.1", server.Port, ct);
        var stream = partial.GetStream();
        await stream.WriteAsync("GET /v1 HTTP/1.1\r\n"u8.ToArray(), ct);
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        await ws.ConnectAsync(new Uri($"{server.Url}?token={server.Token}"), ct);
        var stop = server.StopAsync();
        Assert.Same(stop, server.StopAsync());
        Assert.Same(stop, server.DisposeAsync().AsTask());
        Assert.Same(stop, server.DisposeAsync().AsTask());
        var received = await ws.ReceiveAsync(new ArraySegment<byte>(new byte[64]), ct).WaitAsync(Wait, ct);
        Assert.Equal(WebSocketMessageType.Close, received.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, received.CloseStatus);
        if (acknowledge)
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct);
        await stop.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);
        Assert.False(File.Exists(path));
        Assert.Equal("emulator-5554", Assert.Single(adb.KilledEmulators));
        try
        {
            Assert.Equal(0, await stream.ReadAsync(new byte[1], ct).AsTask().WaitAsync(TimeSpan.FromSeconds(1), ct));
        }
        catch (IOException) { } // Windows may reset a TCP connection with unread header bytes.
    }

    [Fact]
    public async Task ProxyServerHybridModeForwardsModOpsAndRemovesForwardOnClose()
    {
        var ct = TestContext.Current.CancellationToken;
        bool upstreamClosed = false;
        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ping" => new JsonObject { ["ok"] = true, ["protocol"] = 2, ["kind"] = "client", ["nativeMod"] = true },
            "custom" => new JsonObject { ["ok"] = true, ["echo"] = req["v"]?.DeepClone() },
            "close" => MarkClosed(),
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });
        JsonObject MarkClosed()
        {
            upstreamClosed = true;
            return new JsonObject { ["ok"] = true };
        }

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        Assert.Single(adb.Forwards);
        Assert.True(server.UpstreamConnected);

        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // ping forwarded to upstream and enriched with bridge metadata
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.True((bool?)ping["nativeMod"]);
        Assert.Equal("hybrid", (string?)ping["bridgeMode"]);
        Assert.True((bool?)ping["upstreamConnected"]);

        // custom op forwarded to upstream
        var custom = await client.CallAsync(new JsonObject { ["op"] = "custom", ["v"] = 42 }, Wait, ct);
        Assert.True(GameClient.IsOk(custom));
        Assert.Equal(42, (int?)custom["echo"]);

        // mouse handled locally via ADB
        var click = await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["x"] = 50, ["y"] = 60 }, Wait, ct);
        Assert.True(GameClient.IsOk(click));
        Assert.Contains("input swipe 50 60 50 60 120", adb.ShellCommands);

        // close forwards upstream, removes adb forward, deletes discovery file
        var close = await client.CallAsync("close", Wait, ct);
        Assert.True(GameClient.IsOk(close));
        await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);
        Assert.True(upstreamClosed);
        Assert.Contains(("emulator-5554", upstream.Port), adb.RemovedForwards);
    }

    [Fact]
    public async Task ProxyServerBucketBMouseRelativeRefAndWheelOps()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient
        {
            UiDumpXml = """
                <?xml version="1.0" encoding="UTF-8"?>
                <hierarchy rotation="0">
                  <node text="Play" resource-id="com.mojang.minecraftpe:id/play" class="android.widget.Button" content-desc="" clickable="true" visible-to-user="true" bounds="[200,300][400,380]" />
                </hierarchy>
                """,
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Populate UI node cache for ref lookups.
        var view = await client.CallAsync(new JsonObject { ["op"] = "ui", ["action"] = "view" }, Wait, ct);
        Assert.True(GameClient.IsOk(view));

        // Relative coords rx/ry on 1080x2400 -> (540, 600) with default 120ms holdMs.
        var relClick = await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["rx"] = 0.5, ["ry"] = 0.25 }, Wait, ct);
        Assert.True(GameClient.IsOk(relClick));
        Assert.Equal(540, (int?)relClick["x"]);
        Assert.Equal(600, (int?)relClick["y"]);
        Assert.Contains("input swipe 540 600 540 600 120", adb.ShellCommands);

        // Click by cached UI node ref -> center (300, 340).
        var refClick = await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["ref"] = "n0" }, Wait, ct);
        Assert.True(GameClient.IsOk(refClick));
        Assert.Equal(300, (int?)refClick["x"]);
        Assert.Equal(340, (int?)refClick["y"]);
        Assert.Contains("input swipe 300 340 300 340 120", adb.ShellCommands);

        // Unknown ref returns not_found error.
        var badRef = await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["ref"] = "n99" }, Wait, ct);
        Assert.False(GameClient.IsOk(badRef));
        Assert.Equal("not_found", (string?)badRef["code"]);

        // Wheel scroll centered at screen center (540, 1200) with deltaY=300 -> swipe 540 1350 -> 540 1050.
        var wheelCenter = await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "wheel", ["deltaY"] = 300 }, Wait, ct);
        Assert.True(GameClient.IsOk(wheelCenter));
        Assert.Contains("input swipe 540 1350 540 1050 200", adb.ShellCommands);

        // Wheel scroll at explicit (x, y) with negative delta -> swipe down (400 -> 600).
        var wheelPos = await client.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "wheel", ["x"] = 200, ["y"] = 500, ["delta"] = -200 }, Wait, ct);
        Assert.True(GameClient.IsOk(wheelPos));
        Assert.Contains("input swipe 200 400 200 600 200", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerBucketBKeyActionsHoldReleaseAndTextDelay()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Short press vs longpress (holdMs >= 400).
        var shortPress = await client.CallAsync(new JsonObject { ["op"] = "key", ["key"] = "ENTER", ["action"] = "press", ["holdMs"] = 100 }, Wait, ct);
        Assert.True(GameClient.IsOk(shortPress));
        Assert.Contains("input keyevent 66", adb.ShellCommands);

        var longPress = await client.CallAsync(new JsonObject { ["op"] = "key", ["key"] = "ENTER", ["action"] = "press", ["holdMs"] = 500 }, Wait, ct);
        Assert.True(GameClient.IsOk(longPress));
        Assert.True((bool?)longPress["longpress"]);
        Assert.Contains("input keyevent --longpress 66", adb.ShellCommands);

        // Down records keys in held state; up removes single key; release clears the rest.
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "key", ["key"] = "W", ["action"] = "down" }, Wait, ct)));
        Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject { ["op"] = "key", ["key"] = "SHIFT", ["action"] = "down" }, Wait, ct)));

        var stateHeld = await client.CallAsync("state", Wait, ct);
        var heldKeys = stateHeld["held"]?["keys"]?.AsArray();
        Assert.NotNull(heldKeys);
        Assert.Equal(2, heldKeys.Count);
        Assert.Contains("W", heldKeys.Select(n => (string?)n));
        Assert.Contains("SHIFT", heldKeys.Select(n => (string?)n));

        var keyUp = await client.CallAsync(new JsonObject { ["op"] = "key", ["key"] = "w", ["action"] = "up" }, Wait, ct);
        Assert.True(GameClient.IsOk(keyUp));
        Assert.True((bool?)keyUp["wasHeld"]);

        var release = await client.CallAsync("release", Wait, ct);
        Assert.True(GameClient.IsOk(release));
        var released = release["releasedKeys"]?.AsArray();
        Assert.NotNull(released);
        Assert.Single(released);
        Assert.Equal("SHIFT", (string?)released[0]);

        var stateAfterRelease = await client.CallAsync("state", Wait, ct);
        Assert.Empty(stateAfterRelease["held"]!["keys"]!.AsArray());

        // Text with delayMs types char-by-char.
        adb.ShellCommands.Clear();
        var delayedText = await client.CallAsync(new JsonObject { ["op"] = "text", ["text"] = "ab", ["delayMs"] = 1 }, Wait, ct);
        Assert.True(GameClient.IsOk(delayedText));
        Assert.Equal(["input text a", "input text b"], adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerBucketBRawRelativeSwipeAndClamping()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Default origin is screen center (540, 1200) and default durationMs is 180.
        var rawCenter = await client.CallAsync(new JsonObject { ["op"] = "raw", ["dx"] = 120, ["dy"] = -80 }, Wait, ct);
        Assert.True(GameClient.IsOk(rawCenter));
        Assert.Equal(540, (int?)rawCenter["from"]?[0]);
        Assert.Equal(1200, (int?)rawCenter["from"]?[1]);
        Assert.Equal(660, (int?)rawCenter["to"]?[0]);
        Assert.Equal(1120, (int?)rawCenter["to"]?[1]);
        Assert.Equal(180, (int?)rawCenter["durationMs"]);
        Assert.Contains("input swipe 540 1200 660 1120 180", adb.ShellCommands);

        // Clamps to upper bounds [0..w-1, 0..h-1] and computes steps*16.
        var rawClampHi = await client.CallAsync(new JsonObject { ["op"] = "raw", ["x"] = 1000, ["y"] = 2350, ["dx"] = 500, ["dy"] = 500, ["steps"] = 10 }, Wait, ct);
        Assert.True(GameClient.IsOk(rawClampHi));
        Assert.Equal(1079, (int?)rawClampHi["to"]?[0]);
        Assert.Equal(2399, (int?)rawClampHi["to"]?[1]);
        Assert.Equal(160, (int?)rawClampHi["durationMs"]);
        Assert.Contains("input swipe 1000 2350 1079 2399 160", adb.ShellCommands);

        // Clamps to lower bounds [0, 0] and clamps durationMs to >= 50.
        var rawClampLo = await client.CallAsync(new JsonObject { ["op"] = "raw", ["x"] = 10, ["y"] = 10, ["dx"] = -500, ["dy"] = -500, ["durationMs"] = 5 }, Wait, ct);
        Assert.True(GameClient.IsOk(rawClampLo));
        Assert.Equal(0, (int?)rawClampLo["to"]?[0]);
        Assert.Equal(0, (int?)rawClampLo["to"]?[1]);
        Assert.Equal(50, (int?)rawClampLo["durationMs"]);
        Assert.Contains("input swipe 10 10 0 0 50", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerBucketBFlushFocusWindowManagerAndSymbolsAdbMode()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        adb.Props["sys.boot_completed"] = "1";
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            Label = "parity",
            StopAppOnClose = "com.mojang.minecraftpe",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // ping & state include client {width, height} and state includes held & audioMuted.
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal(1080, (int?)ping["client"]?["width"]);
        Assert.Equal(2400, (int?)ping["client"]?["height"]);

        // flush uses ADB barrier getprop sys.boot_completed.
        var flush = await client.CallAsync("flush", Wait, ct);
        Assert.True(GameClient.IsOk(flush));
        Assert.Equal("adb", (string?)flush["source"]);
        Assert.Contains("getprop sys.boot_completed", adb.ShellCommands);

        // focus query without restore, then with restore:true using StopAppOnClose.
        var focusQuery = await client.CallAsync("focus", Wait, ct);
        Assert.True(GameClient.IsOk(focusQuery));
        Assert.Contains("com.mojang.minecraftpe", (string?)focusQuery["focus"]);
        Assert.False((bool?)focusQuery["restored"]);
        Assert.Empty(adb.StartedApps);

        var focusRestore = await client.CallAsync(new JsonObject { ["op"] = "focus", ["restore"] = true }, Wait, ct);
        Assert.True(GameClient.IsOk(focusRestore));
        Assert.True((bool?)focusRestore["restored"]);
        Assert.Contains(("emulator-5554", "com.mojang.minecraftpe"), adb.StartedApps);

        // window query, wm size resize, and wm size reset.
        var winQuery = await client.CallAsync("window", Wait, ct);
        Assert.True(GameClient.IsOk(winQuery));
        Assert.Equal(1080, (int?)winQuery["width"]);
        Assert.Equal(2400, (int?)winQuery["height"]);
        Assert.Equal(1080, (int?)winQuery["clientWidth"]);
        Assert.Equal(2400, (int?)winQuery["clientHeight"]);

        var winResize = await client.CallAsync(new JsonObject { ["op"] = "window", ["width"] = 720, ["height"] = 1280 }, Wait, ct);
        Assert.True(GameClient.IsOk(winResize));
        Assert.Equal(720, (int?)winResize["width"]);
        Assert.Equal(1280, (int?)winResize["height"]);
        Assert.Contains("wm size 720x1280", adb.ShellCommands);

        var winReset = await client.CallAsync(new JsonObject { ["op"] = "window", ["reset"] = true }, Wait, ct);
        Assert.True(GameClient.IsOk(winReset));
        Assert.Equal(1080, (int?)winReset["width"]);
        Assert.Equal(2400, (int?)winReset["height"]);
        Assert.Contains("wm size reset", adb.ShellCommands);

        // manager attach, audio mute/unmute, and status.
        var attach = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "attach" }, Wait, ct);
        Assert.True(GameClient.IsOk(attach));
        Assert.True((bool?)attach["attached"]);

        var mute = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "audio", ["muted"] = true }, Wait, ct);
        Assert.True(GameClient.IsOk(mute));
        Assert.True((bool?)mute["audioMuted"]);
        Assert.Contains("cmd media_session volume --stream 3 --set 0", adb.ShellCommands);

        var stateMuted = await client.CallAsync("state", Wait, ct);
        Assert.True((bool?)stateMuted["audioMuted"]);
        Assert.Equal(1080, (int?)stateMuted["client"]?["width"]);
        Assert.Equal(2400, (int?)stateMuted["client"]?["height"]);

        var unmute = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "audio", ["muted"] = false }, Wait, ct);
        Assert.True(GameClient.IsOk(unmute));
        Assert.False((bool?)unmute["audioMuted"]);
        Assert.Contains("cmd media_session volume --stream 3 --set 8", adb.ShellCommands);

        var status = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "status" }, Wait, ct);
        Assert.True(GameClient.IsOk(status));
        Assert.True((bool?)status["attached"]);
        Assert.False((bool?)status["audioMuted"]);
        Assert.Equal("parity", (string?)status["label"]);

        // symbols in ADB-only mode returns clear ERR_HYBRID_REQUIRED error.
        var symbols = await client.CallAsync("symbols", Wait, ct);
        Assert.False(GameClient.IsOk(symbols));
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)symbols["error"]);
        Assert.Contains("libbedd_android.so", (string?)symbols["message"]);
    }

    [Fact]
    public async Task ProxyServerBucketBHybridScreenshotFlushWindowAndSymbols()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] eglPng = FakePngBytes(640, 360);
        string eglB64 = Convert.ToBase64String(eglPng);
        bool failEglScreenshot = false;
        int upstreamFlushCalls = 0;
        int upstreamReleaseCalls = 0;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ping" => new JsonObject
            {
                ["ok"] = true,
                ["protocol"] = 2,
                ["kind"] = "client",
                ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
            },
            "state" => new JsonObject
            {
                ["ok"] = true,
                ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
            },
            "flush" => HandleUpstreamFlush(),
            "release" => HandleUpstreamRelease(),
            "window" => new JsonObject { ["ok"] = true, ["clientWidth"] = 1280, ["clientHeight"] = 720 },
            "symbols" => new JsonObject { ["ok"] = true, ["count"] = 42, ["resolved"] = true },
            "screenshot" => failEglScreenshot
                ? new JsonObject { ["ok"] = false, ["code"] = "ERR_NO_EGL_CONTEXT", ["error"] = "ERR_NO_EGL_CONTEXT" }
                : new JsonObject { ["ok"] = true, ["format"] = "png", ["width"] = 640, ["height"] = 360, ["data"] = eglB64 },
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        JsonObject HandleUpstreamFlush()
        {
            upstreamFlushCalls++;
            return new JsonObject { ["ok"] = true, ["frame"] = 99 };
        }

        JsonObject HandleUpstreamRelease()
        {
            upstreamReleaseCalls++;
            return new JsonObject { ["ok"] = true };
        }

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // ping & window report upstream client dimensions.
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal(1280, (int?)ping["client"]?["width"]);
        Assert.Equal(720, (int?)ping["client"]?["height"]);

        var win = await client.CallAsync("window", Wait, ct);
        Assert.True(GameClient.IsOk(win));
        Assert.Equal(1280, (int?)win["clientWidth"]);
        Assert.Equal(720, (int?)win["clientHeight"]);

        // flush forwards to upstream in Hybrid mode.
        var flush = await client.CallAsync("flush", Wait, ct);
        Assert.True(GameClient.IsOk(flush));
        Assert.Equal(1, upstreamFlushCalls);
        Assert.Equal(99, (int?)flush["frame"]);

        // release forwards to upstream best-effort.
        var release = await client.CallAsync("release", Wait, ct);
        Assert.True(GameClient.IsOk(release));
        Assert.Equal(1, upstreamReleaseCalls);

        // symbols forwards cleanly to upstream.
        var symbols = await client.CallAsync("symbols", Wait, ct);
        Assert.True(GameClient.IsOk(symbols));
        Assert.Equal(42, (int?)symbols["count"]);

        // preferNative uses EGL without invoking ADB screencap.
        adb.ShellCommands.Clear();
        var eglShot = await client.CallAsync(new JsonObject
        {
            ["op"] = "screenshot",
            ["preferNative"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(eglShot));
        Assert.Equal("egl", (string?)eglShot["source"]);
        Assert.Equal("png", (string?)eglShot["format"]);
        Assert.Equal(640, (int?)eglShot["width"]);
        Assert.Equal(360, (int?)eglShot["height"]);
        Assert.Equal(eglPng.Length, (int?)eglShot["bytes"]);
        Assert.Equal(eglB64, (string?)eglShot["data"]);
        Assert.DoesNotContain("exec-out:screencap -p", adb.ShellCommands);

        // screenshot with source:"egl" in-memory keeps data.
        var eglShotMem = await client.CallAsync(new JsonObject { ["op"] = "screenshot", ["source"] = "egl" }, Wait, ct);
        Assert.True(GameClient.IsOk(eglShotMem));
        Assert.Equal("egl", (string?)eglShotMem["source"]);
        Assert.Equal(eglB64, (string?)eglShotMem["data"]);

        // screenshot preferNative:true automatically falls back to ADB when upstream returns ERR_NO_EGL_CONTEXT.
        failEglScreenshot = true;
        var fallbackShot = await client.CallAsync(new JsonObject
        {
            ["op"] = "screenshot",
            ["preferNative"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(fallbackShot));
        Assert.Equal("adb", (string?)fallbackShot["source"]);
        Assert.Equal(1080, (int?)fallbackShot["width"]);
        Assert.Equal(2400, (int?)fallbackShot["height"]);
        Assert.Equal(Convert.ToBase64String(adb.ScreenshotBytes), (string?)fallbackShot["data"]);
        Assert.Contains("exec-out:screencap -p", adb.ShellCommands);

        // Default screenshot (without preferNative/source) uses ADB directly.
        adb.ShellCommands.Clear();
        failEglScreenshot = false;
        var defaultShot = await client.CallAsync(new JsonObject { ["op"] = "screenshot" }, Wait, ct);
        Assert.True(GameClient.IsOk(defaultShot));
        Assert.Equal("adb", (string?)defaultShot["source"]);
        Assert.Contains("exec-out:screencap -p", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerOreUiAdbOnlyReturnsHybridRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var oreui = await client.CallAsync("oreui", Wait, ct);
        Assert.False(GameClient.IsOk(oreui));
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)oreui["code"]);
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)oreui["error"]);
        Assert.Contains("libbedd_android.so", (string?)oreui["message"]);

        var uiOreOnly = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["source"] = "oreui",
        }, Wait, ct);
        Assert.False(GameClient.IsOk(uiOreOnly));
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)uiOreOnly["code"]);
    }

    [Fact]
    public async Task ProxyServerOreUiHybridForwardsAndCachesScaledRefsForMouseClick()
    {
        var ct = TestContext.Current.CancellationToken;
        string? seenUrl = null;
        int? seenTimeout = null;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "oreui" => HandleUpstreamOreUi(req),
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        JsonObject HandleUpstreamOreUi(JsonObject req)
        {
            seenUrl = (string?)req["url"];
            seenTimeout = (int?)req["timeoutMs"];
            return new JsonObject
            {
                ["ok"] = true,
                ["url"] = "ui://./hbui/index.html#/play",
                ["title"] = "Play",
                ["viewport"] = new JsonObject { ["width"] = 640, ["height"] = 360 },
                ["nodes"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "button",
                        ["id"] = "play-btn",
                        ["testId"] = "play-button",
                        ["text"] = "Play",
                        ["bounds"] = new JsonObject { ["x"] = 100, ["y"] = 50, ["w"] = 120, ["h"] = 40 },
                    },
                    new JsonObject
                    {
                        ["ref"] = "custom-settings",
                        ["tag"] = "button",
                        ["text"] = "Settings",
                        ["rect"] = new JsonObject { ["x"] = 100, ["y"] = 120, ["width"] = 120, ["height"] = 40 },
                    },
                },
            };
        }

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1280, 720),
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var oreui = await client.CallAsync(new JsonObject
        {
            ["op"] = "oreui",
            ["url"] = "hbui/index.html",
            ["timeoutMs"] = 3500,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(oreui));
        Assert.Equal("hbui/index.html", seenUrl);
        Assert.Equal(3500, seenTimeout);
        var nodes = (JsonArray)oreui["nodes"]!;
        Assert.Equal(2, nodes.Count);
        Assert.Equal("ore-0", (string?)nodes[0]!["ref"]);
        Assert.Equal("custom-settings", (string?)nodes[1]!["ref"]);

        // 640x360 -> 1280x720 (2x scale): [100,50,220,90] -> [200,100,440,180] -> center (320, 140).
        var click0 = await client.CallAsync(new JsonObject
        {
            ["op"] = "mouse",
            ["action"] = "click",
            ["ref"] = "ore-0",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(click0));
        Assert.Equal(320, (int?)click0["x"]);
        Assert.Equal(140, (int?)click0["y"]);
        Assert.Contains("input swipe 320 140 320 140 120", adb.ShellCommands);

        // Second node kept its explicit ref "custom-settings": [100,120,220,160] -> [200,240,440,320] -> center (320, 280).
        var click1 = await client.CallAsync(new JsonObject
        {
            ["op"] = "mouse",
            ["action"] = "click",
            ["ref"] = "custom-settings",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(click1));
        Assert.Equal(320, (int?)click1["x"]);
        Assert.Equal(280, (int?)click1["y"]);
        Assert.Contains("input swipe 320 280 320 280 120", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerUiOreUiReadScalesViewportAndClickScrollByTextTestIdRef()
    {
        var ct = TestContext.Current.CancellationToken;
        int oreUiCalls = 0;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "oreui" => HandleUpstreamOreUi(),
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        JsonObject HandleUpstreamOreUi()
        {
            oreUiCalls++;
            return new JsonObject
            {
                ["ok"] = true,
                ["url"] = "ui://./hbui/index.html#/worlds",
                ["title"] = "Worlds",
                ["viewport"] = new JsonObject { ["width"] = 640, ["height"] = 360 },
                ["nodes"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "button",
                        ["id"] = "btn-play",
                        ["testId"] = "play-world-btn",
                        ["role"] = "button",
                        ["text"] = "Create New World",
                        ["ariaLabel"] = "Create New World",
                        ["act"] = 1,
                        ["disabled"] = false,
                        ["bounds"] = new JsonObject { ["x"] = 80, ["y"] = 40, ["w"] = 100, ["h"] = 30 },
                    },
                    new JsonObject
                    {
                        ["tag"] = "div",
                        ["id"] = "world-list",
                        ["testId"] = "worlds-scroll",
                        ["role"] = "region",
                        ["text"] = "My World",
                        ["clickable"] = false,
                        ["bounds"] = new JsonObject { ["x"] = 200, ["y"] = 100, ["w"] = 200, ["h"] = 160 },
                    },
                },
            };
        }

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1280, 720),
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Read OreUI tree with viewport scaling 640x360 -> 1280x720.
        var read = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "tree",
            ["source"] = "oreui",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(read));
        Assert.Equal("oreui", (string?)read["source"]);
        Assert.Equal("ui://./hbui/index.html#/worlds", (string?)read["url"]);
        Assert.Equal("Worlds", (string?)read["title"]);
        Assert.Equal(2, (int?)read["count"]);

        var node0 = (JsonObject)read["nodes"]![0]!;
        Assert.Equal("ore-0", (string?)node0["ref"]);
        Assert.Equal("Create New World", (string?)node0["text"]);
        Assert.Equal("play-world-btn", (string?)node0["testId"]);
        Assert.True((bool?)node0["clickable"]);
        Assert.False((bool?)node0["disabled"]);
        // [80,40,180,70] * 2 = [160,80,360,140], center = [260, 110].
        Assert.Equal(160, (int?)node0["bounds"]![0]);
        Assert.Equal(80, (int?)node0["bounds"]![1]);
        Assert.Equal(360, (int?)node0["bounds"]![2]);
        Assert.Equal(140, (int?)node0["bounds"]![3]);
        Assert.Equal(260, (int?)node0["center"]![0]);
        Assert.Equal(110, (int?)node0["center"]![1]);

        // Filtered read (clickableOnly: true).
        var clickableOnly = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "list",
            ["source"] = "oreui",
            ["clickableOnly"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickableOnly));
        Assert.Equal(1, (int?)clickableOnly["count"]);

        // The cached ref avoids a lookup before the swipe. Only the observation reads Ore UI.
        int callsBeforeRefClick = oreUiCalls;
        int callsAtSwipe = -1;
        adb.CustomShell = cmd =>
        {
            if (cmd.StartsWith("input swipe ", StringComparison.Ordinal))
                callsAtSwipe = oreUiCalls;
            return null;
        };
        adb.ShellCommands.Clear();
        var clickRef = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["source"] = "oreui",
            ["ref"] = "ore-0",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickRef));
        Assert.Equal("oreui", (string?)clickRef["source"]);
        Assert.Equal(callsBeforeRefClick, callsAtSwipe);
        Assert.True(oreUiCalls > callsAtSwipe);
        Assert.Equal("unchanged", (string?)clickRef["outcome"]);
        Assert.False((bool?)clickRef["changed"]);
        Assert.Contains("input swipe 260 110 260 110 120", adb.ShellCommands);
        Assert.Equal("ore-0", (string?)clickRef["clicked"]?["ref"]);

        // Click by text (case-insensitive substring fallback).
        adb.ShellCommands.Clear();
        var clickText = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["source"] = "oreui",
            ["text"] = "create new",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickText));
        Assert.Equal("oreui", (string?)clickText["source"]);
        Assert.Contains("input swipe 260 110 260 110 120", adb.ShellCommands);

        // Click by testId -> node 1 [200,100,400,260] * 2 = [400,200,800,520], center = (600, 360).
        adb.ShellCommands.Clear();
        var clickTestId = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "tap",
            ["source"] = "oreui",
            ["testId"] = "worlds-scroll",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickTestId));
        Assert.Equal("oreui", (string?)clickTestId["source"]);
        Assert.Contains("input swipe 600 360 600 360 120", adb.ShellCommands);

        // Scroll by cached ref "ore-1" at (600, 360) with deltaY=200 -> swipe 600 460 600 260 200.
        adb.ShellCommands.Clear();
        var scrollRef = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "scroll",
            ["source"] = "oreui",
            ["ref"] = "ore-1",
            ["deltaY"] = 200,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(scrollRef));
        Assert.Equal("oreui", (string?)scrollRef["source"]);
        Assert.Contains("input swipe 600 460 600 260 200", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerUiAutoFallsBackToUiAutomatorWhenOreUiUnavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        int oreUiCalls = 0;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "oreui" => ReturnOreUiUnavailable(),
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        JsonObject ReturnOreUiUnavailable()
        {
            oreUiCalls++;
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = "ERR_OREUI_UNAVAILABLE",
                ["error"] = "ERR_OREUI_UNAVAILABLE",
                ["message"] = "no active OreUI view",
            };
        }

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            UiDumpXml = """
                <?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
                <hierarchy rotation="0">
                  <node text="Allow" resource-id="com.android.permissioncontroller:id/allow" class="android.widget.Button" content-desc="" clickable="true" visible-to-user="true" bounds="[100,200][300,280]" />
                </hierarchy>
                """,
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Default source:"auto" tries OreUI first (Minecraft is in foreground), then transparently falls back to uiautomator.
        var read = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["source"] = "auto",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(read));
        Assert.True(oreUiCalls >= 1);
        Assert.Equal("uiautomator", (string?)read["source"]);
        Assert.Equal(1, (int?)read["count"]);
        Assert.Equal("Allow", (string?)read["nodes"]![0]!["text"]);

        // Explicit source:"oreui" does NOT fall back to uiautomator; surfaces upstream error.
        var explicitOre = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["source"] = "oreui",
        }, Wait, ct);
        Assert.False(GameClient.IsOk(explicitOre));
        Assert.Equal("ERR_OREUI_UNAVAILABLE", (string?)explicitOre["code"]);
    }

    [Fact]
    public async Task ProxyServerBucketCWave1AdbOnlyReturnsHybridRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        var modes = Assert.IsType<JsonObject>(ping["modes"]);
        var bedbooModes = Assert.IsType<JsonArray>(modes["bedboo"]);
        var inputModes = Assert.IsType<JsonArray>(modes["input"]);
        var uiModes = Assert.IsType<JsonArray>(modes["ui"]);
        Assert.Empty(bedbooModes);
        Assert.Contains(inputModes, n => (string?)n == "key");
        Assert.Contains(inputModes, n => (string?)n == "mouse");
        Assert.Contains(uiModes, n => (string?)n == "ui");
        Assert.DoesNotContain(uiModes, n => (string?)n == "oreui");
        Assert.Null(modes["oreui"]);

        foreach (string op in new[] { "world", "slot", "look", "timescale", "join", "dig" })
        {
            var resp = await client.CallAsync(new JsonObject { ["op"] = op }, Wait, ct);
            Assert.False(GameClient.IsOk(resp));
            Assert.Equal("ERR_HYBRID_REQUIRED", (string?)resp["code"]);
            Assert.Equal("ERR_HYBRID_REQUIRED", (string?)resp["error"]);
            Assert.Contains($"{op} op requires Android Hybrid mode", (string?)resp["message"]);
            Assert.Contains("libbedd_android.so", (string?)resp["message"]);
        }
    }

    [Fact]
    public async Task ProxyServerBucketCWave1HybridPassthroughAndPingModes()
    {
        var ct = TestContext.Current.CancellationToken;
        var received = new List<JsonObject>();

        await using var upstream = new FakeGameServer(req =>
        {
            received.Add((JsonObject)req.DeepClone());
            return (string?)req["op"] switch
            {
                "ping" => new JsonObject
                {
                    ["ok"] = true,
                    ["protocol"] = 2,
                    ["kind"] = "client",
                    ["defaultMode"] = "bedboo",
                    ["modes"] = new JsonObject
                    {
                        ["bedboo"] = true,
                        ["oreui"] = true,
                    },
                    ["ops"] = new JsonArray("ping", "state", "symbols", "oreui", "world", "slot", "look", "timescale", "join"),
                    ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
                },
                "world" => new JsonObject
                {
                    ["ok"] = true,
                    ["inWorld"] = true,
                    ["worldName"] = "FlatTest",
                    ["tick"] = 1234,
                    ["echoAction"] = req["action"]?.DeepClone(),
                },
                "slot" => new JsonObject
                {
                    ["ok"] = true,
                    ["slot"] = req["slot"]?.DeepClone(),
                },
                "look" => new JsonObject
                {
                    ["ok"] = true,
                    ["yaw"] = req["yaw"]?.DeepClone(),
                    ["pitch"] = req["pitch"]?.DeepClone(),
                },
                "timescale" => new JsonObject
                {
                    ["ok"] = true,
                    ["scale"] = req["scale"]?.DeepClone(),
                },
                "join" => new JsonObject
                {
                    ["ok"] = true,
                    ["host"] = req["host"]?.DeepClone(),
                    ["port"] = req["port"]?.DeepClone(),
                },
                "close" => new JsonObject { ["ok"] = true },
                _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
            };
        });

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // ping propagates upstream modes (normalized to op-name string arrays) and ops cleanly.
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        var modes = Assert.IsType<JsonObject>(ping["modes"]);
        var bedbooModes = Assert.IsType<JsonArray>(modes["bedboo"]);
        var inputModes = Assert.IsType<JsonArray>(modes["input"]);
        var uiModes = Assert.IsType<JsonArray>(modes["ui"]);
        Assert.Contains(bedbooModes, n => (string?)n == "world");
        Assert.Contains(bedbooModes, n => (string?)n == "timescale");
        Assert.Contains(bedbooModes, n => (string?)n == "join");
        Assert.Contains(inputModes, n => (string?)n == "key");
        Assert.Contains(inputModes, n => (string?)n == "mouse");
        Assert.Contains(uiModes, n => (string?)n == "ui");
        Assert.Contains(uiModes, n => (string?)n == "oreui");
        Assert.Null(modes["oreui"]);
        var ops = Assert.IsType<JsonArray>(ping["ops"]);
        Assert.Contains(ops, n => (string?)n == "world");
        Assert.Contains(ops, n => (string?)n == "timescale");
        Assert.Contains(ops, n => (string?)n == "join");

        // world forwards params and returns upstream response.
        var world = await client.CallAsync(new JsonObject { ["op"] = "world", ["action"] = "info" }, Wait, ct);
        Assert.True(GameClient.IsOk(world));
        Assert.True((bool?)world["inWorld"]);
        Assert.Equal("FlatTest", (string?)world["worldName"]);
        Assert.Equal("info", (string?)world["echoAction"]);

        // slot forwards params and returns upstream response.
        var slot = await client.CallAsync(new JsonObject { ["op"] = "slot", ["slot"] = 3 }, Wait, ct);
        Assert.True(GameClient.IsOk(slot));
        Assert.Equal(3, (int?)slot["slot"]);

        // look forwards params and returns upstream response.
        var look = await client.CallAsync(new JsonObject { ["op"] = "look", ["yaw"] = 45.5, ["pitch"] = -12.25 }, Wait, ct);
        Assert.True(GameClient.IsOk(look));
        Assert.Equal(45.5, (double?)look["yaw"]);
        Assert.Equal(-12.25, (double?)look["pitch"]);

        // timescale forwards params and returns upstream response.
        var timescale = await client.CallAsync(new JsonObject { ["op"] = "timescale", ["scale"] = 2.0 }, Wait, ct);
        Assert.True(GameClient.IsOk(timescale));
        Assert.Equal(2.0, (double?)timescale["scale"]);

        // join forwards params and returns upstream response.
        var join = await client.CallAsync(new JsonObject { ["op"] = "join", ["host"] = "127.0.0.1", ["port"] = 19132 }, Wait, ct);
        Assert.True(GameClient.IsOk(join));
        Assert.Equal("127.0.0.1", (string?)join["host"]);
        Assert.Equal(19132, (int?)join["port"]);

        Assert.Contains(received, r => (string?)r["op"] == "world" && (string?)r["action"] == "info");
        Assert.Contains(received, r => (string?)r["op"] == "slot" && (int?)r["slot"] == 3);
        Assert.Contains(received, r => (string?)r["op"] == "look" && (double?)r["yaw"] == 45.5);
        Assert.Contains(received, r => (string?)r["op"] == "timescale" && (double?)r["scale"] == 2.0);
        Assert.Contains(received, r => (string?)r["op"] == "join" && (string?)r["host"] == "127.0.0.1");
    }

    [Fact]
    public async Task ProxyServerBucketCWave2AAdbOnlyReturnsHybridRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        foreach (string op in new[] { "settings", "input", "action", "button" })
        {
            var resp = await client.CallAsync(new JsonObject { ["op"] = op }, Wait, ct);
            Assert.False(GameClient.IsOk(resp));
            Assert.Equal("ERR_HYBRID_REQUIRED", (string?)resp["code"]);
            Assert.Equal("ERR_HYBRID_REQUIRED", (string?)resp["error"]);
            Assert.Contains($"{op} op requires Android Hybrid mode", (string?)resp["message"]);
        }

        var uiJsonOnly = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["source"] = "jsonui",
        }, Wait, ct);
        Assert.False(GameClient.IsOk(uiJsonOnly));
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)uiJsonOnly["code"]);
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)uiJsonOnly["error"]);
        Assert.Contains("jsonui", (string?)uiJsonOnly["message"]);
    }

    [Fact]
    public async Task ProxyServerBucketCWave2AHybridForwardsSettingsInputActionButton()
    {
        var ct = TestContext.Current.CancellationToken;
        var received = new List<JsonObject>();

        await using var upstream = new FakeGameServer(req =>
        {
            received.Add((JsonObject)req.DeepClone());
            string op = (string?)req["op"] ?? "";
            return op switch
            {
                "settings" => new JsonObject
                {
                    ["ok"] = true,
                    ["key"] = req["key"]?.DeepClone(),
                    ["value"] = req["value"]?.DeepClone(),
                },
                "input" => new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = req["action"]?.DeepClone(),
                    ["moveX"] = req["moveX"]?.DeepClone(),
                },
                "action" => new JsonObject
                {
                    ["ok"] = true,
                    ["name"] = req["name"]?.DeepClone(),
                    ["pressed"] = req["pressed"]?.DeepClone(),
                },
                "button" => new JsonObject
                {
                    ["ok"] = true,
                    ["button"] = req["button"]?.DeepClone(),
                    ["state"] = req["state"]?.DeepClone(),
                },
                "close" => new JsonObject { ["ok"] = true },
                _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
            };
        });

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var settings = await client.CallAsync(new JsonObject
        {
            ["op"] = "settings",
            ["key"] = "render_distance",
            ["value"] = 8,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(settings));
        Assert.Equal("render_distance", (string?)settings["key"]);
        Assert.Equal(8, (int?)settings["value"]);

        var input = await client.CallAsync(new JsonObject
        {
            ["op"] = "input",
            ["action"] = "move",
            ["moveX"] = 1.0,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(input));
        Assert.Equal("move", (string?)input["action"]);
        Assert.Equal(1.0, (double?)input["moveX"]);

        var action = await client.CallAsync(new JsonObject
        {
            ["op"] = "action",
            ["name"] = "jump",
            ["pressed"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(action));
        Assert.Equal("jump", (string?)action["name"]);
        Assert.True((bool?)action["pressed"]);

        var button = await client.CallAsync(new JsonObject
        {
            ["op"] = "button",
            ["button"] = "button.menu_ok",
            ["state"] = "down",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(button));
        Assert.Equal("button.menu_ok", (string?)button["button"]);
        Assert.Equal("down", (string?)button["state"]);

        Assert.Contains(received, r => (string?)r["op"] == "settings" && (string?)r["key"] == "render_distance");
        Assert.Contains(received, r => (string?)r["op"] == "input" && (string?)r["action"] == "move");
        Assert.Contains(received, r => (string?)r["op"] == "action" && (string?)r["name"] == "jump");
        Assert.Contains(received, r => (string?)r["op"] == "button" && (string?)r["button"] == "button.menu_ok");
    }

    [Fact]
    public async Task ProxyServerBucketCWave2BAdbOnlyReturnsHybridRequired()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        foreach (string op in new[] { "send", "tap", "stack" })
        {
            var resp = await client.CallAsync(new JsonObject { ["op"] = op }, Wait, ct);
            Assert.False(GameClient.IsOk(resp));
            Assert.Equal("ERR_HYBRID_REQUIRED", (string?)resp["code"]);
            Assert.Equal("ERR_HYBRID_REQUIRED", (string?)resp["error"]);
            Assert.Contains($"{op} op requires Android Hybrid mode", (string?)resp["message"]);
            Assert.Contains("libbedd_android.so", (string?)resp["message"]);
        }

        var tapSub = await client.CallAsync(new JsonObject
        {
            ["op"] = "tap",
            ["action"] = "subscribe",
        }, Wait, ct);
        Assert.False(GameClient.IsOk(tapSub));
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)tapSub["code"]);
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)tapSub["error"]);
    }

    [Fact]
    public async Task ProxyServerBucketCWave2BHybridForwardsSendAndStack()
    {
        var ct = TestContext.Current.CancellationToken;
        var received = new List<JsonObject>();

        await using var upstream = new FakeGameServer(req =>
        {
            lock (received)
                received.Add((JsonObject)req.DeepClone());
            string op = (string?)req["op"] ?? "";
            return op switch
            {
                "send" => new JsonObject
                {
                    ["ok"] = true,
                    ["packetId"] = req["packetId"]?.DeepClone(),
                    ["sent"] = true,
                },
                "stack" => new JsonObject
                {
                    ["ok"] = true,
                    ["view"] = req["view"]?.DeepClone(),
                    ["items"] = new JsonArray { new JsonObject { ["slot"] = 0, ["count"] = 64 } },
                },
                "close" => new JsonObject { ["ok"] = true },
                _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
            };
        });

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var sendResp = await client.CallAsync(new JsonObject
        {
            ["op"] = "send",
            ["packetId"] = 9,
            ["payload"] = "aGVsbG8=",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(sendResp));
        Assert.Equal(9, (int?)sendResp["packetId"]);
        Assert.True((bool?)sendResp["sent"]);

        var stackResp = await client.CallAsync(new JsonObject
        {
            ["op"] = "stack",
            ["view"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(stackResp));
        Assert.True((bool?)stackResp["view"]);
        Assert.Equal(64, (int?)stackResp["items"]?[0]?["count"]);

        lock (received)
        {
            Assert.Contains(received, r => (string?)r["op"] == "send" && (int?)r["packetId"] == 9);
            Assert.Contains(received, r => (string?)r["op"] == "stack" && (bool?)r["view"] == true);
        }
    }

    [Fact]
    public async Task ProxyServerBucketCWave2BTapSubscribeRelaysBinaryAndUnsubscribesOnDisconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var unsubscribeTcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        int subscribeCalls = 0;

        await using var upstream = new FakeGameServer(req =>
        {
            string op = (string?)req["op"] ?? "";
            if (op == "tap")
            {
                string action = (string?)req["action"] ?? "";
                if (action == "subscribe")
                {
                    Interlocked.Increment(ref subscribeCalls);
                    return new JsonObject { ["ok"] = true, ["subscribed"] = true };
                }
                if (action == "unsubscribe")
                {
                    unsubscribeTcs.TrySetResult((JsonObject)req.DeepClone());
                    return new JsonObject { ["ok"] = true, ["subscribed"] = false };
                }
                return new JsonObject { ["ok"] = true, ["enabled"] = true, ["attached"] = Volatile.Read(ref subscribeCalls) > 0 };
            }
            if (op == "close")
                return new JsonObject { ["ok"] = true };
            return new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" };
        });

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        var binaryTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messageTcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        int bystanderFrames = 0;

        await using var bystander = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        bystander.Binary += (_, _) => Interlocked.Increment(ref bystanderFrames);
        bystander.Message += (_, _) => Interlocked.Increment(ref bystanderFrames);

        var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        client.Binary += (_, data) => binaryTcs.TrySetResult(data.ToArray());
        client.Message += (_, msg) => messageTcs.TrySetResult((JsonObject)msg.DeepClone());

        // Tap status query forwards cleanly without subscribing.
        var status = await client.CallAsync(new JsonObject { ["op"] = "tap" }, Wait, ct);
        Assert.True(GameClient.IsOk(status));
        Assert.True((bool?)status["enabled"]);

        // Subscribe to tap stream.
        var sub = await client.CallAsync(new JsonObject
        {
            ["op"] = "tap",
            ["action"] = "subscribe",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(sub));
        Assert.Equal(1, Volatile.Read(ref subscribeCalls));

        // Upstream pushes a binary tap frame and an unsolicited JSON text event.
        byte[] expectedBinary = [0x01, 0x02, 0x03, 0x04];
        await upstream.BroadcastAsync(expectedBinary, WebSocketMessageType.Binary);
        await upstream.BroadcastAsync(
            Encoding.UTF8.GetBytes("""{"event":"tap_drop","dropped":2}"""),
            WebSocketMessageType.Text);

        byte[] gotBinary = await binaryTcs.Task.WaitAsync(Wait, ct);
        Assert.Equal(expectedBinary, gotBinary);

        JsonObject gotEvent = await messageTcs.Task.WaitAsync(Wait, ct);
        Assert.Equal("tap_drop", (string?)gotEvent["event"]);
        Assert.Equal(2, (int?)gotEvent["dropped"]);
        Assert.Equal(0, Volatile.Read(ref bystanderFrames));

        // Disconnecting the sole tap subscriber sends best-effort unsubscribe to upstream.
        await client.DisposeAsync();
        JsonObject unsubReq = await unsubscribeTcs.Task.WaitAsync(Wait, ct);
        Assert.Equal("tap", (string?)unsubReq["op"]);
        Assert.Equal("unsubscribe", (string?)unsubReq["action"]);
    }

    private static async Task<JsonObject> ReadUiAsync(GameClient client, JsonNode? since = null, bool full = false)
    {
        var request = new JsonObject { ["op"] = "ui", ["action"] = "read" };
        if (since is not null)
            request["since"] = since;
        if (full)
            request["full"] = true;
        var reply = await client.CallAsync(request, Wait, TestContext.Current.CancellationToken);
        Assert.True(GameClient.IsOk(reply));
        Assert.NotNull(reply["revision"]);
        return reply;
    }

    private static JsonArray UiDiff(JsonObject reply, bool changed)
    {
        Assert.Equal(changed, (bool?)reply["changed"]);
        Assert.False(reply.ContainsKey("nodes"));
        return Assert.IsType<JsonArray>(reply["diff"]);
    }

    [Fact]
    public async Task UiReadComparesLatestOrSpecifiedRevisionAndCanForceFullNodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient { UiDumpXml = """
            <hierarchy><node text="Play" bounds="[10,20][30,40]"/></hierarchy>
            """ };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var first = await ReadUiAsync(client);
        long initial = (long)first["revision"]!;
        Assert.Equal("Play", (string?)first["nodes"]![0]!["text"]);

        adb.UiDumpXml = """
            <hierarchy><node text="Resume" bounds="[10,20][30,40]"/><node text="Quit" bounds="[40,20][60,40]"/></hierarchy>
            """;
        var second = await ReadUiAsync(client, initial);
        Assert.True((long)second["revision"]! > initial);
        var diff = UiDiff(second, true);
        Assert.Equal(2, diff.Count);
        var update = Assert.Single(diff, item => (string?)item!["ref"] == "n0")!;
        Assert.Equal("update", (string?)update["op"]);
        Assert.Equal("Resume", (string?)update["node"]!["text"]);
        var add = Assert.Single(diff, item => (string?)item!["ref"] == "n1")!;
        Assert.Equal("add", (string?)add["op"]);
        Assert.Equal("Quit", (string?)add["node"]!["text"]);
        Assert.Empty(UiDiff(await ReadUiAsync(client, "latest"), false));

        adb.UiDumpXml = """<hierarchy><node text="Resume" bounds="[10,20][30,40]"/></hierarchy>""";
        var remove = Assert.Single(UiDiff(await ReadUiAsync(client, "latest"), true))!;
        Assert.Equal("remove", (string?)remove["op"]);
        Assert.Equal("n1", (string?)remove["ref"]);
        Assert.False(remove.AsObject().ContainsKey("node"));
        var older = Assert.Single(UiDiff(await ReadUiAsync(client, initial), true))!;
        Assert.True(JsonNode.DeepEquals(update, older));
        var forced = await ReadUiAsync(client, "latest", full: true);
        Assert.True((bool?)forced["full"]);
        Assert.True(JsonNode.DeepEquals(update["node"], Assert.Single(forced["nodes"]!.AsArray())));
    }

    [Fact]
    public async Task PipelinedUiReadUsesThePrecedingStepsObservationAsLatestRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient { UiDumpXml = """<hierarchy><node text="Play" bounds="[10,20][30,40]"/></hierarchy>""" };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var batch = client.CallAsync(new JsonObject
        {
            ["op"] = "steps",
            ["steps"] = new JsonArray(new JsonObject { ["op"] = "wait", ["until"] = new JsonObject { ["ms"] = 150 } }),
            ["observe"] = new JsonObject { ["ui"] = new JsonObject() },
        }, Wait, ct);
        var read = ReadUiAsync(client, "latest");
        var reply = await batch;
        Assert.True(GameClient.IsOk(reply));
        var observed = reply["observation"]!["ui"]!;
        Assert.Equal("Play", (string?)observed["nodes"]![0]!["text"]);
        long revision = (long)observed["revision"]!;
        var next = await read;
        Assert.True((long)next["revision"]! > revision);
        Assert.Empty(UiDiff(next, false));

        adb.UiDumpXml = """<hierarchy><node text="Resume" bounds="[10,20][30,40]"/></hierarchy>""";
        var update = Assert.Single(UiDiff(await ReadUiAsync(client, revision), true))!;
        Assert.Equal("Resume", (string?)update["node"]!["text"]);
    }

    [Fact]
    public async Task UiKeepsSixteenRevisionsAndIndependentRefCoordinatesPerConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var a = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        await using var b = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        adb.UiDumpXml = """<hierarchy><node text="A" bounds="[10,20][30,40]"/></hierarchy>""";
        long first = (long)(await ReadUiAsync(a))["revision"]!;
        var unknown = await b.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["ref"] = "n0" }, Wait, ct);
        Assert.Equal("not_found", (string?)unknown["code"]);
        const string other = """<hierarchy><node text="B" bounds="[90,20][110,40]"/></hierarchy>""";
        adb.UiDumpXml = other;
        var missing = await ReadUiAsync(b, first);
        Assert.True((bool?)missing["full"]);
        Assert.Equal("B", (string?)missing["nodes"]![0]!["text"]);
        long otherRevision = (long)missing["revision"]!;
        var click = await a.CallAsync(new JsonObject { ["op"] = "mouse", ["action"] = "click", ["ref"] = "n0" }, Wait, ct);
        Assert.Equal(20, (int?)click["x"]);

        long previous = first;
        for (int i = 2; i <= 17; ++i)
        {
            adb.UiDumpXml = $"""<hierarchy><node text="A{i}" bounds="[10,20][30,40]"/></hierarchy>""";
            var reply = i == 17 ? await ReadUiAsync(a, first) : await ReadUiAsync(a);
            long revision = (long)reply["revision"]!;
            Assert.True(revision > previous);
            previous = revision;
            if (i == 17)
                Assert.Equal("A17", (string?)Assert.Single(UiDiff(reply, true))!["node"]!["text"]);
        }
        var evicted = await ReadUiAsync(a, first);
        Assert.True((bool?)evicted["full"]);
        Assert.Equal("A17", (string?)evicted["nodes"]![0]!["text"]);
        var tap = await b.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "tap", ["ref"] = "n0", ["observeMs"] = 0,
        }, Wait, ct);
        Assert.Equal(100, (int?)tap["x"]);
        adb.UiDumpXml = other;
        Assert.Empty(UiDiff(await ReadUiAsync(b, "latest"), false));
        Assert.Empty(UiDiff(await ReadUiAsync(b, otherRevision), false));
    }

    private AndroidProxyServer JsonUiProxy(FakeGameServer upstream, MockAdbClient adb, TimeProvider? clock = null)
    {
        adb.ForwardReturnPort = upstream.Port;
        return new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RemotePort = 19135, RemoteToken = upstream.Token, RunDir = _dir, Adb = adb,
            Clock = clock ?? TimeProvider.System,
        });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    [InlineData(41)]
    public async Task UiActionPollsUntilChangeAndPublishesTheCompleteNewRevision(int count)
    {
        var ct = TestContext.Current.CancellationToken;
        int reads = 0;
        var timeouts = new List<int>();
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "ui")
                return new JsonObject { ["ok"] = true };
            if (req["timeoutMs"] is { } timeout)
                timeouts.Add((int)timeout);
            bool changed = Interlocked.Increment(ref reads) >= 3;
            var nodes = new JsonArray();
            for (int i = 0; i < count; i++)
                nodes.Add(new JsonObject
                {
                    ["ref"] = $"item-{i:D2}", ["text"] = changed ? $"New {i}" : $"Old {i}",
                    ["role"] = "button", ["bounds"] = new JsonArray(10, i * 20, 30, i * 20 + 20),
                });
            return new JsonObject { ["ok"] = true, ["sceneType"] = "json_ui", ["nodes"] = nodes };
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var initial = await ReadUiAsync(client);
        Assert.Equal("jsonui", (string?)initial["source"]);
        var action = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "click", ["ref"] = "item-00", ["observeMs"] = 4000,
        }, TimeSpan.FromSeconds(2), ct);
        Assert.True(GameClient.IsOk(action));
        Assert.Equal(3, reads);
        Assert.Equal(2, timeouts.Count);
        Assert.InRange(timeouts[0], 1, 4000);
        Assert.InRange(timeouts[1], 1, timeouts[0] - 1);
        Assert.Equal("changed", (string?)action["outcome"]);
        Assert.True((bool?)action["changed"]);
        long revision = (long)action["revision"]!;
        Assert.True(revision > (long)initial["revision"]!);
        var diff = Assert.IsType<JsonArray>(action["diff"]);
        Assert.Equal(Math.Min(count, 40), diff.Count);
        for (int i = 0; i < diff.Count; i++)
        {
            Assert.Equal("update", (string?)diff[i]!["op"]);
            Assert.Equal(i, (int?)diff[i]!["index"]);
            Assert.Equal($"item-{i:D2}", (string?)diff[i]!["ref"]);
            Assert.Equal($"New {i}", (string?)diff[i]!["node"]!["text"]);
        }
        if (count > 40)
        {
            Assert.True((bool?)action["truncated"]);
            Assert.True((bool?)action["full"]);
            var nodes = Assert.IsType<JsonArray>(action["nodes"]);
            Assert.Equal(Enumerable.Range(0, count).Select(i => $"New {i}"), nodes.Select(n => (string?)n!["text"]));
            var compared = await ReadUiAsync(client, (long)initial["revision"]!);
            Assert.True((bool?)compared["truncated"]);
            Assert.True((bool?)compared["full"]);
            Assert.True(JsonNode.DeepEquals(nodes, compared["nodes"]));
            Assert.True(JsonNode.DeepEquals(diff, compared["diff"]));
        }
        else
        {
            Assert.False((bool?)action["truncated"] ?? false);
            Assert.False(action.ContainsKey("nodes"));
        }
        Assert.Empty(UiDiff(await ReadUiAsync(client, "latest"), false));
        Assert.Empty(UiDiff(await ReadUiAsync(client, revision), false));
    }

    [Theory]
    [InlineData("ui")]
    [InlineData("mouse")]
    public async Task FindClickPrefersExactTextFiltersByRoleAndReportsAmbiguity(string op)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(req => (string?)req["op"] == "ui" ? JsonNode.Parse("""
            {"ok":true,"sceneType":"json_ui","nodes":[
              {"text":"Play Online","role":"button","bounds":[10,10,30,30]},
              {"text":"Play","role":"button","bounds":[40,10,60,30]},
              {"text":"Play Online","role":"link","bounds":[70,10,90,30]}
            ]}
            """)!.AsObject() : new JsonObject { ["ok"] = true });
        var adb = new MockAdbClient();
        await using var server = JsonUiProxy(upstream, adb);
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Task<JsonObject> Click(string find, string? role = null)
        {
            var req = new JsonObject { ["op"] = op, ["action"] = "click", ["find"] = find, ["observeMs"] = 0 };
            if (role is not null)
                req["role"] = role;
            return client.CallAsync(req, Wait, ct);
        }

        Assert.Equal(50, (int?)(await Click("Play"))["x"]);
        Assert.Equal(80, (int?)(await Click("Online", "link"))["x"]);
        Assert.Contains("input swipe 50 20 50 20 120", adb.ShellCommands);
        Assert.Contains("input swipe 80 20 80 20 120", adb.ShellCommands);
        adb.ShellCommands.Clear();
        var ambiguous = await Click("Play Online");
        Assert.False(GameClient.IsOk(ambiguous));
        Assert.Equal("ambiguous", (string?)ambiguous["code"]);
        var candidates = Assert.IsType<JsonArray>(ambiguous["candidates"]);
        Assert.Equal(2, candidates.Count);
        foreach (var (nodeRef, role) in new[] { ("json-0", "button"), ("json-2", "link") })
        {
            var candidate = Assert.Single(candidates, n => (string?)n!["ref"] == nodeRef)!;
            Assert.Equal(role, (string?)candidate["role"]);
            Assert.Equal("Play Online", (string?)candidate["text"]);
        }
        Assert.Equal("not_found", (string?)(await Click("Play Online", "slider"))["code"]);
        Assert.Equal("not_found", (string?)(await Click("Absent"))["code"]);
        Assert.DoesNotContain(adb.ShellCommands, cmd => cmd.StartsWith("input ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    public async Task ObservationDeadlineBoundsStalledReadAndZeroSkipsIt(int budget)
    {
        var ct = TestContext.Current.CancellationToken;
        int reads = 0;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "ui")
                return new JsonObject { ["ok"] = true };
            if (Interlocked.Increment(ref reads) > 1)
                return null;
            return JsonNode.Parse("""
                {"ok":true,"sceneType":"json_ui","nodes":[{"text":"Play","role":"button","bounds":[10,10,30,30]}]}
                """)!.AsObject();
        });
        var adb = new MockAdbClient();
        await using var server = JsonUiProxy(upstream, adb);
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        await ReadUiAsync(client);
        var reply = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "tap", ["ref"] = "json-0", ["observeMs"] = budget,
        }, TimeSpan.FromSeconds(1), ct);
        Assert.True(GameClient.IsOk(reply));
        Assert.Equal("unverified", (string?)reply["outcome"]);
        Assert.False((bool?)reply["changed"]);
        Assert.Contains("input swipe 20 20 20 20 120", adb.ShellCommands);
        Assert.Equal(budget == 0 ? 1 : 2, reads);
    }

    [Fact]
    public async Task FindTargetsNestedControlAndNonClickableScrollView()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(req => (string?)req["op"] == "ui" ? JsonNode.Parse("""
            {"ok":true,"sceneType":"json_ui","nodes":[
              {"name":"Launch","role":"button","bounds":[10,10,100,100],"children":[
                {"value":"Launch","role":"button","bounds":[20,20,40,40]}]},
              {"name":"Worlds","role":"scroll","interactive":false,"bounds":[50,100,150,500]}
            ]}
            """)!.AsObject() : new JsonObject { ["ok"] = true });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var click = await client.CallAsync(new JsonObject
        {
            ["op"] = "mouse", ["action"] = "click", ["find"] = "LAUNCH", ["offsetX"] = 3,
        }, Wait, ct);
        Assert.Equal(33, (int?)click["x"]);
        var scroll = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui", ["action"] = "scroll", ["find"] = "world", ["role"] = "scroll", ["observeMs"] = 0,
        }, Wait, ct);
        Assert.Equal("json-2", (string?)scroll["ref"]);
        Assert.Equal(100, (int?)scroll["x"]);
    }

    [Fact]
    public async Task ObservationDeadlineDoesNotWaitForBlockedUiAutomatorDump()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient
        {
            UiDumpXml = """<hierarchy><node text="Play" bounds="[10,20][30,40]"/></hierarchy>""",
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        await ReadUiAsync(client);
        using var release = new ManualResetEventSlim();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adb.CustomShell = cmd =>
        {
            if (!cmd.StartsWith("uiautomator dump", StringComparison.Ordinal))
                return null;
            release.Wait(Wait, ct);
            finished.TrySetResult();
            return (0, "<hierarchy/>", "");
        };
        try
        {
            var reply = await client.CallAsync(new JsonObject
            {
                ["op"] = "ui", ["action"] = "tap", ["ref"] = "n0", ["observeMs"] = 200,
            }, TimeSpan.FromSeconds(1), ct);
            Assert.True(GameClient.IsOk(reply));
            Assert.Equal("unverified", (string?)reply["outcome"]);
            Assert.False((bool?)reply["changed"]);
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(1), ct);
    }

    [Fact]
    public async Task JsonUiFindKeepsOnlyMatchingBranchesInTreeOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(req => (string?)req["op"] == "ui" ? JsonNode.Parse("""
            {"ok":true,"sceneType":"json_ui","nodes":[
              {"path":"/root","depth":0,"name":"root"},
              {"path":"/root/group","depth":1,"name":"group"},
              {"path":"/root/group/skip","depth":2,"ariaLabel":"Needle","value":42},
              {"path":"/root/group","depth":1,"name":"group"},
              {"path":"/root/group/a","depth":2,"text":"the NEEDLE"},
              {"path":"/root/group/b","depth":2,"value":"Needle in a haystack"},
              {"path":"/root/c","depth":1,"name":"needle_button"},
              {"path":"/other","depth":0,"id":"needle"}
            ]}
            """)!.AsObject() : new JsonObject { ["ok"] = true });
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RemotePort = 19135, RemoteToken = upstream.Token, RunDir = _dir,
            Adb = new MockAdbClient { ForwardReturnPort = upstream.Port },
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        async Task<JsonArray> Find(string term)
        {
            var reply = await client.CallAsync(new JsonObject
            {
                ["op"] = "ui", ["format"] = "json", ["source"] = "jsonui", ["find"] = term,
            }, Wait, ct);
            Assert.True(GameClient.IsOk(reply));
            return reply["nodes"]!.AsArray();
        }

        var found = await Find("nEeDlE");
        Assert.Equal(new[] { "json-0", "json-3", "json-4", "json-5", "json-6" }, found.Select(n => (string?)n!["ref"]));
        Assert.Equal(2, (int?)found[3]!["depth"]);
        Assert.Equal("Needle in a haystack", (string?)found[3]!["value"]);
        Assert.Empty(await Find("42"));
        Assert.Equal(8, (await Find("")).Count);
    }

    [Theory]
    [InlineData("value", "changed", true)]
    [InlineData("move", "changed", true)]
    [InlineData("hover", "unchanged", false)]
    [InlineData("empty", "closed", true)]
    [InlineData("scene", "closed", true)]
    [InlineData("failure", "unverified", false)]
    [InlineData("missing", "unverified", false)]
    [InlineData("unknown", "unverified", false)]
    public async Task JsonUiObservesTheOriginalSceneAfterInput(string change, string outcome, bool changed)
    {
        var ct = TestContext.Current.CancellationToken;
        int reads = 0;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "ui")
                return new JsonObject { ["ok"] = true };
            bool after = ++reads > 1;
            if (after && change is "failure" or "missing")
                return new JsonObject { ["ok"] = change == "missing" };
            var node = new JsonObject
            {
                ["name"] = "play_button", ["text"] = "Play", ["hover"] = after,
                ["value"] = after && change == "value" ? "on" : "off",
                ["bounds"] = new JsonArray(10, after && change == "move" ? 20 : 10, 60, 40),
            };
            return new JsonObject
            {
                ["ok"] = true, ["scene"] = after && change == "scene" ? "settings" : "start",
                ["sceneType"] = after && change == "unknown" ? "unknown" : "json_ui",
                ["nodes"] = after && change is "empty" or "unknown" ? new JsonArray() : new JsonArray(node),
            };
        });
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RemotePort = 19135, RemoteToken = upstream.Token, RunDir = _dir,
            Adb = new MockAdbClient { ForwardReturnPort = upstream.Port },
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var action = new JsonObject
        {
            ["op"] = "ui", ["source"] = "jsonui", ["action"] = change == "move" ? "scroll" : "tap", ["observeMs"] = 250,
        };
        if (change != "move")
            action["name"] = "play_button";
        var reply = await client.CallAsync(action, Wait, ct);
        Assert.True(GameClient.IsOk(reply));
        if (changed)
            Assert.Equal(2, reads);
        else
            Assert.True(reads >= 2);
        Assert.Equal(outcome, (string?)reply["outcome"]);
        Assert.Equal(changed, (bool?)reply["changed"]);
    }

    [Fact]
    public async Task ProxyServerUiAutoJsonUiScalesViewportAndClicksByTextNameRefWith120msSwipe()
    {
        var ct = TestContext.Current.CancellationToken;
        int nativeUiCalls = 0;
        int oreUiCalls = 0;
        JsonObject? lastUiReq = null;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ui" => HandleNativeUi(req),
            "oreui" => HandleOreUi(),
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        JsonObject HandleNativeUi(JsonObject req)
        {
            nativeUiCalls++;
            lastUiReq = (JsonObject)req.DeepClone();
            return new JsonObject
            {
                ["ok"] = true,
                ["sceneType"] = "jsonui",
                ["scene"] = "start_screen",
                ["viewport"] = new JsonObject { ["width"] = 426, ["height"] = 240 },
                ["nodes"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "play_button",
                        ["id"] = "btn_play",
                        ["text"] = "Play",
                        ["clickable"] = true,
                        ["bounds"] = new JsonObject { ["x"] = 100, ["y"] = 80, ["w"] = 100, ["h"] = 20 },
                    },
                    new JsonObject
                    {
                        ["name"] = "settings_button",
                        ["id"] = "btn_settings",
                        ["text"] = "Settings",
                        ["clickable"] = true,
                        ["bounds"] = new JsonArray(213, 120, 313, 160),
                    },
                    new JsonObject
                    {
                        ["name"] = "title_label",
                        ["text"] = "Minecraft",
                        ["clickable"] = false,
                        ["bounds"] = new JsonObject { ["x"] = 100, ["y"] = 10, ["w"] = 226, ["h"] = 30 },
                    },
                },
            };
        }

        JsonObject HandleOreUi()
        {
            oreUiCalls++;
            return new JsonObject { ["ok"] = false, ["code"] = "ERR_OREUI_UNAVAILABLE" };
        }

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1280, 720),
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Read with source:"auto" hits native jsonui first, scales 426x240 -> 1280x720, and never calls oreui.
        var read = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "view",
            ["source"] = "auto",
            ["maxNodes"] = 250,
            ["timeoutMs"] = 1500,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(read));
        Assert.Equal("jsonui", (string?)read["source"]);
        Assert.Equal("jsonui", (string?)read["sceneType"]);
        Assert.Equal("start_screen", (string?)read["scene"]);
        Assert.Equal(3, (int?)read["count"]);
        Assert.Equal(0, oreUiCalls);
        Assert.NotNull(lastUiReq);
        Assert.Equal(250, (int?)lastUiReq!["maxNodes"]);
        Assert.Equal(1500, (int?)lastUiReq["timeoutMs"]);

        // Node 0: [100,80,200,100] scaled from 426x240 -> 1280x720 = [300,240,601,300], center = [450, 270].
        var node0 = (JsonObject)read["nodes"]![0]!;
        Assert.Equal("json-0", (string?)node0["ref"]);
        Assert.Equal("play_button", (string?)node0["name"]);
        Assert.Equal("Play", (string?)node0["text"]);
        Assert.True((bool?)node0["clickable"]);
        Assert.Equal(300, (int?)node0["bounds"]![0]);
        Assert.Equal(240, (int?)node0["bounds"]![1]);
        Assert.Equal(601, (int?)node0["bounds"]![2]);
        Assert.Equal(300, (int?)node0["bounds"]![3]);
        Assert.Equal(450, (int?)node0["center"]![0]);
        Assert.Equal(270, (int?)node0["center"]![1]);

        // Filtered read by clickableOnly + name.
        var filtered = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "find",
            ["source"] = "auto",
            ["name"] = "settings",
            ["clickableOnly"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(filtered));
        Assert.Equal("jsonui", (string?)filtered["source"]);
        Assert.Equal(1, (int?)filtered["count"]);
        Assert.Equal("json-1", (string?)filtered["nodes"]![0]!["ref"]);

        // Both ref actions dispatch before polling the original source.
        int callsBeforeRefClick = nativeUiCalls;
        int callsAtSwipe = -1;
        adb.CustomShell = cmd =>
        {
            if (cmd.StartsWith("input swipe ", StringComparison.Ordinal))
                callsAtSwipe = nativeUiCalls;
            return null;
        };
        adb.ShellCommands.Clear();
        var clickRef = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["source"] = "auto",
            ["ref"] = "json-0",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickRef));
        Assert.Equal("jsonui", (string?)clickRef["source"]);
        Assert.Equal(callsBeforeRefClick, callsAtSwipe);
        Assert.True(nativeUiCalls > callsAtSwipe);
        Assert.Equal("unchanged", (string?)clickRef["outcome"]);
        Assert.False((bool?)clickRef["changed"]);
        Assert.Equal(450, (int?)clickRef["x"]);
        Assert.Equal(270, (int?)clickRef["y"]);
        Assert.Contains("input swipe 450 270 450 270 120", adb.ShellCommands);

        // Click by name ("settings_button") -> [213,120,313,160] scaled = [640,360,940,480], center = (790, 420).
        adb.ShellCommands.Clear();
        var clickName = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["source"] = "auto",
            ["name"] = "settings_button",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickName));
        Assert.Equal("jsonui", (string?)clickName["source"]);
        Assert.Equal("json-1", (string?)clickName["ref"]);
        Assert.Contains("input swipe 790 420 790 420 120", adb.ShellCommands);

        // Click by text (case-insensitive substring fallback).
        adb.ShellCommands.Clear();
        var clickText = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "tap",
            ["source"] = "auto",
            ["text"] = "pla",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickText));
        Assert.Equal("jsonui", (string?)clickText["source"]);
        Assert.Equal("json-0", (string?)clickText["ref"]);
        Assert.Contains("input swipe 450 270 450 270 120", adb.ShellCommands);

        // Scroll on the cached JSON UI ref, then observe the result.
        int callsBeforeScroll = nativeUiCalls;
        adb.ShellCommands.Clear();
        var scrollRef = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "scroll",
            ["source"] = "auto",
            ["ref"] = "json-1",
            ["deltaY"] = 200,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(scrollRef));
        Assert.Equal("jsonui", (string?)scrollRef["source"]);
        Assert.Equal(callsBeforeScroll, callsAtSwipe);
        Assert.True(nativeUiCalls > callsAtSwipe);
        Assert.Equal("unchanged", (string?)scrollRef["outcome"]);
        Assert.Contains("input swipe 790 520 790 320 200", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerUiAutoRoutesToOreUiWhenNativeUiReportsOreUiScene()
    {
        var ct = TestContext.Current.CancellationToken;
        int nativeUiCalls = 0;
        int oreUiCalls = 0;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ui" => HandleNativeUi(),
            "oreui" => HandleOreUi(),
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        JsonObject HandleNativeUi()
        {
            nativeUiCalls++;
            return new JsonObject
            {
                ["ok"] = true,
                ["sceneType"] = "oreui",
                ["scene"] = "play_screen",
                ["nodes"] = new JsonArray(),
            };
        }

        JsonObject HandleOreUi()
        {
            oreUiCalls++;
            return new JsonObject
            {
                ["ok"] = true,
                ["url"] = "ui://./hbui/index.html#/play",
                ["title"] = "Play",
                ["viewport"] = new JsonObject { ["width"] = 640, ["height"] = 360 },
                ["nodes"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "button",
                        ["id"] = "create-world",
                        ["testId"] = "create-new-world",
                        ["role"] = "button",
                        ["text"] = "Create New",
                        ["clickable"] = true,
                        ["bounds"] = new JsonObject { ["x"] = 100, ["y"] = 50, ["w"] = 120, ["h"] = 40 },
                    },
                },
            };
        }

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1280, 720),
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Read with source:"auto" queries native ui -> sees sceneType:"oreui" -> routes directly to oreui.
        var read = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "view",
            ["source"] = "auto",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(read));
        Assert.Equal("oreui", (string?)read["source"]);
        Assert.Equal("ui://./hbui/index.html#/play", (string?)read["url"]);
        Assert.Equal(1, (int?)read["count"]);
        Assert.Equal(1, nativeUiCalls);
        Assert.Equal(1, oreUiCalls);

        var node0 = (JsonObject)read["nodes"]![0]!;
        Assert.Equal("ore-0", (string?)node0["ref"]);
        // [100,50,220,90] * 2 = [200,100,440,180], center = [320, 140].
        Assert.Equal(320, (int?)node0["center"]![0]);
        Assert.Equal(140, (int?)node0["center"]![1]);

        // Click by text in source:"auto" also routes through sceneType:"oreui" -> oreui and taps with 120ms swipe.
        adb.ShellCommands.Clear();
        var click = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["source"] = "auto",
            ["text"] = "Create New",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(click));
        Assert.Equal("oreui", (string?)click["source"]);
        Assert.Equal("ore-0", (string?)click["ref"]);
        Assert.Contains("input swipe 320 140 320 140 120", adb.ShellCommands);
    }

    private sealed class MockEmulatorWindowController(nint foundHwnd) : IEmulatorWindowController
    {
        public int FindCalls { get; private set; }
        public List<nint> Cloaked { get; } = [];
        public List<nint> Restored { get; } = [];
        public List<nint> Revealed { get; } = [];
        public bool RevealResult { get; set; } = true;

        public nint FindWindow(string serial, string avdName)
        {
            FindCalls++;
            return foundHwnd;
        }

        public bool Cloak(nint hwnd)
        {
            if (hwnd == 0)
                return false;
            Cloaked.Add(hwnd);
            return true;
        }

        public void Restore(nint hwnd) => Restored.Add(hwnd);

        public bool Reveal(nint hwnd)
        {
            if (hwnd == 0 || !RevealResult)
                return false;
            Revealed.Add(hwnd);
            return true;
        }
    }

    [Fact]
    public async Task ProxyServerPingStateAndAttachCloakEmulatorWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient { PhysicalScreenSize = (1280, 720) };
        const nint fakeHwnd = 0x123456;
        var winCtrl = new MockEmulatorWindowController(fakeHwnd);

        await using (var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AvdName = "mc-test",
            Label = "vm-tile",
            RunDir = _dir,
            Adb = adb,
            EmulatorWindow = winCtrl,
        }))
        {
            await server.StartAsync(ct);
            await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            Assert.Equal("android", (string?)ping["platform"]);
            Assert.Equal("vm", (string?)ping["androidMode"]);
            Assert.Equal((long)fakeHwnd, (long?)ping["hwnd"]);
            Assert.Equal("frame", (string?)ping["previewMode"]);
            Assert.Equal(1280, (int?)ping["client"]?["w"]);
            Assert.Equal(720, (int?)ping["client"]?["h"]);
            Assert.Equal(1280, (int?)ping["client"]?["width"]);
            Assert.Equal(720, (int?)ping["client"]?["height"]);

            var state = await client.CallAsync("state", Wait, ct);
            Assert.True(GameClient.IsOk(state));
            Assert.Equal("android", (string?)state["platform"]);
            Assert.Equal("vm", (string?)state["androidMode"]);
            Assert.Equal((long)fakeHwnd, (long?)state["hwnd"]);
            Assert.Equal(1280, (int?)state["client"]?["w"]);
            Assert.Equal(720, (int?)state["client"]?["h"]);

            var attach = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "attach" }, Wait, ct);
            Assert.True(GameClient.IsOk(attach));
            Assert.True((bool?)attach["attached"]);
            Assert.Equal((long)fakeHwnd, (long?)attach["hwnd"]);
            Assert.Contains(fakeHwnd, winCtrl.Cloaked);

            var detach = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "detach" }, Wait, ct);
            Assert.True(GameClient.IsOk(detach));
            Assert.False((bool?)detach["attached"]);
            Assert.Contains(fakeHwnd, winCtrl.Restored);

            // Re-attach so DisposeAsync must restore the cloaked window automatically.
            winCtrl.Cloaked.Clear();
            winCtrl.Restored.Clear();
            var reattach = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "attach" }, Wait, ct);
            Assert.True(GameClient.IsOk(reattach));
            Assert.Single(winCtrl.Cloaked, fakeHwnd);
        }

        Assert.Contains(fakeHwnd, winCtrl.Restored);
    }

    [Fact]
    public async Task ProxyServerPhysicalDeviceAlwaysReportsZeroHwndAndFrameMode()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient { PhysicalScreenSize = (1080, 2400) };
        var winCtrl = new MockEmulatorWindowController(0x999999);

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "R5CR123456A",
            RunDir = _dir,
            Adb = adb,
            EmulatorWindow = winCtrl,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal("android", (string?)ping["platform"]);
        Assert.Equal("device", (string?)ping["androidMode"]);
        Assert.Equal(0L, (long?)ping["hwnd"]);
        Assert.Equal("frame", (string?)ping["previewMode"]);
        Assert.Equal(1080, (int?)ping["client"]?["w"]);
        Assert.Equal(2400, (int?)ping["client"]?["h"]);

        var attach = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "attach" }, Wait, ct);
        Assert.True(GameClient.IsOk(attach));
        Assert.Equal(0L, (long?)attach["hwnd"]);
        Assert.Equal(0, winCtrl.FindCalls);
        Assert.Empty(winCtrl.Cloaked);
    }

    [Fact]
    public void EmulatorWindowTitleMatchingMatchesAvdOrConsolePort()
    {
        Assert.Equal("5554", Win32EmulatorWindowController.TryExtractConsolePort("emulator-5554"));
        Assert.Equal("", Win32EmulatorWindowController.TryExtractConsolePort("R5CR123456A"));

        Assert.True(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - mc_test:5554", "mc_test", "5554"));
        Assert.True(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - other:5554", "mc_test", "5554"));
        Assert.True(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("mc_test", "mc_test", ""));
        Assert.False(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - other:15554", "mc_test", "5554"));
        Assert.False(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - other:5556", "mc_test", "5554"));
    }

    [Fact]
    public async Task ProxyServerManagerInputForwardsClickDragWheelAndKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient { PhysicalScreenSize = (1280, 720) };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Short click (distance ~6.4 px <= 12 px) -> OreUI-safe 120ms tap.
        adb.ShellCommands.Clear();
        var clickReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "input",
            ["events"] = new JsonArray
            {
                new JsonObject { ["t"] = "move", ["x"] = 300, ["y"] = 400 },
                new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = true },
                new JsonObject { ["t"] = "move", ["x"] = 305, ["y"] = 404 },
                new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = false },
            },
        }, Wait, ct);
        Assert.True(GameClient.IsOk(clickReply));
        Assert.Equal(1, (int?)clickReply["dispatched"]);
        Assert.Contains("input swipe 305 404 305 404 120", adb.ShellCommands);

        // Drag (distance > 12 px) -> smooth input swipe from down origin to up point.
        adb.ShellCommands.Clear();
        var dragReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "input",
            ["events"] = new JsonArray
            {
                new JsonObject { ["t"] = "move", ["x"] = 100, ["y"] = 200 },
                new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = true },
                new JsonObject { ["t"] = "move", ["x"] = 500, ["y"] = 600 },
                new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = false },
            },
        }, Wait, ct);
        Assert.True(GameClient.IsOk(dragReply));
        Assert.Equal(1, (int?)dragReply["dispatched"]);
        Assert.Contains(adb.ShellCommands, c => c.StartsWith("input swipe 100 200 500 600 ", StringComparison.Ordinal));

        // Wheel at pointer position -> vertical swipe.
        adb.ShellCommands.Clear();
        var wheelReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "input",
            ["events"] = new JsonArray
            {
                new JsonObject { ["t"] = "move", ["x"] = 640, ["y"] = 360 },
                new JsonObject { ["t"] = "wheel", ["notches"] = -1 },
            },
        }, Wait, ct);
        Assert.True(GameClient.IsOk(wheelReply));
        Assert.Equal(1, (int?)wheelReply["dispatched"]);
        Assert.Contains("input swipe 640 420 640 300 200", adb.ShellCommands);

        // Keys & chars: Esc, Enter, Backspace, Space, ArrowUp, W (+ deduped 'w' char), '5', and '@' char.
        adb.ShellCommands.Clear();
        var keyReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "input",
            ["events"] = new JsonArray
            {
                new JsonObject { ["t"] = "key", ["vk"] = 0x1B, ["down"] = true },
                new JsonObject { ["t"] = "key", ["vk"] = 0x0D, ["down"] = true },
                new JsonObject { ["t"] = "char", ["c"] = 0x0D },
                new JsonObject { ["t"] = "key", ["vk"] = 0x08, ["down"] = true },
                new JsonObject { ["t"] = "key", ["vk"] = 0x20, ["down"] = true },
                new JsonObject { ["t"] = "key", ["vk"] = 0x26, ["down"] = true },
                new JsonObject { ["t"] = "key", ["vk"] = 0x57, ["down"] = true },
                new JsonObject { ["t"] = "char", ["c"] = (int)'w' },
                new JsonObject { ["t"] = "key", ["vk"] = 0x57, ["down"] = false },
                new JsonObject { ["t"] = "key", ["vk"] = 0x35, ["down"] = true },
                new JsonObject { ["t"] = "char", ["c"] = (int)'@' },
            },
        }, Wait, ct);
        Assert.True(GameClient.IsOk(keyReply));
        Assert.Equal(8, (int?)keyReply["dispatched"]);
        Assert.Contains("input keyevent 111", adb.ShellCommands); // Esc
        Assert.Contains("input keyevent 66", adb.ShellCommands);  // Enter
        Assert.Contains("input keyevent 67", adb.ShellCommands);  // Backspace
        Assert.Contains("input keyevent 62", adb.ShellCommands);  // Space
        Assert.Contains("input keyevent 19", adb.ShellCommands);  // Up
        Assert.Contains("input keyevent 51", adb.ShellCommands);  // W
        Assert.Contains("input text 5", adb.ShellCommands);  // 5
        Assert.Contains("input text @", adb.ShellCommands);       // '@'
        Assert.DoesNotContain("input text w", adb.ShellCommands); // no double 'w'
    }

    [Fact]
    public void GameApplyRecognizesAndroidAndIsNotStuckStartingWhenHwndZero()
    {
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0);

        // PC game without HWND still reports "starting".
        var pc = new Game(new GameEndpoint { Pid = 10, Url = "ws://127.0.0.1:5000/v1", Token = "pc", Instance = "base" })
        {
            Started = t0,
            Connected = true,
            Attached = true,
        };
        pc.Apply(JsonNode.Parse("""{"ok":true,"hwnd":0,"client":{"w":1280,"h":720}}""")!.AsObject(), t0);
        Assert.False(pc.IsAndroid);
        Assert.Equal("starting", pc.Status(t0.AddSeconds(10)).Text);

        // Android tile with Hwnd == 0 is ready as soon as ClientSize or a frame arrives.
        var android = new Game(new GameEndpoint { Pid = 20, Url = "ws://127.0.0.1:5001/v1", Token = "and", Instance = "android-device:R5CR" })
        {
            Started = t0,
            Connected = true,
            Attached = true,
        };
        android.Apply(JsonNode.Parse("""{"ok":true,"platform":"android","androidMode":"device","hwnd":0,"client":{"w":1280,"h":720}}""")!.AsObject(), t0);
        Assert.True(android.IsAndroid);
        Assert.Equal("device", android.AndroidMode);
        Assert.True(android.UsesFrameStream);
        Assert.Equal(new Size(1280, 720), android.ClientSize);
        Assert.Equal("idle 15 s", android.Status(t0.AddSeconds(15)).Text);

        // Coordinate mapping maps Dest -> ClientSize accurately even with downscaled preview frames.
        android.Dest = new Rectangle(100, 50, 640, 360);
        Assert.Equal(new Point(640, 360), android.ToGame(new Point(420, 230)));
    }

    private sealed class FakePreviewSession(string serial, int maxSize, int maxFps,
        Action<byte[], int, int> onFrame, ChannelWriter<FakePreviewSession> started) : IAndroidPreviewSession
    {
        public string Serial { get; } = serial;
        public int MaxSize { get; } = maxSize;
        public int MaxFps { get; } = maxFps;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls;

        public void Start() => started.TryWrite(this);
        public void PushFrame(byte[] bgra, int width, int height) => onFrame(bgra, width, height);
        public Task StopAsync()
        {
            Interlocked.Increment(ref StopCalls);
            return Task.CompletedTask;
        }
        public void Dispose() => Disposed.TrySetResult();
    }

    [Theory]
    [InlineData("device", "R5CR123456A", 0, true)]
    [InlineData("vm", "emulator-5556", 1234, false)]
    public async Task GameMonitorRunsOneScrcpySessionPerVisibleAndroidTile(
        string mode, string serial, int hwnd, bool disconnect)
    {
        var ct = TestContext.Current.CancellationToken;
        int screenshotCalls = 0, streamCalls = 0, sessions = 0;
        var stateApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeGameServer(req =>
        {
            string? op = (string?)req["op"];
            if (op == "screenshot")
                Interlocked.Increment(ref screenshotCalls);
            if (op == "stream")
                Interlocked.Increment(ref streamCalls);
            if (op == "manager")
                return new JsonObject { ["ok"] = true, ["attached"] = true };
            return new JsonObject
            {
                ["ok"] = true, ["platform"] = "android", ["androidMode"] = mode, ["serial"] = serial,
                ["hwnd"] = hwnd, ["previewMode"] = "frame", ["client"] = new JsonObject { ["w"] = 1280, ["h"] = 720 },
                ["grabbed"] = op == "state",
            };
        });
        var ep = server.Endpoint() with { Instance = "android-device:stale-serial" };
        await File.WriteAllTextAsync(Path.Combine(_dir, ep.Pid + ".json"),
            JsonSerializer.Serialize(ep, DiscoveryJson.Default.GameEndpoint), ct);

        var started = Channel.CreateUnbounded<FakePreviewSession>();
        FakePreviewSession CreatePreview(string device, int maxSize, int maxFps,
            Action<byte[], int, int> onFrame, Action<string> onStatus)
        {
            Interlocked.Increment(ref sessions);
            return new FakePreviewSession(device, maxSize, maxFps, onFrame, started.Writer);
        }

        FakePreviewSession resumed;
        using (var monitor = new GameMonitor(_dir, useJobs: false, previewFps: 45, previewWidth: 960, previewFactory: CreatePreview))
        {
            monitor.Changed += () =>
            {
                lock (monitor.Sync)
                    if (monitor.Games.Any(g => g.Grabbed))
                        stateApplied.TrySetResult();
            };
            monitor.Scan();
            var first = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Wait, ct);
            Assert.Equal(serial, first.Serial);
            Assert.Equal(960, first.MaxSize);
            Assert.Equal(45, first.MaxFps);
            byte[] bgra = [56, 34, 12, 255, 78, 90, 123, 255];
            first.PushFrame(bgra, 2, 1);
            await stateApplied.Task.WaitAsync(Wait, ct);
            monitor.Scan();
            Game game;
            lock (monitor.Sync)
            {
                game = Assert.Single(monitor.Games);
                Assert.Equal(serial, game.Serial);
                Assert.Equal("scrcpy", game.ActivePreview);
                Assert.Equal(2, game.FrameW);
                Assert.Equal(1, game.FrameH);
                Assert.Equal(bgra, game.FrameBgra);
                Assert.Equal(1, Volatile.Read(ref sessions));
                game.TileVisible = false;
            }
            await first.Disposed.Task.WaitAsync(Wait, ct);
            Assert.Equal(1, first.StopCalls);
            lock (monitor.Sync)
            {
                Assert.Equal(1, Volatile.Read(ref sessions));
                Assert.Equal("none", game.ActivePreview);
                Assert.False(game.HasFrame);
                game.TileVisible = true;
            }
            resumed = await started.Reader.ReadAsync(ct).AsTask().WaitAsync(Wait, ct);
            Assert.NotSame(first, resumed);
            Assert.Equal(serial, resumed.Serial);
            resumed.PushFrame(bgra, 2, 1);
            first.PushFrame([1, 2, 3, 255], 1, 1);
            lock (monitor.Sync)
            {
                Assert.Equal("scrcpy", game.ActivePreview);
                Assert.Equal(bgra, game.FrameBgra);
            }
            if (disconnect)
            {
                await server.CloseAllAsync();
                await resumed.Disposed.Task.WaitAsync(Wait, ct);
                Assert.Empty(monitor.Snapshot());
            }
        }
        Assert.True(resumed.Disposed.Task.IsCompletedSuccessfully);
        Assert.Equal(1, resumed.StopCalls);
        Assert.Equal(2, Volatile.Read(ref sessions));
        Assert.False(started.Reader.TryRead(out _));
        Assert.Equal(0, Volatile.Read(ref screenshotCalls));
        Assert.Equal(0, Volatile.Read(ref streamCalls));
    }

    private static async Task<string> SendRawHandshakeAsync(int port, string rawHttp, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port, ct);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(rawHttp), ct);
        await stream.FlushAsync(ct);
        var buf = new byte[1024];
        int n = await stream.ReadAsync(buf, ct);
        return Encoding.ASCII.GetString(buf, 0, n);
    }

    private static void CreateLevipackZip(string zipPath, string entryPrefix, byte[] soBytes, string manifestJson)
    {
        string? parent = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        using var fs = File.Create(zipPath);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);

        var manifestEntry = archive.CreateEntry($"{entryPrefix}/{AndroidModDeploy.ManifestFile}");
        using (var ms = manifestEntry.Open())
        using (var sw = new StreamWriter(ms, new UTF8Encoding(false)))
            sw.Write(manifestJson);

        var soEntry = archive.CreateEntry($"{entryPrefix}/{AndroidModDeploy.EntryFile}");
        using (var ss = soEntry.Open())
            ss.Write(soBytes, 0, soBytes.Length);
    }

    [Fact]
    public void AndroidModDeployMergeModsConfigJsonHandlesEmptyDisabledAndExistingEntries()
    {
        // Null/empty/invalid JSON starts fresh and adds BeDD Android enabled at order 0.
        foreach (string? emptyInput in new string?[] { null, "", "   ", "{not an array" })
        {
            string merged = AndroidModDeploy.MergeModsConfigJson(emptyInput);
            var arr = Assert.IsType<JsonArray>(JsonNode.Parse(merged));
            var item = Assert.Single(arr)!.AsObject();
            Assert.Equal(AndroidModDeploy.ModName, (string?)item["name"]);
            Assert.True((bool?)item["enabled"]);
            Assert.Equal(0, (int?)item["order"]);
        }

        // Existing disabled BeDD Android flips enabled to true while preserving order and extra properties.
        const string disabledExisting = """[{"name":"BeDD Android","enabled":false,"order":2,"custom":"keep"}]""";
        var flippedArr = Assert.IsType<JsonArray>(JsonNode.Parse(AndroidModDeploy.MergeModsConfigJson(disabledExisting)));
        var flippedItem = Assert.Single(flippedArr)!.AsObject();
        Assert.Equal("BeDD Android", (string?)flippedItem["name"]);
        Assert.True((bool?)flippedItem["enabled"]);
        Assert.Equal(2, (int?)flippedItem["order"]);
        Assert.Equal("keep", (string?)flippedItem["custom"]);

        // Existing other mods are preserved untouched and BeDD Android gets maxOrder + 1.
        const string otherMods = """[{"name":"ShaderPack","enabled":false,"order":0},{"name":"Tweaks","enabled":true,"order":3}]""";
        var mergedOther = Assert.IsType<JsonArray>(JsonNode.Parse(AndroidModDeploy.MergeModsConfigJson(otherMods)));
        Assert.Equal(3, mergedOther.Count);
        Assert.Equal("ShaderPack", (string?)mergedOther[0]!["name"]);
        Assert.False((bool?)mergedOther[0]!["enabled"]);
        Assert.Equal("Tweaks", (string?)mergedOther[1]!["name"]);
        Assert.Equal(3, (int?)mergedOther[1]!["order"]);
        Assert.Equal("BeDD Android", (string?)mergedOther[2]!["name"]);
        Assert.True((bool?)mergedOther[2]!["enabled"]);
        Assert.Equal(4, (int?)mergedOther[2]!["order"]);
    }

    [Fact]
    public void AndroidModDeployFindSourceResolvesLooseFolderAndLevipack()
    {
        string cacheRoot = Path.Combine(_dir, "cache-root");
        string emptyAppDir = Path.Combine(_dir, "empty-app");
        string emptyCwd = Path.Combine(_dir, "empty-cwd");
        Directory.CreateDirectory(emptyAppDir);
        Directory.CreateDirectory(emptyCwd);

        // 1. Loose folder via --from.
        string looseDir = Path.Combine(_dir, "loose-mod");
        Directory.CreateDirectory(looseDir);
        byte[] looseSo = Encoding.UTF8.GetBytes("FAKE-ELF-LOOSE");
        File.WriteAllBytes(Path.Combine(looseDir, AndroidModDeploy.EntryFile), looseSo);
        File.WriteAllText(Path.Combine(looseDir, AndroidModDeploy.ManifestFile), """{"name":"BeDD Android","version":"0.1.5"}""");

        var looseSource = AndroidModDeploy.FindSource(looseDir, cwd: emptyCwd, appDir: emptyAppDir, cacheRoot: cacheRoot);
        Assert.NotNull(looseSource);
        Assert.Equal(Path.GetFullPath(Path.Combine(looseDir, AndroidModDeploy.EntryFile)), looseSource.SoPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(looseDir, AndroidModDeploy.ManifestFile)), looseSource.ManifestPath);
        Assert.Null(looseSource.LevipackPath);
        Assert.Equal("0.1.5", looseSource.Version);
        Assert.Equal("dir", looseSource.SourceKind);

        // 2. .levipack ZIP extraction via --from.
        string packPath = Path.Combine(_dir, "bedd_android-0.2.0-arm64-v8a.levipack");
        byte[] packSo = Encoding.UTF8.GetBytes("FAKE-ELF-LEVIPACK");
        CreateLevipackZip(packPath, "BeDD Android", packSo, """{"name":"BeDD Android","version":"0.2.0"}""");

        var packSource = AndroidModDeploy.FindSource(packPath, cwd: emptyCwd, appDir: emptyAppDir, cacheRoot: cacheRoot);
        Assert.NotNull(packSource);
        Assert.Equal("levipack", packSource.SourceKind);
        Assert.Equal(Path.GetFullPath(packPath), packSource.LevipackPath);
        Assert.Equal("0.2.0", packSource.Version);
        Assert.StartsWith(Path.Combine(cacheRoot, "cache", "android-mod", "extract"), packSource.SoPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(packSo, File.ReadAllBytes(packSource.SoPath));
        Assert.Contains("0.2.0", File.ReadAllText(packSource.ManifestPath));

        // 3. Auto-discovery from cwd walking up to android/build/.
        string repoRoot = Path.Combine(_dir, "repo");
        string buildDir = Path.Combine(repoRoot, "android", "build");
        string nestedCwd = Path.Combine(repoRoot, "app", "BeDD");
        Directory.CreateDirectory(buildDir);
        Directory.CreateDirectory(nestedCwd);
        File.WriteAllBytes(Path.Combine(buildDir, AndroidModDeploy.EntryFile), Encoding.UTF8.GetBytes("FAKE-ELF-BUILD"));
        File.WriteAllText(Path.Combine(buildDir, AndroidModDeploy.ManifestFile), """{"name":"BeDD Android","version":"0.2.5"}""");

        var devSource = AndroidModDeploy.FindSource(null, cwd: nestedCwd, appDir: emptyAppDir, cacheRoot: cacheRoot);
        Assert.NotNull(devSource);
        Assert.Equal("0.2.5", devSource.Version);
        Assert.Equal("dir", devSource.SourceKind);
        Assert.Equal(Path.GetFullPath(Path.Combine(buildDir, AndroidModDeploy.EntryFile)), devSource.SoPath);
    }

    [Fact]
    public void AndroidModDeployEnsureCurrentInstallsUpdatesEnablesAndRespectsRunningApp()
    {
        string cacheRoot = Path.Combine(_dir, "ensure-cache");
        string emptyAppDir = Path.Combine(_dir, "ensure-app");
        string emptyCwd = Path.Combine(_dir, "ensure-cwd");
        string sourceDir = Path.Combine(_dir, "mod-src");
        Directory.CreateDirectory(emptyAppDir);
        Directory.CreateDirectory(emptyCwd);
        Directory.CreateDirectory(sourceDir);

        File.WriteAllBytes(Path.Combine(sourceDir, AndroidModDeploy.EntryFile), Encoding.UTF8.GetBytes("SO-V1"));
        File.WriteAllText(Path.Combine(sourceDir, AndroidModDeploy.ManifestFile), """{"name":"BeDD Android","version":"0.1.0"}""");

        var adb = new MockAdbClient();
        string baseDir = AndroidModDeploy.LeviMinecraftBaseDir;
        adb.RemoteDirectories.Add($"{baseDir}/_shared");
        adb.RemoteDirectories.Add($"{baseDir}/com.mojang.minecraftpe");
        adb.RemoteDirectories.Add($"{baseDir}/.hidden");
        adb.RemoteDirectories.Add($"{baseDir}/1.26.51.01");
        adb.RemoteDirectories.Add($"{baseDir}/1.26.60.05");

        // Verify version discovery filters out non-version dirs and sorts descending.
        var versions = AndroidModDeploy.ListInstalledVersions(adb, "emulator-5554");
        Assert.Equal(["1.26.60.05", "1.26.51.01"], versions);

        // 1. Fresh install pushes .so, manifest.json, and mods_config.json to both versions.
        var r1 = AndroidModDeploy.EnsureCurrent(adb, "emulator-5554", from: sourceDir, cwd: emptyCwd, appDir: emptyAppDir, cacheRoot: cacheRoot);
        Assert.Equal(2, r1.Versions.Count);
        Assert.All(r1.Versions, v =>
        {
            Assert.Equal("installed", v.Action);
            Assert.Null(v.FromVersion);
            Assert.Equal("0.1.0", v.ToVersion);
        });
        Assert.Equal(6, adb.PushedFiles.Count);
        Assert.Contains(adb.PushedFiles, p => p.RemotePath == $"{baseDir}/1.26.60.05/mods/{AndroidModDeploy.ModName}/{AndroidModDeploy.EntryFile}");
        Assert.Contains(adb.PushedFiles, p => p.RemotePath == $"{baseDir}/1.26.60.05/mods/{AndroidModDeploy.ModName}/{AndroidModDeploy.ManifestFile}");
        var cfgPush = Assert.Single(adb.PushedFiles, p => p.RemotePath == $"{baseDir}/1.26.60.05/mods/mods_config.json");
        var cfgArr = Assert.IsType<JsonArray>(JsonNode.Parse(Encoding.UTF8.GetString(cfgPush.Content)));
        Assert.True((bool?)cfgArr[0]!["enabled"]);

        // 2. Second run with identical hashes and enabled config performs ZERO pushes.
        adb.PushedFiles.Clear();
        var r2 = AndroidModDeploy.EnsureCurrent(adb, "emulator-5554", from: sourceDir, cwd: emptyCwd, appDir: emptyAppDir, cacheRoot: cacheRoot);
        Assert.Empty(adb.PushedFiles);
        Assert.All(r2.Versions, v => Assert.Equal("current", v.Action));

        // 3. If mods_config.json has BeDD Android disabled, EnsureCurrent flips it without re-pushing .so.
        adb.PushedFiles.Clear();
        adb.RemoteFiles[$"{baseDir}/1.26.60.05/mods/mods_config.json"] =
            Encoding.UTF8.GetBytes("""[{"name":"OtherMod","enabled":true,"order":0},{"name":"BeDD Android","enabled":false,"order":1}]""");
        var rEnabled = AndroidModDeploy.EnsureCurrent(adb, "emulator-5554", from: sourceDir, cwd: emptyCwd, appDir: emptyAppDir, cacheRoot: cacheRoot);
        Assert.Equal("enabled", rEnabled.Versions.Single(v => v.GameVersion == "1.26.60.05").Action);
        Assert.Equal("current", rEnabled.Versions.Single(v => v.GameVersion == "1.26.51.01").Action);
        var reEnabledPush = Assert.Single(adb.PushedFiles);
        Assert.Equal($"{baseDir}/1.26.60.05/mods/mods_config.json", reEnabledPush.RemotePath);
        var reEnabledArr = Assert.IsType<JsonArray>(JsonNode.Parse(Encoding.UTF8.GetString(reEnabledPush.Content)));
        Assert.Equal(2, reEnabledArr.Count);
        Assert.True((bool?)reEnabledArr[1]!["enabled"]);

        // 4. Outdated hash while LeviLauncher is running: without --force -> "running" (no overwrite); with --force -> "updated".
        File.WriteAllBytes(Path.Combine(sourceDir, AndroidModDeploy.EntryFile), Encoding.UTF8.GetBytes("SO-V2"));
        File.WriteAllText(Path.Combine(sourceDir, AndroidModDeploy.ManifestFile), """{"name":"BeDD Android","version":"0.2.0"}""");
        adb.RunningPackages.Add(AndroidModDeploy.LeviLauncherPackage);
        adb.PushedFiles.Clear();

        var rRunning = AndroidModDeploy.EnsureCurrent(
            adb,
            "emulator-5554",
            from: sourceDir,
            versionFilter: "1.26.60.05",
            force: false,
            cwd: emptyCwd,
            appDir: emptyAppDir,
            cacheRoot: cacheRoot);
        var runningVer = Assert.Single(rRunning.Versions);
        Assert.Equal("running", runningVer.Action);
        Assert.Equal("0.1.0", runningVer.FromVersion);
        Assert.Equal("0.2.0", runningVer.ToVersion);
        Assert.Empty(adb.PushedFiles);

        var rForced = AndroidModDeploy.EnsureCurrent(
            adb,
            "emulator-5554",
            from: sourceDir,
            versionFilter: "1.26.60.05",
            force: true,
            cwd: emptyCwd,
            appDir: emptyAppDir,
            cacheRoot: cacheRoot);
        var forcedVer = Assert.Single(rForced.Versions);
        Assert.Equal("updated", forcedVer.Action);
        Assert.Equal("0.1.0", forcedVer.FromVersion);
        Assert.Equal("0.2.0", forcedVer.ToVersion);
        Assert.Contains(adb.PushedFiles, p => p.RemotePath == $"{baseDir}/1.26.60.05/mods/{AndroidModDeploy.ModName}/{AndroidModDeploy.EntryFile}");
        Assert.Contains(adb.PushedFiles, p => p.RemotePath == $"{baseDir}/1.26.60.05/mods/{AndroidModDeploy.ModName}/{AndroidModDeploy.ManifestFile}");

        // Explicit missing --version throws CliError NotFound.
        var missingErr = Assert.Throws<CliError>(() =>
            AndroidModDeploy.EnsureCurrent(adb, "emulator-5554", from: sourceDir, versionFilter: "1.20.0.0", cwd: emptyCwd, appDir: emptyAppDir, cacheRoot: cacheRoot));
        Assert.Equal("ERR_VERSION_NOT_FOUND", missingErr.Code);
    }

    [Fact]
    public void AndroidModDeployTryDownloadFromReleaseAndEnsureCurrentFallbackOffline()
    {
        string cacheRoot = Path.Combine(_dir, "dl-cache");
        string emptyAppDir = Path.Combine(_dir, "dl-app");
        string emptyCwd = Path.Combine(_dir, "dl-cwd");
        Directory.CreateDirectory(emptyAppDir);
        Directory.CreateDirectory(emptyCwd);

        byte[] soBytes = Encoding.UTF8.GetBytes("SO-RELEASE-0.3.0");
        string stagingPack = Path.Combine(_dir, "staging", "bedd_android-0.3.0-arm64-v8a.levipack");
        CreateLevipackZip(stagingPack, "BeDD Android", soBytes, """{"name":"BeDD Android","version":"0.3.0"}""");

        string? requestedApiUrl = null;
        string? requestedAssetUrl = null;
        string releaseJson = """
            {
              "tag_name": "v0.3.0",
              "assets": [
                {
                  "name": "BeDD-win-x64.zip",
                  "browser_download_url": "https://example.invalid/BeDD-win-x64.zip"
                },
                {
                  "name": "bedd_android-0.3.0-arm64-v8a.levipack",
                  "browser_download_url": "https://example.invalid/bedd_android-0.3.0-arm64-v8a.levipack"
                }
              ]
            }
            """;

        string? FakeFetchJson(string url)
        {
            requestedApiUrl = url;
            return releaseJson;
        }

        void FakeDownload(string url, string destPath)
        {
            requestedAssetUrl = url;
            File.Copy(stagingPack, destPath, overwrite: true);
        }

        var adb = new MockAdbClient();
        adb.RemoteDirectories.Add($"{AndroidModDeploy.LeviMinecraftBaseDir}/1.26.60.05");

        var report = AndroidModDeploy.EnsureCurrent(
            adb,
            "emulator-5554",
            allowDownload: true,
            repo: "LiteLDev/BeDD",
            cwd: emptyCwd,
            appDir: emptyAppDir,
            cacheRoot: cacheRoot,
            fetchJson: FakeFetchJson,
            downloadFile: FakeDownload);

        Assert.Equal("https://api.github.com/repos/LiteLDev/BeDD/releases/latest", requestedApiUrl);
        Assert.Equal("https://example.invalid/bedd_android-0.3.0-arm64-v8a.levipack", requestedAssetUrl);
        Assert.True(report.Downloaded);
        Assert.Equal("0.3.0", report.SourceVersion);
        Assert.NotNull(report.SourcePath);
        Assert.Equal(soBytes, File.ReadAllBytes(report.SourcePath));
        var installed = Assert.Single(report.Versions);
        Assert.Equal("installed", installed.Action);
        Assert.Equal("1.26.60.05", installed.GameVersion);
        Assert.Equal("0.3.0", installed.ToVersion);
    }

    [Fact]
    public async Task ProxyServerScreenshotSendsBase64OnceUnlessCompactFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] eglPng = FakePngBytes(640, 360);
        string eglB64 = Convert.ToBase64String(eglPng);

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ping" => new JsonObject
            {
                ["ok"] = true,
                ["protocol"] = 2,
                ["kind"] = "client",
                ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
            },
            "screenshot" => new JsonObject
            {
                ["ok"] = true,
                ["format"] = "png",
                ["width"] = 640,
                ["height"] = 360,
                ["data"] = eglB64,
            },
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            ScreenshotBytes = FakePngBytes(1080, 2400),
        };
        string adbB64 = Convert.ToBase64String(adb.ScreenshotBytes);

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Default ADB screenshot sends the base64 once, in "data" (the fake PNG cannot be decoded, so it passes through).
        var adbDefault = await client.CallAsync(new JsonObject { ["op"] = "screenshot" }, Wait, ct);
        Assert.True(GameClient.IsOk(adbDefault));
        Assert.Equal("adb", (string?)adbDefault["source"]);
        Assert.Equal(adbB64, (string?)adbDefault["data"]);
        Assert.False(adbDefault.ContainsKey("base64"));
        var compact = await client.CallAsync(new JsonObject { ["op"] = "screenshot", ["compact"] = true }, Wait, ct);
        Assert.Equal(adbB64, (string?)compact["data"]);
        Assert.False(compact.ContainsKey("base64"));

        // compact:false also repeats it in "base64".
        var adbFull = await client.CallAsync(new JsonObject { ["op"] = "screenshot", ["compact"] = false }, Wait, ct);
        Assert.True(GameClient.IsOk(adbFull));
        Assert.Equal(adbB64, (string?)adbFull["data"]);
        Assert.Equal(adbB64, (string?)adbFull["base64"]);

        // The same for EGL.
        var eglDefault = await client.CallAsync(new JsonObject { ["op"] = "screenshot", ["source"] = "egl" }, Wait, ct);
        Assert.True(GameClient.IsOk(eglDefault));
        Assert.Equal("egl", (string?)eglDefault["source"]);
        Assert.Equal(eglB64, (string?)eglDefault["data"]);
        Assert.False(eglDefault.ContainsKey("base64"));

        var eglFull = await client.CallAsync(new JsonObject { ["op"] = "screenshot", ["source"] = "egl", ["compact"] = false }, Wait, ct);
        Assert.True(GameClient.IsOk(eglFull));
        Assert.Equal(eglB64, (string?)eglFull["data"]);
        Assert.Equal(eglB64, (string?)eglFull["base64"]);

        // A region on a picture that cannot be decoded is refused rather than ignored.
        var regionShot = await client.CallAsync(new JsonObject
        {
            ["op"] = "screenshot",
            ["region"] = new JsonObject { ["rx"] = 0, ["ry"] = 0, ["rw"] = 0.5, ["rh"] = 0.5 },
        }, Wait, ct);
        Assert.False(GameClient.IsOk(regionShot));
        Assert.Equal("unavailable", (string?)regionShot["code"]);

        var badRegion = await client.CallAsync(new JsonObject
        {
            ["op"] = "screenshot",
            ["region"] = new JsonObject { ["x"] = 0, ["ry"] = 0, ["w"] = 5, ["h"] = 5 },
        }, Wait, ct);
        Assert.Equal("invalid_arg", (string?)badRegion["code"]);

        foreach (var (key, value) in new (string, JsonNode)[] { ("format", "png"), ("quality", 80), ("maxWidth", 0) })
        {
            var failed = await client.CallAsync(new JsonObject { ["op"] = "screenshot", [key] = value }, Wait, ct);
            Assert.Equal("unavailable", (string?)failed["code"]);
            Assert.False(failed.ContainsKey("data"));
        }

        eglB64 = "!invalid!";
        adb.ScreenshotBytes = WicTranscoderTests.Png(64, 32);
        var cropped = await client.CallAsync(new JsonObject
        {
            ["op"] = "screenshot", ["source"] = "egl", ["format"] = "jpeg", ["maxWidth"] = 8,
            ["region"] = new JsonObject { ["x"] = 8, ["y"] = 0, ["w"] = 32, ["h"] = 16 },
        }, Wait, ct);
        Assert.Equal("adb", (string?)cropped["source"]);
        Assert.Equal(8, (int?)cropped["width"]);
        Assert.Equal(4, (int?)cropped["height"]);
        Assert.Equal(8, (int?)cropped["region"]?["x"]);
        Assert.Equal(new byte[] { 0xff, 0xd8 }, Convert.FromBase64String((string)cropped["data"]!)[..2]);

        adb.ScreenshotBytes = [];
        var missing = await client.CallAsync(new JsonObject { ["op"] = "screenshot", ["source"] = "egl", ["quality"] = 90 }, Wait, ct);
        Assert.Equal("unavailable", (string?)missing["code"]);
        Assert.False(missing.ContainsKey("data"));
    }

    [Fact]
    public async Task ProxyServerRunsStepsInOrderAndWaits()
    {
        var ct = TestContext.Current.CancellationToken;
        var upstreamOps = new List<string>();
        await using var upstream = new FakeGameServer(req =>
        {
            string op = (string?)req["op"] ?? "";
            lock (upstreamOps)
                upstreamOps.Add(op);
            return op switch
            {
                "ping" => new JsonObject { ["ok"] = true, ["protocol"] = 2, ["kind"] = "client" },
                "world" => new JsonObject { ["ok"] = true, ["inLevel"] = true, ["topScreen"] = "hud_screen", ["tick"] = 7 },
                "slot" => new JsonObject { ["ok"] = true, ["slot"] = (int?)req["slot"] ?? 0 },
                "look" => new JsonObject { ["ok"] = false, ["code"] = "not_in_level", ["error"] = "not in a world" },
                "close" => new JsonObject { ["ok"] = true },
                _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
            };
        });
        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var ping = await client.CallAsync(new JsonObject { ["op"] = "ping" }, Wait, ct);
        Assert.Contains(Assert.IsType<JsonArray>(ping["features"]), n => (string?)n == "steps");

        // A batch with a step that cannot run runs nothing.
        var invalid = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps",
            ["steps"] = new JsonArray(new JsonObject { ["op"] = "slot", ["slot"] = 1 }, new JsonObject { ["op"] = "world" }),
        }, Wait, ct);
        Assert.Equal("bad_args", (string?)invalid["code"]);
        Assert.Equal(1, (int?)invalid["failedStep"]);
        Assert.Equal(0, (int?)invalid["executed"]);
        lock (upstreamOps)
            Assert.DoesNotContain("slot", upstreamOps);

        // Steps run in order, then the observation.
        var batch = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps",
            ["steps"] = new JsonArray(new JsonObject { ["op"] = "slot", ["slot"] = 3 }, new JsonObject { ["op"] = "slot", ["slot"] = 4 }),
            ["observe"] = new JsonObject { ["world"] = new JsonObject() },
        }, Wait, ct);
        Assert.True(GameClient.IsOk(batch), batch.ToJsonString());
        Assert.Equal(2, (int?)batch["executed"]);
        Assert.Equal(4, (int?)batch["results"]![1]!["slot"]);
        Assert.Equal("hud_screen", (string?)batch["observation"]!["world"]!["topScreen"]);

        // The batch stops at the first step that fails and carries its code.
        var stopped = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps",
            ["steps"] = new JsonArray(
                new JsonObject { ["op"] = "look", ["yaw"] = 90 },
                new JsonObject { ["op"] = "slot", ["slot"] = 8 }),
        }, Wait, ct);
        Assert.False(GameClient.IsOk(stopped));
        Assert.Equal("not_in_level", (string?)stopped["code"]);
        Assert.Equal(0, (int?)stopped["failedStep"]);
        Assert.Equal(1, (int?)stopped["executed"]);

        var waited = await client.CallAsync(new JsonObject { ["op"] = "wait", ["until"] = new JsonObject { ["ms"] = 50 } }, Wait, ct);
        Assert.True(GameClient.IsOk(waited));
        Assert.True((long?)waited["waitedMs"] >= 50);
        var inLevel = await client.CallAsync(new JsonObject { ["op"] = "wait", ["until"] = new JsonObject { ["inLevel"] = true } }, Wait, ct);
        Assert.True(GameClient.IsOk(inLevel));
        Assert.Equal(7, (int?)inLevel["tick"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("offline")]
    public async Task ProxyWorldHandlesOverlappingFieldsWithNonObjectPlayer(string? player)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(req => new JsonObject { ["ok"] = true, ["player"] = player });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var reply = await client.CallAsync(new JsonObject
        {
            ["op"] = "world", ["fields"] = new JsonArray("player", "player.slot"),
        }, Wait, ct);
        if (player is null)
        {
            Assert.True(GameClient.IsOk(reply));
            Assert.True(reply.ContainsKey("player"));
            Assert.Null(reply["player"]);
        }
        else
        {
            Assert.Equal("bad_args", (string?)reply["code"]);
            Assert.Equal("world has no field 'player.slot'", (string?)reply["error"]);
        }
    }

    [Fact]
    public async Task ProxyWorldPreservesNativeFieldsAndProjectsNestedAliasesInSteps()
    {
        var ct = TestContext.Current.CancellationToken;
        bool live = true;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "world")
                return new JsonObject { ["ok"] = true };
            if (req.ContainsKey("fields"))
                return new JsonObject { ["ok"] = false, ["code"] = "unknown_argument" };
            return JsonNode.Parse(live ? """
                {"ok":true,"screen":"hud_screen","inGame":true,"localPlayer":true,"ticks":900,"levelTick":0,
                 "dimension":-1,"pos":[1.5,64,-2],"rot":[-20,90],"slot":3}
                """ : """
                {"ok":true,"screen":"loading","inGame":true,"localPlayer":false,"ticks":912,"pos":null,"rot":null,"slot":null}
                """)!.AsObject();
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var full = await client.CallAsync("world", Wait, ct);
        Assert.True((bool?)full["inLevel"]);
        Assert.Equal("hud_screen", (string?)full["topScreen"]);
        Assert.Equal(0, (int?)full["tick"]);
        Assert.Equal(900, (int?)full["ticks"]);
        Assert.Equal(-20, (int?)full["rot"]?[0]);
        Assert.Equal(64, (int?)full["pos"]?[1]);
        Assert.Equal(3, (int?)full["slot"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"eye":{"x":1.5,"y":64,"z":-2},"rot":{"pitch":-20,"yaw":90},"slot":3}
            """), full["player"]));

        var fields = new JsonArray("player.eye.z", "player.eye.x", "player.rot.yaw", "dimension", "screen", "levelTick");
        var projected = await client.CallAsync(new JsonObject { ["op"] = "world", ["fields"] = fields }, Wait, ct);
        Assert.True(GameClient.IsOk(projected));
        projected.Remove("ok");
        projected.Remove("id");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"player":{"eye":{"z":-2,"x":1.5},"rot":{"yaw":90}},"dimension":-1,"screen":"hud_screen","levelTick":0}
            """), projected));
        var batch = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps", ["steps"] = new JsonArray(new JsonObject { ["op"] = "slot" }),
            ["observe"] = new JsonObject { ["world"] = new JsonObject { ["fields"] = fields.DeepClone() } },
        }, Wait, ct);
        Assert.True(JsonNode.DeepEquals(projected, batch["observation"]?["world"]));
        foreach (string invalid in new[] { "null", "1", "[false]", "[\"player.eye.w\"]", "[\"slot\",\"slot.x\"]", "[\"pos.0\"]" })
        {
            var bad = await client.CallAsync(new JsonObject { ["op"] = "world", ["fields"] = JsonNode.Parse(invalid) }, Wait, ct);
            Assert.Equal("bad_args", (string?)bad["code"]);
        }
        live = false;
        var menu = await client.CallAsync(new JsonObject { ["op"] = "world", ["fields"] = new JsonArray("player.eye.x", "inLevel", "tick") }, Wait, ct);
        Assert.True(menu.ContainsKey("player"));
        Assert.Null(menu["player"]);
        Assert.False((bool?)menu["inLevel"]);
        Assert.Equal(912, (int?)menu["tick"]);
    }

    [Theory]
    [InlineData("block")]
    [InlineData("entity")]
    [InlineData("none")]
    public async Task ProxyWorldProjectsHeldItemAndTargetInReadsAndSteps(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var native = JsonNode.Parse("""
            {"ok":true,"inGame":true,"localPlayer":true,"slot":1,"heldItem":{"name":"minecraft:stone","count":3},
             "target":{"type":"block","x":4,"y":6,"z":8,"face":"east","block":"minecraft:dirt"}}
            """)!.AsObject();
        if (kind == "entity")
        {
            native["player"] = JsonNode.Parse("""{"target":{"type":"entity","entityId":17,"hitPos":[1,2,3]}}""");
            native.Remove("target");
        }
        if (kind == "none")
        {
            native["heldItem"] = null;
            native["target"] = new JsonObject { ["type"] = "none" };
            native["player"] = new JsonObject { ["target"] = native["target"]!.DeepClone(), ["heldItem"] = null };
        }
        await using var upstream = new FakeGameServer(req => (string?)req["op"] == "world"
            ? native.DeepClone().AsObject() : new JsonObject { ["ok"] = true });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var full = await client.CallAsync("world", Wait, ct);
        Assert.True(JsonNode.DeepEquals(native["target"], full["target"]));
        var player = Assert.IsType<JsonObject>(full["player"]);
        Assert.True(player.ContainsKey("heldItem") && player.ContainsKey("target"));
        Assert.True(JsonNode.DeepEquals(native["heldItem"], player["heldItem"]));
        var target = kind == "none" ? null : native["target"] ?? native["player"]?["target"];
        Assert.True(JsonNode.DeepEquals(target, player["target"]));
        var read = new JsonObject { ["op"] = "world", ["fields"] = new JsonArray("player.heldItem.name", "player.target") };
        var projected = await client.CallAsync(read, Wait, ct);
        var expected = new JsonObject
        {
            ["heldItem"] = kind == "none" ? null : new JsonObject { ["name"] = "minecraft:stone" },
            ["target"] = target?.DeepClone(),
        };
        Assert.True(JsonNode.DeepEquals(expected, projected["player"]));
        var batch = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps", ["steps"] = new JsonArray(new JsonObject { ["op"] = "slot" }),
            ["observe"] = new JsonObject { ["world"] = new JsonObject { ["fields"] = read["fields"]!.DeepClone() } },
        }, Wait, ct);
        Assert.True(JsonNode.DeepEquals(expected, batch["observation"]?["world"]?["player"]));
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("disabled", false)]
    [InlineData("flags", true)]
    [InlineData("names", true)]
    public async Task ProxyGatesSemanticOpsOnNativeFeatures(string format, bool enabled)
    {
        var ct = TestContext.Current.CancellationToken;
        int actions = 0;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] == "ping")
            {
                var pong = JsonNode.Parse("""{"ok":true,"ops":["world","dig"],"modes":{"bedboo":true}}""")!.AsObject();
                if (format != "missing")
                    pong["features"] = format == "names" ? new JsonArray("dig", "inputUntil", "worldTarget") :
                        new JsonObject { ["dig"] = enabled, ["inputUntil"] = enabled, ["worldTarget"] = enabled };
                return pong;
            }
            Interlocked.Increment(ref actions);
            return new JsonObject { ["ok"] = true, ["broken"] = true, ["reached"] = true };
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var ping = await client.CallAsync("ping", Wait, ct);
        foreach (string name in new[] { "dig", "inputUntil", "worldTarget" })
        {
            Assert.Equal(enabled, ping["features"]!.AsArray().Any(n => (string?)n == name));
            if (format is "flags" or "disabled")
                Assert.Equal(enabled, (bool?)ping["nativeFeatures"]?[name]);
        }
        Assert.Equal(enabled, ping["ops"]!.AsArray().Any(n => (string?)n == "dig"));
        Assert.Equal(enabled, ping["modes"]!["bedboo"]!.AsArray().Any(n => (string?)n == "dig"));
        foreach (string request in new[] { """{"op":"dig"}""", """{"op":"input","move":{"z":1},"until":{"ticks":3}}""",
            """{"op":"steps","steps":[{"op":"dig"}]}""" })
        {
            var result = await client.CallAsync(JsonNode.Parse(request)!.AsObject(), Wait, ct);
            Assert.Equal(enabled, GameClient.IsOk(result));
            if (!enabled)
                Assert.Equal("unsupported", (string?)result["code"]);
        }
        Assert.Equal(enabled ? 3 : 0, actions);
    }

    [Theory]
    [InlineData("input", null)]
    [InlineData("input", "timeout")]
    [InlineData("input", "busy")]
    [InlineData("input", "not_in_level")]
    [InlineData("dig", null)]
    [InlineData("dig", "refused")]
    [InlineData("dig", "timeout")]
    [InlineData("dig", "busy")]
    [InlineData("dig", "not_in_level")]
    public async Task ProxyForwardsSemanticActionsAndKeepsNativeResultsInSteps(string op, string? code)
    {
        var ct = TestContext.Current.CancellationToken;
        var request = JsonNode.Parse(op == "dig" ? """{"op":"dig","block":{"x":2,"y":65,"z":-4}}""" : """
            {"op":"input","move":{"z":1},"sprint":true,"until":{"distance":2,"position":{"x":3,"z":4,"within":0.2},"ticks":50}}
            """)!.AsObject();
        request["timeoutMs"] = 45000;
        var reply = JsonNode.Parse(op == "dig" ? """{"broken":true,"block":{"x":2,"y":65,"z":-4},"ticks":5}""" : """
            {"reached":true,"moved":2.1,"ticks":10,"position":{"x":3,"y":70,"z":4}}
            """)!.AsObject();
        if (code == "refused")
            reply = JsonNode.Parse("""{"target":{"x":1,"y":65,"z":-4}}""")!.AsObject();
        else if (code != null)
            reply[op == "dig" ? "broken" : "reached"] = false;
        reply["ok"] = code == null;
        if (code != null)
        {
            reply["code"] = code;
            reply["error"] = "native failure";
        }
        JsonObject? sent = null;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] == "ping")
                return SemanticPing();
            sent = req;
            return reply.DeepClone().AsObject();
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var result = await client.CallAsync(request.DeepClone().AsObject(), Wait, ct);
        result.Remove("id");
        Assert.True(JsonNode.DeepEquals(reply, result));
        Assert.NotNull(sent);
        Assert.InRange((int)sent["timeoutMs"]!, 30000, 45000);
        sent.Remove("id");
        sent["timeoutMs"] = 45000;
        Assert.True(JsonNode.DeepEquals(request, sent));
        var batch = await client.CallAsync(new JsonObject { ["op"] = "steps", ["steps"] = new JsonArray(request) }, Wait, ct);
        Assert.Equal(code, (string?)batch["code"]);
        if (code != null)
            Assert.Equal(0, (int?)batch["failedStep"]);
        reply.Remove("position");
        Assert.True(JsonNode.DeepEquals(reply, batch["results"]?[0]));
    }

    private static JsonObject SemanticPing() => new()
    {
        ["ok"] = true, ["features"] = new JsonObject { ["dig"] = true, ["inputUntil"] = true },
    };

    [Theory]
    [InlineData("dig")]
    [InlineData("input")]
    public async Task ProxyRejectsLateOrUnconfirmedSemanticSuccess(string op)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new OffsetClock();
        int forwarded = 0;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] == "ping")
                return SemanticPing();
            if ((string?)req["op"] == "flush")
                clock.Advance(57000);
            else if ((int?)req["timeoutMs"] <= 3000)
            {
                forwarded = (int)req["timeoutMs"]!;
                clock.Advance(3500);
                return new JsonObject { ["ok"] = true, ["broken"] = true, ["reached"] = true };
            }
            return new JsonObject { ["ok"] = true };
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient(), clock);
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var request = new JsonObject { ["op"] = op };
        if (op == "input")
            request["until"] = new JsonObject { ["ticks"] = 1 };
        Assert.Equal("unavailable", (string?)(await client.CallAsync(request, Wait, ct))["code"]);
        var result = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps", ["steps"] = new JsonArray(new JsonObject { ["op"] = "flush" }, request),
        }, Wait, ct);
        Assert.InRange(forwarded, 1, 3000);
        Assert.Equal("timeout", (string?)result["code"]);
        Assert.Equal(1, (int?)result["failedStep"]);
    }

    [Theory]
    [InlineData("dig", "caller")]
    [InlineData("input", "caller")]
    [InlineData("dig", "upstream")]
    [InlineData("input", "upstream")]
    [InlineData("dig", "timeout")]
    [InlineData("input", "timeout")]
    public async Task ProxyCancelsOnlyTheHeldActionOnDisconnectOrTimeout(string op, string cause)
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] == "ping")
                return SemanticPing();
            started.TrySetResult();
            return null;
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var request = new JsonObject { ["op"] = op };
        if (op == "input")
            request["until"] = new JsonObject { ["distance"] = 40 };
        if (cause == "timeout")
            request["timeoutMs"] = 1000;
        var pending = client.CallAsync(request, Wait, ct);
        await started.Task.WaitAsync(Wait, ct);
        if (cause == "upstream")
        {
            await upstream.CloseAllAsync();
            var result = await pending;
            Assert.False(GameClient.IsOk(result));
            Assert.Equal("upstream_unavailable", (string?)result["code"]);
            return;
        }
        int Connected() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
            .Count(c => c.LocalEndPoint.Port == upstream.Port && c.State == TcpState.Established);
        if (cause == "timeout")
            Assert.Equal("timeout", (string?)(await pending)["code"]);
        else
        {
            Assert.Equal(2, Connected());
            await client.CloseAsync();
            Assert.Equal("closed", (await Assert.ThrowsAsync<GameClientException>(() => pending)).Code);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Wait);
        while (Connected() != 1)
            await Task.Delay(10, limit.Token);
        Assert.True(server.UpstreamConnected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProxyWaitUsesOneWorldClockForAbsoluteAndRelativeTicks(bool levelTick)
    {
        var ct = TestContext.Current.CancellationToken;
        int reads = 0;
        const ulong start = 4_294_967_296;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "world")
                return new JsonObject { ["ok"] = true };
            int i = Interlocked.Increment(ref reads);
            var world = new JsonObject
            {
                ["ok"] = true, ["screen"] = "hud_screen", ["inGame"] = true, ["localPlayer"] = i > 1,
                ["ticks"] = levelTick ? 9999999999UL : start + (ulong)i,
            };
            if (levelTick)
                world["levelTick"] = start + (ulong)i;
            return world;
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Task<JsonObject> Until(JsonObject until) => client.CallAsync(new JsonObject { ["op"] = "wait", ["until"] = until }, Wait, ct);
        var loading = await Until(new JsonObject { ["inLevel"] = false });
        Assert.False((bool?)loading["inLevel"]);
        var absolute = await Until(new JsonObject { ["tick"] = start + 3, ["inLevel"] = true, ["screen"] = "hud_screen" });
        Assert.True(GameClient.IsOk(absolute));
        Assert.Equal(start + 3, (ulong?)absolute["tick"]);
        Assert.Equal("hud_screen", (string?)absolute["topScreen"]);
        Assert.True((bool?)absolute["inLevel"]);
        var relative = await Until(new JsonObject { ["ticks"] = 2 });
        Assert.True(GameClient.IsOk(relative));
        Assert.Equal(start + 6, (ulong?)relative["tick"]);
        Assert.Equal(6, reads);
        foreach (string invalid in new[] { "{\"tick\":1,\"ticks\":2}", "{\"ticks\":-1}", "{\"tick\":1.5}", "{\"inLevel\":1}" })
            Assert.Equal("bad_args", (string?)(await Until(JsonNode.Parse(invalid)!.AsObject()))["code"]);
    }

    [Fact]
    public async Task ProxyRelativeTicksRestartWhenTheNativeCounterChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        int reads = 0;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "world")
                return new JsonObject { ["ok"] = true };
            int i = Interlocked.Increment(ref reads);
            var world = new JsonObject { ["ok"] = true, ["ticks"] = 1000 + i };
            if (i == 1)
                world["levelTick"] = 0;
            if (i == 2)
                world["levelTick"] = null;
            return world;
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var result = await client.CallAsync(new JsonObject
        {
            ["op"] = "wait", ["until"] = new JsonObject { ["ticks"] = 1 },
        }, Wait, ct);
        Assert.True(GameClient.IsOk(result));
        Assert.Equal(1004, (int?)result["tick"]);
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task ProxyPingCombinesNativeFlagsAndProxyFeatures()
    {
        var ct = TestContext.Current.CancellationToken;
        bool useArray = false;
        await using var upstream = new FakeGameServer(_ => new JsonObject
        {
            ["ok"] = true,
            ["features"] = useArray ? new JsonArray("canWorld", "levelTick", "steps", "extras") :
                new JsonObject { ["canWorld"] = true, ["levelTick"] = true, ["dimension"] = false },
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient());
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        foreach (bool asArray in new[] { false, true })
        {
            useArray = asArray;
            var result = await client.CallAsync("ping", Wait, ct);
            var features = Assert.IsType<JsonArray>(result["features"]).Select(n => (string?)n).ToArray();
            foreach (var name in new[] { "canWorld", "levelTick", "steps", "wait", "uiSince", "uiFind", "worldFields" })
                Assert.Single(features, f => f == name);
            Assert.DoesNotContain("dimension", features);
            if (asArray)
                Assert.Contains("extras", features);
            else
                Assert.False((bool?)result["nativeFeatures"]?["dimension"]);
        }
    }

    [Fact]
    public async Task ProxyWaitRejectsLateSuccessAndBoundsBlockingUiReads()
    {
        var ct = TestContext.Current.CancellationToken;
        using var release = new ManualResetEventSlim();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adb = new MockAdbClient
        {
            CustomShell = cmd =>
            {
                if (!cmd.StartsWith("uiautomator dump", StringComparison.Ordinal))
                    return null;
                release.Wait(Wait, ct);
                finished.TrySetResult();
                return (0, "<hierarchy/>", "");
            },
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions { Serial = "emulator-5554", RunDir = _dir, Adb = adb });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Task<JsonObject> Until(JsonObject until, int timeout) => client.CallAsync(new JsonObject
        {
            ["op"] = "wait", ["until"] = until, ["timeoutMs"] = timeout,
        }, TimeSpan.FromSeconds(2), ct);
        var adbFeatures = Assert.IsType<JsonArray>((await client.CallAsync("ping", Wait, ct))["features"]);
        Assert.DoesNotContain(adbFeatures, name => (string?)name == "worldFields");
        Assert.Contains(adbFeatures, name => (string?)name == "uiSince");
        Assert.Equal("ERR_HYBRID_REQUIRED", (string?)(await Until(new JsonObject { ["tick"] = 1 }, 500))["code"]);
        Assert.Equal("timeout", (string?)(await Until(new JsonObject { ["ms"] = 0 }, 0))["code"]);
        Assert.Equal("timeout", (string?)(await Until(new JsonObject { ["ms"] = 35 }, 25))["code"]);
        try
        {
            var late = await Until(new JsonObject { ["ui"] = new JsonObject { ["find"] = "gone", ["present"] = false } }, 200);
            Assert.Equal("timeout", (string?)late["code"]);
            Assert.IsType<JsonObject>(late["last"]);
            Assert.False(finished.Task.IsCompleted);
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(Wait, ct);
    }

    private sealed class OffsetClock : TimeProvider
    {
        private long _offset;
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _offset);
        public void Advance(int ms) => Interlocked.Add(ref _offset, ms * TimestampFrequency / 1000);
    }

    [Fact]
    public async Task ProxyWaitDiscardsLateWorldReadAndKeepsLastTimelyTick()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new OffsetClock();
        int reads = 0, remainingMs = -1;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "world")
                return new JsonObject { ["ok"] = true };
            int tick = Interlocked.Increment(ref reads);
            if (tick == 2)
            {
                remainingMs = (int?)req["timeoutMs"] ?? -1;
                clock.Advance(1000);
            }
            return new JsonObject { ["ok"] = true, ["levelTick"] = tick, ["ticks"] = 1000 };
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient(), clock);
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var result = await client.CallAsync(new JsonObject
        {
            ["op"] = "wait", ["until"] = new JsonObject { ["tick"] = 2 }, ["timeoutMs"] = 1000,
        }, Wait, ct);
        Assert.Equal("timeout", (string?)result["code"]);
        Assert.Equal(1, (int?)result["last"]?["tick"]);
        Assert.InRange(remainingMs, 1, 950);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData("delay")]
    [InlineData("wait")]
    [InlineData("slot")]
    [InlineData("observe")]
    public async Task ProxyStepsSharesSixtySecondsAcrossAllWork(string phase)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new OffsetClock();
        int operations = 0, forwardedMs = -1;
        await using var upstream = new FakeGameServer(req =>
        {
            string? op = (string?)req["op"];
            if (op == "flush")
                clock.Advance(59600);
            if (op is "slot" or "world")
            {
                Interlocked.Increment(ref operations);
                forwardedMs = (int?)req["timeoutMs"] ?? -1;
                if (op == "slot")
                    return null;
                clock.Advance(500);
            }
            return new JsonObject { ["ok"] = true };
        });
        await using var server = JsonUiProxy(upstream, new MockAdbClient(), clock);
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var steps = new JsonArray(new JsonObject { ["op"] = "flush" });
        if (phase != "observe")
            steps.Add(phase == "wait"
                ? new JsonObject { ["op"] = "wait", ["until"] = new JsonObject { ["ms"] = 5000 }, ["timeoutMs"] = 60000 }
                : new JsonObject { ["op"] = "slot", ["slot"] = 4, ["timeoutMs"] = 60000 });
        var result = await client.CallAsync(new JsonObject
        {
            ["op"] = "steps", ["steps"] = steps, ["delayMs"] = phase == "delay" ? 2000 : 0,
            ["observe"] = new JsonObject { ["world"] = new JsonObject() },
        }, TimeSpan.FromSeconds(2), ct);
        Assert.Equal("timeout", (string?)result["code"]);
        Assert.Equal(phase is "delay" or "observe" ? 1 : 2, (int?)result["executed"]);
        Assert.InRange((long)result["ms"]!, 59990, 61500);
        if (phase != "observe")
            Assert.Equal(1, (int?)result["failedStep"]);
        Assert.Equal(phase is "slot" or "observe" ? 1 : 0, operations);
        if (operations != 0)
            Assert.InRange(forwardedMs, 1, 400);
        if (phase == "observe")
            Assert.Equal("timeout", (string?)result["observation"]?["world"]?["code"]);
    }

    [Fact]
    public void AndroidVmStartOptionsDefaultsGpuModeToHost()
    {
        var opts = new AndroidVmStartOptions("mc-test");
        Assert.Equal("host", opts.GpuMode);
    }

    [Fact]
    public void AndroidVmCreateOptionsEmpiricalDefaults()
    {
        var opts = new AndroidVmCreateOptions("mc-test");
        Assert.Equal(3072, opts.RamMb);
        Assert.Equal(3, opts.Cores);
        Assert.Equal(8192, opts.DiskMb);
        Assert.True(opts.PlayStore);
    }

    [Fact]
    public void AndroidVmManagerUpdateAvdConfigUpdatesKeysPreservingOthers()
    {
        string avdHome = Path.Combine(_dir, "avd-cfg");
        string avdDir = Path.Combine(avdHome, "mc-cfg.avd");
        Directory.CreateDirectory(avdDir);

        string iniPath = Path.Combine(avdHome, "mc-cfg.ini");
        File.WriteAllText(iniPath, $"avd.ini.encoding=UTF-8\npath={avdDir}\ntarget=android-35\n");

        string configPath = Path.Combine(avdDir, "config.ini");
        File.WriteAllText(configPath, """
            # user comment
            ; semicolon comment
            AvdId=mc-cfg
            hw.cpu.ncore=2
            hw.ramSize=2048
            hw.lcd.width=800
            hw.lcd.height=600
            hw.gpu.mode=swiftshader_indirect
            custom.unrelated.key=keep-me
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");

        var adb = new MockAdbClient { Devices = [] };
        var mgr = new AndroidVmManager(adb, avdHome: avdHome);

        var updated = mgr.UpdateAvdConfig(
            "mc-cfg",
            ramMb: 4096,
            cores: 4,
            width: 1280,
            height: 720,
            gpuMode: "host");

        Assert.Equal("mc-cfg", updated.Name);
        Assert.Equal(4096, updated.RamMb);
        Assert.Equal(4, updated.Cores);
        Assert.Equal(1280, updated.Width);
        Assert.Equal(720, updated.Height);
        Assert.Equal("host", updated.GpuMode);

        string cfgText = File.ReadAllText(configPath);
        Assert.Contains("# user comment", cfgText);
        Assert.Contains("; semicolon comment", cfgText);
        Assert.Contains("AvdId=mc-cfg", cfgText);
        Assert.Contains("custom.unrelated.key=keep-me", cfgText);

        var parsed = AndroidVmManager.ParseIniFile(configPath);
        Assert.Equal("4096", parsed["hw.ramSize"]);
        Assert.Equal("4", parsed["hw.cpu.ncore"]);
        Assert.Equal("1280", parsed["hw.lcd.width"]);
        Assert.Equal("720", parsed["hw.lcd.height"]);
        Assert.Equal("host", parsed["hw.gpu.mode"]);
        Assert.Equal("keep-me", parsed["custom.unrelated.key"]);

        // Rejects running AVD with CliError Conflict.
        adb.Devices = [new AdbDevice("emulator-5554", "device", "Pixel", "sdk", "emu")];
        adb.Props["ro.boot.qemu.avd_name"] = "mc-cfg";
        var conflict = Assert.Throws<CliError>(() => mgr.UpdateAvdConfig("mc-cfg", ramMb: 3072));
        Assert.Equal(ExitCode.Conflict, conflict.Exit);
        Assert.Equal("ERR_AVD_RUNNING", conflict.Code);
    }

    [Fact]
    public void AndroidVmStartOptionsSupportsRuntimeMemoryAndCoresOverrides()
    {
        var defaults = new AndroidVmStartOptions("mc-test");
        Assert.Equal(0, defaults.MemoryMb);
        Assert.Equal(0, defaults.Cores);
        Assert.True(defaults.Headless);
        Assert.False(defaults.ShowWindow);

        List<string> defaultArgs = AndroidVmManager.BuildEmulatorArgs("mc-test", 5554, defaults);
        Assert.DoesNotContain("-memory", defaultArgs);
        Assert.DoesNotContain("-cores", defaultArgs);
        Assert.Contains("-no-window", defaultArgs);

        List<string> headlessArgs = AndroidVmManager.BuildEmulatorArgs("mc-test", 5554, new AndroidVmStartOptions("mc-test", Headless: true));
        Assert.Contains("-no-window", headlessArgs);
        var auth = defaults with { Headless = false, ShowWindow = true };
        Assert.DoesNotContain("-no-window", AndroidVmManager.BuildEmulatorArgs("mc-test", 5554, auth));

        var withOverrides = new AndroidVmStartOptions("mc-test", MemoryMb: 4096, Cores: 4);
        List<string> overrideArgs = AndroidVmManager.BuildEmulatorArgs("mc-test", 5554, withOverrides);
        int memIdx = overrideArgs.IndexOf("-memory");
        Assert.True(memIdx >= 0 && memIdx + 1 < overrideArgs.Count);
        Assert.Equal("4096", overrideArgs[memIdx + 1]);

        int coresIdx = overrideArgs.IndexOf("-cores");
        Assert.True(coresIdx >= 0 && coresIdx + 1 < overrideArgs.Count);
        Assert.Equal("4", overrideArgs[coresIdx + 1]);

        Assert.Throws<CliError>(() => AndroidVmManager.BuildEmulatorArgs(
            "mc-test", 5554, new AndroidVmStartOptions("mc-test", MemoryMb: 512)));
        Assert.Throws<CliError>(() => AndroidVmManager.BuildEmulatorArgs(
            "mc-test", 5554, new AndroidVmStartOptions("mc-test", Cores: 32)));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("--auto-discover=false", null, false)]
    [InlineData(null, 12345, false)]
    [InlineData("--auto-discover", 12345, true)]
    [InlineData("--auto-discover=true", 12345, true)]
    public void AndroidSessionDiscoveryAndProxyArguments(string? flag, int? remotePort, bool expected)
    {
        static (int? RemotePort, bool AutoDiscover) Parse(string verb, List<string> options)
        {
            var (command, _) = Registry.Find(["android", verb]);
            Assert.NotNull(command);
            var (args, flags) = Dispatcher.Parse(command, options);
            var ctx = new Ctx(command, args, flags, true, false, false, TextWriter.Null, TextWriter.Null);
            return AndroidCommands.ResolveDiscovery(ctx);
        }

        List<string> options = flag is null ? [] : [flag];
        if (remotePort.HasValue)
            options.Add($"--remote-port={remotePort}");
        Assert.Equal((remotePort, expected), Parse("proxy", options));
        foreach (string verb in new[] { "launch", "attach" })
        {
            var parent = Parse(verb, options);
            Assert.Equal((remotePort, expected), parent);
            var child = AndroidCommands.BuildProxyChildArgs("test-device", "device", "", parent.AutoDiscover,
                parent.RemotePort, null, false, null, "");
            Assert.Contains(expected ? "--auto-discover" : "--auto-discover=false", child);
            Assert.Equal(parent, Parse("proxy", child[2..]));
        }
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("--no-manager", false, true)]
    [InlineData("--headless", true, true)]
    public void AndroidLaunchManagerVisibilityAndProxyArguments(string? flag, bool hidden, bool skipStartup)
    {
        var (launch, _) = Registry.Find(["android", "launch"]);
        Assert.NotNull(launch);
        var (args, flags) = Dispatcher.Parse(launch, flag is null ? [] : [flag]);
        var ctx = new Ctx(launch, args, flags, true, false, false, TextWriter.Null, TextWriter.Null);
        var mode = AndroidCommands.ResolveManagerMode(ctx);
        Assert.Equal((hidden, skipStartup), mode);

        var child = AndroidCommands.BuildProxyChildArgs("emulator-5554", "vm", "mc-test", false,
            null, null, false, null, "", hideFromManager: mode.HideFromManager);
        var (proxy, _) = Registry.Find(["android", "proxy"]);
        Assert.NotNull(proxy);
        var (_, proxyFlags) = Dispatcher.Parse(proxy, child[2..]);
        Assert.Equal(hidden, proxyFlags.ContainsKey("hide-from-manager"));
    }

    [Fact]
    public void AndroidVmLaunchRejectsWindowedReuseAndRequiresExplicitSignIn()
    {
        var adb = new MockAdbClient();
        var gui = new MockEmulatorWindowController(123);
        var conflict = Assert.Throws<CliError>(() => AndroidCommands.CheckVmForLaunch(adb, "emulator-5554", "mc-test", gui));
        Assert.Equal("ERR_AVD_WINDOWED", conflict.Code);
        Assert.Empty(gui.Cloaked);
        Assert.Empty(gui.Revealed);

        var headless = new MockEmulatorWindowController(0);
        var auth = Assert.Throws<CliError>(() => AndroidCommands.CheckVmForLaunch(adb, "emulator-5554", "mc-test", headless));
        Assert.Equal("ERR_GOOGLE_AUTH_HEADLESS", auth.Code);
        Assert.Contains("android vm auth mc-test --auto-window", auth.Hint);
        Assert.Empty(adb.KilledEmulators);
        Assert.Empty(adb.StartedApps);
        Assert.DoesNotContain(adb.ShellCommands, cmd => cmd.StartsWith("monkey ") || cmd.StartsWith("am start "));
    }

    [Fact]
    public async Task ProxyServerAppliesInitialRenderDistanceOnUpstreamConnect()
    {
        var ct = TestContext.Current.CancellationToken;
        int settingsCount = 0;
        var settingsTcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var upstream = new FakeGameServer(req =>
        {
            string op = (string?)req["op"] ?? "";
            if (op == "settings")
            {
                Interlocked.Increment(ref settingsCount);
                settingsTcs.TrySetResult((JsonObject)req.DeepClone());
                return new JsonObject { ["ok"] = true, ["renderDistance"] = req["renderDistance"]?.DeepClone() };
            }
            if (op == "ping")
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["protocol"] = 2,
                    ["kind"] = "client",
                    ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
                };
            }
            if (op == "close")
                return new JsonObject { ["ok"] = true };
            return new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" };
        });

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            InitialRenderDistance = 6,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);

        JsonObject settingsReq = await settingsTcs.Task.WaitAsync(Wait, ct);
        Assert.Equal("settings", (string?)settingsReq["op"]);
        Assert.Equal(6, (int?)settingsReq["renderDistance"]);

        // Subsequent calls on the same upstream session must not re-send initial renderDistance.
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal(1, Volatile.Read(ref settingsCount));
    }

    private static string CreateTestZip(string zipPath, params (string EntryName, byte[] Content)[] entries)
    {
        string? parent = Path.GetDirectoryName(zipPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        using (var fs = File.Create(zipPath))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = archive.CreateEntry(entryName);
                using var s = entry.Open();
                s.Write(content, 0, content.Length);
            }
        }
        return Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant();
    }

    [Fact]
    public void AndroidSdkInstallerParseToolPackageXmlSelectsWindowsX64Stable()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <sdk:sdk-repository xmlns:sdk="http://schemas.android.com/sdk/android/repo/repository2/03"
                                xmlns:common="http://schemas.android.com/repository/android/common/02"
                                xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <channel id="channel-0">stable</channel>
              <channel id="channel-3">canary</channel>
              <remotePackage path="platform-tools">
                <type-details xsi:type="common:genericDetailsType"/>
                <revision><major>35</major><minor>0</minor><micro>2</micro></revision>
                <display-name>Android SDK Platform-Tools</display-name>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>11111</size>
                      <checksum type="sha1">1111111111111111111111111111111111111111</checksum>
                      <url>platform-tools_r35.0.2-linux.zip</url>
                    </complete>
                    <host-os>linux</host-os>
                  </archive>
                  <archive>
                    <complete>
                      <size>12345</size>
                      <checksum type="sha1">aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</checksum>
                      <url>platform-tools_r35.0.2-win.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="emulator">
                <type-details xsi:type="common:genericDetailsType"/>
                <revision><major>36</major><minor>0</minor><micro>0</micro></revision>
                <display-name>Android Emulator Canary</display-name>
                <channelRef ref="channel-3"/>
                <archives>
                  <archive>
                    <complete>
                      <size>999999</size>
                      <checksum type="sha1">9999999999999999999999999999999999999999</checksum>
                      <url>emulator-windows_x64-canary.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                    <host-arch>x64</host-arch>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="emulator">
                <type-details xsi:type="common:genericDetailsType"/>
                <revision><major>35</major><minor>3</minor><micro>11</micro></revision>
                <display-name>Android Emulator</display-name>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>555555</size>
                      <checksum type="sha1">5555555555555555555555555555555555555555</checksum>
                      <url>emulator-linux_x64-12836668.zip</url>
                    </complete>
                    <host-os>linux</host-os>
                    <host-arch>x64</host-arch>
                  </archive>
                  <archive>
                    <complete>
                      <size>777777</size>
                      <checksum type="sha1">7777777777777777777777777777777777777777</checksum>
                      <url>emulator-windows_aarch64-12836668.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                    <host-arch>aarch64</host-arch>
                  </archive>
                  <archive>
                    <complete>
                      <size>987654</size>
                      <checksum type="sha1">bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb</checksum>
                      <url>emulator-windows_x64-12836668.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                    <host-arch>x64</host-arch>
                  </archive>
                </archives>
              </remotePackage>
            </sdk:sdk-repository>
            """;

        var pt = AndroidSdkInstaller.ParseToolPackageXml(xml, "platform-tools", requireX64: false);
        Assert.NotNull(pt);
        Assert.Equal("platform-tools", pt.PackagePath);
        Assert.Equal(AndroidSdkInstaller.DefaultRepoBaseUrl + "platform-tools_r35.0.2-win.zip", pt.DownloadUrl);
        Assert.Equal(12345, pt.SizeBytes);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", pt.Sha1Hex);

        var emu = AndroidSdkInstaller.ParseToolPackageXml(xml, "emulator", requireX64: true);
        Assert.NotNull(emu);
        Assert.Equal("emulator", emu.PackagePath);
        Assert.Equal(AndroidSdkInstaller.DefaultRepoBaseUrl + "emulator-windows_x64-12836668.zip", emu.DownloadUrl);
        Assert.Equal(987654, emu.SizeBytes);
        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", emu.Sha1Hex);
    }

    [Fact]
    public void AndroidSdkInstallerParseSystemImageXmlSkipsCanaryAndPs16k()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <sys-img:sdk-sys-img xmlns:sys-img="http://schemas.android.com/sdk/android/repo/sys-img2/03"
                                 xmlns:common="http://schemas.android.com/repository/android/common/02"
                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <channel id="channel-0">stable</channel>
              <channel id="channel-3">canary</channel>
              <remotePackage path="system-images;android-CANARY;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>37</api-level>
                  <codename>CANARY</codename>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>1</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>1000</size>
                      <checksum type="sha1">1010101010101010101010101010101010101010</checksum>
                      <url>x86_64-canary.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-36;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>36</api-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>2</major></revision>
                <channelRef ref="channel-3"/>
                <archives>
                  <archive>
                    <complete>
                      <size>2000</size>
                      <checksum type="sha1">2020202020202020202020202020202020202020</checksum>
                      <url>x86_64-36_canary.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-37;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>37</api-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>1</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>3000</size>
                      <checksum type="sha1">3030303030303030303030303030303030303030</checksum>
                      <url>x86_64-37_r01.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-34-ext10;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>34</api-level>
                  <extension-level>10</extension-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>1</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>4000</size>
                      <checksum type="sha1">4040404040404040404040404040404040404040</checksum>
                      <url>x86_64-34-ext10.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-35;google_apis_ps16k;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>35</api-level>
                  <tag><id>google_apis_ps16k</id><display>Google APIs (16 KB Page Size)</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>9</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>5000</size>
                      <checksum type="sha1">5050505050505050505050505050505050505050</checksum>
                      <url>x86_64-35_ps16k.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-36;google_apis;arm64-v8a">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>36</api-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>arm64-v8a</abi>
                </type-details>
                <revision><major>1</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>5500</size>
                      <checksum type="sha1">5555555555555555555555555555555555555555</checksum>
                      <url>arm64-36_r01.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-34;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>34</api-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>14</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>400000</size>
                      <checksum type="sha1">dddddddddddddddddddddddddddddddddddddddd</checksum>
                      <url>x86_64-34_r14.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-35;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>35</api-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>9</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>500000</size>
                      <checksum type="sha1">cccccccccccccccccccccccccccccccccccccccc</checksum>
                      <url>x86_64-35_r09.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="system-images;android-35;google_apis_playstore;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>35</api-level>
                  <tag><id>google_apis_playstore</id><display>Google Play</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>5</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>600000</size>
                      <checksum type="sha1">eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee</checksum>
                      <url>x86_64-35_play_r05.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
            </sys-img:sdk-sys-img>
            """;

        // Default (preferredApiLevel = 0): selects highest stable x86_64 <= 36 (API 35), skipping CANARY, canary-channel 36, >36, ext10, and ps16k.
        var latest = AndroidSdkInstaller.ParseSystemImageXml(xml, "google_apis", preferredApiLevel: 0);
        Assert.NotNull(latest);
        Assert.Equal("system-images;android-35;google_apis;x86_64", latest.PackagePath);
        Assert.Equal(35, latest.ApiLevel);
        Assert.Equal("google_apis", latest.Tag);
        Assert.Equal("x86_64", latest.Abi);
        Assert.Equal(AndroidSdkInstaller.DefaultRepoBaseUrl + "x86_64-35_r09.zip", latest.DownloadUrl);
        Assert.Equal("cccccccccccccccccccccccccccccccccccccccc", latest.Sha1Hex);

        // Explicit preferredApiLevel = 34 selects android-34 (ignoring android-34-ext10).
        var api34 = AndroidSdkInstaller.ParseSystemImageXml(xml, "google_apis", preferredApiLevel: 34);
        Assert.NotNull(api34);
        Assert.Equal("system-images;android-34;google_apis;x86_64", api34.PackagePath);
        Assert.Equal(34, api34.ApiLevel);
        Assert.Equal(AndroidSdkInstaller.DefaultRepoBaseUrl + "x86_64-34_r14.zip", api34.DownloadUrl);

        // Play Store tag selects google_apis_playstore.
        var play = AndroidSdkInstaller.ParseSystemImageXml(xml, "google_apis_playstore", preferredApiLevel: 35);
        Assert.NotNull(play);
        Assert.Equal("system-images;android-35;google_apis_playstore;x86_64", play.PackagePath);
        Assert.Equal("google_apis_playstore", play.Tag);

        // ps16k is never selected even if requested explicitly, or returns null when absent.
        Assert.Null(AndroidSdkInstaller.ParseSystemImageXml(xml, "google_apis_ps16k", preferredApiLevel: 35));
    }

    [Fact]
    public void AndroidSdkInstallerEnsureAdbDownloadsExtractsAndCachesOffline()
    {
        string stagingZip = Path.Combine(_dir, "staging", "platform-tools-latest-windows.zip");
        byte[] fakeAdbBytes = Encoding.UTF8.GetBytes("FAKE-ADB-EXE-BYTES");
        CreateTestZip(stagingZip, ("platform-tools/adb.exe", fakeAdbBytes));

        string sdkRoot = Path.Combine(_dir, "sdk-ensure-adb");
        int downloads = 0;
        void FakeDownload(string url, string destPath)
        {
            downloads++;
            Assert.Equal(AndroidSdkInstaller.DefaultPlatformToolsUrl, url);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(stagingZip, destPath, overwrite: true);
        }

        string adb1 = AndroidSdkInstaller.EnsureAdb(sdkRoot: sdkRoot, downloadFile: FakeDownload);
        Assert.Equal(1, downloads);
        Assert.Equal(Path.GetFullPath(Path.Combine(sdkRoot, "platform-tools", "adb.exe")), Path.GetFullPath(adb1));
        Assert.True(File.Exists(adb1));
        Assert.Equal(fakeAdbBytes, File.ReadAllBytes(adb1));

        // Second call returns cached adb.exe with 0 downloads.
        string adb2 = AndroidSdkInstaller.EnsureAdb(sdkRoot: sdkRoot, downloadFile: FakeDownload);
        Assert.Equal(1, downloads);
        Assert.Equal(Path.GetFullPath(adb1), Path.GetFullPath(adb2));
    }

    [Fact]
    public void AndroidSdkInstallerSetupVmEnvironmentInstallsVerifiesSha1AndSkipsOnSecondRun()
    {
        string stagingDir = Path.Combine(_dir, "vm-setup-staging");
        string ptZip = Path.Combine(stagingDir, "platform-tools_r35.0.2-win.zip");
        string emuZip = Path.Combine(stagingDir, "emulator-windows_x64-12836668.zip");
        string imgZip = Path.Combine(stagingDir, "x86_64-35_r09.zip");

        byte[] adbBytes = Encoding.UTF8.GetBytes("FAKE-ADB");
        byte[] emuBytes = Encoding.UTF8.GetBytes("FAKE-EMULATOR");
        byte[] sysImgBytes = Encoding.UTF8.GetBytes("FAKE-SYSTEM-IMG");
        byte[] propsBytes = Encoding.UTF8.GetBytes("AndroidVersion.ApiLevel=35\nSystemImage.Abi=x86_64\n");

        string ptSha1 = CreateTestZip(ptZip, ("platform-tools/adb.exe", adbBytes));
        string emuSha1 = CreateTestZip(emuZip, ("emulator/emulator.exe", emuBytes));
        string imgSha1 = CreateTestZip(
            imgZip,
            ("x86_64/system.img", sysImgBytes),
            ("x86_64/source.properties", propsBytes));

        long ptSize = new FileInfo(ptZip).Length;
        long emuSize = new FileInfo(emuZip).Length;
        long imgSize = new FileInfo(imgZip).Length;

        string BuildRepoXml(string platformToolsChecksum) => $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <sdk:sdk-repository xmlns:sdk="http://schemas.android.com/sdk/android/repo/repository2/03"
                                xmlns:common="http://schemas.android.com/repository/android/common/02"
                                xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <channel id="channel-0">stable</channel>
              <remotePackage path="platform-tools">
                <type-details xsi:type="common:genericDetailsType"/>
                <revision><major>35</major><minor>0</minor><micro>2</micro></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>{ptSize}</size>
                      <checksum type="sha1">{platformToolsChecksum}</checksum>
                      <url>platform-tools_r35.0.2-win.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                  </archive>
                </archives>
              </remotePackage>
              <remotePackage path="emulator">
                <type-details xsi:type="common:genericDetailsType"/>
                <revision><major>35</major><minor>3</minor><micro>11</micro></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>{emuSize}</size>
                      <checksum type="sha1">{emuSha1}</checksum>
                      <url>emulator-windows_x64-12836668.zip</url>
                    </complete>
                    <host-os>windows</host-os>
                    <host-arch>x64</host-arch>
                  </archive>
                </archives>
              </remotePackage>
            </sdk:sdk-repository>
            """;

        string sysImgXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <sys-img:sdk-sys-img xmlns:sys-img="http://schemas.android.com/sdk/android/repo/sys-img2/03"
                                 xmlns:common="http://schemas.android.com/repository/android/common/02"
                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <channel id="channel-0">stable</channel>
              <remotePackage path="system-images;android-35;google_apis;x86_64">
                <type-details xsi:type="sys-img:sysImgDetailsType">
                  <api-level>35</api-level>
                  <tag><id>google_apis</id><display>Google APIs</display></tag>
                  <abi>x86_64</abi>
                </type-details>
                <revision><major>9</major></revision>
                <channelRef ref="channel-0"/>
                <archives>
                  <archive>
                    <complete>
                      <size>{imgSize}</size>
                      <checksum type="sha1">{imgSha1}</checksum>
                      <url>x86_64-35_r09.zip</url>
                    </complete>
                  </archive>
                </archives>
              </remotePackage>
            </sys-img:sdk-sys-img>
            """;

        string repoXml = BuildRepoXml(ptSha1);
        int downloadCount = 0;

        string FakeFetchText(string url) =>
            url.Contains("sys-img", StringComparison.OrdinalIgnoreCase) ? sysImgXml : repoXml;

        void FakeDownload(string url, string destPath)
        {
            downloadCount++;
            string fileName = Path.GetFileName(new Uri(url).AbsolutePath);
            string src = Path.Combine(stagingDir, fileName);
            Assert.True(File.Exists(src), $"unexpected download url '{url}'");
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(src, destPath, overwrite: true);
        }

        string sdkRoot = Path.Combine(_dir, "sdk-vm-setup");
        var first = AndroidSdkInstaller.SetupVmEnvironment(
            new AndroidVmSetupOptions(SdkRoot: sdkRoot, PlayStore: false),
            fetchText: FakeFetchText,
            downloadFile: FakeDownload);

        Assert.Equal(Path.GetFullPath(sdkRoot), Path.GetFullPath(first.SdkRoot));
        Assert.Equal(3, downloadCount);
        Assert.Equal(3, first.InstalledComponents.Count);
        Assert.Empty(first.SkippedComponents);
        Assert.True(File.Exists(first.AdbPath));
        Assert.True(File.Exists(first.EmulatorPath));
        Assert.Equal(adbBytes, File.ReadAllBytes(first.AdbPath));
        Assert.Equal(emuBytes, File.ReadAllBytes(first.EmulatorPath));
        Assert.Equal(35, first.SystemImageApi);
        Assert.Equal("google_apis", first.SystemImageTag);
        Assert.False(string.IsNullOrWhiteSpace(first.SystemImagePath));

        var scannedImages = AndroidVmManager.ScanSystemImages(sdkRoot);
        var scanned = Assert.Single(scannedImages);
        Assert.Equal(35, scanned.ApiLevel);
        Assert.Equal("google_apis", scanned.Tag);
        Assert.Equal("x86_64", scanned.Abi);

        // Second run skips all 3 components with 0 downloads.
        downloadCount = 0;
        var second = AndroidSdkInstaller.SetupVmEnvironment(
            new AndroidVmSetupOptions(SdkRoot: sdkRoot, PlayStore: false),
            fetchText: FakeFetchText,
            downloadFile: FakeDownload);

        Assert.Equal(0, downloadCount);
        Assert.Empty(second.InstalledComponents);
        Assert.Equal(3, second.SkippedComponents.Count);

        // SHA-1 mismatch rejects the downloaded archive and does not extract adb.exe.
        string badRepoXml = BuildRepoXml("0000000000000000000000000000000000000000");
        string badSdkRoot = Path.Combine(_dir, "sdk-bad-sha1");
        Assert.ThrowsAny<Exception>(() => AndroidSdkInstaller.SetupVmEnvironment(
            new AndroidVmSetupOptions(SdkRoot: badSdkRoot),
            fetchText: url => url.Contains("sys-img", StringComparison.OrdinalIgnoreCase) ? sysImgXml : badRepoXml,
            downloadFile: FakeDownload));
        Assert.False(File.Exists(Path.Combine(badSdkRoot, "platform-tools", "adb.exe")));
    }

    [Fact]
    public void EmulatorWindowTitleMatchingDisambiguatesMultiVmPrefixesAndPorts()
    {
        Assert.False(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - mc_test2:5556", "mc_test", "5554"));
        Assert.True(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - mc_test2:5556", "mc_test2", "5556"));
        Assert.True(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - mc_test:5554", "mc_test", "5554"));
        Assert.False(Win32EmulatorWindowController.MatchesEmulatorWindowTitle("Android Emulator - mc_test2", "mc_test", ""));
    }

    [Fact]
    public void GameMonitorResolvePreviewFpsAcceptsUpTo60Fps()
    {
        string? prevEnv = Environment.GetEnvironmentVariable(GameMonitor.PreviewFpsEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(GameMonitor.PreviewFpsEnvVar, null);
            Assert.Equal(60.0, GameMonitor.MaxPreviewFps);
            Assert.Equal(30.0, GameMonitor.DefaultPreviewFps);
            Assert.Equal(60.0, GameMonitor.ResolvePreviewFps(60));
            Assert.Equal(60.0, GameMonitor.ResolvePreviewFps(120));
            Assert.Equal(30.0, GameMonitor.ResolvePreviewFps());
        }
        finally
        {
            Environment.SetEnvironmentVariable(GameMonitor.PreviewFpsEnvVar, prevEnv);
        }
    }

    [Fact]
    public void AndroidGoogleAuthParseGoogleAccountCountHandlesMultipleFormatsAndNeverExposesEmails()
    {
        Assert.Equal(0, AndroidGoogleAuth.ParseGoogleAccountCount(null));
        Assert.Equal(0, AndroidGoogleAuth.ParseGoogleAccountCount(""));
        Assert.Equal(0, AndroidGoogleAuth.ParseGoogleAccountCount("   \n\t  "));

        const string nonGoogleOnly = """
            User UserInfo{0:Owner:13}:
              Accounts: 2
                Account {name=someone@example.com, type=com.google.android.gm.exchange}
                Account {name=local@device, type=com.android.local}
            """;
        Assert.Equal(0, AndroidGoogleAuth.ParseGoogleAccountCount(nonGoogleOnly));

        const string multiFormatAccounts = """
            User UserInfo{0:Owner:13}:
              Accounts: 3
                Account {name=alice.secret@example.com, type=com.google} mUserId=0
                Account {name=bob.hidden@example.com,type=com.google}
                Account {type=com.google, name=carol.private@example.com}
                Account {name=ignore.sub@example.com, type=com.google.android.apps.tachyon}
            """;
        Assert.Equal(3, AndroidGoogleAuth.ParseGoogleAccountCount(multiFormatAccounts));

        var adb = new MockAdbClient
        {
            CustomShell = args => args == "dumpsys account" ? (0, multiFormatAccounts, "") : null,
        };
        adb.InstalledPackages.Add(AndroidGoogleAuth.PlayStorePackage);
        adb.InstalledPackages.Add(AndroidGoogleAuth.LeviLauncherPackage);

        var status = AndroidGoogleAuth.CheckStatus(adb, "emulator-5554");
        Assert.True(status.HasGoogleAccount);
        Assert.Equal(3, status.GoogleAccountCount);
        Assert.True(status.HasPlayStore);
        Assert.True(status.HasLeviLauncher);

        var authRes = AndroidGoogleAuth.EnsureAuthenticated(
            adb,
            new AndroidAuthOptions("emulator-5554", "mc-test", Interactive: false),
            new MockEmulatorWindowController(0),
            cancel: TestContext.Current.CancellationToken);
        Assert.True(authRes.Authenticated);
        Assert.True(authRes.AlreadyAuthenticated);
        Assert.Equal(3, authRes.GoogleAccountCount);
        Assert.DoesNotContain("@", authRes.Summary);
        Assert.DoesNotContain("alice.secret", authRes.Summary);
        Assert.DoesNotContain("bob.hidden", authRes.Summary);
        Assert.DoesNotContain("carol.private", authRes.Summary);
    }

    [Fact]
    public void AndroidGoogleAuthShouldGateLaunchCoversFreshPlayStoreInstalledAndOverrides()
    {
        // Fresh Play Store VM with no Google account -> gated.
        var freshVm = new AndroidAuthStatus(
            "emulator-5554",
            HasGoogleAccount: false,
            GoogleAccountCount: 0,
            HasPlayStore: true,
            HasLeviLauncher: true,
            HasInstalledMinecraft: false,
            LeviVersions: []);
        Assert.True(AndroidGoogleAuth.ShouldGateLaunch(freshVm));

        // Even with custom LeviLauncher versions or installed Minecraft, missing Google account is ALWAYS gated.
        var unauthenticatedWithLevi = freshVm with { LeviVersions = ["1.26.60.05"] };
        Assert.True(AndroidGoogleAuth.ShouldGateLaunch(unauthenticatedWithLevi));

        var unauthenticatedWithMc = freshVm with { HasInstalledMinecraft = true };
        Assert.True(AndroidGoogleAuth.ShouldGateLaunch(unauthenticatedWithMc));

        var unauthenticatedWithoutPlayStore = freshVm with { HasPlayStore = false, HasLeviLauncher = false };
        Assert.True(AndroidGoogleAuth.ShouldGateLaunch(unauthenticatedWithoutPlayStore));

        // Only a signed-in Google account clears the launch gate.
        var authenticated = freshVm with { HasGoogleAccount = true, GoogleAccountCount = 1 };
        Assert.False(AndroidGoogleAuth.ShouldGateLaunch(authenticated));

        // Verify CLI registry contract: android launch has no --skip-auth-check or --require-google-auth bypass.
        var (launchCmd, _) = Registry.Find(["android", "launch"]);
        Assert.NotNull(launchCmd);
        Assert.DoesNotContain(launchCmd.Flags, f => f.Name == "skip-auth-check");
        Assert.DoesNotContain(launchCmd.Flags, f => f.Name == "require-google-auth");
        Assert.Contains(launchCmd.Flags, f => f.Name == "version");
        Assert.Contains(launchCmd.Flags, f => f.Name == "auto-auth");
        Assert.Contains(launchCmd.Flags, f => f.Name == "auth-timeout");
        Assert.Contains(launchCmd.Flags, f => f.Name == "no-manager");
        Assert.Throws<CliError>(() => Dispatcher.Parse(launchCmd, ["--window"]));
        var (startCmd, _) = Registry.Find(["android", "vm", "start"]);
        Assert.NotNull(startCmd);
        Assert.Throws<CliError>(() => Dispatcher.Parse(startCmd, ["mc-test", "--window"]));

        var (vmAuthCmd, _) = Registry.Find(["android", "vm", "auth"]);
        Assert.NotNull(vmAuthCmd);
        Assert.Equal("android vm auth", vmAuthCmd.Path);
        Assert.Contains(vmAuthCmd.Flags, f => f.Name == "check-only");
        Assert.Contains(vmAuthCmd.Flags, f => f.Name == "auto-window");
    }

    [Fact]
    public void AndroidGoogleAuthSelectLatestVersionUsesNumericSemanticOrdering()
    {
        Assert.Null(AndroidGoogleAuth.SelectLatestVersion([]));
        Assert.Null(AndroidGoogleAuth.SelectLatestVersion(["", "   "]));

        // Numeric ordering must rank 1.26.60.05 > 1.26.10.2 > 1.26.9.1 and 1.10.0 > 1.9.9.
        Assert.Equal("1.26.60.05", AndroidGoogleAuth.SelectLatestVersion(["1.26.9.1", "1.26.60.05", "1.26.10.2"]));
        Assert.Equal("1.10.0", AndroidGoogleAuth.SelectLatestVersion(["1.2.0", "1.9.9", "1.10.0"]));
        Assert.Equal("1.26.33.1", AndroidGoogleAuth.SelectLatestVersion(["1.26.33", "1.26.33.1"]));
    }

    [Fact]
    public void AndroidGoogleAuthEnsureAuthenticatedRevealsSignInAndRecloaksAfterLogin()
    {
        // 1. Cloaked windowed VM: Reveal -> OpenGoogleSignIn -> polls until com.google appears -> Cloak in finally.
        const nint fakeHwnd = 0x445566;
        bool signedIn = false;
        int accountPolls = 0;
        var winCtrl = new MockEmulatorWindowController(fakeHwnd);
        var adb = new MockAdbClient();
        adb.InstalledPackages.Add(AndroidGoogleAuth.PlayStorePackage);
        adb.CustomShell = args =>
        {
            if (args == "dumpsys account")
            {
                accountPolls++;
                return signedIn
                    ? (0, "  Account {name=player@example.com, type=com.google}\n", "")
                    : (0, "  Accounts: 0\n", "");
            }
            if (args.StartsWith("monkey -p com.android.vending", StringComparison.Ordinal))
            {
                signedIn = true;
                return (0, "Events injected: 1\n", "");
            }
            return null;
        };

        var notices = new List<string>();
        var result = AndroidGoogleAuth.EnsureAuthenticated(
            adb,
            new AndroidAuthOptions("emulator-5554", "mc-test", TimeoutSeconds: 5, PollIntervalMs: 10, Interactive: true),
            winCtrl,
            notices.Add,
            TestContext.Current.CancellationToken);

        Assert.True(result.Authenticated);
        Assert.False(result.AlreadyAuthenticated);
        Assert.True(result.WindowWasRevealed);
        Assert.Equal(1, result.GoogleAccountCount);
        Assert.Equal([fakeHwnd], winCtrl.Revealed);
        Assert.Equal([fakeHwnd], winCtrl.Cloaked);
        Assert.Contains("monkey -p com.android.vending -c android.intent.category.LAUNCHER 1", adb.ShellCommands);
        Assert.True(accountPolls >= 2);
        Assert.DoesNotContain(notices, n => n.Contains("player@example.com", StringComparison.OrdinalIgnoreCase));

        // 2. Headless VM (hwnd == 0): returns clear headless failure without throwing or opening sign-in.
        var headlessCtrl = new MockEmulatorWindowController(0);
        var headlessAdb = new MockAdbClient
        {
            CustomShell = args => args == "dumpsys account" ? (0, "  Accounts: 0\n", "") : null,
        };
        var headlessRes = AndroidGoogleAuth.EnsureAuthenticated(
            headlessAdb,
            new AndroidAuthOptions("emulator-5554", "mc-test", TimeoutSeconds: 5, PollIntervalMs: 10, Interactive: true),
            headlessCtrl,
            cancel: TestContext.Current.CancellationToken);

        Assert.False(headlessRes.Authenticated);
        Assert.False(headlessRes.AlreadyAuthenticated);
        Assert.False(headlessRes.WindowWasRevealed);
        Assert.Contains("headless", headlessRes.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(headlessCtrl.Revealed);
        Assert.Empty(headlessCtrl.Cloaked);
        Assert.DoesNotContain(headlessAdb.ShellCommands, c => c.StartsWith("monkey ", StringComparison.Ordinal) || c.StartsWith("am start ", StringComparison.Ordinal));
    }

    [Fact]
    public void AndroidGoogleAuthLaunchLeviInstanceUsesNativeShortcutForExplicitLatestAndFallback()
    {
        string baseDir = AndroidModDeploy.LeviMinecraftBaseDir;

        // 1. Explicit version launches custom instance shortcut with exact arguments.
        var adbExplicit = new MockAdbClient();
        adbExplicit.RemoteDirectories.Add($"{baseDir}/1.26.33.1");
        adbExplicit.RemoteDirectories.Add($"{baseDir}/1.26.60.05");
        var explicitLaunch = AndroidGoogleAuth.LaunchLeviInstance(adbExplicit, "emulator-5554", "1.26.33.1");
        Assert.Equal(("custom-shortcut", "1.26.33.1"), explicitLaunch);
        Assert.Contains(
            "am start -n org.levimc.launcher/.ui.activities.MainActivity -a org.levimc.launcher.action.LAUNCH_INSTANCE_SHORTCUT " +
            "--es org.levimc.launcher.extra.SHORTCUT_INSTANCE_TYPE custom --es org.levimc.launcher.extra.SHORTCUT_INSTANCE_KEY '1.26.33.1'",
            adbExplicit.ShellCommands);

        // 2. Null preferredVersion selects latest version using numeric semantic ordering.
        var adbLatest = new MockAdbClient();
        adbLatest.RemoteDirectories.Add($"{baseDir}/1.26.9.1");
        adbLatest.RemoteDirectories.Add($"{baseDir}/1.26.60.05");
        var latestLaunch = AndroidGoogleAuth.LaunchLeviInstance(adbLatest, "emulator-5554", preferredVersion: null);
        Assert.Equal(("custom-shortcut", "1.26.60.05"), latestLaunch);
        Assert.Contains(
            "am start -n org.levimc.launcher/.ui.activities.MainActivity -a org.levimc.launcher.action.LAUNCH_INSTANCE_SHORTCUT " +
            "--es org.levimc.launcher.extra.SHORTCUT_INSTANCE_TYPE custom --es org.levimc.launcher.extra.SHORTCUT_INSTANCE_KEY '1.26.60.05'",
            adbLatest.ShellCommands);

        // 3. No custom versions + installed Minecraft falls back to installed-shortcut.
        var adbInstalled = new MockAdbClient();
        adbInstalled.InstalledPackages.Add(AndroidGoogleAuth.MinecraftPackage);
        var installedLaunch = AndroidGoogleAuth.LaunchLeviInstance(adbInstalled, "emulator-5554");
        Assert.Equal(("installed-shortcut", AndroidGoogleAuth.MinecraftPackage), installedLaunch);
        Assert.Contains(
            "am start -n org.levimc.launcher/.ui.activities.MainActivity -a org.levimc.launcher.action.LAUNCH_INSTANCE_SHORTCUT " +
            "--es org.levimc.launcher.extra.SHORTCUT_INSTANCE_TYPE installed --es org.levimc.launcher.extra.SHORTCUT_INSTANCE_KEY 'com.mojang.minecraftpe'",
            adbInstalled.ShellCommands);

        // 4. No custom versions + no installed Minecraft falls back to starting LeviLauncher app.
        var adbLauncher = new MockAdbClient();
        var launcherLaunch = AndroidGoogleAuth.LaunchLeviInstance(adbLauncher, "emulator-5554");
        Assert.Equal(("launcher", AndroidGoogleAuth.LeviLauncherPackage), launcherLaunch);
        Assert.Contains("monkey -p org.levimc.launcher -c android.intent.category.LAUNCHER 1", adbLauncher.ShellCommands);

        // 5. Unknown explicit version throws ERR_MC_VERSION_NOT_FOUND.
        var notFound = Assert.Throws<CliError>(() => AndroidGoogleAuth.LaunchLeviInstance(adbExplicit, "emulator-5554", "1.99.0.0"));
        Assert.Equal(ExitCode.NotFound, notFound.Exit);
        Assert.Equal("ERR_MC_VERSION_NOT_FOUND", notFound.Code);
    }

    [Fact]
    public void AdbClientParseDisplaySizeFromDumpsysParsesCurAndDisplayFramesAndRejectsInvalid()
    {
        const string curDumpsys = """
            DISPLAY MANAGER (dumpsys window displays)
              Display: mDisplayId=0 stacks=1
                init=1264x2780 480dpi base=1264x2780 480dpi cur=2780x1264 app=2780x1264 rng=1264x1264-2780x2780
            """;
        Assert.Equal((2780, 1264), AdbClient.ParseDisplaySizeFromDumpsys(curDumpsys));

        const string displayFramesDumpsys = """
            Display: mDisplayId=0
              DisplayFrames w=2780 h=1264 r=1
            """;
        Assert.Equal((2780, 1264), AdbClient.ParseDisplaySizeFromDumpsys(displayFramesDumpsys));

        Assert.Equal((0, 0), AdbClient.ParseDisplaySizeFromDumpsys(""));
        Assert.Equal((0, 0), AdbClient.ParseDisplaySizeFromDumpsys("   \n\t  "));
        Assert.Equal((0, 0), AdbClient.ParseDisplaySizeFromDumpsys("garbage without display size"));
        Assert.Equal((0, 0), AdbClient.ParseDisplaySizeFromDumpsys("cur=0x1264"));
        Assert.Equal((0, 0), AdbClient.ParseDisplaySizeFromDumpsys("DisplayFrames w=0 h=0 r=1"));
    }

    [Fact]
    public void AdbClientDiscoverNativeEndpointPrefersNewestAlivePidAcrossRunFilesWithSpaces()
    {
        const string spacedRunPath =
            "/sdcard/Android/media/org.levimc.launcher/minecraft/1.26.60/mods/BeDD Android/data/bedd_run.json";
        var parsed = AdbClient.ParseRunFileEndpoint(
            """{"port":19142,"token":"alive-newest","pid":2222,"runtime":"android-levi"}""",
            spacedRunPath);
        Assert.NotNull(parsed);
        Assert.Equal(19142, parsed.Port);
        Assert.Equal("alive-newest", parsed.Token);
        Assert.Equal(2222, parsed.Pid);
        Assert.Equal(spacedRunPath, parsed.Source);
        Assert.Equal("android-levi", parsed.Runtime);

        string fakeAdb = Path.Combine(_dir, "fake_adb_discover.cmd");
        File.WriteAllText(fakeAdb, """
            @echo off
            setlocal EnableDelayedExpansion
            if "%~3"=="logcat" exit /b 0
            set "cntFile=%~dp0discover_calls.txt"
            set /a n=0
            if exist "%cntFile%" set /p n=<"%cntFile%"
            set /a n+=1
            >"%cntFile%" echo !n!
            if !n!==1 (
              echo ===BEDD_RUN:/data/local/tmp/bedd_run.json===
              echo {"port":19141,"token":"dead-newest","pid":4444,"runtime":"android-levi","startedAt":"2026-12-05T10:05:00Z"}
              echo ===BEDD_RUN:/sdcard/Android/media/org.levimc.launcher/minecraft/1.26.60/mods/BeDD Android/data/bedd_run.json===
              echo {"port":19142,"token":"alive-newest","pid":2222,"runtime":"android-levi","startedAt":"2026-12-05T10:03:00Z"}
              echo ===BEDD_RUN:/sdcard/Android/media/org.levimc.launcher/bedd_run.json===
              echo {"port":19140,"token":"alive-older","pid":1111,"runtime":"android","startedAt":"2026-12-05T10:00:00Z"}
              exit /b 0
            )
            if !n!==2 (
              echo DEAD
              exit /b 0
            )
            if !n!==3 (
              echo ALIVE
              exit /b 0
            )
            exit /b 0
            """);

        var adb = new AdbClient(fakeAdb);
        var discovered = adb.DiscoverNativeEndpoint("emulator-5554");
        Assert.NotNull(discovered);
        Assert.Equal(19142, discovered.Port);
        Assert.Equal("alive-newest", discovered.Token);
        Assert.Equal(2222, discovered.Pid);
        Assert.Equal(spacedRunPath, discovered.Source);
        Assert.Equal("android-levi", discovered.Runtime);
    }

    [Fact]
    public async Task AndroidProxyServerRejectsStreamWithoutForwardingToConnectedLegacyMod()
    {
        var ct = TestContext.Current.CancellationToken;
        int streamCalls = 0;
        await using var upstream = new FakeGameServer(req =>
        {
            if ((string?)req["op"] == "stream")
                Interlocked.Increment(ref streamCalls);
            return new JsonObject { ["ok"] = true };
        });
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = new MockAdbClient { ForwardReturnPort = upstream.Port },
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Assert.True(server.UpstreamConnected);
        foreach (string action in new[] { "start", "stop" })
        {
            var reply = await client.CallAsync(new JsonObject { ["op"] = "stream", ["action"] = action }, Wait, ct);
            Assert.False(GameClient.IsOk(reply));
            Assert.Equal("unknown_op", (string?)reply["code"]);
        }
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True((bool?)ping["upstreamConnected"]);
        Assert.Equal(0, Volatile.Read(ref streamCalls));
    }

    [Fact]
    public async Task AndroidProxyServerAdbModeRejectsStreamCachesPropsAndUsesRotatedDisplaySize()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient
        {
            DiscoveredEndpoint = null,
            PhysicalScreenSize = (1080, 2400),
            CustomShell = args => args == "dumpsys window displays"
                ? (0, "  mCurrentFocus=Window{a1b2c3 u0 com.mojang.minecraftpe/com.mojang.minecraftpe.MainActivity}\n  DisplayFrames w=2780 h=1264 r=1\n", "")
                : null,
        };
        adb.Props["ro.build.version.release"] = "15";
        adb.Props["ro.product.cpu.abi"] = "arm64-v8a";

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var streamStart = await client.CallAsync(new JsonObject
        {
            ["op"] = "stream",
            ["action"] = "start",
        }, Wait, ct);
        Assert.False(GameClient.IsOk(streamStart));
        Assert.Equal("unknown_op", (string?)streamStart["code"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)streamStart["error"]));

        var state1 = await client.CallAsync("state", Wait, ct);
        Assert.True(GameClient.IsOk(state1));
        Assert.Equal(2780, (int?)state1["width"]);
        Assert.Equal(1264, (int?)state1["height"]);
        Assert.Equal(2780, (int?)state1["client"]?["width"]);
        Assert.Equal(1264, (int?)state1["client"]?["height"]);
        Assert.Equal("15", (string?)state1["androidVersion"]);
        Assert.Equal("arm64-v8a", (string?)state1["abi"]);
        Assert.Equal("adb", (string?)state1["bridgeMode"]);
        Assert.False((bool?)state1["upstreamConnected"]);

        adb.ShellCommands.Clear();
        var state2 = await client.CallAsync("state", Wait, ct);
        Assert.True(GameClient.IsOk(state2));
        Assert.Equal("15", (string?)state2["androidVersion"]);
        Assert.Equal("arm64-v8a", (string?)state2["abi"]);
        Assert.DoesNotContain("getprop ro.build.version.release", adb.ShellCommands);
        Assert.DoesNotContain("getprop ro.product.cpu.abi", adb.ShellCommands);
    }

    [Fact]
    public async Task AndroidProxyServerEnsureClientSizePreservesUpstreamTopLevelDimensionsOverPortraitWmSize()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ping" => new JsonObject
            {
                ["ok"] = true,
                ["protocol"] = 2,
                ["kind"] = "client",
                ["clientWidth"] = 2780,
                ["clientHeight"] = 1264,
            },
            "state" => new JsonObject
            {
                ["ok"] = true,
                ["clientWidth"] = 2780,
                ["clientHeight"] = 1264,
            },
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1264, 2780),
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var state = await client.CallAsync("state", Wait, ct);
        Assert.True(GameClient.IsOk(state));
        Assert.Equal(2780, (int?)state["client"]?["width"]);
        Assert.Equal(1264, (int?)state["client"]?["height"]);
        Assert.Equal(2780, (int?)state["client"]?["w"]);
        Assert.Equal(1264, (int?)state["client"]?["h"]);
        Assert.Equal("hybrid", (string?)state["bridgeMode"]);
        Assert.True((bool?)state["upstreamConnected"]);
    }

    [Fact]
    public void GameApplyParsesBridgeModeAndUpstreamConnected()
    {
        var game = new Game(new GameEndpoint
        {
            Pid = 20,
            Url = "ws://127.0.0.1:5001/v1",
            Token = "tok",
            Instance = "android-vm:mc",
        });

        Assert.Equal("", game.BridgeMode);
        Assert.False(game.UpstreamConnected);

        game.Apply(new JsonObject
        {
            ["platform"] = "android",
            ["bridgeMode"] = "adb",
            ["upstreamConnected"] = false,
        }, DateTime.UtcNow);
        Assert.Equal("adb", game.BridgeMode);
        Assert.False(game.UpstreamConnected);

        game.Apply(new JsonObject
        {
            ["bridgeMode"] = "hybrid",
            ["upstreamConnected"] = true,
        }, DateTime.UtcNow);
        Assert.Equal("hybrid", game.BridgeMode);
        Assert.True(game.UpstreamConnected);

        game.Apply(new JsonObject
        {
            ["bridgeMode"] = "   ",
            ["upstreamConnected"] = false,
        }, DateTime.UtcNow);
        Assert.Equal("hybrid", game.BridgeMode);
        Assert.False(game.UpstreamConnected);
    }

    [Fact]
    public void GameToGameOrientationGuardAndClampedEdgeMapping()
    {
        var game = new Game(new GameEndpoint
        {
            Pid = 21,
            Url = "ws://127.0.0.1:5002/v1",
            Token = "tok",
            Instance = "android-device:test",
        })
        {
            IsAndroid = true,
            PreviewMode = "frame",
            FrameW = 960,
            FrameH = 436,
            FrameBgra = new byte[960 * 436 * 4],
            ClientSize = new Size(1264, 2780),
            Dest = new Rectangle(0, 0, 960, 436),
        };

        Assert.Equal(new Point(1390, 632), game.ToGame(new Point(480, 218)));
        Assert.Null(game.ToGame(new Point(960, 500)));
        Assert.Equal(game.ToGame(new Point(959, 435)), game.ToGameClamped(new Point(960, 500)));
        Assert.Equal(new Point(2777, 1261), game.ToGameClamped(new Point(960, 500)));
    }

    [Fact]
    public async Task InputForwarderOptionalCoordsAndKeyRepeat()
    {
        var ct = TestContext.Current.CancellationToken;
        var batches = new List<JsonArray>();
        using var first = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        await using var server = new FakeGameServer(req =>
        {
            if ((string?)req["op"] != "manager" || (string?)req["action"] != "input")
                return new JsonObject { ["ok"] = false };
            lock (batches)
                batches.Add((JsonArray)req["events"]!.DeepClone());
            first.Set();
            gate.Wait(TimeSpan.FromSeconds(10));
            return new JsonObject { ["ok"] = true };
        });

        await using var client = await GameClient.ConnectAsync(server.Endpoint(), Wait, ct);
        int replies = 0;
        var fwd = new InputForwarder(client, r =>
        {
            if (GameClient.IsOk(r))
                Interlocked.Increment(ref replies);
        });

        fwd.Button("left", true);
        Assert.True(first.Wait(Wait, ct));

        fwd.Button("left", true, 120, 340);
        fwd.Wheel(-2);
        fwd.Wheel(-2, 400, 200);
        fwd.Key(0x57, true);
        fwd.Key(0x57, true, repeat: true);
        gate.Set();

        var deadline = DateTime.UtcNow + Wait;
        while (Volatile.Read(ref replies) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(20, ct);
        Assert.Equal(2, replies);

        lock (batches)
        {
            Assert.Equal(2, batches.Count);

            var btnNoCoords = Assert.IsType<JsonObject>(batches[0][0]);
            Assert.Equal("button", (string?)btnNoCoords["t"]);
            Assert.Equal("left", (string?)btnNoCoords["button"]);
            Assert.True((bool?)btnNoCoords["down"]);
            Assert.False(btnNoCoords.ContainsKey("x"));
            Assert.False(btnNoCoords.ContainsKey("y"));

            Assert.Equal(5, batches[1].Count);

            var btnCoords = Assert.IsType<JsonObject>(batches[1][0]);
            Assert.Equal(120, (int?)btnCoords["x"]);
            Assert.Equal(340, (int?)btnCoords["y"]);

            var wheelNoCoords = Assert.IsType<JsonObject>(batches[1][1]);
            Assert.Equal("wheel", (string?)wheelNoCoords["t"]);
            Assert.Equal(-2, (int?)wheelNoCoords["notches"]);
            Assert.False(wheelNoCoords.ContainsKey("x"));
            Assert.False(wheelNoCoords.ContainsKey("y"));

            var wheelCoords = Assert.IsType<JsonObject>(batches[1][2]);
            Assert.Equal(-2, (int?)wheelCoords["notches"]);
            Assert.Equal(400, (int?)wheelCoords["x"]);
            Assert.Equal(200, (int?)wheelCoords["y"]);

            var keyNoRepeat = Assert.IsType<JsonObject>(batches[1][3]);
            Assert.Equal("key", (string?)keyNoRepeat["t"]);
            Assert.Equal(0x57, (int?)keyNoRepeat["vk"]);
            Assert.True((bool?)keyNoRepeat["down"]);
            Assert.False(keyNoRepeat.ContainsKey("repeat"));

            var keyRepeat = Assert.IsType<JsonObject>(batches[1][4]);
            Assert.Equal(0x57, (int?)keyRepeat["vk"]);
            Assert.True((bool?)keyRepeat["down"]);
            Assert.True((bool?)keyRepeat["repeat"]);
        }
    }

    [Fact]
    public async Task ProxyServerRealTimeInputSessionStreamsMotionEventsScrollBackAndCancel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession
        {
            SupportsMotionEvent = true,
            SupportsMouseScroll = true,
        };
        var adb = new MockAdbClient
        {
            DiscoveredEndpoint = null,
            PhysicalScreenSize = (2780, 1264),
            InputSessionFactory = _ => session,
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        async Task<JsonObject> SendEventsAsync(params JsonObject[] events)
        {
            var reply = await client.CallAsync(new JsonObject
            {
                ["op"] = "manager",
                ["action"] = "input",
                ["events"] = new JsonArray([.. events]),
            }, Wait, ct);
            Assert.True(GameClient.IsOk(reply));
            return reply;
        }

        await SendEventsAsync(new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = true, ["x"] = 200, ["y"] = 300 });
        string[] cmds = await session.WaitForCommandsAsync(1, Wait, ct);
        Assert.Equal("cmd input touchscreen motionevent DOWN 200 300", cmds[0]);

        await SendEventsAsync(new JsonObject { ["t"] = "move", ["x"] = 400, ["y"] = 500 });
        cmds = await session.WaitForCommandsAsync(2, Wait, ct);
        Assert.Equal("cmd input touchscreen motionevent MOVE 400 500", cmds[1]);

        await SendEventsAsync(new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = false, ["x"] = 410, ["y"] = 510 });
        cmds = await session.WaitForCommandsAsync(3, Wait, ct);
        Assert.Equal("cmd input touchscreen motionevent UP 410 510", cmds[2]);

        await SendEventsAsync(new JsonObject { ["t"] = "button", ["button"] = "right", ["down"] = true });
        cmds = await session.WaitForCommandsAsync(4, Wait, ct);
        Assert.Equal("cmd input keyevent --async 4", cmds[3]);

        await SendEventsAsync(new JsonObject { ["t"] = "button", ["button"] = "x1", ["down"] = true });
        cmds = await session.WaitForCommandsAsync(5, Wait, ct);
        Assert.Equal("cmd input keyevent --async 4", cmds[4]);

        await SendEventsAsync(new JsonObject { ["t"] = "wheel", ["notches"] = -2, ["x"] = 500, ["y"] = 250 });
        cmds = await session.WaitForCommandsAsync(6, Wait, ct);
        Assert.Equal("cmd input mouse scroll 500 250 --axis VSCROLL,-2", cmds[5]);

        await SendEventsAsync(new JsonObject { ["t"] = "button", ["button"] = "left", ["down"] = true, ["x"] = 250, ["y"] = 350 });
        cmds = await session.WaitForCommandsAsync(7, Wait, ct);
        Assert.Equal("cmd input touchscreen motionevent DOWN 250 350", cmds[6]);

        await SendEventsAsync(new JsonObject { ["t"] = "release" });
        cmds = await session.WaitForCommandsAsync(8, Wait, ct);
        Assert.Equal("cmd input touchscreen motionevent CANCEL 250 350", cmds[7]);
    }

    [Fact]
    public async Task ProxyServerManagerInputCrossBatchCharDedupAndRepeatThrottle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession();
        var adb = new MockAdbClient
        {
            DiscoveredEndpoint = null,
            PhysicalScreenSize = (1080, 2400),
            InputSessionFactory = _ => session,
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adb,
        });
        server.CharDedupWindowMs = 2000;
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        async Task<JsonObject> SendEventsAsync(params JsonObject[] events)
        {
            var reply = await client.CallAsync(new JsonObject
            {
                ["op"] = "manager",
                ["action"] = "input",
                ["events"] = new JsonArray([.. events]),
            }, Wait, ct);
            Assert.True(GameClient.IsOk(reply));
            return reply;
        }

        var keyWReply = await SendEventsAsync(new JsonObject { ["t"] = "key", ["vk"] = 0x57, ["down"] = true });
        Assert.Equal(1, (int?)keyWReply["dispatched"]);
        string[] cmds = await session.WaitForCommandsAsync(1, Wait, ct);
        Assert.Equal("cmd input keyevent --async 51", cmds[0]);

        var charWReply = await SendEventsAsync(new JsonObject { ["t"] = "char", ["c"] = (int)'w' });
        Assert.Equal(0, (int?)charWReply["dispatched"]);

        var repeatWReply = await SendEventsAsync(new JsonObject { ["t"] = "key", ["vk"] = 0x57, ["down"] = true, ["repeat"] = true });
        Assert.Equal(0, (int?)repeatWReply["dispatched"]);

        var repeatBackspaceReply = await SendEventsAsync(new JsonObject { ["t"] = "key", ["vk"] = 0x08, ["down"] = true, ["repeat"] = true });
        Assert.Equal(1, (int?)repeatBackspaceReply["dispatched"]);
        cmds = await session.WaitForCommandsAsync(2, Wait, ct);
        Assert.Equal(new[]
        {
            "cmd input keyevent --async 51",
            "cmd input keyevent --async 67",
        }, cmds);
        Assert.DoesNotContain(cmds, c => c.Contains("input text", StringComparison.Ordinal));
    }

    [Fact]
    public void AndroidCommandsIsAndroidProxyForSerialMatchesDeviceAndVmOnly()
    {
        Assert.True(AndroidCommands.IsAndroidProxyForSerial("android-device:TESTDEV000123456", "TESTDEV000123456"));
        Assert.True(AndroidCommands.IsAndroidProxyForSerial("android-device:myphone@TESTDEV000123456", "TESTDEV000123456"));
        Assert.True(AndroidCommands.IsAndroidProxyForSerial("android-vm:emulator-5554", "emulator-5554"));
        Assert.True(AndroidCommands.IsAndroidProxyForSerial("android-vm:bedd-api35@emulator-5554", "emulator-5554"));
        Assert.True(AndroidCommands.IsAndroidProxyForSerial("ANDROID-DEVICE:TESTDEV000123456", "testdev000123456"));
        Assert.True(AndroidCommands.IsAndroidProxyForSerial("ANDROID-VM:bedd-api35@EMULATOR-5554", "emulator-5554"));

        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-device:OTHER", "TESTDEV000123456"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-device:myphone@OTHER", "TESTDEV000123456"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-vm:emulator-5556", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-vm:bedd-api35@emulator-5556", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-vm:@emulator-5554", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-device:   @TESTDEV000123456", "TESTDEV000123456"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("base-1", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("1.26.20", "TESTDEV000123456"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("pc:emulator-5554", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial(null, "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("   ", "emulator-5554"));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-vm:emulator-5554", ""));
        Assert.False(AndroidCommands.IsAndroidProxyForSerial("android-vm:emulator-5554", "   "));
    }

    [Fact]
    public void AdbClientParseDisplaySizeFromDumpsysPrefersPrimaryDisplayAndIgnoresInitAndSecondaryDisplays()
    {
        const string android16Landscape = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=0 (organized)
                init=1264x2780 450dpi cur=2780x1264 app=2780x1264 rng=1264x1180-2780x2696
                DisplayFrames w=2780 h=1264 r=1
            """;
        Assert.Equal((2780, 1264), AdbClient.ParseDisplaySizeFromDumpsys(android16Landscape));

        // Secondary virtual display listed BEFORE display 0 must not win over mDisplayId=0.
        const string multiDisplaySecondaryFirst = """
            WINDOW MANAGER DISPLAY CONTENTS (dumpsys window displays)
              Display: mDisplayId=2 (organized)
                init=800x600 160dpi cur=800x600 app=800x600
              Display: mDisplayId=0 (organized)
                init=1264x2780 450dpi cur=2780x1264 app=2780x1264 rng=1264x1180-2780x2696
            """;
        Assert.Equal((2780, 1264), AdbClient.ParseDisplaySizeFromDumpsys(multiDisplaySecondaryFirst));

        // Primary display #0 having only DisplayFrames must beat secondary display's cur=.
        const string primaryDisplayFramesBeatsSecondaryCur = """
              Display #0 (state=ON):
                init=1264x2780 450dpi
                DisplayFrames w=2780 h=1264 r=1
              Display #1 (state=ON):
                init=1080x1920 320dpi cur=1080x1920 app=1080x1920
            """;
        Assert.Equal((2780, 1264), AdbClient.ParseDisplaySizeFromDumpsys(primaryDisplayFramesBeatsSecondaryCur));

        // Must NEVER fall back to physical portrait init= dimensions.
        const string initOnlyDumpsys = """
              Display: mDisplayId=0 (organized)
                init=1264x2780 450dpi base=1264x2780 450dpi
            """;
        Assert.Equal((0, 0), AdbClient.ParseDisplaySizeFromDumpsys(initOnlyDumpsys));
    }

    [Fact]
    public async Task ProxyServerPortraitWmSizeDoesNotDistortLandscapeJsonUiOrOreUiOrRelativeMouse()
    {
        var ct = TestContext.Current.CancellationToken;
        bool useOreUi = false;

        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "ping" => new JsonObject
            {
                ["ok"] = true,
                ["protocol"] = 2,
                ["kind"] = "client",
                // Simulate early startup before EGL reported non-zero dimensions so ADB portrait wm size gets cached.
                ["client"] = new JsonObject { ["width"] = 0, ["height"] = 0 },
            },
            "ui" => useOreUi
                ? new JsonObject
                {
                    ["ok"] = true,
                    ["sceneType"] = "oreui",
                    ["nodes"] = new JsonArray(),
                }
                : new JsonObject
                {
                    ["ok"] = true,
                    ["sceneType"] = "json_ui",
                    ["scene"] = "start_screen",
                    ["viewport"] = new JsonObject { ["width"] = 2780, ["height"] = 1264 },
                    ["nodes"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "play_button",
                            ["text"] = "Play",
                            ["interactive"] = true,
                            ["bounds"] = new JsonObject { ["x"] = 1800, ["y"] = 600, ["width"] = 200, ["height"] = 100 },
                        },
                    },
                },
            "oreui" => new JsonObject
            {
                ["ok"] = true,
                ["url"] = "ui://./hbui/index.html#/play",
                ["title"] = "Play",
                ["width"] = 2780,
                ["height"] = 1264,
                ["viewport"] = new JsonObject { ["width"] = 2780, ["height"] = 1264 },
                ["nodes"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "button",
                        ["testId"] = "play-world-btn",
                        ["text"] = "Play World",
                        ["act"] = 1,
                        ["bounds"] = new JsonObject { ["x"] = 2000, ["y"] = 500, ["w"] = 200, ["h"] = 100 },
                    },
                },
            },
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1264, 2780), // Portrait physical wm size fallback
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // 1. Seed stale portrait cache (1264x2780) before UI arrives.
        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.Equal(1264, (int?)ping["client"]?["width"]);
        Assert.Equal(2780, (int?)ping["client"]?["height"]);

        // 2. JSON UI landscape viewport 2780x1264 must stay 1:1 (NOT stretched by 0.455x / 2.20x).
        var jsonView = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "view",
            ["source"] = "jsonui",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(jsonView));
        var jsonNode = (JsonObject)jsonView["nodes"]![0]!;
        Assert.Equal(1800, (int?)jsonNode["bounds"]![0]);
        Assert.Equal(600, (int?)jsonNode["bounds"]![1]);
        Assert.Equal(2000, (int?)jsonNode["bounds"]![2]);
        Assert.Equal(700, (int?)jsonNode["bounds"]![3]);
        Assert.Equal(1900, (int?)jsonNode["center"]![0]);
        Assert.Equal(650, (int?)jsonNode["center"]![1]);

        // 3. ui click must dispatch exact landscape x=1900 (> 1264), NOT clamped to 1263.
        adb.ShellCommands.Clear();
        var jsonClick = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["ref"] = (string?)jsonNode["ref"],
        }, Wait, ct);
        Assert.True(GameClient.IsOk(jsonClick));
        Assert.Equal(1900, (int?)jsonClick["x"]);
        Assert.Equal(650, (int?)jsonClick["y"]);
        Assert.Contains("input swipe 1900 650 1900 650 120", adb.ShellCommands);

        // 4. Relative mouse rx/ry must now map against landscape 2780x1264 (center 1390x632).
        adb.ShellCommands.Clear();
        var relClick = await client.CallAsync(new JsonObject
        {
            ["op"] = "mouse",
            ["action"] = "click",
            ["rx"] = 0.5,
            ["ry"] = 0.5,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(relClick));
        Assert.Equal(1390, (int?)relClick["x"]);
        Assert.Equal(632, (int?)relClick["y"]);
        Assert.Contains("input swipe 1390 632 1390 632 120", adb.ShellCommands);

        // 5. Re-poison via a fresh server instance to verify OreUI landscape viewport 2780x1264 too.
        await server.StopAsync().WaitAsync(Wait, ct); // Release the mock's fixed upstream port before reusing it.
        useOreUi = true;
        await using var server2 = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server2.StartAsync(ct);
        await using var client2 = await GameClient.ConnectAsync(server2.Endpoint!, Wait, ct);

        await client2.CallAsync("ping", Wait, ct); // caches portrait 1264x2780
        var oreView = await client2.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "view",
            ["source"] = "oreui",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(oreView));
        var oreNode = (JsonObject)oreView["nodes"]![0]!;
        Assert.Equal(2000, (int?)oreNode["bounds"]![0]);
        Assert.Equal(500, (int?)oreNode["bounds"]![1]);
        Assert.Equal(2200, (int?)oreNode["bounds"]![2]);
        Assert.Equal(600, (int?)oreNode["bounds"]![3]);
        Assert.Equal(2100, (int?)oreNode["center"]![0]);
        Assert.Equal(550, (int?)oreNode["center"]![1]);

        adb.ShellCommands.Clear();
        var oreClick = await client2.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["ref"] = (string?)oreNode["ref"],
        }, Wait, ct);
        Assert.True(GameClient.IsOk(oreClick));
        Assert.Equal(2100, (int?)oreClick["x"]);
        Assert.Equal(550, (int?)oreClick["y"]);
        Assert.Contains("input swipe 2100 550 2100 550 120", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerHalfResLandscapeViewportAgainstPortraitWmSizeUsesUniformRotatedScale()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
        {
            "oreui" => new JsonObject
            {
                ["ok"] = true,
                ["url"] = "ui://./hbui/index.html#/play",
                ["title"] = "Play",
                ["width"] = 1390,
                ["height"] = 632,
                ["viewport"] = new JsonObject { ["width"] = 1390, ["height"] = 632 },
                ["nodes"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["tag"] = "button",
                        ["testId"] = "half-res-btn",
                        ["text"] = "Half Res",
                        ["act"] = 1,
                        ["bounds"] = new JsonObject { ["x"] = 900, ["y"] = 300, ["w"] = 100, ["h"] = 50 },
                    },
                },
            },
            "close" => new JsonObject { ["ok"] = true },
            _ => new JsonObject { ["ok"] = false, ["code"] = "unknown_op", ["error"] = "unknown" },
        });

        var adb = new MockAdbClient
        {
            ForwardReturnPort = upstream.Port,
            PhysicalScreenSize = (1264, 2780), // Portrait wm size fallback
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // 1390x632 against portrait wm size 1264x2780 must rotate screen to 2780x1264 and scale uniformly by 2x.
        var scale = server.ComputeUiScale(new JsonObject
        {
            ["viewport"] = new JsonObject { ["width"] = 1390, ["height"] = 632 },
        });
        Assert.Equal(2.0, scale.ScaleX, precision: 6);
        Assert.Equal(2.0, scale.ScaleY, precision: 6);
        Assert.Equal(2780, scale.ScreenW);
        Assert.Equal(1264, scale.ScreenH);

        var oreView = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "view",
            ["source"] = "oreui",
        }, Wait, ct);
        Assert.True(GameClient.IsOk(oreView));
        var node = (JsonObject)oreView["nodes"]![0]!;
        Assert.Equal(1800, (int?)node["bounds"]![0]);
        Assert.Equal(600, (int?)node["bounds"]![1]);
        Assert.Equal(2000, (int?)node["bounds"]![2]);
        Assert.Equal(700, (int?)node["bounds"]![3]);
        Assert.Equal(1900, (int?)node["center"]![0]);
        Assert.Equal(650, (int?)node["center"]![1]);

        adb.ShellCommands.Clear();
        var click = await client.CallAsync(new JsonObject
        {
            ["op"] = "ui",
            ["action"] = "click",
            ["ref"] = (string?)node["ref"],
        }, Wait, ct);
        Assert.True(GameClient.IsOk(click));
        Assert.Contains("input swipe 1900 650 1900 650 120", adb.ShellCommands);

        // Subsequent relative mouse maps against the rotated 2780x1264 landscape display.
        adb.ShellCommands.Clear();
        var relClick = await client.CallAsync(new JsonObject
        {
            ["op"] = "mouse",
            ["action"] = "click",
            ["rx"] = 0.5,
            ["ry"] = 0.5,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(relClick));
        Assert.Equal(1390, (int?)relClick["x"]);
        Assert.Equal(632, (int?)relClick["y"]);
    }

    [Fact]
    public async Task ProxyServerStalePortraitNonNativeCacheRefreshesToLandscapeAfterTtl()
    {
        var ct = TestContext.Current.CancellationToken;
        (int Width, int Height) currentDisplay = (1264, 2780);
        var adb = new MockAdbClient
        {
            DiscoveredEndpoint = null,
            PhysicalScreenSize = (1264, 2780),
            CustomDisplaySize = _ => currentDisplay,
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adb,
        });
        server.NonNativeScreenCacheTtlMs = 20;
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Early startup caches portrait 1264x2780.
        var earlyPing = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(earlyPing));
        Assert.Equal(1264, (int?)earlyPing["client"]?["width"]);
        Assert.Equal(2780, (int?)earlyPing["client"]?["height"]);

        // Activity rotates to landscape 2780x1264; after TTL expires, relative mouse refreshes automatically.
        long afterPingTick = Environment.TickCount64;
        currentDisplay = (2780, 1264);
        await Task.Delay(100, ct);
        while (Environment.TickCount64 - afterPingTick <= server.NonNativeScreenCacheTtlMs + 20)
            await Task.Delay(25, ct);

        var relClick = await client.CallAsync(new JsonObject
        {
            ["op"] = "mouse",
            ["action"] = "click",
            ["rx"] = 0.5,
            ["ry"] = 0.5,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(relClick));
        Assert.Equal(1390, (int?)relClick["x"]);
        Assert.Equal(632, (int?)relClick["y"]);
        Assert.Contains("input swipe 1390 632 1390 632 120", adb.ShellCommands);
    }

    [Fact]
    public async Task ProxyServerCloseProxyOnlyDoesNotForwardCloseToUpstream()
    {
        var ct = TestContext.Current.CancellationToken;
        int upstreamCloseCalls = 0;

        await using var upstream = new FakeGameServer(req =>
        {
            string op = (string?)req["op"] ?? "";
            if (op == "close")
            {
                Interlocked.Increment(ref upstreamCloseCalls);
                return new JsonObject { ["ok"] = true };
            }
            if (op == "ping")
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["protocol"] = 2,
                    ["kind"] = "client",
                    ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
                };
            }
            return new JsonObject { ["ok"] = true };
        });

        // 1) proxyOnly: true shuts down the proxy WITHOUT forwarding close to upstream.
        {
            var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
            await using var server = new AndroidProxyServer(new AndroidProxyOptions
            {
                Serial = "emulator-5554",
                RemotePort = 19135,
                RemoteToken = upstream.Token,
                StopVmOnClose = true,
                StopAppOnClose = "test.pkg",
                RunDir = _dir,
                Adb = adb,
            });
            await server.StartAsync(ct);
            await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            Assert.True(server.UpstreamConnected);

            var closeReply = await client.CallAsync(new JsonObject
            {
                ["op"] = "close",
                ["proxyOnly"] = true,
            }, Wait, ct);
            Assert.True(GameClient.IsOk(closeReply));
            Assert.True((bool?)closeReply["proxyOnly"]);

            await server.DisposeAsync().AsTask().WaitAsync(Wait, ct);
            await server.WaitForShutdownAsync(ct).WaitAsync(Wait, ct);
            Assert.Equal(0, Volatile.Read(ref upstreamCloseCalls));
            Assert.Empty(adb.KilledEmulators);
            Assert.Empty(adb.ForceStoppedApps);
            Assert.Empty(adb.Mappings);
            Assert.Null(server.DiscoveryFile);
        }

        // 2) Standard op: "close" (without proxyOnly) still forwards close to upstream.
        {
            var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
            await using var server = new AndroidProxyServer(new AndroidProxyOptions
            {
                Serial = "emulator-5554",
                RemotePort = 19135,
                RemoteToken = upstream.Token,
                RunDir = _dir,
                Adb = adb,
            });
            await server.StartAsync(ct);
            await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            Assert.True(server.UpstreamConnected);

            var closeReply = await client.CallAsync(new JsonObject { ["op"] = "close" }, Wait, ct);
            Assert.True(GameClient.IsOk(closeReply));

            await server.WaitForShutdownAsync(ct);
            Assert.Equal(1, Volatile.Read(ref upstreamCloseCalls));
        }
    }

    [Fact]
    public async Task ProxyServerManagerAudioForwardsBothOnAndMutedToUpstream()
    {
        var ct = TestContext.Current.CancellationToken;
        var audioReqs = new List<JsonObject>();
        var gate = new object();

        await using var upstream = new FakeGameServer(req =>
        {
            string op = (string?)req["op"] ?? "";
            if (op == "manager" && (string?)req["action"] == "audio")
            {
                lock (gate)
                    audioReqs.Add((JsonObject)req.DeepClone());
                return new JsonObject { ["ok"] = true };
            }
            if (op == "ping")
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["protocol"] = 2,
                    ["kind"] = "client",
                    ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
                };
            }
            return new JsonObject { ["ok"] = true };
        });

        var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            RemotePort = 19135,
            RemoteToken = upstream.Token,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        var ping = await client.CallAsync("ping", Wait, ct);
        Assert.True(GameClient.IsOk(ping));
        Assert.True(server.UpstreamConnected);

        var unmuteReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "audio",
            ["on"] = true,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(unmuteReply));
        Assert.True((bool?)unmuteReply["audio"]);
        Assert.False((bool?)unmuteReply["muted"]);
        Assert.False((bool?)unmuteReply["audioMuted"]);

        var muteReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "audio",
            ["on"] = false,
        }, Wait, ct);
        Assert.True(GameClient.IsOk(muteReply));
        Assert.False((bool?)muteReply["audio"]);
        Assert.True((bool?)muteReply["muted"]);
        Assert.True((bool?)muteReply["audioMuted"]);

        JsonObject[] forwarded;
        lock (gate)
            forwarded = [.. audioReqs];

        Assert.Equal(2, forwarded.Length);
        Assert.True((bool?)forwarded[0]["on"]);
        Assert.False((bool?)forwarded[0]["muted"]);
        Assert.False((bool?)forwarded[1]["on"]);
        Assert.True((bool?)forwarded[1]["muted"]);
    }

    [Fact]
    public async Task QueueBackpressureRejectsWholeBatchAndAllowsRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var gate = new ManualResetEventSlim();
        using var session = new FakeAndroidInputSession { Gate = gate };
        var adb = new MockAdbClient { InputSessionFactory = _ => session };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Task<JsonObject> Send() => client.CallAsync(new JsonObject
        {
            ["op"] = "manager", ["action"] = "input",
            ["events"] = new JsonArray([.. Enumerable.Range(0, 512)
                .Select(_ => (JsonNode)new JsonObject { ["t"] = "keydown", ["vk"] = 65 })]),
        }, Wait, ct);
        try
        {
            Assert.Equal(512, (int?)(await Send())["dispatched"]);
            Assert.Equal("input_busy", (string?)(await Send())["code"]);
        }
        finally { gate.Set(); }
        Assert.Equal(512, (await session.WaitForCommandsAsync(512, Wait, ct)).Length);
        Assert.True(GameClient.IsOk(await Send()));
        Assert.Equal(1024, (await session.WaitForCommandsAsync(1024, Wait, ct)).Length);
    }

    [Fact]
    public async Task InputBurstKeepsEdgesAndRejectsInvalidBatchesBeforeDispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession { SupportsMotionEvent = true };
        var adb = new MockAdbClient { InputSessionFactory = _ => session, PhysicalScreenSize = (1080, 2400) };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Task<JsonObject> Send(JsonArray events) => client.CallAsync(new JsonObject
        {
            ["op"] = "manager", ["action"] = "input", ["events"] = events,
        }, Wait, ct);
        Assert.Equal("invalid_arg", (string?)(await Send(JsonNode.Parse("""[{"t":"down"}]""")!.AsArray()))["code"]);
        Assert.Equal("invalid_arg", (string?)(await Send(JsonNode.Parse("""[{"t":"up","x":1,"y":2}]""")!.AsArray()))["code"]);
        var clicks = new JsonArray();
        for (int i = 0; i < 128; i++)
        {
            clicks.Add((JsonNode)new JsonObject { ["type"] = "down", ["x"] = i, ["y"] = 40 });
            clicks.Add((JsonNode)new JsonObject { ["type"] = "up" });
        }
        var invalid = (JsonArray)clicks.DeepClone();
        invalid.Add((JsonNode)new JsonObject { ["t"] = "oops" });
        Assert.Equal("invalid_arg", (string?)(await Send(invalid))["code"]);
        Assert.Equal("batch_too_large", (string?)(await Send(new JsonArray(new JsonNode?[513])))["code"]);
        Assert.Equal(256, (int?)(await Send(clicks))["dispatched"]);
        // Each tap has a minimum hold. Drain the burst before timing the chord acknowledgement.
        await session.WaitForCommandsAsync(256, TimeSpan.FromSeconds(20), ct);
        var keys = JsonNode.Parse("""[{"t":"keydown","vk":162},{"t":"keydown","vk":65},{"t":"keyup","vk":162},{"t":"keydown","vk":97},{"t":"char","c":49}]""")!.AsArray();
        Assert.True(GameClient.IsOk(await Send(keys)));
        string[] commands = await session.WaitForCommandsAsync(258, Wait, ct);
        for (int i = 0; i < 128; i++)
        {
            Assert.Equal($"cmd input touchscreen motionevent DOWN {i} 40", commands[i * 2]);
            Assert.Equal($"cmd input touchscreen motionevent UP {i} 40", commands[i * 2 + 1]);
        }
        Assert.Equal("cmd input keycombination 113 29", commands[256]);
        Assert.Equal("cmd input text 1", commands[257]);
    }

    private static Task<JsonObject> SendManagerInput(GameClient client, string events, CancellationToken ct) =>
        client.CallAsync(new JsonObject
        {
            ["op"] = "manager", ["action"] = "input", ["events"] = JsonNode.Parse(events),
        }, Wait, ct);

    [Fact]
    public async Task ManagerInputMapsFiveButtonsAndIgnoresOnlyMiddleEdges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "test-device", RunDir = _dir, Adb = new MockAdbClient { InputSessionFactory = _ => session },
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var reply = await SendManagerInput(client, """
            [
              {"t":"button","button":"right","down":true}, {"t":"button","button":"right","down":false},
              {"t":"down","button":"x1"}, {"t":"up","button":"x1"},
              {"t":"button","button":"x2","down":true}, {"t":"button","button":"x2","down":false},
              {"t":"button","button":"left","down":true,"x":20,"y":40},
              {"t":"button","button":"middle","down":true,"x":50,"y":60}, {"t":"up","button":"middle"},
              {"t":"button","button":"left","down":false}, {"t":"raw","dx":1,"dy":2}
            ]
            """, ct);
        Assert.True(GameClient.IsOk(reply));
        Assert.Equal(5, (int?)reply["dispatched"]);
        Assert.Equal(2, (int?)reply["ignoredButtons"]);
        Assert.Equal(1, (int?)reply["ignoredRaw"]);
        Assert.Equal(new[]
        {
            "cmd input keyevent --async 4", "cmd input keyevent --async 4", "cmd input keyevent --async 125",
            "cmd input touchscreen motionevent DOWN 20 40", "cmd input touchscreen motionevent UP 20 40",
        }, await session.WaitForCommandsAsync(5, Wait, ct));
    }

    [Fact]
    public async Task ManagerInputRejectsMalformedBatchesBeforeAnyStateOrDeviceChange()
    {
        var ct = TestContext.Current.CancellationToken;
        var adb = new MockAdbClient();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "test-device", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        adb.ShellCommands.Clear();
        string[] malformed =
        [
            """{"t":"button","button":"x3","down":true}""", """{"t":"up","button":"unknown"}""",
            """{"t":"button","button":"middle"}""", """{"t":"button","button":"right","down":1}""",
            """{"t":"key"}""", """{"t":"keydown","vk":"65"}""", """{"t":"keyup","vk":255}""",
            """{"t":"key","vk":65,"down":"true"}""", """{"t":"key","vk":65,"repeat":1}""",
            """{"t":"keydown","key":"unknown"}""", """{"t":"keyup","code":-1}""",
            """{"t":"char"}""", """{"t":"char","c":0}""", """{"t":"char","c":65536}""",
            """{"t":"char","text":""}""", """{"t":"char","c":"A"}""",
            """{"t":"wheel"}""", """{"t":"wheel","notches":"1"}""", """{"t":"wheel","notches":0}""",
            """{"t":"wheel","notches":0.5}""", """{"t":"wheel","deltaY":-2147483648}""",
            """{"t":"wheel","x":30,"notches":1}""", """{"t":"wheel","notches":2147483647}""",
        ];
        foreach (string tail in malformed)
        {
            var reply = await SendManagerInput(client, $$"""
                [{"t":"move","x":10,"y":20},{"t":"keydown","vk":65},{"t":"keydown","vk":162},{{tail}}]
                """, ct);
            Assert.Equal("invalid_arg", (string?)reply["code"]);
        }
        Assert.Equal("invalid_arg", (string?)(await SendManagerInput(client, """[{"t":"down"}]""", ct))["code"]);
        Assert.DoesNotContain(adb.ShellCommands, s => s.StartsWith("input ", StringComparison.Ordinal));
        var valid = await SendManagerInput(client, """
            [{"t":"keydown","vk":66},{"t":"down","button":"x2"},{"t":"up","button":"x2"}]
            """, ct);
        Assert.Equal(2, (int?)valid["dispatched"]);
        Assert.Equal(new[] { "input keyevent 30", "input keyevent 125" },
            adb.ShellCommands.Where(s => s.StartsWith("input ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ManagerInputDuplicateDownPreservesActiveGesture()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "test-device", RunDir = _dir, Adb = new MockAdbClient { InputSessionFactory = _ => session },
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Task<JsonObject> Send(string events) => SendManagerInput(client, events, ct);
        Assert.Equal("invalid_arg", (string?)(await Send("""[{"t":"down","x":1,"y":2},{"t":"down"}]"""))["code"]);
        Assert.True(GameClient.IsOk(await Send("""[{"t":"down","x":10,"y":20}]""")));
        var duplicate = await Send("""
            [{"t":"move","x":30,"y":40},{"t":"button","button":"left","down":true,"x":50,"y":60}]
            """);
        Assert.Equal("invalid_arg", (string?)duplicate["code"]);
        Assert.True(GameClient.IsOk(await Send("""[{"t":"up"}]""")));
        Assert.Equal(new[]
        {
            "cmd input touchscreen motionevent DOWN 10 20", "cmd input touchscreen motionevent UP 10 20",
        }, await session.WaitForCommandsAsync(2, Wait, ct));
    }

    [Fact]
    public async Task ManagerInputModifiersAndTouchResetOnReleaseAndAttachedDisconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession();
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "test-device", RunDir = _dir, Adb = new MockAdbClient { InputSessionFactory = _ => session },
        });
        await server.StartAsync(ct);
        await using (var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct))
        {
            Assert.True(GameClient.IsOk(await client.CallAsync(new JsonObject
            {
                ["op"] = "manager", ["action"] = "attach",
            }, Wait, ct)));
            var reply = await SendManagerInput(client, """
                [
                  {"t":"keydown","vk":162},{"t":"keydown","vk":65},{"t":"char","c":1},{"t":"key","vk":162},
                  {"t":"keydown","vk":161},{"t":"keydown","vk":50},{"t":"char","c":64},{"t":"keyup","vk":161},
                  {"t":"key","vk":163,"down":true},{"t":"key","vk":65,"down":true},
                  {"t":"down","x":11,"y":22},{"t":"release"},
                  {"t":"keydown","vk":99},{"t":"char","c":51},
                  {"t":"keydown","vk":163},{"t":"keydown","vk":160},{"t":"down","x":33,"y":44}
                ]
                """, ct);
            Assert.True(GameClient.IsOk(reply));
            Assert.Equal(6, (int?)reply["dispatched"]);
        }
        await session.WaitForCommandsAsync(8, Wait, ct); // CANCEL follows the attached socket closing.
        await using var next = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        Assert.Empty((await next.CallAsync("state", Wait, ct))["held"]!["keys"]!.AsArray());
        Assert.True(GameClient.IsOk(await SendManagerInput(next, """[{"t":"keydown","vk":65}]""", ct)));
        Assert.Equal(new[]
        {
            "cmd input keycombination 113 29", "cmd input text @", "cmd input keycombination 114 29",
            "cmd input touchscreen motionevent DOWN 11 22", "cmd input touchscreen motionevent CANCEL 11 22",
            "cmd input text 3", "cmd input touchscreen motionevent DOWN 33 44",
            "cmd input touchscreen motionevent CANCEL 33 44", "cmd input keyevent --async 29",
        }, await session.WaitForCommandsAsync(9, Wait, ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagerInputReportsFailedKeyCombinationWithoutInjectingPlainKey(bool persistent)
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession { SupportsKeyCombination = false };
        var adb = new MockAdbClient
        {
            InputSessionFactory = _ => persistent ? session : null,
            CustomShell = cmd => cmd.StartsWith("input keycombination ", StringComparison.Ordinal) ? (1, "", "unsupported") : null,
        };
        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "test-device", RunDir = _dir, Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);
        var reply = await SendManagerInput(client, """
            [{"t":"keydown","vk":162},{"t":"keydown","vk":65},{"t":"release"}]
            """, ct);
        Assert.False(GameClient.IsOk(reply));
        Assert.Equal("unsupported", (string?)reply["code"]);
        Assert.Contains("keycombination", (string?)reply["error"]);
        if (persistent)
            Assert.Equal(new[] { "cmd input keycombination 113 29" }, session.SnapshotCommands());
        else
            Assert.Equal(new[] { "input keycombination 113 29" },
                adb.ShellCommands.Where(s => s.StartsWith("input ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ProxyServerManagerInputFastSingleBatchDragPreservesDownMoveUpOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession { SupportsMotionEvent = true };
        var adb = new MockAdbClient
        {
            DiscoveredEndpoint = null,
            PhysicalScreenSize = (1080, 2400),
            InputSessionFactory = _ => session,
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adb,
        });
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        // Single batch: down -> move -> up must deliver DOWN, MOVE, UP in order (never dropping MOVE).
        var dragReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "input",
            ["events"] = new JsonArray(
                new JsonObject { ["t"] = "down", ["button"] = "left", ["x"] = 200, ["y"] = 400 },
                new JsonObject { ["t"] = "move", ["x"] = 500, ["y"] = 420 },
                new JsonObject { ["t"] = "up", ["button"] = "left", ["x"] = 600, ["y"] = 450 }),
        }, Wait, ct);
        Assert.True(GameClient.IsOk(dragReply));

        string[] cmds = await session.WaitForCommandsAsync(3, Wait, ct);
        Assert.Equal(new[]
        {
            "cmd input touchscreen motionevent DOWN 200 400",
            "cmd input touchscreen motionevent MOVE 500 420",
            "cmd input touchscreen motionevent UP 600 450",
        }, cmds);

        // Single batch: down -> up at different coordinates synthesizes MOVE before UP.
        var synthDragReply = await client.CallAsync(new JsonObject
        {
            ["op"] = "manager",
            ["action"] = "input",
            ["events"] = new JsonArray(
                new JsonObject { ["t"] = "down", ["button"] = "left", ["x"] = 100, ["y"] = 200 },
                new JsonObject { ["t"] = "up", ["button"] = "left", ["x"] = 400, ["y"] = 500 }),
        }, Wait, ct);
        Assert.True(GameClient.IsOk(synthDragReply));

        cmds = await session.WaitForCommandsAsync(6, Wait, ct);
        Assert.Equal(new[]
        {
            "cmd input touchscreen motionevent DOWN 100 200",
            "cmd input touchscreen motionevent MOVE 400 500",
            "cmd input touchscreen motionevent UP 400 500",
        }, cmds[3..6]);
    }

    [Fact]
    public async Task ProxyServerManagerInputShiftKeyInjectsShiftedCharOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = new FakeAndroidInputSession();
        var adb = new MockAdbClient
        {
            DiscoveredEndpoint = null,
            PhysicalScreenSize = (1080, 2400),
            InputSessionFactory = _ => session,
        };

        await using var server = new AndroidProxyServer(new AndroidProxyOptions
        {
            Serial = "emulator-5554",
            AutoDiscover = true,
            RunDir = _dir,
            Adb = adb,
        });
        server.CharDedupWindowMs = 2000;
        await server.StartAsync(ct);
        await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

        async Task<JsonObject> SendEventsAsync(params JsonObject[] events)
        {
            var reply = await client.CallAsync(new JsonObject
            {
                ["op"] = "manager",
                ["action"] = "input",
                ["events"] = new JsonArray([.. events]),
            }, Wait, ct);
            Assert.True(GameClient.IsOk(reply));
            return reply;
        }

        // Hold Shift + vk=0x32 ('2') + char='@' -> injects ONLY '@' (never '2@').
        var shiftAtReply = await SendEventsAsync(
            new JsonObject { ["t"] = "key", ["vk"] = 0x10, ["down"] = true },
            new JsonObject { ["t"] = "key", ["vk"] = 0x32, ["down"] = true },
            new JsonObject { ["t"] = "char", ["c"] = (int)'@' },
            new JsonObject { ["t"] = "key", ["vk"] = 0x32, ["down"] = false });
        Assert.Equal(1, (int?)shiftAtReply["dispatched"]);

        // Still holding Shift + vk=0x41 ('A') + char='A' -> injects 'A' (never lowercase 'a' keyevent).
        var shiftUpperAReply = await SendEventsAsync(
            new JsonObject { ["t"] = "key", ["vk"] = 0x41, ["down"] = true },
            new JsonObject { ["t"] = "char", ["c"] = (int)'A' },
            new JsonObject { ["t"] = "key", ["vk"] = 0x41, ["down"] = false });
        Assert.Equal(1, (int?)shiftUpperAReply["dispatched"]);

        // Release Shift -> unshifted 'A' dispatches normal Android keyevent 29.
        var releaseAndNormalReply = await SendEventsAsync(
            new JsonObject { ["t"] = "key", ["vk"] = 0x10, ["down"] = false },
            new JsonObject { ["t"] = "key", ["vk"] = 0x41, ["down"] = true },
            new JsonObject { ["t"] = "char", ["c"] = (int)'a' });
        Assert.Equal(1, (int?)releaseAndNormalReply["dispatched"]);

        string[] cmds = await session.WaitForCommandsAsync(3, Wait, ct);
        Assert.Equal(new[]
        {
            "cmd input text @",
            "cmd input text A",
            "cmd input keyevent --async 29",
        }, cmds);
    }

    [Fact]
    public void AdbClientValidationHelpersRejectShellInjectionAndQuotePosixSingle()
    {
        Assert.True(AdbClient.IsValidPackageName("com.mojang.minecraftpe"));
        Assert.True(AdbClient.IsValidPackageName("org.levimc.launcher"));
        Assert.False(AdbClient.IsValidPackageName("com.foo;id"));
        Assert.False(AdbClient.IsValidPackageName("com.foo$(id)"));
        Assert.False(AdbClient.IsValidPackageName("com.foo`id`"));
        Assert.False(AdbClient.IsValidPackageName("com.foo bar"));
        Assert.False(AdbClient.IsValidPackageName("singleword"));
        Assert.False(AdbClient.IsValidPackageName(""));
        Assert.False(AdbClient.IsValidPackageName(null));

        Assert.True(AdbClient.IsValidPropKey("ro.build.version.release"));
        Assert.True(AdbClient.IsValidPropKey("ro.product.cpu.abi"));
        Assert.True(AdbClient.IsValidPropKey("persist.sys.my-prop_1"));
        Assert.False(AdbClient.IsValidPropKey("ro.a;id"));
        Assert.False(AdbClient.IsValidPropKey("ro.a$(id)"));
        Assert.False(AdbClient.IsValidPropKey("ro.a`id`"));
        Assert.False(AdbClient.IsValidPropKey("ro.a b"));
        Assert.False(AdbClient.IsValidPropKey("ro.a'b"));
        Assert.False(AdbClient.IsValidPropKey(""));
        Assert.False(AdbClient.IsValidPropKey(null));

        Assert.Equal("'hello'", AdbClient.QuotePosixSingle("hello"));
        Assert.Equal("'a'\\''b'", AdbClient.QuotePosixSingle("a'b"));
        Assert.Equal("'; rm -rf /'", AdbClient.QuotePosixSingle("; rm -rf /"));
        Assert.Equal("'$(id)'", AdbClient.QuotePosixSingle("$(id)"));

        var adb = new AdbClient("adb");
        Assert.Throws<ArgumentException>(() => adb.GetProp("emulator-5554", "ro.a;id"));
        Assert.Throws<ArgumentException>(() => adb.HasPackage("emulator-5554", "com.foo$(id)"));
    }

    [Fact]
    public void AndroidSdkInstallerValidateDownloadUrlEnforcesHttpsExceptLoopback()
    {
        string? prev = Environment.GetEnvironmentVariable("BEDD_ALLOW_INSECURE_HTTP");
        try
        {
            Environment.SetEnvironmentVariable("BEDD_ALLOW_INSECURE_HTTP", null);

            AndroidSdkInstaller.ValidateDownloadUrl("https://dl.google.com/android/repository/platform-tools.zip");
            AndroidSdkInstaller.ValidateDownloadUrl("http://127.0.0.1:18080/repo.xml");
            AndroidSdkInstaller.ValidateDownloadUrl("http://localhost:18080/repo.xml");
            AndroidSdkInstaller.ValidateDownloadUrl("http://[::1]:18080/repo.xml");

            Assert.Throws<InvalidOperationException>(() =>
                AndroidSdkInstaller.ValidateDownloadUrl("http://example.com/platform-tools.zip"));
            Assert.Throws<InvalidOperationException>(() =>
                AndroidSdkInstaller.ValidateDownloadUrl("file:///C:/temp/platform-tools.zip"));
            Assert.Throws<InvalidOperationException>(() =>
                AndroidSdkInstaller.ValidateDownloadUrl("ftp://example.com/platform-tools.zip"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEDD_ALLOW_INSECURE_HTTP", prev);
        }
    }

    [Fact]
    public void AndroidModDeployResolveRepoRejectsInvalidFormats()
    {
        Assert.Equal("Bedrock-OSS/BeDD", AndroidModDeploy.ResolveRepo("Bedrock-OSS/BeDD"));
        Assert.Equal("my.org/my_repo-1", AndroidModDeploy.ResolveRepo("my.org/my_repo-1"));

        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("../evil"));
        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("a/b/c"));
        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("owner/repo?x=1"));
        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("owner/.."));
        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("./repo"));
        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("owner/repo#frag"));
        Assert.Throws<CliError>(() => AndroidModDeploy.ResolveRepo("onlyone"));
    }

    [Fact]
    public async Task ProxyServerPingReturnsOpNameArraysAndFiltersLegacyStream()
    {
        var ct = TestContext.Current.CancellationToken;

        static void AssertModesAreOpNameArrays(JsonObject ping)
        {
            var modes = Assert.IsType<JsonObject>(ping["modes"]);
            Assert.NotEmpty(modes);
            foreach (var kv in modes)
            {
                var arr = Assert.IsType<JsonArray>(kv.Value);
                foreach (var item in arr)
                {
                    var val = Assert.IsAssignableFrom<JsonValue>(item);
                    Assert.True(val.TryGetValue(out string? opName));
                    Assert.False(string.IsNullOrWhiteSpace(opName));
                    Assert.NotEqual("stream", opName);
                }
            }
        }

        // 1) ADB-only mode returns JsonArray op lists (never booleans).
        {
            var adb = new MockAdbClient();
            await using var server = new AndroidProxyServer(new AndroidProxyOptions
            {
                Serial = "emulator-5554",
                RunDir = _dir,
                Adb = adb,
            });
            await server.StartAsync(ct);
            await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            AssertModesAreOpNameArrays(ping);
            Assert.Empty(Assert.IsType<JsonArray>(ping["modes"]!["bedboo"]));
            Assert.Contains(Assert.IsType<JsonArray>(ping["modes"]!["input"]), n => (string?)n == "screenshot");
            Assert.Contains(Assert.IsType<JsonArray>(ping["modes"]!["ui"]), n => (string?)n == "ui");
        }

        // 2) Hybrid mode with native array-based modes returns JsonArray op lists (never booleans).
        {
            await using var upstream = new FakeGameServer(req => (string?)req["op"] switch
            {
                "ping" => new JsonObject
                {
                    ["ok"] = true,
                    ["protocol"] = 2,
                    ["kind"] = "client",
                    ["ops"] = new JsonArray("tap", "stream", "screenshot"),
                    ["modes"] = new JsonObject
                    {
                        ["bedboo"] = new JsonArray("world", "slot", "look", "stream"),
                        ["input"] = new JsonArray("stream", "release", "flush", "window", "screenshot"),
                        ["ui"] = new JsonArray("ui", "stream", "oreui"),
                    },
                    ["client"] = new JsonObject { ["width"] = 1280, ["height"] = 720 },
                },
                _ => new JsonObject { ["ok"] = true },
            });

            var adb = new MockAdbClient { ForwardReturnPort = upstream.Port };
            await using var server = new AndroidProxyServer(new AndroidProxyOptions
            {
                Serial = "emulator-5554",
                RemotePort = 19135,
                RemoteToken = upstream.Token,
                RunDir = _dir,
                Adb = adb,
            });
            await server.StartAsync(ct);
            await using var client = await GameClient.ConnectAsync(server.Endpoint!, Wait, ct);

            var ping = await client.CallAsync("ping", Wait, ct);
            Assert.True(GameClient.IsOk(ping));
            Assert.True((bool?)ping["upstreamConnected"]);
            var ops = Assert.IsType<JsonArray>(ping["ops"]);
            Assert.DoesNotContain(ops, n => (string?)n == "stream");
            Assert.Contains(ops, n => (string?)n == "tap");
            Assert.Contains(ops, n => (string?)n == "screenshot");
            AssertModesAreOpNameArrays(ping);
            Assert.Contains(Assert.IsType<JsonArray>(ping["modes"]!["bedboo"]), n => (string?)n == "world");
            Assert.Contains(Assert.IsType<JsonArray>(ping["modes"]!["input"]), n => (string?)n == "key");
            Assert.Contains(Assert.IsType<JsonArray>(ping["modes"]!["ui"]), n => (string?)n == "oreui");
        }
    }
}
