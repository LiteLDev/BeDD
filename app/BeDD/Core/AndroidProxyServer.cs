using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Xml;
using System.Xml.Linq;

namespace BeDD.Core;

public sealed record AndroidProxyOptions
{
    public required string Serial { get; init; }
    public int? RemotePort { get; init; }
    public string? RemoteToken { get; init; }
    public string Label { get; init; } = "";
    public bool HideFromManager { get; init; } = false;
    internal bool ReplaceExisting { get; init; }
    internal TimeSpan? IdleTimeout { get; init; }
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public string? RunDir { get; init; }
    public string? Token { get; init; }
    public IAdbClient? Adb { get; init; }
    public Action<string>? Log { get; init; }
    public string TargetMode { get; init; } = "";
    public string AvdName { get; init; } = "";
    public bool AutoDiscover { get; init; } = false;
    public bool StopVmOnClose { get; init; } = false;
    public string? StopAppOnClose { get; init; } = null;
    public IEmulatorWindowController? EmulatorWindow { get; init; }
    public int? InitialRenderDistance { get; init; } = null;
}

// Host-side BeDD v2 WebSocket server bridging a local loopback endpoint to an Android device
// via ADB (ADB-only mode) and optionally an Android native BeDD WS server via `adb forward` (hybrid mode).
public sealed class AndroidProxyServer : IAsyncDisposable
{
    public const string BridgeVersion = "android-bridge-0.2.0";
    public const int DefaultClickHoldMs = 120;
    private const int MaxHandshakeBytes = 16 << 10;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private static readonly Regex BoundsRegex = new(@"^\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]$", RegexOptions.CultureInvariant);

    private readonly AndroidProxyOptions _options;
    private readonly IAdbClient _adb;
    private readonly IEmulatorWindowController _emulatorWindow;
    private readonly string _runDir;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _abortClients = new();
    private readonly ConcurrentDictionary<TcpClient, Task> _clientTasks = new();
    private readonly TaskCompletionSource _shutdownTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<WebSocket> _clients = [];
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _clientSendGates = new();
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _tapSubscribers = new();
    private readonly object _tapLock = new();
    private readonly Channel<(WebSocketMessageType Type, byte[] Payload)> _tapChannel =
        Channel.CreateBounded<(WebSocketMessageType, byte[])>(new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    private readonly SemaphoreSlim _upstreamGate = new(1, 1);
    private long _nextUiRevision;

    private sealed class UiSession
    {
        public UiObservation? Current;
        public readonly AndroidUiHistory History = new();
    }
    private readonly object _stateLock = new();
    private readonly HashSet<string> _heldKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _managerAttached;
    private WebSocket? _managerWs;
    private nint _cloakedHwnd;
    private bool _audioMuted;
    private int _cachedScreenWidth;
    private int _cachedScreenHeight;
    private long _cachedScreenTickMs;
    private bool _cachedScreenFromNative;
    internal long NonNativeScreenCacheTtlMs { get; set; } = 2500;
    private string? _cachedAndroidVersion;
    private string? _cachedAbi;
    private long _cachedFocusTickMs;
    private string _cachedFocus = "";
    private int _cachedDumpsysWidth;
    private int _cachedDumpsysHeight;
    private const long FocusCacheTtlMs = 3000;
    private const int MaxInputQueueSize = 1024;
    private readonly object _batchLock = new();
    private int _mgrControl;
    private const int MinTapHoldMs = 60;
    internal int CharDedupWindowMs { get; set; } = 250;

    private static readonly string[] BedbooModeOps =
        ["world", "look", "input", "slot", "action", "button", "settings", "send", "stack", "timescale", "join", "tap"];
    private static readonly string[] InputModeOps =
        ["key", "text", "mouse", "raw", "release", "flush", "focus", "window", "screenshot"];
    private static readonly string[] UiModeBaseOps = ["ui"];
    private static readonly string[] ProxyFeatures = ["steps", "wait", "uiSince", "uiFind"];

    private enum ManagerInputKind
    {
        TouchDown,
        TouchMove,
        TouchUp,
        TouchCancel,
        Swipe,
        Scroll,
        Chord,
        KeyEvent,
        Text,
    }

    private readonly record struct ManagerInputAction(
        ManagerInputKind Kind,
        int X1 = 0,
        int Y1 = 0,
        int X2 = 0,
        int Y2 = 0,
        int Param = 0,
        string? Text = null,
        TaskCompletionSource<bool>? ChordResult = null);

    private long _syntheticCount;
    private int _mgrPointerX;
    private int _mgrPointerY;
    private bool _mgrHasPointer;
    private bool _mgrPointerDown;
    private bool _mgrMovedSinceDown;
    private int _mgrDownX;
    private int _mgrDownY;
    private long _mgrDownTimeMs;
    private bool _mgrShiftDown;
    private int _mgrLastKeyDownVk = -1;
    private long _mgrLastKeyDownTickMs;

    private IAndroidInputSession? _inputSession;
    private bool _inputSessionProbed;
    private readonly object _inputQueueLock = new();
    private readonly Queue<ManagerInputAction> _inputQueue = new();
    private readonly SemaphoreSlim _inputSignal = new(0);
    private Task? _inputWorkerTask;
    private bool _hasPendingTouchMove;
    private int _pendingTouchMoveX;
    private int _pendingTouchMoveY;
    private bool _workerTouchIsDown;
    private long _workerTouchDownTickMs;
    private bool _useAsyncKeyEvent = true;

    private Task _acceptLoop = Task.CompletedTask;
    private Task _tapPumpLoop = Task.CompletedTask;
    private Task _autoDiscoverLoop = Task.CompletedTask;
    private volatile GameClient? _upstream;
    private bool _initialRenderDistanceSent;
    private int _effectiveRemotePort;
    private volatile string? _effectiveRemoteToken;
    private volatile string? _discoverySource;
    private volatile AdbForward? _ownedForward;
    private string? _discoveryFile;
    private long _idleSince;
    private bool _started;
    private int _stopped;
    private volatile bool _retireOnly;
    private int _lastDownX;
    private int _lastDownY;
    private bool _hasDown;

    public AndroidProxyServer(AndroidProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Serial))
            throw new ArgumentException("serial is required", nameof(options));
        _options = options;
        _adb = options.Adb ?? new AdbClient();
        _emulatorWindow = options.EmulatorWindow
            ?? (options.Adb is null || options.Adb is AdbClient
                ? new Win32EmulatorWindowController()
                : NullEmulatorWindowController.Instance);
        _runDir = options.RunDir ?? Paths.Run;
        _effectiveRemotePort = options.RemotePort is > 0 ? options.RemotePort.Value : 0;
        _effectiveRemoteToken = options.RemoteToken;
        string rawMode = options.TargetMode.Trim().ToLowerInvariant();
        TargetMode = rawMode switch
        {
            "vm" or "emulator" => "vm",
            "device" or "physical" => "device",
            _ => options.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) ? "vm" : "device",
        };
        Token = string.IsNullOrWhiteSpace(options.Token)
            ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))
            : options.Token.Trim();
    }

    public string Serial => _options.Serial;
    public string TargetMode { get; }
    public string AvdName => _options.AvdName;
    public string Token { get; }
    public int Port { get; private set; }
    public string Url => $"ws://127.0.0.1:{Port}/v1";
    public bool IsHybrid => Volatile.Read(ref _effectiveRemotePort) > 0;
    public string BridgeMode => IsHybrid ? "hybrid" : "adb";
    public string? DiscoverySource => _discoverySource;
    public int ForwardedLocalPort => _ownedForward?.LocalPort ?? 0;
    public bool UpstreamConnected => _upstream?.IsOpen == true;
    public string? DiscoveryFile => _discoveryFile;
    public GameEndpoint? Endpoint { get; private set; }

    public async Task StartAsync(CancellationToken cancel = default)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        try
        {
            NativeModEndpoint? discovered = null;
            if (!IsHybrid && _options.AutoDiscover)
            {
                try
                {
                    discovered = _adb.DiscoverNativeEndpoint(Serial);
                    if (discovered is not { Port: > 0 })
                        _options.Log?.Invoke("no native BeDD endpoint auto-discovered; staying in adb mode");
                }
                catch (Exception e)
                {
                    _options.Log?.Invoke($"native endpoint auto-discovery failed: {e.Message}; staying in adb mode");
                }
            }

            if (IsHybrid || discovered is { Port: > 0 })
                await TryConnectUpstreamAsync(cancel, discovered).ConfigureAwait(false);

            // Stop must see all published loops and the discovery file, or none of them.
            lock (_lifecycleLock)
            {
                cancel.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopped) != 0, this);
                _idleSince = Environment.TickCount64;
                _tapPumpLoop = Task.Run(() => TapPumpLoopAsync(_stop.Token));
                _acceptLoop = Task.Run(() => AcceptLoopAsync(_stop.Token));
                if (_options.ReplaceExisting)
                {
                    var previous = ProxyRegistration.Publish(_runDir, Serial, () => Endpoint = WriteDiscoveryFile());
                    foreach (var old in previous)
                        _ = ClosePreviousProxyAsync(old);
                }
                else
                    Endpoint = WriteDiscoveryFile();
                _started = true;
                if (_options.IdleTimeout is { } timeout)
                    _ = ExpireWhenIdleAsync(timeout, _stop.Token);
                if (_options.AutoDiscover)
                    _autoDiscoverLoop = Task.Run(() => AutoDiscoverLoopAsync(_stop.Token));
            }
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ClosePreviousProxyAsync(GameEndpoint old)
    {
        // A stale PID must never authorize killing another process. Only the authenticated
        // endpoint can retire itself. In particular, do not stop its VM or game.
        try
        {
            var timeout = TimeSpan.FromSeconds(2);
            await using var client = await GameClient.ConnectAsync(old, timeout).ConfigureAwait(false);
            await client.CallAsync(new JsonObject { ["op"] = "close", ["proxyOnly"] = true }, timeout)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _options.Log?.Invoke($"could not retire proxy {old.Pid}: {e.Message}");
        }
    }

    private async Task ExpireWhenIdleAsync(TimeSpan timeout, CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds, 10, 10000)), cancel)
                    .ConfigureAwait(false);
                lock (_clients)
                {
                    if (_clients.Count != 0 || Environment.TickCount64 - _idleSince < timeout.TotalMilliseconds)
                        continue;
                }
                await StopInternalAsync(proxyOnly: true).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    public Task WaitForShutdownAsync(CancellationToken cancel = default) =>
        _shutdownTcs.Task.WaitAsync(cancel);

    public Task StopAsync() => StopInternalAsync(proxyOnly: false);

    private Task StopInternalAsync(bool proxyOnly, bool closeUpstream = false)
    {
        if (proxyOnly)
            _retireOnly = true;
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _stopped) != 0)
                return _shutdownTcs.Task;
            Volatile.Write(ref _stopped, 1);
        }
        _ = CompleteShutdownAsync(closeUpstream);
        return _shutdownTcs.Task;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task CompleteShutdownAsync(bool closeUpstream)
    {
        try
        {
            try
            {
                await StopCoreAsync(closeUpstream).ConfigureAwait(false);
            }
            finally
            {
                DeleteDiscoveryFile();
                _stop.Dispose();
                _abortClients.Dispose();
                _upstreamGate.Dispose();
            }
            _shutdownTcs.TrySetResult();
        }
        catch (Exception e)
        {
            _shutdownTcs.TrySetException(e);
        }
    }

    private static async Task CloseClientOutputAsync(WebSocket ws, SemaphoreSlim gate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "proxy stopping", timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException or SocketException or InvalidOperationException)
        {
        }
    }

    private async Task DrainClientsAsync()
    {
        // The accept loop has exited. A handshake finishing after this snapshot sends
        // its own close frame; all accepted TCP connections are included in the drain.
        var clients = _clientTasks.ToArray();
        await Task.WhenAll(_clientSendGates.ToArray().Select(pair => CloseClientOutputAsync(pair.Key, pair.Value)))
            .ConfigureAwait(false);
        var drained = Task.WhenAll(clients.Select(pair => pair.Value));
        try
        {
            await drained.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _abortClients.Cancel();
            foreach (var (tcp, task) in clients)
            {
                if (!task.IsCompleted)
                    tcp.Dispose();
            }
            // A synchronous device operation can outlive its transport.
            try { await drained.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception) { }
        }
        catch (Exception) { }
    }

    private async Task StopCoreAsync(bool closeUpstream)
    {
        _stop.Cancel();
        _tapChannel.Writer.TryComplete();
        try { _listener.Stop(); }
        catch (SocketException) { }

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        await DrainClientsAsync().ConfigureAwait(false);

        try
        {
            await Task.WhenAll(_tapPumpLoop, _autoDiscoverLoop).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        IAndroidInputSession? inputSession;
        Task? inputWorker;
        lock (_inputQueueLock)
        {
            inputSession = _inputSession;
            _inputSession = null;
            _inputSessionProbed = true;
            inputWorker = _inputWorkerTask;
            _inputWorkerTask = null;
            _inputQueue.Clear();
            _hasPendingTouchMove = false;
        }
        try
        {
            inputSession?.Dispose();
        }
        catch (Exception)
        {
        }
        if (inputWorker is not null)
        {
            try
            {
                await inputWorker.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        try
        {
            _inputSignal.Dispose();
        }
        catch (Exception)
        {
        }

        await _upstreamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (closeUpstream && !_retireOnly && _upstream is { IsOpen: true } up)
            {
                try
                {
                    await up.CallAsync(new JsonObject { ["op"] = "close" }, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (Exception) { }
            }
            try { await DisposeUpstreamLockedAsync().ConfigureAwait(false); }
            catch (Exception) { }
            ReleaseForwardLocked();
        }
        finally
        {
            _upstreamGate.Release();
        }

        _tapSubscribers.Clear();
        _clientSendGates.Clear();

        RestoreCloakedWindow();

        if (_started && !_retireOnly)
        {
            if (!string.IsNullOrWhiteSpace(_options.StopAppOnClose))
            {
                try
                {
                    _adb.ForceStopApp(Serial, _options.StopAppOnClose.Trim());
                }
                catch (Exception e)
                {
                    _options.Log?.Invoke($"force-stop '{_options.StopAppOnClose}' failed: {e.Message}");
                }
            }

            if (_options.StopVmOnClose && TargetMode == "vm")
            {
                try
                {
                    _adb.EmuKill(Serial);
                }
                catch (Exception e)
                {
                    _options.Log?.Invoke($"emu kill '{Serial}' failed: {e.Message}");
                }
            }
        }
    }

    private string BuildInstanceName()
    {
        string prefix = TargetMode == "vm" ? "android-vm" : "android-device";
        return string.IsNullOrWhiteSpace(_options.AvdName)
            ? $"{prefix}:{Serial}"
            : $"{prefix}:{_options.AvdName.Trim()}@{Serial}";
    }

    private GameEndpoint WriteDiscoveryFile()
    {
        Directory.CreateDirectory(_runDir);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        int pid = Environment.ProcessId;
        string path = Path.Combine(_runDir, pid.ToString(CultureInfo.InvariantCulture) + ".json");
        var ep = new GameEndpoint
        {
            Protocol = 2,
            Kind = "client",
            HideFromManager = _options.HideFromManager,
            Pid = pid,
            Url = Url,
            Token = Token,
            Instance = BuildInstanceName(),
            InstanceDir = "",
            Label = _options.Label,
            ModVersion = BridgeVersion,
            ProcessStartUtcTicks = process.StartTime.ToUniversalTime().Ticks,
            StartedAt = DateTimeOffset.UtcNow,
            File = path,
        };
        string json = JsonSerializer.Serialize(ep, DiscoveryJson.Default.GameEndpoint);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
        _discoveryFile = path;
        return ep;
    }

    private void DeleteDiscoveryFile()
    {
        string? file = Interlocked.Exchange(ref _discoveryFile, null);
        if (file is null)
            return;
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Forward ownership only changes under _upstreamGate. ADB removes by local port,
    // so a duplicate listener (even on a different device) is unsafe to remove or reuse.
    private bool IsCurrentForwardLocked(AdbForward owned)
    {
        try
        {
            bool found = false;
            foreach (var entry in _adb.ListForwards())
            {
                if (entry.LocalPort != owned.LocalPort)
                    continue;
                if (found || entry != owned)
                    return false;
                found = true;
            }
            return found;
        }
        catch (Exception e)
        {
            _options.Log?.Invoke($"could not verify adb forward tcp:{owned.LocalPort}: {e.Message}");
            return false;
        }
    }

    private void ReleaseForwardLocked()
    {
        var owned = _ownedForward;
        _ownedForward = null;
        if (owned is null || !IsCurrentForwardLocked(owned))
            return;
        try
        {
            _adb.RemoveForward(owned.Serial, owned.LocalPort);
        }
        catch (Exception e)
        {
            _options.Log?.Invoke($"could not remove adb forward tcp:{owned.LocalPort}: {e.Message}");
        }
    }

    private async Task DisposeUpstreamLockedAsync()
    {
        var client = _upstream;
        if (client is null)
            return;
        _upstream = null;
        UnhookUpstreamEvents(client);
        await client.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<GameClient?> TryConnectUpstreamAsync(CancellationToken cancel, NativeModEndpoint? discovered = null)
    {
        if (Volatile.Read(ref _stopped) != 0 || (!IsHybrid && discovered is null))
            return null;

        await _upstreamGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _stopped) != 0)
                return null;
            if (_upstream is { IsOpen: true })
                return _upstream;

            await DisposeUpstreamLockedAsync().ConfigureAwait(false);
            int previousRemote = Volatile.Read(ref _effectiveRemotePort);
            int remote = discovered?.Port ?? previousRemote;
            if (discovered is not null)
            {
                if (remote != previousRemote)
                    ReleaseForwardLocked();
                Volatile.Write(ref _effectiveRemotePort, remote);
                _effectiveRemoteToken = string.IsNullOrEmpty(discovered.Token) ? _options.RemoteToken : discovered.Token;
                _discoverySource = discovered.Source;
                _options.Log?.Invoke(
                    $"auto-discovered native BeDD endpoint on port {remote} (source: {discovered.Source}, pid: {discovered.Pid})");
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel, _stop.Token);
            var token = attempt.Token;
            if (_ownedForward is { } cached)
            {
                if (cached.RemotePort == remote && IsCurrentForwardLocked(cached))
                {
                    var connected = await ConnectLockedAsync(cached.LocalPort, token).ConfigureAwait(false);
                    if (connected is not null)
                        return connected;
                    // The target may have changed during the connection attempt. Verify again.
                    ReleaseForwardLocked();
                }
                else
                    _ownedForward = null;
            }

            token.ThrowIfCancellationRequested();
            int local = _adb.Forward(Serial, 0, remote);
            _ownedForward = new AdbForward(Serial, local, $"tcp:{remote}");
            try
            {
                _options.Log?.Invoke($"adb forward tcp:{local} -> tcp:{remote}");
                return await ConnectLockedAsync(local, token).ConfigureAwait(false);
            }
            finally
            {
                if (_upstream is null)
                    ReleaseForwardLocked();
            }
        }
        finally
        {
            _upstreamGate.Release();
        }
    }

    private async Task<GameClient?> ConnectLockedAsync(int localPort, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        _initialRenderDistanceSent = false;
        var ep = new GameEndpoint
        {
            Protocol = 2,
            Kind = "client",
            Pid = Environment.ProcessId,
            Url = $"ws://127.0.0.1:{localPort}/v1",
            Token = _effectiveRemoteToken ?? "",
            Instance = BuildInstanceName(),
            Label = _options.Label,
        };
        try
        {
            var client = await GameClient.ConnectAsync(ep, TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
            HookUpstreamEvents(client);
            _upstream = client;
            if (_options.InitialRenderDistance is int rd and >= 2 and <= 128 && !_initialRenderDistanceSent)
            {
                _initialRenderDistanceSent = true;
                _ = Task.Run(() => ApplyInitialRenderDistanceBestEffortAsync(client, rd));
            }
            return client;
        }
        catch (GameClientException e)
        {
            _options.Log?.Invoke($"upstream connect failed: {e.Message}");
            return null;
        }
    }

    private async Task AutoDiscoverLoopAsync(CancellationToken cancel)
    {
        int delay = 2000;
        while (!cancel.IsCancellationRequested && Volatile.Read(ref _stopped) == 0)
        {
            try
            {
                await Task.Delay(delay, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (UpstreamConnected || Volatile.Read(ref _stopped) != 0)
            {
                delay = 2000;
                continue;
            }
            delay = Math.Min(30000, delay * 2);

            NativeModEndpoint? discovered;
            try
            {
                discovered = _adb.DiscoverNativeEndpoint(Serial);
            }
            catch (Exception)
            {
                continue;
            }

            if (discovered is not { Port: > 0 })
                continue;

            try
            {
                await TryConnectUpstreamAsync(cancel, discovered).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                _options.Log?.Invoke($"native endpoint auto-discovery loop error: {e.Message}");
            }
        }
    }

    private async Task ApplyInitialRenderDistanceBestEffortAsync(GameClient client, int renderDistance)
    {
        if (Volatile.Read(ref _stopped) != 0)
            return;
        try
        {
            await client.CallAsync(
                new JsonObject { ["op"] = "settings", ["renderDistance"] = renderDistance },
                TimeSpan.FromSeconds(5),
                _stop.Token).ConfigureAwait(false);
            _options.Log?.Invoke($"applied initial renderDistance={renderDistance} to upstream");
        }
        catch (Exception e)
        {
            _options.Log?.Invoke($"initial renderDistance={renderDistance} failed (ignored): {e.Message}");
        }
    }

    private void HookUpstreamEvents(GameClient upstream)
    {
        upstream.Binary += OnUpstreamBinary;
        upstream.Message += OnUpstreamMessage;
    }

    private void UnhookUpstreamEvents(GameClient upstream)
    {
        upstream.Binary -= OnUpstreamBinary;
        upstream.Message -= OnUpstreamMessage;
    }

    private void OnUpstreamBinary(GameClient sender, ReadOnlyMemory<byte> data)
    {
        if (_tapSubscribers.IsEmpty || Volatile.Read(ref _stopped) != 0)
            return;
        // GameClient reuses its receive buffer after this callback returns: copy immediately.
        byte[] copy = data.ToArray();
        _tapChannel.Writer.TryWrite((WebSocketMessageType.Binary, copy));
    }

    private void OnUpstreamMessage(GameClient sender, JsonObject message)
    {
        if (_tapSubscribers.IsEmpty || Volatile.Read(ref _stopped) != 0)
            return;
        byte[] payload = Encoding.UTF8.GetBytes(message.ToJsonString());
        _tapChannel.Writer.TryWrite((WebSocketMessageType.Text, payload));
    }

    private async Task TapPumpLoopAsync(CancellationToken cancel)
    {
        using var sendTimeout = new ReusableSendTimeout(_abortClients.Token);
        try
        {
            while (await _tapChannel.Reader.WaitToReadAsync(cancel).ConfigureAwait(false))
            {
                while (_tapChannel.Reader.TryRead(out var item))
                {
                    if (_tapSubscribers.IsEmpty)
                        continue;

                    foreach (var (ws, sendGate) in _tapSubscribers)
                    {
                        cancel.ThrowIfCancellationRequested();
                        bool sent = await TrySendClientFrameAsync(ws, sendGate, item.Payload, item.Type, sendTimeout).ConfigureAwait(false);
                        if (!sent && RemoveTapSubscriber(ws) && Volatile.Read(ref _stopped) == 0 && IsHybrid)
                            _ = Task.Run(UnsubscribeUpstreamBestEffortAsync);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private static async Task<bool> TrySendClientFrameAsync(
        WebSocket ws,
        SemaphoreSlim sendGate,
        ReadOnlyMemory<byte> payload,
        WebSocketMessageType messageType,
        ReusableSendTimeout sendTimeout)
    {
        bool entered = false;
        try
        {
            if (ws.State != WebSocketState.Open)
                return false;

            CancellationToken timeoutToken = sendTimeout.Arm(TimeSpan.FromSeconds(5));
            await sendGate.WaitAsync(timeoutToken).ConfigureAwait(false);
            entered = true;

            if (ws.State != WebSocketState.Open)
                return false;

            await ws.SendAsync(payload, messageType, endOfMessage: true, timeoutToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException
                                      or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            sendTimeout.Disarm();
            if (entered)
            {
                try
                {
                    sendGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private sealed class ReusableSendTimeout : IDisposable
    {
        private readonly CancellationToken _stopToken;
        private CancellationTokenSource _cts;
        private CancellationTokenRegistration _reg;

        public ReusableSendTimeout(CancellationToken stopToken)
        {
            _stopToken = stopToken;
            _cts = new CancellationTokenSource();
            _reg = RegisterStop(stopToken, _cts);
        }

        private static CancellationTokenRegistration RegisterStop(CancellationToken stopToken, CancellationTokenSource cts) =>
            stopToken.Register(static state =>
            {
                try
                {
                    ((CancellationTokenSource)state!).Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }, cts);

        public CancellationToken Arm(TimeSpan timeout)
        {
            if (!_cts.TryReset())
            {
                _reg.Dispose();
                _cts.Dispose();
                _cts = new CancellationTokenSource();
                _reg = RegisterStop(_stopToken, _cts);
            }
            if (_stopToken.IsCancellationRequested)
                _cts.Cancel();
            else
                _cts.CancelAfter(timeout);
            return _cts.Token;
        }

        public void Disarm()
        {
            try
            {
                _cts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _reg.Dispose();
            _cts.Dispose();
        }
    }

    private bool RemoveTapSubscriber(WebSocket ws)
    {
        lock (_tapLock)
        {
            bool removed = _tapSubscribers.TryRemove(ws, out _);
            return removed && _tapSubscribers.IsEmpty;
        }
    }

    private async Task UnsubscribeUpstreamBestEffortAsync()
    {
        if (!IsHybrid || Volatile.Read(ref _stopped) != 0)
            return;

        lock (_tapLock)
        {
            if (!_tapSubscribers.IsEmpty)
                return;
        }

        if (_upstream is not { IsOpen: true } up)
            return;

        try
        {
            await up.CallAsync(
                new JsonObject { ["op"] = "tap", ["action"] = "unsubscribe" },
                TimeSpan.FromSeconds(2),
                _stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameClientException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
            var task = Task.Run(() => ServeClientAsync(tcp, cancel));
            _clientTasks[tcp] = task;
            _ = ObserveClientAsync(tcp, task);
        }
    }

    private async Task ObserveClientAsync(TcpClient tcp, Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { _options.Log?.Invoke($"client failed: {e.Message}"); }
        finally { _clientTasks.TryRemove(tcp, out _); }
    }

    private async Task ServeClientAsync(TcpClient tcp, CancellationToken stopAccepting)
    {
        using var tcpOwner = tcp;
        tcp.NoDelay = true;
        var stream = tcp.GetStream();

        if (!await HandshakeAsync(stream, stopAccepting).ConfigureAwait(false))
            return;

        using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(15),
        });
        using var sendGate = new SemaphoreSlim(1, 1);
        using var opConcurrency = new SemaphoreSlim(8, 8);
        var ui = new UiSession();
        Task previousUi = Task.CompletedTask;
        using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(_abortClients.Token);
        var clientToken = clientCts.Token;
        var opLock = new object();
        int activeOps = 0;
        bool receiveDone = false;
        var opsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _clientSendGates[ws] = sendGate;
        lock (_clients)
            _clients.Add(ws);
        try
        {
            if (stopAccepting.IsCancellationRequested)
                await CloseClientOutputAsync(ws, sendGate).ConfigureAwait(false);
            var msgBuf = new ArrayBufferWriter<byte>(4096);
            var chunk = new byte[16384];
            while ((ws.State is WebSocketState.Open or WebSocketState.CloseSent) && !clientToken.IsCancellationRequested)
            {
                msgBuf.Clear();
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(chunk.AsMemory(), clientToken).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        if (ws.State == WebSocketState.CloseReceived)
                        {
                            await sendGate.WaitAsync(clientToken).ConfigureAwait(false);
                            try
                            {
                                if (ws.State == WebSocketState.CloseReceived)
                                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", clientToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                sendGate.Release();
                            }
                        }
                        return;
                    }
                    if (msgBuf.WrittenCount + r.Count > GameClient.MaxMessageBytes)
                    {
                        await sendGate.WaitAsync(clientToken).ConfigureAwait(false);
                        try
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "message too large", clientToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            sendGate.Release();
                        }
                        return;
                    }
                    msgBuf.Write(chunk.AsSpan(0, r.Count));
                } while (!r.EndOfMessage);

                if (stopAccepting.IsCancellationRequested || r.MessageType != WebSocketMessageType.Text)
                    continue;

                JsonObject? req;
                try
                {
                    req = JsonNode.Parse(msgBuf.WrittenSpan) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }
                if (req is null)
                    continue;

                await opConcurrency.WaitAsync(clientToken).ConfigureAwait(false);
                lock (opLock)
                    activeOps++;

                // Do not let Task.Run reorder pipelined input batches on one socket.
                bool ordered = req["op"]?.ToString().Equals("manager", StringComparison.OrdinalIgnoreCase) == true &&
                    req["action"]?.ToString().Equals("input", StringComparison.OrdinalIgnoreCase) == true;
                // Preserve pipelined ref and revision order on this socket without blocking unrelated ops.
                bool usesUi = GetTrimmedString(req, "op")?.ToLowerInvariant() is "ui" or "oreui" or "mouse" or "steps";
                var predecessor = usesUi ? previousUi : Task.CompletedTask;
                var operation = Task.Run(async () =>
                {
                    try
                    {
                        await predecessor.ConfigureAwait(false);
                        var (reply, triggerClose, closeProxyOnly) = await DispatchOpAsync(req, ws, ui, clientToken).ConfigureAwait(false);
                        if (req["id"] is { } idNode)
                            reply["id"] = idNode.DeepClone();

                        byte[] payload = Encoding.UTF8.GetBytes(reply.ToJsonString());
                        await sendGate.WaitAsync(clientToken).ConfigureAwait(false);
                        try
                        {
                            // A caller may dispose immediately upon receiving the retirement reply.
                            if (triggerClose && closeProxyOnly)
                                _retireOnly = true;
                            if (ws.State == WebSocketState.Open)
                                await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, clientToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            sendGate.Release();
                            if (triggerClose)
                                _ = StopInternalAsync(closeProxyOnly, closeUpstream: true);
                        }
                    }
                    catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        opConcurrency.Release();
                        bool done;
                        lock (opLock)
                        {
                            activeOps--;
                            done = activeOps == 0 && receiveDone;
                        }
                        if (done)
                            opsDrained.TrySetResult();
                    }
                }, CancellationToken.None);
                if (usesUi)
                    previousUi = operation;
                if (ordered)
                    await operation.ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            bool shouldUnsubscribeTap = RemoveTapSubscriber(ws);
            _clientSendGates.TryRemove(ws, out _);
            lock (_clients)
            {
                _clients.Remove(ws);
                _idleSince = Environment.TickCount64;
            }
            bool waitDrain;
            lock (opLock)
            {
                receiveDone = true;
                waitDrain = activeOps > 0;
            }
            try
            {
                clientCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            if (waitDrain)
                await opsDrained.Task.ConfigureAwait(false);

            bool restoreManager = false;
            bool wasPointerDown = false;
            int cancelX = 0;
            int cancelY = 0;
            lock (_stateLock)
            {
                if (ReferenceEquals(_managerWs, ws))
                {
                    _managerWs = null;
                    _managerAttached = false;
                    wasPointerDown = _mgrPointerDown;
                    cancelX = _mgrPointerX;
                    cancelY = _mgrPointerY;
                    _mgrPointerDown = false;
                    _mgrMovedSinceDown = false;
                    _mgrShiftDown = false;
                    _mgrControl = 0;
                    _heldKeys.Clear();
                    _mgrLastKeyDownVk = -1;
                    restoreManager = true;
                }
            }
            if (wasPointerDown && TryGetActiveMotionSession())
            {
                ClampToDisplay(ref cancelX, ref cancelY);
                EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchCancel, cancelX, cancelY));
            }
            if (restoreManager)
                RestoreCloakedWindow();
            if (shouldUnsubscribeTap)
                await UnsubscribeUpstreamBestEffortAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> HandshakeAsync(NetworkStream stream, CancellationToken cancel)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeoutCts.Token;

        var headBytes = new List<byte>(512);
        var one = new byte[1];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(one.AsMemory(), ct).ConfigureAwait(false);
                if (n == 0)
                    return false;
                headBytes.Add(one[0]);
                int len = headBytes.Count;
                if (len >= 4 &&
                    headBytes[len - 4] == (byte)'\r' &&
                    headBytes[len - 3] == (byte)'\n' &&
                    headBytes[len - 2] == (byte)'\r' &&
                    headBytes[len - 1] == (byte)'\n')
                {
                    break;
                }
                if (len > MaxHandshakeBytes)
                {
                    await RejectAsync(stream, 431, "Request Header Fields Too Large", "", ct).ConfigureAwait(false);
                    return false;
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        string head = Encoding.ASCII.GetString(headBytes.ToArray(), 0, headBytes.Count - 4);
        string[] lines = head.Split("\r\n");
        if (lines.Length == 0)
        {
            await RejectAsync(stream, 400, "Bad Request", "", ct).ConfigureAwait(false);
            return false;
        }

        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length != 3 || !reqLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
        {
            await RejectAsync(stream, 400, "Bad Request", "", ct).ConfigureAwait(false);
            return false;
        }

        string method = reqLine[0];
        string target = reqLine[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
                continue;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            if (headers.TryGetValue(name, out string? existing))
                headers[name] = existing + ", " + value;
            else
                headers[name] = value;
        }

        int q = target.IndexOf('?');
        string path = q >= 0 ? target[..q] : target;
        string query = q >= 0 ? target[(q + 1)..] : "";

        if (!string.Equals(path, "/v1", StringComparison.Ordinal))
        {
            await RejectAsync(stream, 404, "Not Found", "", ct).ConfigureAwait(false);
            return false;
        }

        if (headers.ContainsKey("Origin"))
        {
            await RejectAsync(stream, 403, "Forbidden", "", ct).ConfigureAwait(false);
            return false;
        }

        string suppliedToken = ExtractQueryToken(query);
        if (headers.TryGetValue("Authorization", out string? auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            suppliedToken = auth[7..].Trim();
        }

        if (!ConstantTimeEquals(suppliedToken, Token))
        {
            await RejectAsync(stream, 401, "Unauthorized", "WWW-Authenticate: Bearer\r\n", ct).ConfigureAwait(false);
            return false;
        }

        if (!string.Equals(method, "GET", StringComparison.Ordinal))
        {
            await RejectAsync(stream, 405, "Method Not Allowed", "Allow: GET\r\n", ct).ConfigureAwait(false);
            return false;
        }

        if (!headers.TryGetValue("Upgrade", out string? upgrade) || !HasCsvToken(upgrade, "websocket") ||
            !headers.TryGetValue("Connection", out string? conn) || !HasCsvToken(conn, "upgrade"))
        {
            await RejectAsync(stream, 426, "Upgrade Required", "Upgrade: websocket\r\nSec-WebSocket-Version: 13\r\n", ct).ConfigureAwait(false);
            return false;
        }

        if (!headers.TryGetValue("Sec-WebSocket-Version", out string? ver) || ver.Trim() != "13")
        {
            await RejectAsync(stream, 426, "Upgrade Required", "Sec-WebSocket-Version: 13\r\n", ct).ConfigureAwait(false);
            return false;
        }

        if (!headers.TryGetValue("Sec-WebSocket-Key", out string? key) || string.IsNullOrWhiteSpace(key))
        {
            await RejectAsync(stream, 400, "Bad Request", "", ct).ConfigureAwait(false);
            return false;
        }

        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid)));
        string response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        return true;
    }

    private static async Task RejectAsync(NetworkStream stream, int status, string reason, string extraHeaders, CancellationToken ct)
    {
        string body = reason + "\n";
        string resp =
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
            "Connection: close\r\n" +
            extraHeaders +
            "\r\n" +
            body;
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static string ExtractQueryToken(string query)
    {
        if (string.IsNullOrEmpty(query))
            return "";
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("token=", StringComparison.Ordinal))
                return part[6..];
        }
        return "";
    }

    private static bool HasCsvToken(string value, string token)
    {
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Trim().Equals(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private async Task<(JsonObject Reply, bool TriggerClose, bool CloseProxyOnly)> DispatchOpAsync(JsonObject req, WebSocket? callerWs, UiSession ui, CancellationToken cancel)
    {
        string op = ((string?)req["op"] ?? "").Trim().ToLowerInvariant();
        try
        {
            if (op == "close")
            {
                bool proxyOnly = TryGetBool(req, "proxyOnly", out bool po) && po;
                var closeReply = new JsonObject { ["ok"] = true };
                if (proxyOnly)
                    closeReply["proxyOnly"] = true;
                return (closeReply, true, proxyOnly);
            }

            // Local and hybrid-aware Bucket B PC-parity ops, plus explicit Bucket C Wave 1, Wave 2A & Wave 2B Hybrid-only ops.
            switch (op)
            {
                case "ping":
                    return (await HandlePingAsync(req, cancel).ConfigureAwait(false), false, false);
                case "state":
                    return (await HandleStateAsync(req, cancel).ConfigureAwait(false), false, false);
                case "screenshot":
                    return (await HandleScreenshotAsync(req, cancel).ConfigureAwait(false), false, false);
                case "mouse":
                case "ui":
                    return (await DispatchUiAsync(ui, req, op == "mouse", cancel).ConfigureAwait(false), false, false);
                case "key":
                    return (HandleKey(req), false, false);
                case "text":
                    return (HandleText(req), false, false);
                case "raw":
                    return (HandleRaw(req), false, false);
                case "release":
                    return (await HandleReleaseAsync(req, cancel).ConfigureAwait(false), false, false);
                case "flush":
                    return (await HandleFlushAsync(req, cancel).ConfigureAwait(false), false, false);
                case "focus":
                    return (HandleFocus(req), false, false);
                case "window":
                    return (await HandleWindowAsync(req, cancel).ConfigureAwait(false), false, false);
                case "manager":
                    return (await HandleManagerAsync(req, callerWs, cancel).ConfigureAwait(false), false, false);
                case "oreui":
                    return (await HandleOreUiAsync(ui, req, cancel).ConfigureAwait(false), false, false);
                case "symbols":
                case "world":
                case "slot":
                case "look":
                case "timescale":
                case "join":
                case "settings":
                case "input":
                case "dig":
                case "action":
                case "button":
                case "send":
                case "stack":
                    return (await HandleHybridOnlyOpAsync(op, req, cancel).ConfigureAwait(false), false, false);
                case "tap":
                    return (await HandleTapAsync(req, callerWs, cancel).ConfigureAwait(false), false, false);
                case "steps":
                    return (await HandleStepsAsync(req, callerWs, ui, cancel).ConfigureAwait(false), false, false);
                case "wait":
                    return (await HandleWaitAsync(req, cancel).ConfigureAwait(false), false, false);
                case "stream":
                    // Block the retired operation even when a legacy mod still supports it.
                    return (Error("unknown_op", $"unknown op '{op}'"), false, false);
            }

            // Hybrid mode: forward remaining non-ADB ops (e.g. custom mod ops) to Android native BeDD WS server.
            if (IsHybrid)
            {
                var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
                if (forwarded is not null)
                    return (forwarded, false, false);

                return (Error("upstream_unavailable", "Android upstream BeDD server is not connected"), false, false);
            }

            return (Error("unknown_op", $"unknown op '{op}'"), false, false);
        }
        catch (Exception e)
        {
            return (Error("adb_error", e.Message), false, false);
        }
    }

    private async Task<JsonObject?> TryForwardUpstreamAsync(JsonObject req, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        RequestDeadline.Current?.Check();
        var up = await TryConnectUpstreamAsync(cancel).ConfigureAwait(false);
        if (up is null)
            return null;

        var copy = (JsonObject)req.DeepClone();
        copy.Remove("id");
        if (RequestDeadline.Current is { } deadline)
        {
            int left = deadline.Limit(60000);
            // Keep the native default when it is shorter than the remaining budget.
            int defaultMs = (string?)copy["op"] switch
            {
                "world" => 2000,
                "send" or "stack" => 3000,
                _ => 2500,
            };
            if (copy.ContainsKey("timeoutMs") ? TryGetCoord(copy, "timeoutMs", out int ms) && ms > left : defaultMs > left)
                copy["timeoutMs"] = left;
        }
        try
        {
            var resp = await up.CallAsync(copy, TimeSpan.FromSeconds(15), cancel).ConfigureAwait(false);
            resp.Remove("id");
            return resp;
        }
        catch (GameClientException e)
        {
            _options.Log?.Invoke($"upstream call failed ({e.Code}): {e.Message}");
            return null;
        }
    }

    private void EnrichBridgeMetadata(JsonObject obj, bool upstreamConnected)
    {
        obj["platform"] = "android";
        obj["androidMode"] = TargetMode;
        obj["serial"] = Serial;
        obj["targetMode"] = TargetMode;
        if (!string.IsNullOrWhiteSpace(_options.AvdName))
            obj["avd"] = _options.AvdName.Trim();
        obj["bridgeMode"] = BridgeMode;
        if (!string.IsNullOrWhiteSpace(_discoverySource))
            obj["discoverySource"] = _discoverySource;
        obj["upstreamConnected"] = upstreamConnected;

        nint hwnd = DiscoverEmulatorHwnd(cloakIfAttached: true);
        obj["hwnd"] = (long)hwnd;
        obj["previewMode"] = "frame";
        obj["audio"] = !IsAudioMuted();
        obj["grabbed"] ??= false;
        int clientCount;
        lock (_clients)
            clientCount = _clients.Count;
        obj["clients"] = clientCount;
        if (obj["stats"] is JsonObject stats)
            stats["synthetic"] ??= Interlocked.Read(ref _syntheticCount);
        else
            obj["stats"] = new JsonObject { ["synthetic"] = Interlocked.Read(ref _syntheticCount) };
    }

    private nint DiscoverEmulatorHwnd(bool cloakIfAttached = false)
    {
        if (TargetMode != "vm")
            return 0;

        nint hwnd;
        try
        {
            hwnd = _emulatorWindow.FindWindow(Serial, AvdName);
        }
        catch (Exception)
        {
            hwnd = 0;
        }

        if (hwnd != 0 && cloakIfAttached)
        {
            bool shouldCloak = false;
            lock (_stateLock)
            {
                if (_managerAttached && _cloakedHwnd != hwnd)
                    shouldCloak = true;
            }
            if (shouldCloak)
                TryCloakEmulatorWindow(hwnd);
        }

        return hwnd;
    }

    private nint TryCloakEmulatorWindow(nint hwnd)
    {
        if (TargetMode != "vm" || hwnd == 0)
            return 0;
        try
        {
            if (_emulatorWindow.Cloak(hwnd))
            {
                lock (_stateLock)
                    _cloakedHwnd = hwnd;
                return hwnd;
            }
        }
        catch (Exception e)
        {
            _options.Log?.Invoke($"cloak emulator window failed: {e.Message}");
        }
        return 0;
    }

    private void RestoreCloakedWindow()
    {
        nint hwnd;
        lock (_stateLock)
        {
            hwnd = _cloakedHwnd;
            _cloakedHwnd = 0;
        }
        if (hwnd == 0)
            return;
        try
        {
            _emulatorWindow.Restore(hwnd);
        }
        catch (Exception e)
        {
            _options.Log?.Invoke($"restore emulator window failed: {e.Message}");
        }
    }

    private string GetCachedProp(ref string? cache, string prop)
    {
        string? cached = Volatile.Read(ref cache);
        if (cached is not null)
            return cached;
        try
        {
            string val = _adb.GetProp(Serial, prop);
            Volatile.Write(ref cache, val);
            return val;
        }
        catch (Exception)
        {
            return "";
        }
    }

    private void CacheScreenSize(int width, int height, bool fromNative)
    {
        if (width <= 0 || height <= 0)
            return;
        lock (_stateLock)
        {
            _cachedScreenWidth = width;
            _cachedScreenHeight = height;
            _cachedScreenTickMs = Environment.TickCount64;
            _cachedScreenFromNative = fromNative;
        }
    }

    private (int Width, int Height) TryGetScreenSize(bool refresh = false)
    {
        long now = Environment.TickCount64;
        if (!refresh)
        {
            lock (_stateLock)
            {
                if (_cachedScreenWidth > 0 && _cachedScreenHeight > 0 &&
                    ((_cachedScreenFromNative && UpstreamConnected) ||
                     (_cachedScreenTickMs > 0 && (now - _cachedScreenTickMs) < NonNativeScreenCacheTtlMs)))
                {
                    return (_cachedScreenWidth, _cachedScreenHeight);
                }
            }
        }
        try
        {
            var (w, h) = _adb.TryGetDisplaySize(Serial);
            if (w > 0 && h > 0)
            {
                lock (_stateLock)
                {
                    // Never let a non-refresh ADB fallback overwrite a native-authoritative size while upstream is connected.
                    bool keepNative = !refresh &&
                        _cachedScreenFromNative &&
                        UpstreamConnected &&
                        _cachedScreenWidth > 0 &&
                        _cachedScreenHeight > 0;
                    if (!keepNative)
                    {
                        _cachedScreenWidth = w;
                        _cachedScreenHeight = h;
                        _cachedScreenTickMs = Environment.TickCount64;
                        _cachedScreenFromNative = false;
                    }
                }
                return (w, h);
            }
        }
        catch (Exception)
        {
        }
        lock (_stateLock)
        {
            if (_cachedScreenWidth > 0 && _cachedScreenHeight > 0)
                return (_cachedScreenWidth, _cachedScreenHeight);
        }
        return (0, 0);
    }

    private void InvalidateScreenSizeCache()
    {
        lock (_stateLock)
        {
            _cachedScreenWidth = 0;
            _cachedScreenHeight = 0;
            _cachedScreenTickMs = 0;
            _cachedScreenFromNative = false;
            _cachedDumpsysWidth = 0;
            _cachedDumpsysHeight = 0;
            _cachedFocusTickMs = 0;
        }
    }

    private void EnsureClientSize(JsonObject obj)
    {
        if (obj["client"] is JsonObject clientObj)
        {
            bool hasW = TryGetCoord(clientObj, "width", out int cw) && cw > 0;
            bool hasH = TryGetCoord(clientObj, "height", out int ch) && ch > 0;
            if (!hasW && TryGetCoord(clientObj, "w", out int shortW) && shortW > 0)
            {
                clientObj["width"] = shortW;
                cw = shortW;
                hasW = true;
            }
            if (!hasH && TryGetCoord(clientObj, "h", out int shortH) && shortH > 0)
            {
                clientObj["height"] = shortH;
                ch = shortH;
                hasH = true;
            }
            if (hasW && hasH)
            {
                clientObj["w"] = cw;
                clientObj["h"] = ch;
                CacheScreenSize(cw, ch, fromNative: true);
                return;
            }
        }

        if (TryGetCoord(obj, "clientWidth", out int topW) && topW > 0 &&
            TryGetCoord(obj, "clientHeight", out int topH) && topH > 0)
        {
            obj["client"] = new JsonObject
            {
                ["w"] = topW,
                ["h"] = topH,
                ["width"] = topW,
                ["height"] = topH,
            };
            CacheScreenSize(topW, topH, fromNative: true);
            return;
        }

        var (w, h) = TryGetScreenSize();
        obj["client"] = new JsonObject
        {
            ["w"] = w,
            ["h"] = h,
            ["width"] = w,
            ["height"] = h,
        };
    }

    private string[] GetHeldKeysSnapshot()
    {
        lock (_stateLock)
        {
            string[] arr = [.. _heldKeys];
            Array.Sort(arr, StringComparer.Ordinal);
            return arr;
        }
    }

    private JsonObject BuildHeldStateJson()
    {
        var keys = new JsonArray();
        foreach (string k in GetHeldKeysSnapshot())
            keys.Add((JsonNode)JsonValue.Create(k));
        return new JsonObject { ["keys"] = keys };
    }

    private bool IsAudioMuted()
    {
        lock (_stateLock)
            return _audioMuted;
    }

    private bool IsManagerAttached()
    {
        lock (_stateLock)
            return _managerAttached;
    }

    private string QueryCurrentFocus(out int fallbackWidth, out int fallbackHeight, bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        if (!forceRefresh)
        {
            lock (_stateLock)
            {
                if (_cachedFocusTickMs > 0 && (now - _cachedFocusTickMs) < FocusCacheTtlMs)
                {
                    fallbackWidth = _cachedDumpsysWidth;
                    fallbackHeight = _cachedDumpsysHeight;
                    return _cachedFocus;
                }
            }
        }

        fallbackWidth = 0;
        fallbackHeight = 0;
        string focus = "";

        var (winExit, winOut, _) = _adb.Shell(Serial, "dumpsys window displays", RequestDeadline.LimitCurrent(10000));
        if (winExit == 0)
        {
            focus = ParseFocusFromDumpsys(winOut);
            (fallbackWidth, fallbackHeight) = ParseDisplaySizeFromDumpsys(winOut);
        }

        if (focus.Length == 0)
        {
            var (actExit, actOut, _) = _adb.Shell(Serial, "dumpsys activity activities", RequestDeadline.LimitCurrent(10000));
            if (actExit == 0)
                focus = ParseFocusFromDumpsys(actOut);
        }

        if (winExit == 0)
        {
            lock (_stateLock)
            {
                _cachedFocus = focus;
                _cachedDumpsysWidth = fallbackWidth;
                _cachedDumpsysHeight = fallbackHeight;
                _cachedFocusTickMs = Environment.TickCount64;
            }
        }

        return focus;
    }

    private async Task<JsonObject> HandleHybridOnlyOpAsync(string op, JsonObject req, CancellationToken cancel)
    {
        if (!IsHybrid)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = "ERR_HYBRID_REQUIRED",
                ["error"] = "ERR_HYBRID_REQUIRED",
                ["message"] = $"{op} op requires Android Hybrid mode with libbedd_android.so loaded",
            };
        }

        if (op == "dig" || (op == "input" && req.ContainsKey("until")))
            return await ForwardHeldActionAsync(op, req, cancel).ConfigureAwait(false);

        // Always project the complete snapshot locally, including aliases unknown to older mods.
        var upstream = req;
        if (op == "world" && req.ContainsKey("fields"))
        {
            upstream = (JsonObject)req.DeepClone();
            upstream.Remove("fields");
        }
        var forwarded = await TryForwardUpstreamAsync(upstream, cancel).ConfigureAwait(false);
        if (forwarded is null)
            return Error("upstream_unavailable", "Android upstream BeDD server is not connected");

        return op == "world" && GameClient.IsOk(forwarded) ? WorldReply(forwarded, req) : forwarded;
    }

    private async Task<JsonObject> ForwardHeldActionAsync(string op, JsonObject req, CancellationToken cancel)
    {
        bool dig = op == "dig";
        long ms = 10000;
        if (req.ContainsKey("timeoutMs") && (req["timeoutMs"] is not JsonValue value || !value.TryGetValue(out ms)))
            return Error("bad_args", "timeoutMs must be an integer");
        if (!dig && ms < 1)
            return Error("bad_args", "timeoutMs must be >= 1");
        var deadline = new RequestDeadline(_options.Clock, (int)Math.Clamp(ms, dig ? 100 : 1, MaxBudgetMs), cancel);
        JsonObject Timeout() => Error("timeout", $"{op}: timed out before completion");
        try
        {
            return await deadline.RunAsync(async token =>
            {
                var upstream = await TryConnectUpstreamAsync(token).ConfigureAwait(false);
                if (upstream is null)
                    return Error("upstream_unavailable", "Android upstream BeDD server is not connected");

                // Native holds belong to a connection. Drop only this socket on cancellation, so
                // the native waiter releases its own generation without disturbing a later hold.
                using var owner = await GameClient.ConnectAsync(upstream.Endpoint, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                var ping = await owner.CallAsync("ping", TimeSpan.FromMilliseconds(deadline.Limit(5000)), token).ConfigureAwait(false);
                if (!GameClient.IsOk(ping))
                {
                    ping.Remove("id");
                    return ping;
                }
                string feature = dig ? "dig" : "inputUntil";
                if (!EnabledFeatures(ping["features"]).Contains(feature))
                    return Error("unsupported", $"Android native module does not advertise {feature}");

                var request = (JsonObject)req.DeepClone();
                request["op"] = op;
                int left = deadline.Limit(MaxBudgetMs);
                request["timeoutMs"] = left;
                var reply = await owner.CallAsync(request, TimeSpan.FromMilliseconds(left), token).ConfigureAwait(false);
                reply.Remove("id");
                string confirmation = dig ? "broken" : "reached";
                if (GameClient.IsOk(reply) && !(TryGetBool(reply, confirmation, out bool done) && done))
                    return Error("unavailable", $"Android native module did not confirm {confirmation}");
                return reply;
            }).ConfigureAwait(false) ?? Timeout();
        }
        catch (GameClientException e)
        {
            return e.Code == "timeout" ? Timeout() : Error("upstream_unavailable", $"{op}: Android native connection lost");
        }
    }

    private static JsonObject WorldReply(JsonObject world, JsonObject req)
    {
        if (world.ContainsKey("screen"))
            world["topScreen"] ??= world["screen"]?.DeepClone();
        if (world.ContainsKey("levelTick") || world.ContainsKey("ticks"))
            world["tick"] = world[world.ContainsKey("levelTick") ? "levelTick" : "ticks"]?.DeepClone();
        if (TryGetBool(world, "inGame", out bool inGame))
        {
            bool live = inGame && TryGetBool(world, "localPlayer", out bool local) && local;
            world["inLevel"] = live;
            if (!live)
                world["player"] = null;
            else
            {
                var player = world["player"] as JsonObject ?? new JsonObject();
                player["eye"] ??= world["pos"] is JsonArray { Count: >= 3 } pos ? new JsonObject
                {
                    ["x"] = pos[0]?.DeepClone(), ["y"] = pos[1]?.DeepClone(), ["z"] = pos[2]?.DeepClone(),
                } : null;
                player["rot"] ??= world["rot"] is JsonArray { Count: >= 2 } rot ? new JsonObject
                {
                    ["pitch"] = rot[0]?.DeepClone(), ["yaw"] = rot[1]?.DeepClone(),
                } : null;
                player["slot"] ??= world["slot"]?.DeepClone();
                world["player"] = player;
            }
        }
        if (world["player"] is JsonObject snapshot)
        {
            foreach (string key in new[] { "heldItem", "target" })
                if (!snapshot.ContainsKey(key) && world.TryGetPropertyValue(key, out var field))
                    snapshot[key] = field?.DeepClone();
            if (snapshot["target"] is JsonObject target && (string?)target["type"] == "none")
                snapshot["target"] = null;
        }

        if (!req.ContainsKey("fields"))
            return world;
        if (req["fields"] is not JsonArray fields)
            return Error("bad_args", "fields must be an array of names");
        var result = new JsonObject { ["ok"] = true };
        foreach (var field in fields)
        {
            if (field is not JsonValue name || !name.TryGetValue(out string? path))
                return Error("bad_args", "fields must be an array of names");
            JsonNode source = world;
            JsonObject target = result;
            int at = 0;
            while (true)
            {
                int dot = path.IndexOf('.', at);
                string key = dot < 0 ? path[at..] : path[at..dot];
                if (source is not JsonObject obj || !obj.TryGetPropertyValue(key, out var next))
                    return Error("bad_args", $"world has no field '{path}'");
                if (dot < 0 || next is null)
                {
                    target[key] = next?.DeepClone();
                    break;
                }
                if (next is not JsonObject)
                    return Error("bad_args", $"world has no field '{path}'");
                source = next;
                if (target[key] is not JsonObject nextTarget)
                {
                    nextTarget = new JsonObject();
                    target[key] = nextTarget;
                }
                target = nextTarget;
                at = dot + 1;
            }
        }
        return result;
    }

    private async Task<JsonObject> HandleTapAsync(JsonObject req, WebSocket? callerWs, CancellationToken cancel)
    {
        if (!IsHybrid)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = "ERR_HYBRID_REQUIRED",
                ["error"] = "ERR_HYBRID_REQUIRED",
                ["message"] = "tap op requires Android Hybrid mode with libbedd_android.so loaded",
            };
        }

        string action = ((string?)req["action"] ?? "").Trim().ToLowerInvariant();

        if (action is "subscribe" or "start")
        {
            if (callerWs is null || !_clientSendGates.TryGetValue(callerWs, out var sendGate))
                return Error("bad_request", "tap subscribe requires an active WebSocket connection");

            bool preRegistered = false;
            lock (_tapLock)
            {
                if (_tapSubscribers.IsEmpty)
                {
                    _tapSubscribers[callerWs] = sendGate;
                    preRegistered = true;
                }
            }

            var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
            if (forwarded is null)
            {
                if (preRegistered)
                    RemoveTapSubscriber(callerWs);
                return Error("upstream_unavailable", "Android upstream BeDD server is not connected");
            }

            if (GameClient.IsOk(forwarded))
            {
                lock (_tapLock)
                {
                    if (_clientSendGates.ContainsKey(callerWs))
                        _tapSubscribers[callerWs] = sendGate;
                }
            }
            else if (preRegistered)
            {
                RemoveTapSubscriber(callerWs);
            }

            return forwarded;
        }

        if (action is "unsubscribe" or "stop")
        {
            bool hasRemainingSubscribers;
            lock (_tapLock)
            {
                if (callerWs is not null)
                    _tapSubscribers.TryRemove(callerWs, out _);
                hasRemainingSubscribers = !_tapSubscribers.IsEmpty;
            }

            if (hasRemainingSubscribers)
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["subscribed"] = false,
                };
            }

            var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
            if (forwarded is null)
                return Error("upstream_unavailable", "Android upstream BeDD server is not connected");

            return forwarded;
        }

        var statusReply = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
        if (statusReply is null)
            return Error("upstream_unavailable", "Android upstream BeDD server is not connected");

        return statusReply;
    }

    private static JsonArray CreateStringArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in items)
        {
            if (!string.IsNullOrWhiteSpace(item) && seen.Add(item))
                arr.Add((JsonNode)JsonValue.Create(item));
        }
        return arr;
    }

    private static IEnumerable<string> EnabledFeatures(JsonNode? features)
    {
        if (features is JsonArray names)
        {
            foreach (var name in names.OfType<JsonValue>())
                if (name.TryGetValue(out string? feature))
                    yield return feature;
        }
        else if (features is JsonObject flags)
        {
            foreach (var (key, _) in flags)
                if (TryGetBool(flags, key, out bool enabled) && enabled)
                    yield return key;
        }
    }

    private static List<string> ReadPingOps(JsonArray arr)
    {
        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) &&
                !s.Trim().Equals("stream", StringComparison.OrdinalIgnoreCase) &&
                !s.Trim().Equals("dig", StringComparison.OrdinalIgnoreCase))
                list.Add(s);
        }
        return list;
    }

    private static JsonObject NormalizePingModes(JsonObject? upstreamModes, bool dig)
    {
        var bedbooOps = new List<string>();
        if (upstreamModes?["bedboo"] is JsonArray upstreamBedboo)
        {
            bedbooOps.AddRange(ReadPingOps(upstreamBedboo));
        }
        else if (upstreamModes?["bedboo"] is JsonValue bv && bv.TryGetValue(out bool hasBedboo) && hasBedboo)
        {
            bedbooOps.AddRange(BedbooModeOps);
        }
        if (dig)
            bedbooOps.Add("dig");

        var inputOps = new List<string>();
        if (upstreamModes?["input"] is JsonArray upstreamInput)
            inputOps.AddRange(ReadPingOps(upstreamInput));
        inputOps.AddRange(InputModeOps);

        var uiOps = new List<string>();
        bool hadUpstreamUiArray = upstreamModes?["ui"] is JsonArray;
        if (upstreamModes?["ui"] is JsonArray upstreamUi)
            uiOps.AddRange(ReadPingOps(upstreamUi));
        uiOps.AddRange(UiModeBaseOps);

        if (upstreamModes?["oreui"] is JsonArray upstreamOreUi)
        {
            var oreList = ReadPingOps(upstreamOreUi);
            uiOps.AddRange(oreList);
            if (oreList.Count > 0)
                uiOps.Add("oreui");
        }
        else if (upstreamModes?["oreui"] is JsonValue ov && ov.TryGetValue(out bool hasOreUi) && hasOreUi)
        {
            uiOps.Add("oreui");
        }
        else if (!hadUpstreamUiArray && upstreamModes?["ui"] is JsonValue uiv && uiv.TryGetValue(out bool _) &&
                 upstreamModes["oreui"] is null)
        {
            // Keep base ["ui"] unless upstream explicitly enabled oreui.
        }

        return new JsonObject
        {
            ["bedboo"] = CreateStringArray(bedbooOps),
            ["input"] = CreateStringArray(inputOps),
            ["ui"] = CreateStringArray(uiOps),
        };
    }

    private async Task<JsonObject> HandlePingAsync(JsonObject req, CancellationToken cancel)
    {
        if (IsHybrid)
        {
            var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
            if (forwarded is not null && GameClient.IsOk(forwarded))
            {
                EnrichBridgeMetadata(forwarded, upstreamConnected: true);
                var features = new List<string>(ProxyFeatures) { "worldFields" };
                features.AddRange(EnabledFeatures(forwarded["features"]));
                if (forwarded["features"] is JsonObject flags)
                    forwarded["nativeFeatures"] ??= flags.DeepClone();
                forwarded["features"] = CreateStringArray(features);
                bool dig = features.Contains("dig");
                if (forwarded["ops"] is JsonArray ops)
                {
                    var supported = ReadPingOps(ops);
                    if (dig)
                        supported.Add("dig");
                    forwarded["ops"] = CreateStringArray(supported);
                }
                forwarded["modes"] = NormalizePingModes(forwarded["modes"] as JsonObject, dig);
                EnsureClientSize(forwarded);
                return forwarded;
            }
        }

        return HandlePing();
    }

    private JsonObject HandlePing()
    {
        var (width, height) = TryGetScreenSize();
        var reply = new JsonObject
        {
            ["ok"] = true,
            ["protocol"] = 2,
            ["kind"] = "client",
            ["platform"] = "android",
            ["serial"] = Serial,
            ["defaultMode"] = "input",
            ["modes"] = new JsonObject
            {
                ["bedboo"] = new JsonArray(),
                ["input"] = CreateStringArray(InputModeOps),
                ["ui"] = CreateStringArray(UiModeBaseOps),
            },
            ["features"] = CreateStringArray(ProxyFeatures),
            ["client"] = new JsonObject
            {
                ["w"] = width,
                ["h"] = height,
                ["width"] = width,
                ["height"] = height,
            },
        };
        EnrichBridgeMetadata(reply, UpstreamConnected);
        return reply;
    }

    private async Task<JsonObject> HandleStateAsync(JsonObject req, CancellationToken cancel)
    {
        if (IsHybrid)
        {
            var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
            if (forwarded is not null && GameClient.IsOk(forwarded))
            {
                EnrichBridgeMetadata(forwarded, upstreamConnected: true);
                EnsureClientSize(forwarded);
                forwarded["held"] ??= BuildHeldStateJson();
                forwarded["audioMuted"] ??= IsAudioMuted();
                if (forwarded["androidVersion"] is null)
                {
                    string ver = GetCachedProp(ref _cachedAndroidVersion, "ro.build.version.release");
                    if (ver.Length > 0)
                        forwarded["androidVersion"] = ver;
                }
                if (forwarded["abi"] is null)
                {
                    string abi = GetCachedProp(ref _cachedAbi, "ro.product.cpu.abi");
                    if (abi.Length > 0)
                        forwarded["abi"] = abi;
                }
                return forwarded;
            }
        }

        return HandleState();
    }

    private JsonObject HandleState()
    {
        string focus = QueryCurrentFocus(out int dumpsysW, out int dumpsysH);
        int width = dumpsysW;
        int height = dumpsysH;
        if (width > 0 && height > 0)
        {
            long now = Environment.TickCount64;
            lock (_stateLock)
            {
                bool keepFreshNative = _cachedScreenFromNative &&
                    _cachedScreenWidth > 0 &&
                    _cachedScreenHeight > 0 &&
                    (now - _cachedScreenTickMs) < NonNativeScreenCacheTtlMs;
                if (!keepFreshNative)
                {
                    _cachedScreenWidth = width;
                    _cachedScreenHeight = height;
                    _cachedScreenTickMs = now;
                    _cachedScreenFromNative = false;
                }
            }
        }
        else
        {
            (width, height) = TryGetScreenSize();
        }

        string androidVersion = GetCachedProp(ref _cachedAndroidVersion, "ro.build.version.release");
        string abi = GetCachedProp(ref _cachedAbi, "ro.product.cpu.abi");

        var reply = new JsonObject
        {
            ["ok"] = true,
            ["serial"] = Serial,
            ["width"] = width,
            ["height"] = height,
            ["client"] = new JsonObject
            {
                ["w"] = width,
                ["h"] = height,
                ["width"] = width,
                ["height"] = height,
            },
            ["focus"] = focus,
            ["androidVersion"] = androidVersion,
            ["abi"] = abi,
            ["held"] = BuildHeldStateJson(),
            ["audioMuted"] = IsAudioMuted(),
        };
        EnrichBridgeMetadata(reply, UpstreamConnected);
        return reply;
    }

    private async Task<JsonObject> HandleOreUiAsync(UiSession ui, JsonObject req, CancellationToken cancel)
    {
        if (!IsHybrid)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = "ERR_HYBRID_REQUIRED",
                ["error"] = "ERR_HYBRID_REQUIRED",
                ["message"] = "oreui op requires Android Hybrid mode with libbedd_android.so loaded",
            };
        }

        var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
        if (forwarded is null)
            return Error("upstream_unavailable", "Android upstream BeDD server is not connected");

        if (GameClient.IsOk(forwarded) && forwarded["nodes"] is JsonArray oreNodes)
        {
            ui.Current = DescribeUi(oreNodes, forwarded, OreUiReadRequest(req), assignRefs: true);
        }

        return forwarded;
    }

    private async Task<JsonObject> DispatchUiAsync(UiSession ui, JsonObject req, bool mouse, CancellationToken cancel)
    {
        string? action = GetTrimmedString(req, "action")?.ToLowerInvariant();
        if (!mouse && action is null or "view" or "tree" or "list" or "read" or "find")
        {
            if (req.ContainsKey("since") && !(req["since"] is JsonValue since &&
                (since.TryGetValue(out long _) || since.TryGetValue(out string? name) && name == "latest")))
                return Error("bad_args", "since must be a revision integer or 'latest'");
            if (req.ContainsKey("full") && !(req["full"] is JsonValue full && full.TryGetValue(out bool _)))
                return Error("bad_args", "full must be a boolean");
            var reply = await HandleUiAsync(ui, req, cancel).ConfigureAwait(false);
            if (GameClient.IsOk(reply) && reply["nodes"] is JsonArray)
                ui.History.Read(req, reply, Interlocked.Increment(ref _nextUiRevision), ui.Current?.Scene);
            return reply;
        }

        if (!req.ContainsKey("ref") && (req.ContainsKey("find") || req.ContainsKey("role")))
        {
            if (GetTrimmedString(req, "find") is not { } term ||
                (req.ContainsKey("role") && GetTrimmedString(req, "role") is null))
                return Error("bad_args", "find and optional role must be non-empty strings");

            // Match against one fresh, unfiltered read. A lookup is not a client revision.
            var lookup = new JsonObject();
            foreach (string field in new[] { "source", "url", "maxNodes", "timeoutMs" })
                if (req[field] is { } value)
                    lookup[field] = value.DeepClone();
            var view = await HandleUiAsync(ui, lookup, cancel).ConfigureAwait(false);
            if (!GameClient.IsOk(view))
                return view;
            var matches = MatchControls(view["nodes"]!.AsArray(), term, GetTrimmedString(req, "role"));
            if (matches.Count == 0)
                return Error("not_found", "no matching actionable control");
            if (matches.Count > 1)
            {
                var error = Error("ambiguous", "multiple controls match; choose a ref or narrow the role");
                error["candidates"] = new JsonArray(matches.Take(5).Select(n => n.DeepClone()).ToArray());
                return error;
            }
            req["ref"] = (string?)matches[0]["ref"];
        }

        if (!mouse)
            return await HandleUiAsync(ui, req, cancel).ConfigureAwait(false);
        if (GetTrimmedString(req, "ref") is { } key)
        {
            if (ui.Current?.Resolve(key) is not { } target || !TryReadCenter(target, out int x, out int y))
                return Error("not_found", $"unknown UI node ref '{key}'; run ui view first");
            req.Remove("rx");
            req.Remove("ry");
            req["x"] = x + (TryGetCoord(req, "offsetX", out int ox) ? ox : 0);
            req["y"] = y + (TryGetCoord(req, "offsetY", out int oy) ? oy : 0);
        }
        return HandleMouse(req);
    }

    private static List<JsonObject> MatchControls(JsonArray nodes, string term, string? role)
    {
        List<JsonObject> exact = [], partial = [];
        string[] fields = ["text", "name", "value", "ariaLabel", "desc"];
        foreach (var node in nodes.OfType<JsonObject>())
        {
            if (((bool?)node["clickable"] != true && (string?)node["role"] != "scroll") || (bool?)node["disabled"] == true ||
                (TryGetBool(node, "enabled", out bool enabled) && !enabled) ||
                (TryGetBool(node, "visible", out bool visible) && !visible) || !TryReadBoundsNonEmpty(node) ||
                (role is not null && !role.Equals((string?)node["role"], StringComparison.OrdinalIgnoreCase)))
                continue;
            var values = fields.Select(field => GetTrimmedString(node, field));
            if (values.Any(v => term.Equals(v, StringComparison.OrdinalIgnoreCase)))
                exact.Add(node);
            else if (values.Any(v => v?.Contains(term, StringComparison.OrdinalIgnoreCase) == true))
                partial.Add(node);
        }
        var matches = exact.Count > 0 ? exact : partial;
        if (matches.Count < 2)
            return matches;

        // A matching child inside a matching control is the more specific target.
        var matched = matches.ToHashSet();
        var parents = new Stack<(JsonObject Node, int Depth)>();
        foreach (var node in nodes.OfType<JsonObject>())
        {
            int depth = (int?)node["depth"] ?? 0;
            while (parents.TryPeek(out var parent) && parent.Depth >= depth)
                parents.Pop();
            if (!matched.Contains(node))
                continue;
            if (parents.TryPeek(out var ancestor))
                matched.Remove(ancestor.Node);
            parents.Push((node, depth));
        }
        return matches.Where(matched.Contains).ToList();
    }

    private async Task<JsonObject> HandleUiAsync(UiSession ui, JsonObject req, CancellationToken cancel)
    {
        string action = ((string?)req["action"] ?? "view").Trim().ToLowerInvariant();
        if (action.Length == 0)
            action = "view";

        bool isReadAction = action is "view" or "tree" or "list" or "read" or "find";
        bool isClickAction = action is "click" or "tap";
        bool isScrollAction = action == "scroll";
        if (!isReadAction && !isClickAction && !isScrollAction)
            return Error("invalid_arg", $"unsupported ui action '{action}'");

        string source = ((string?)req["source"] ?? "auto").Trim().ToLowerInvariant();
        if (source.Length == 0)
            source = "auto";
        if (source is not ("auto" or "jsonui" or "oreui" or "uiautomator"))
            return Error("invalid_arg", $"unsupported ui source '{source}'");

        if (source is "jsonui" or "oreui" && !IsHybrid)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["code"] = "ERR_HYBRID_REQUIRED",
                ["error"] = "ERR_HYBRID_REQUIRED",
                ["message"] = $"ui source '{source}' requires Android Hybrid mode with libbedd_android.so loaded",
            };
        }

        // Fast path: click/tap/scroll with an already-cached ref without re-dumping.
        if ((isClickAction || isScrollAction) &&
            req["ref"] is JsonValue fastRefVal && fastRefVal.TryGetValue(out string? fastRefRaw) &&
            !string.IsNullOrWhiteSpace(fastRefRaw))
        {
            string key = fastRefRaw.Trim();
            if (ui.Current is not { } before || (source != "auto" && source != before.Source) ||
                before.Resolve(key) is not { } node || !TryReadCenter(node, out int x, out int y))
                return Error("not_found", $"unknown UI node ref '{key}'; run ui view first");
            return await ExecuteUiActionAsync(ui, req, before.Source, key, x, y, node, before, cancel).ConfigureAwait(false);
        }

        if (source == "uiautomator")
            return await HandleUiAutomatorAsync(ui, req, action, cancel).ConfigureAwait(false);

        if (source == "jsonui")
            return await HandleJsonUiOnlyAsync(ui, req, isReadAction, isClickAction, cancel).ConfigureAwait(false);

        if (source == "oreui")
            return await HandleOreUiOnlyAsync(ui, req, isReadAction, isClickAction, cancel).ConfigureAwait(false);

        // source == "auto": 3-tier unified UI when Hybrid upstream is connected and Minecraft is in foreground.
        bool tryHybridGameUi = IsHybrid &&
            UpstreamConnected &&
            !IsExplicitlyAndroidOnlyLookup(req) &&
            IsMinecraftForeground();

        if (!tryHybridGameUi)
            return await HandleUiAutomatorAsync(ui, req, action, cancel).ConfigureAwait(false);

        if (isClickAction)
        {
            string? refFilter = GetTrimmedString(req, "ref");
            string? nameFilter = GetTrimmedString(req, "name");
            string? testIdFilter = GetTrimmedString(req, "testId");
            string? idFilter = GetTrimmedString(req, "id");
            string? textFilter = GetTrimmedString(req, "text");
            string? ariaLabelFilter = GetTrimmedString(req, "ariaLabel");
            string? descFilter = GetTrimmedString(req, "desc");

            if (refFilter is null && nameFilter is null && testIdFilter is null &&
                idFilter is null && textFilter is null && ariaLabelFilter is null && descFilter is null)
            {
                return Error("invalid_arg", "ui click requires 'ref', 'name', 'testId', 'id', 'text', or 'ariaLabel'");
            }

            // Tier 1: Native Legacy JSON UI (inspects live SceneStack on game thread).
            var jsonFetched = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
            if (jsonFetched.Ok && !jsonFetched.IsOreUiScene && jsonFetched.Nodes.Count > 0 && testIdFilter is null)
            {
                var matched = FindBestJsonUiNode(
                    jsonFetched.Nodes,
                    refFilter,
                    nameFilter,
                    idFilter,
                    textFilter,
                    ariaLabelFilter ?? descFilter);
                if (matched is null)
                    return Error("not_found", "no matching JSON UI node found");
                if (!TryReadCenter(matched, out int cx, out int cy))
                    return Error("not_found", "matched JSON UI node has no valid screen coordinates");

                string matchedRef = (string?)matched["ref"] ?? "";
                return await ExecuteUiActionAsync(ui, req, "jsonui", matchedRef, cx, cy, matched, jsonFetched.Observation, cancel).ConfigureAwait(false);
            }

            // Tier 2: OreUI (either native ui reported sceneType=="oreui", or native ui unavailable/empty).
            var oreFetched = await FetchAndMapOreUiAsync(req, cancel).ConfigureAwait(false);
            if (oreFetched.Ok && oreFetched.Nodes.Count > 0)
            {
                var matched = FindBestOreUiNode(
                    oreFetched.Nodes,
                    refFilter,
                    testIdFilter,
                    idFilter,
                    textFilter,
                    ariaLabelFilter ?? nameFilter ?? descFilter);
                if (matched is null)
                    return Error("not_found", "no matching OreUI node found");
                if (!TryReadCenter(matched, out int cx, out int cy))
                    return Error("not_found", "matched OreUI node has no valid screen coordinates");

                string matchedRef = (string?)matched["ref"] ?? "";
                return await ExecuteUiActionAsync(ui, req, "oreui", matchedRef, cx, cy, matched, oreFetched.Observation, cancel).ConfigureAwait(false);
            }

            // Tier 3: Fallback to OS uiautomator.
            return await HandleUiAutomatorAsync(ui, req, action, cancel).ConfigureAwait(false);
        }

        if (isScrollAction)
        {
            string? refFilter = GetTrimmedString(req, "ref");
            string? nameFilter = GetTrimmedString(req, "name");
            string? testIdFilter = GetTrimmedString(req, "testId");
            string? idFilter = GetTrimmedString(req, "id");
            string? textFilter = GetTrimmedString(req, "text");
            string? ariaLabelFilter = GetTrimmedString(req, "ariaLabel");
            string? descFilter = GetTrimmedString(req, "desc");

            if (refFilter is not null || nameFilter is not null || testIdFilter is not null ||
                idFilter is not null || textFilter is not null || ariaLabelFilter is not null || descFilter is not null)
            {
                var jsonFetched = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
                if (jsonFetched.Ok && !jsonFetched.IsOreUiScene && jsonFetched.Nodes.Count > 0 && testIdFilter is null)
                {
                    var matched = FindBestJsonUiNode(
                        jsonFetched.Nodes,
                        refFilter,
                        nameFilter,
                        idFilter,
                        textFilter,
                        ariaLabelFilter ?? descFilter);
                    if (matched is null || !TryReadCenter(matched, out int cx, out int cy))
                        return Error("not_found", "no matching JSON UI node found for scroll");
                    return await ExecuteUiActionAsync(ui, req, "jsonui", (string?)matched["ref"], cx, cy, matched, jsonFetched.Observation, cancel).ConfigureAwait(false);
                }

                var oreFetched = await FetchAndMapOreUiAsync(req, cancel).ConfigureAwait(false);
                if (oreFetched.Ok && oreFetched.Nodes.Count > 0)
                {
                    var matched = FindBestOreUiNode(
                        oreFetched.Nodes,
                        refFilter,
                        testIdFilter,
                        idFilter,
                        textFilter,
                        ariaLabelFilter ?? nameFilter ?? descFilter);
                    if (matched is null || !TryReadCenter(matched, out int cx, out int cy))
                        return Error("not_found", "no matching OreUI node found for scroll");
                    return await ExecuteUiActionAsync(ui, req, "oreui", (string?)matched["ref"], cx, cy, matched, oreFetched.Observation, cancel).ConfigureAwait(false);
                }

                return await HandleUiAutomatorAsync(ui, req, action, cancel).ConfigureAwait(false);
            }

            var (sw, sh) = TryGetScreenSize();
            if (sw <= 0 || sh <= 0)
                return Error("adb_error", "unable to determine screen size for ui scroll");

            var probeJson = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
            string scrollSource = (probeJson.Ok && !probeJson.IsOreUiScene && probeJson.Nodes.Count > 0)
                ? "jsonui"
                : "oreui";
            return await ExecuteUiActionAsync(ui, req, scrollSource, null, sw / 2, sh / 2, null,
                scrollSource == "jsonui" ? probeJson.Observation : null, cancel).ConfigureAwait(false);
        }

        // Read actions (auto): view / tree / list / read / find
        {
            // Tier 1: Native Legacy JSON UI.
            var jsonFetched = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
            if (jsonFetched.Ok && !jsonFetched.IsOreUiScene && jsonFetched.Nodes.Count > 0)
            {
                ui.Current = jsonFetched.Observation;
                var filtered = FilterJsonUiNodes(jsonFetched.Nodes, req);
                return BuildJsonUiReadReply(jsonFetched, filtered);
            }

            // Tier 2: OreUI.
            var oreFetched = await FetchAndMapOreUiAsync(req, cancel).ConfigureAwait(false);
            if (oreFetched.Ok && oreFetched.Nodes.Count > 0)
            {
                ui.Current = oreFetched.Observation;
                var filtered = FilterOreUiNodes(oreFetched.Nodes, req);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["source"] = "oreui",
                    ["url"] = oreFetched.Url,
                    ["title"] = oreFetched.Title,
                    ["count"] = filtered.Count,
                    ["nodes"] = filtered,
                };
            }

            // Tier 3: OS uiautomator fallback.
            return await HandleUiAutomatorAsync(ui, req, action, cancel).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> HandleJsonUiOnlyAsync(
        UiSession ui,
        JsonObject req,
        bool isReadAction,
        bool isClickAction,
        CancellationToken cancel)
    {
        if (isClickAction)
        {
            string? refFilter = GetTrimmedString(req, "ref");
            string? nameFilter = GetTrimmedString(req, "name");
            string? idFilter = GetTrimmedString(req, "id");
            string? textFilter = GetTrimmedString(req, "text");
            string? ariaLabelFilter = GetTrimmedString(req, "ariaLabel");

            if (refFilter is null && nameFilter is null && idFilter is null && textFilter is null && ariaLabelFilter is null)
                return Error("invalid_arg", "ui click requires 'ref', 'name', 'id', 'text', or 'ariaLabel'");

            var fetched = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
            if (!fetched.Ok)
                return fetched.ErrorReply ?? Error("not_found", "no JSON UI nodes available");
            if (fetched.IsOreUiScene || fetched.Nodes.Count == 0)
                return Error("not_found", "no JSON UI nodes available");

            var matched = FindBestJsonUiNode(fetched.Nodes, refFilter, nameFilter, idFilter, textFilter, ariaLabelFilter);
            if (matched is null)
                return Error("not_found", "no matching JSON UI node found");
            if (!TryReadCenter(matched, out int cx, out int cy))
                return Error("not_found", "matched JSON UI node has no valid screen coordinates");

            string matchedRef = (string?)matched["ref"] ?? "";
            return await ExecuteUiActionAsync(ui, req, "jsonui", matchedRef, cx, cy, matched, fetched.Observation, cancel).ConfigureAwait(false);
        }

        if (!isReadAction)
        {
            // Scroll action
            string? refFilter = GetTrimmedString(req, "ref");
            string? nameFilter = GetTrimmedString(req, "name");
            string? idFilter = GetTrimmedString(req, "id");
            string? textFilter = GetTrimmedString(req, "text");
            string? ariaLabelFilter = GetTrimmedString(req, "ariaLabel");

            if (refFilter is not null || nameFilter is not null || idFilter is not null || textFilter is not null || ariaLabelFilter is not null)
            {
                var fetched = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
                if (!fetched.Ok)
                    return fetched.ErrorReply ?? Error("not_found", "no JSON UI nodes available");
                if (fetched.IsOreUiScene || fetched.Nodes.Count == 0)
                    return Error("not_found", "no JSON UI nodes available");

                var matched = FindBestJsonUiNode(fetched.Nodes, refFilter, nameFilter, idFilter, textFilter, ariaLabelFilter);
                if (matched is null || !TryReadCenter(matched, out int cx, out int cy))
                    return Error("not_found", "no matching JSON UI node found for scroll");

                return await ExecuteUiActionAsync(ui, req, "jsonui", (string?)matched["ref"], cx, cy, matched, fetched.Observation, cancel).ConfigureAwait(false);
            }

            var (sw, sh) = TryGetScreenSize();
            if (sw <= 0 || sh <= 0)
                return Error("adb_error", "unable to determine screen size for ui scroll");
            return await ExecuteUiActionAsync(ui, req, "jsonui", null, sw / 2, sh / 2, null, null, cancel).ConfigureAwait(false);
        }

        // Read actions
        {
            var fetched = await FetchJsonUiAsync(req, cancel).ConfigureAwait(false);
            if (!fetched.Ok)
                return fetched.ErrorReply ?? Error("upstream_unavailable", "Android upstream BeDD server is not connected");
            ui.Current = fetched.Observation;
            if (fetched.IsOreUiScene || fetched.Nodes.Count == 0)
                return BuildJsonUiReadReply(fetched, new JsonArray());

            var filtered = FilterJsonUiNodes(fetched.Nodes, req);
            return BuildJsonUiReadReply(fetched, filtered);
        }
    }

    private async Task<JsonObject> HandleOreUiOnlyAsync(
        UiSession ui,
        JsonObject req,
        bool isReadAction,
        bool isClickAction,
        CancellationToken cancel)
    {
        if (isClickAction)
        {
            string? refFilter = GetTrimmedString(req, "ref");
            string? testIdFilter = GetTrimmedString(req, "testId");
            string? idFilter = GetTrimmedString(req, "id");
            string? textFilter = GetTrimmedString(req, "text");
            string? ariaLabelFilter = GetTrimmedString(req, "ariaLabel");

            if (refFilter is null && testIdFilter is null && idFilter is null && textFilter is null && ariaLabelFilter is null)
                return Error("invalid_arg", "ui click requires 'ref', 'testId', 'id', 'text', or 'ariaLabel'");

            var fetched = await FetchAndMapOreUiAsync(req, cancel).ConfigureAwait(false);
            if (!fetched.Ok || fetched.Nodes.Count == 0)
                return fetched.ErrorReply ?? Error("not_found", "no OreUI nodes available");

            var matched = FindBestOreUiNode(fetched.Nodes, refFilter, testIdFilter, idFilter, textFilter, ariaLabelFilter);
            if (matched is null)
                return Error("not_found", "no matching OreUI node found");

            if (!TryReadCenter(matched, out int cx, out int cy))
                return Error("not_found", "matched OreUI node has no valid screen coordinates");

            string matchedRef = (string?)matched["ref"] ?? "";
            return await ExecuteUiActionAsync(ui, req, "oreui", matchedRef, cx, cy, matched, fetched.Observation, cancel).ConfigureAwait(false);
        }

        if (!isReadAction)
        {
            // Scroll action
            string? refFilter = GetTrimmedString(req, "ref");
            string? testIdFilter = GetTrimmedString(req, "testId");
            string? idFilter = GetTrimmedString(req, "id");
            string? textFilter = GetTrimmedString(req, "text");
            string? ariaLabelFilter = GetTrimmedString(req, "ariaLabel");

            if (refFilter is not null || testIdFilter is not null || idFilter is not null || textFilter is not null || ariaLabelFilter is not null)
            {
                var fetched = await FetchAndMapOreUiAsync(req, cancel).ConfigureAwait(false);
                if (!fetched.Ok || fetched.Nodes.Count == 0)
                    return fetched.ErrorReply ?? Error("not_found", "no OreUI nodes available");

                var matched = FindBestOreUiNode(fetched.Nodes, refFilter, testIdFilter, idFilter, textFilter, ariaLabelFilter);
                if (matched is null || !TryReadCenter(matched, out int cx, out int cy))
                    return Error("not_found", "no matching OreUI node found for scroll");

                return await ExecuteUiActionAsync(ui, req, "oreui", (string?)matched["ref"], cx, cy, matched, fetched.Observation, cancel).ConfigureAwait(false);
            }

            var (sw, sh) = TryGetScreenSize();
            if (sw <= 0 || sh <= 0)
                return Error("adb_error", "unable to determine screen size for ui scroll");
            return await ExecuteUiActionAsync(ui, req, "oreui", null, sw / 2, sh / 2, null, null, cancel).ConfigureAwait(false);
        }

        // Read actions
        {
            var fetched = await FetchAndMapOreUiAsync(req, cancel).ConfigureAwait(false);
            if (!fetched.Ok)
                return fetched.ErrorReply ?? Error("upstream_unavailable", "Android upstream BeDD server is not connected");
            ui.Current = fetched.Observation;
            if (fetched.Nodes.Count == 0)
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["source"] = "oreui",
                    ["url"] = fetched.Url,
                    ["title"] = fetched.Title,
                    ["count"] = 0,
                    ["nodes"] = new JsonArray(),
                };
            }

            var filtered = FilterOreUiNodes(fetched.Nodes, req);
            return new JsonObject
            {
                ["ok"] = true,
                ["source"] = "oreui",
                ["url"] = fetched.Url,
                ["title"] = fetched.Title,
                ["count"] = filtered.Count,
                ["nodes"] = filtered,
            };
        }
    }

    private JsonArray? ReadUiAutomator(int timeoutMs = 20000)
    {
        // A concurrent dump or a late reply must not replace the XML this read will consume.
        string path = $"/sdcard/bedd_ui_{Guid.NewGuid():N}.xml";
        var (exit, stdout, _) = _adb.Shell(Serial,
            $"uiautomator dump {path} >/dev/null 2>&1 && cat {path} && rm -f {path}",
            RequestDeadline.LimitCurrent(timeoutMs));
        RequestDeadline.Current?.Check();
        return exit == 0 ? TryParseUiAutomatorXml(stdout) : null;
    }

    private async Task<JsonObject> HandleUiAutomatorAsync(UiSession ui, JsonObject req, string action, CancellationToken cancel)
    {
        switch (action)
        {
            case "view":
            case "tree":
            case "list":
            case "read":
            case "find":
            {
                var nodes = ReadUiAutomator();
                if (nodes is null)
                    return Error("ui_unavailable", "uiautomator dump failed");
                ui.Current = DescribeUi(nodes);
                var filtered = FilterUiAutomatorNodes(nodes, req);

                return new JsonObject
                {
                    ["ok"] = true,
                    ["source"] = "uiautomator",
                    ["count"] = filtered.Count,
                    ["nodes"] = filtered,
                };
            }
            case "click":
            case "tap":
            {
                string? nodeRef = GetTrimmedString(req, "ref");
                if (nodeRef is not null)
                    return Error("not_found", $"unknown UI node ref '{nodeRef}'; run ui view first");

                string? textFilter = GetTrimmedString(req, "text");
                string? idFilter = GetTrimmedString(req, "id") ?? GetTrimmedString(req, "resourceId");
                string? descFilter = GetTrimmedString(req, "ariaLabel") ?? GetTrimmedString(req, "desc");
                if (textFilter is null && idFilter is null && descFilter is null)
                    return Error("invalid_arg", "ui click requires a 'ref' string");

                var nodes = ReadUiAutomator();
                if (nodes is null)
                    return Error("ui_unavailable", "uiautomator dump failed");
                var before = DescribeUi(nodes);
                var matched = FindBestUiAutomatorNode(nodes, textFilter, idFilter, descFilter);
                if (matched is null || !TryReadCenter(matched, out int cx, out int cy))
                    return Error("not_found", "no matching UI node found");

                return await ExecuteUiActionAsync(ui, req, "uiautomator", (string?)matched["ref"], cx, cy, matched, before, cancel).ConfigureAwait(false);
            }
            case "scroll":
            {
                string? nodeRef = GetTrimmedString(req, "ref");
                if (nodeRef is not null)
                    return Error("not_found", $"unknown UI node ref '{nodeRef}'; run ui view first");
                var (w, h) = TryGetScreenSize();
                if (w <= 0 || h <= 0)
                    return Error("adb_error", "unable to determine screen size for ui scroll");
                return await ExecuteUiActionAsync(ui, req, "uiautomator", null, w / 2, h / 2, null, null, cancel).ConfigureAwait(false);
            }
            default:
                return Error("invalid_arg", $"unsupported ui action '{action}'");
        }
    }

    private sealed record JsonUiFetchResult(
        bool Ok,
        string SceneType,
        string Scene,
        string Screen,
        string Title,
        List<JsonObject> Nodes,
        JsonObject? ErrorReply,
        UiObservation? Observation = null)
    {
        public bool IsOreUiScene => string.Equals(SceneType, "oreui", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record OreUiFetchResult(
        bool Ok,
        string Url,
        string Title,
        List<JsonObject> Nodes,
        JsonObject? ErrorReply,
        UiObservation? Observation = null);

    private static JsonObject JsonUiReadRequest(JsonObject req)
    {
        var uiReq = new JsonObject
        {
            ["op"] = "ui",
        };
        if (TryGetCoord(req, "maxNodes", out int maxNodes) && maxNodes > 0)
            uiReq["maxNodes"] = maxNodes;
        if (TryGetCoord(req, "timeoutMs", out int timeoutMs) && timeoutMs > 0)
            uiReq["timeoutMs"] = timeoutMs;
        return uiReq;
    }

    private async Task<JsonUiFetchResult> FetchJsonUiAsync(JsonObject req, CancellationToken cancel)
    {
        var uiReq = JsonUiReadRequest(req);
        var uiResp = await TryForwardUpstreamAsync(uiReq, cancel).ConfigureAwait(false);
        if (uiResp is null)
        {
            return new JsonUiFetchResult(
                false,
                "",
                "",
                "",
                "",
                [],
                Error("upstream_unavailable", "Android upstream BeDD server is not connected"));
        }

        if (!GameClient.IsOk(uiResp))
            return new JsonUiFetchResult(false, "", "", "", "", [], uiResp);

        string sceneType = ((string?)uiResp["sceneType"] ?? "").Trim();
        string scene = (string?)uiResp["scene"] ?? "";
        string screen = (string?)uiResp["screen"] ?? (string?)uiResp["screenName"] ?? "";
        string title = (string?)uiResp["title"] ?? "";

        if (string.Equals(sceneType, "oreui", StringComparison.OrdinalIgnoreCase))
            return new JsonUiFetchResult(true, sceneType, scene, screen, title, [], null);

        var observation = DescribeUi(uiResp["nodes"] as JsonArray ?? [], uiResp, uiReq);
        return new JsonUiFetchResult(true, sceneType, scene, screen, title, observation.Nodes, null, observation);
    }

    private static JsonObject BuildJsonUiReadReply(JsonUiFetchResult fetched, JsonArray filtered)
    {
        var reply = new JsonObject
        {
            ["ok"] = true,
            ["source"] = "jsonui",
        };
        if (fetched.SceneType.Length > 0)
            reply["sceneType"] = fetched.SceneType;
        if (fetched.Scene.Length > 0)
            reply["scene"] = fetched.Scene;
        if (fetched.Screen.Length > 0)
            reply["screen"] = fetched.Screen;
        if (fetched.Title.Length > 0)
            reply["title"] = fetched.Title;
        reply["count"] = filtered.Count;
        reply["nodes"] = filtered;
        return reply;
    }

    private static void MapJsonUiTree(
        JsonArray rawNodes,
        double scaleX,
        double scaleY,
        int screenW,
        int screenH,
        ref int nextIndex,
        List<JsonObject> mapped,
        int nestedDepth = 0)
    {
        foreach (var item in rawNodes)
        {
            if (item is not JsonObject rawNode)
                continue;

            int idx = nextIndex++;
            string? existingRef = (string?)rawNode["ref"];
            string nodeRef = string.IsNullOrWhiteSpace(existingRef) ? $"json-{idx}" : existingRef.Trim();

            TryExtractOreUiBounds(
                rawNode,
                scaleX,
                scaleY,
                screenW,
                screenH,
                out int x1,
                out int y1,
                out int x2,
                out int y2,
                out int cx,
                out int cy);

            var unified = BuildUnifiedJsonUiNode(rawNode, nodeRef, x1, y1, x2, y2, cx, cy);
            CopyUiState(rawNode, unified);
            int depth = TryGetCoord(rawNode, "depth", out int level) ? level : nestedDepth;
            if (rawNode.ContainsKey("depth") || nestedDepth > 0 || rawNode["children"] is JsonArray)
                unified["depth"] = depth;
            mapped.Add(unified);

            if (rawNode["children"] is JsonArray children && children.Count > 0)
            {
                MapJsonUiTree(children, scaleX, scaleY, screenW, screenH, ref nextIndex, mapped, depth + 1);
            }
        }
    }

    private static JsonObject OreUiReadRequest(JsonObject req)
    {
        int timeoutMs = TryGetCoord(req, "timeoutMs", out int t) && t > 0 ? t : 2500;
        var oreReq = new JsonObject
        {
            ["op"] = "oreui",
            ["timeoutMs"] = timeoutMs,
        };
        if (GetTrimmedString(req, "url") is { } urlFilter)
            oreReq["url"] = urlFilter;
        return oreReq;
    }

    private async Task<OreUiFetchResult> FetchAndMapOreUiAsync(JsonObject req, CancellationToken cancel)
    {
        var oreReq = OreUiReadRequest(req);
        var oreResp = await TryForwardUpstreamAsync(oreReq, cancel).ConfigureAwait(false);
        if (oreResp is null)
        {
            return new OreUiFetchResult(
                false,
                "",
                "",
                [],
                Error("upstream_unavailable", "Android upstream BeDD server is not connected"));
        }

        if (!GameClient.IsOk(oreResp))
            return new OreUiFetchResult(false, "", "", [], oreResp);

        string url = (string?)oreResp["url"] ?? "";
        string title = (string?)oreResp["title"] ?? "";
        var observation = DescribeUi(oreResp["nodes"] as JsonArray ?? [], oreResp, oreReq);
        return new OreUiFetchResult(true, url, title, observation.Nodes, null, observation);
    }

    private static void MapOreUiTree(
        JsonArray rawNodes,
        double scaleX,
        double scaleY,
        int screenW,
        int screenH,
        bool mutateRawRef,
        ref int nextIndex,
        List<JsonObject> mapped,
        int depth = 0)
    {
        foreach (var item in rawNodes)
        {
            if (item is not JsonObject rawNode)
                continue;

            int idx = nextIndex++;
            string? existingRef = (string?)rawNode["ref"];
            string nodeRef = string.IsNullOrWhiteSpace(existingRef) ? $"ore-{idx}" : existingRef.Trim();
            if (mutateRawRef && string.IsNullOrWhiteSpace(existingRef))
                rawNode["ref"] = nodeRef;

            TryExtractOreUiBounds(
                rawNode,
                scaleX,
                scaleY,
                screenW,
                screenH,
                out int x1,
                out int y1,
                out int x2,
                out int y2,
                out int cx,
                out int cy);

            var unified = BuildUnifiedOreUiNode(rawNode, nodeRef, x1, y1, x2, y2, cx, cy);
            CopyUiState(rawNode, unified);
            if (depth > 0)
                unified["depth"] = depth;
            mapped.Add(unified);

            if (rawNode["children"] is JsonArray children && children.Count > 0)
            {
                MapOreUiTree(children, scaleX, scaleY, screenW, screenH, mutateRawRef, ref nextIndex, mapped, depth + 1);
            }
        }
    }

    private static bool IsOrientationMismatch(double w1, double h1, double w2, double h2) =>
        w1 != h1 && w2 != h2 && ((w1 > h1) != (w2 > h2));

    internal (double ScaleX, double ScaleY, int ScreenW, int ScreenH) ComputeUiScale(JsonObject uiResp, bool cachedOnly = false)
    {
        int screenW, screenH;
        if (cachedOnly)
        {
            lock (_stateLock)
                (screenW, screenH) = (_cachedScreenWidth, _cachedScreenHeight);
        }
        else
            (screenW, screenH) = TryGetScreenSize();
        double vpW = 0;
        double vpH = 0;

        if (uiResp["viewport"] is JsonObject vp)
        {
            if (!TryGetDouble(vp, "width", out vpW))
                TryGetDouble(vp, "w", out vpW);
            if (!TryGetDouble(vp, "height", out vpH))
                TryGetDouble(vp, "h", out vpH);
        }
        if (vpW <= 0)
            TryGetDouble(uiResp, "width", out vpW);
        if (vpH <= 0)
            TryGetDouble(uiResp, "height", out vpH);

        bool hasVp = double.IsFinite(vpW) && vpW > 0 && double.IsFinite(vpH) && vpH > 0;
        if (!hasVp)
            return (1.0, 1.0, screenW, screenH);

        int vpWInt = Math.Max(1, (int)Math.Round(vpW));
        int vpHInt = Math.Max(1, (int)Math.Round(vpH));

        if (screenW <= 0 || screenH <= 0)
            return (1.0, 1.0, vpWInt, vpHInt);

        if (IsOrientationMismatch(vpW, vpH, screenW, screenH))
        {
            var (refreshedW, refreshedH) = cachedOnly ? (screenW, screenH) : TryGetScreenSize(refresh: true);
            if (refreshedW > 0 && refreshedH > 0)
            {
                screenW = refreshedW;
                screenH = refreshedH;
            }

            if (IsOrientationMismatch(vpW, vpH, screenW, screenH))
            {
                int orientedW = screenH;
                int orientedH = screenW;
                double orientedSx = orientedW / vpW;
                double orientedSy = orientedH / vpH;
                double minScale = Math.Min(orientedSx, orientedSy);
                double maxScale = Math.Max(orientedSx, orientedSy);

                if (vpWInt == orientedW && vpHInt == orientedH)
                {
                    CacheScreenSize(orientedW, orientedH, fromNative: UpstreamConnected);
                    return (1.0, 1.0, orientedW, orientedH);
                }

                if (minScale > 0 && maxScale / minScale <= 1.15)
                {
                    CacheScreenSize(orientedW, orientedH, fromNative: UpstreamConnected);
                    return (orientedSx, orientedSy, orientedW, orientedH);
                }

                if (vpW > orientedW || vpH > orientedH)
                {
                    CacheScreenSize(orientedW, orientedH, fromNative: UpstreamConnected);
                    return (orientedSx, orientedSy, orientedW, orientedH);
                }

                return (1.0, 1.0, vpWInt, vpHInt);
            }
        }

        double scaleX = screenW / vpW;
        double scaleY = screenH / vpH;
        return (scaleX, scaleY, screenW, screenH);
    }

    private static bool TryExtractRawRect(JsonNode? rectNode, out double rx1, out double ry1, out double rx2, out double ry2)
    {
        if (rectNode is JsonArray arr && arr.Count >= 4 &&
            arr[0] is JsonValue v0 && TryDoubleValue(v0, out double a0) &&
            arr[1] is JsonValue v1 && TryDoubleValue(v1, out double a1) &&
            arr[2] is JsonValue v2 && TryDoubleValue(v2, out double a2) &&
            arr[3] is JsonValue v3 && TryDoubleValue(v3, out double a3))
        {
            rx1 = a0;
            ry1 = a1;
            rx2 = a2;
            ry2 = a3;
            return true;
        }

        if (rectNode is JsonObject obj)
        {
            bool hasX = TryGetDouble(obj, "x", out double x) || TryGetDouble(obj, "left", out x);
            bool hasY = TryGetDouble(obj, "y", out double y) || TryGetDouble(obj, "top", out y);
            if (hasX && hasY)
            {
                if ((TryGetDouble(obj, "w", out double w) || TryGetDouble(obj, "width", out w)) &&
                    (TryGetDouble(obj, "h", out double h) || TryGetDouble(obj, "height", out h)))
                {
                    rx1 = x;
                    ry1 = y;
                    rx2 = x + w;
                    ry2 = y + h;
                    return true;
                }
                if (TryGetDouble(obj, "right", out double right) && TryGetDouble(obj, "bottom", out double bottom))
                {
                    rx1 = x;
                    ry1 = y;
                    rx2 = right;
                    ry2 = bottom;
                    return true;
                }
            }
        }

        rx1 = ry1 = rx2 = ry2 = 0;
        return false;
    }

    private static bool TryExtractOreUiBounds(
        JsonObject rawNode,
        double scaleX,
        double scaleY,
        int screenW,
        int screenH,
        out int x1,
        out int y1,
        out int x2,
        out int y2,
        out int cx,
        out int cy)
    {
        if (TryExtractRawRect(rawNode["bounds"], out double rx1, out double ry1, out double rx2, out double ry2) ||
            TryExtractRawRect(rawNode["rect"], out rx1, out ry1, out rx2, out ry2) ||
            TryExtractRawRect(rawNode, out rx1, out ry1, out rx2, out ry2))
        {
            if (double.IsFinite(rx1) && double.IsFinite(ry1) && double.IsFinite(rx2) && double.IsFinite(ry2) &&
                rx2 > rx1 && ry2 > ry1)
            {
                x1 = (int)Math.Round(rx1 * scaleX);
                y1 = (int)Math.Round(ry1 * scaleY);
                x2 = (int)Math.Round(rx2 * scaleX);
                y2 = (int)Math.Round(ry2 * scaleY);
                cx = (x1 + x2) / 2;
                cy = (y1 + y2) / 2;
                if (screenW > 0 && screenH > 0)
                {
                    cx = Math.Clamp(cx, 0, screenW - 1);
                    cy = Math.Clamp(cy, 0, screenH - 1);
                }
                return true;
            }
        }

        if (rawNode["center"] is JsonArray centerArr && centerArr.Count >= 2 &&
            centerArr[0] is JsonValue cv0 && TryDoubleValue(cv0, out double rawCx) &&
            centerArr[1] is JsonValue cv1 && TryDoubleValue(cv1, out double rawCy) &&
            double.IsFinite(rawCx) && double.IsFinite(rawCy))
        {
            cx = (int)Math.Round(rawCx * scaleX);
            cy = (int)Math.Round(rawCy * scaleY);
            if (screenW > 0 && screenH > 0)
            {
                cx = Math.Clamp(cx, 0, screenW - 1);
                cy = Math.Clamp(cy, 0, screenH - 1);
            }
            x1 = x2 = cx;
            y1 = y2 = cy;
            return true;
        }

        x1 = y1 = x2 = y2 = cx = cy = 0;
        return false;
    }

    private static JsonObject BuildUnifiedOreUiNode(
        JsonObject rawNode,
        string nodeRef,
        int x1,
        int y1,
        int x2,
        int y2,
        int cx,
        int cy)
    {
        string tag = (string?)rawNode["tag"] ?? "";
        string id = (string?)rawNode["id"] ?? "";
        string testId = (string?)rawNode["testId"] ?? (string?)rawNode["dataTestId"] ?? (string?)rawNode["data-testid"] ?? "";
        string role = (string?)rawNode["role"] ?? "";
        string text = (string?)rawNode["text"] ?? "";
        string ariaLabel = (string?)rawNode["ariaLabel"] ?? (string?)rawNode["aria-label"] ?? (string?)rawNode["name"] ?? "";

        bool clickable;
        if (TryGetBool(rawNode, "clickable", out bool cBool))
        {
            clickable = cBool;
        }
        else if (TryGetCoord(rawNode, "act", out int actVal))
        {
            clickable = actVal > 0;
        }
        else
        {
            string lowerTag = tag.Trim().ToLowerInvariant();
            string lowerRole = role.Trim().ToLowerInvariant();
            clickable = lowerTag is "button" or "a" or "input" or "select" or "textarea" ||
                        lowerRole is "button" or "link" or "tab" or "checkbox" or "radio" or "switch" or "menuitem" or "option" or "slider" or "textbox";
        }

        bool disabled = false;
        if (TryGetBool(rawNode, "disabled", out bool dBool))
            disabled = dBool;
        else if (rawNode["state"] is JsonObject stateObj && TryGetBool(stateObj, "disabled", out bool sdBool))
            disabled = sdBool;

        return new JsonObject
        {
            ["ref"] = nodeRef,
            ["text"] = text,
            ["ariaLabel"] = ariaLabel,
            ["testId"] = testId,
            ["id"] = id,
            ["role"] = role.Length > 0 ? role : tag.ToLowerInvariant(),
            ["tag"] = tag,
            ["clickable"] = clickable,
            ["disabled"] = disabled,
            ["bounds"] = new JsonArray(x1, y1, x2, y2),
            ["center"] = new JsonArray(cx, cy),
        };
    }

    private static JsonObject BuildUnifiedJsonUiNode(
        JsonObject rawNode,
        string nodeRef,
        int x1,
        int y1,
        int x2,
        int y2,
        int cx,
        int cy)
    {
        string name = (string?)rawNode["name"] ?? "";
        string id = (string?)rawNode["id"] ?? "";
        string text = (string?)rawNode["text"] ?? "";
        string ariaLabel = (string?)rawNode["ariaLabel"] ?? (string?)rawNode["aria-label"] ?? (string?)rawNode["label"] ?? "";
        string role = (string?)rawNode["role"] ?? (string?)rawNode["type"] ?? "";
        string path = (string?)rawNode["path"] ?? "";

        bool clickable;
        if (TryGetBool(rawNode, "clickable", out bool cBool))
        {
            clickable = cBool;
        }
        else if (TryGetBool(rawNode, "interactive", out bool iBool))
        {
            clickable = iBool;
        }
        else if (TryGetCoord(rawNode, "act", out int actVal))
        {
            clickable = actVal > 0;
        }
        else
        {
            string lowerRole = role.Trim().ToLowerInvariant();
            clickable = lowerRole is "button" or "toggle" or "slider" or "dropdown" or "edit_box" or "input" or "text_input" or "link" or "tab" or "checkbox" or "switch" ||
                        name.Contains("button", StringComparison.OrdinalIgnoreCase);
        }

        bool disabled = false;
        if (TryGetBool(rawNode, "disabled", out bool dBool))
            disabled = dBool;
        else if (TryGetBool(rawNode, "enabled", out bool eBool))
            disabled = !eBool;

        var node = new JsonObject
        {
            ["ref"] = nodeRef,
            ["name"] = name,
            ["id"] = id,
            ["text"] = text,
            ["ariaLabel"] = ariaLabel,
            ["role"] = role,
            ["clickable"] = clickable,
            ["disabled"] = disabled,
            ["bounds"] = new JsonArray(x1, y1, x2, y2),
            ["center"] = new JsonArray(cx, cy),
        };
        if (path.Length > 0)
            node["path"] = path;
        return node;
    }

    private static readonly string[] UiStateFields = ["visible", "enabled", "selected", "checked", "value"];

    private static void CopyUiState(JsonObject raw, JsonObject node)
    {
        var state = raw["state"] as JsonObject;
        foreach (string field in UiStateFields)
            if ((raw[field] ?? state?[field]) is { } value)
                node[field] = value.DeepClone();
        if ((bool?)state?["invisible"] == true || (bool?)state?["hidden"] == true)
            node["visible"] = false;
    }

    private sealed record UiObservation(JsonObject? ReadRequest, string? Scene, List<JsonObject> Nodes, string Digest)
    {
        public string Source => (string?)ReadRequest?["op"] switch
        {
            "ui" => "jsonui", "oreui" => "oreui", _ => "uiautomator",
        };
        public JsonObject? Resolve(string key) => Nodes.FirstOrDefault(node =>
            key.Equals((string?)node["ref"], StringComparison.OrdinalIgnoreCase) && TryReadBoundsNonEmpty(node));
    }

    private static readonly string[] UiDigestFields =
    [
        "ref", "depth", "tag", "class", "interactive", "act", "hidden", "invisible",
        "name", "path", "role", "id", "testId", "resourceId", "text", "desc", "ariaLabel", "aria-label", "value",
        "visible", "enabled", "disabled", "clickable", "selected", "checked", "bounds", "rect", "center",
    ];

    private UiObservation DescribeUi(JsonArray nodes, JsonObject? response = null, JsonObject? readRequest = null,
        bool assignRefs = false, bool cachedOnly = false)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        void WriteFields(JsonObject node)
        {
            foreach (string key in UiDigestFields)
            {
                if (node[key] is not { } value)
                    continue;
                writer.WritePropertyName(key);
                value.WriteTo(writer);
            }
        }

        void WriteNodes(JsonArray items)
        {
            writer.WriteStartArray();
            foreach (var node in items.OfType<JsonObject>())
            {
                writer.WriteStartObject();
                WriteFields(node);
                if (node["state"] is JsonObject state)
                {
                    writer.WritePropertyName("state");
                    writer.WriteStartObject();
                    WriteFields(state);
                    writer.WriteEndObject();
                }
                if (node["children"] is JsonArray children)
                {
                    writer.WritePropertyName("children");
                    WriteNodes(children);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        writer.WriteStartArray();
        writer.WriteStringValue((string?)response?["url"]);
        writer.WriteStringValue((string?)response?["title"]);
        writer.WriteStringValue((string?)response?["route"]);
        WriteNodes(nodes);
        writer.WriteEndArray();
        writer.Flush();
        string? scene = (string?)response?["scene"] ?? (string?)response?["screen"] ?? (string?)response?["screenName"];
        List<JsonObject> mapped = [];
        if (response is null)
            mapped.AddRange(nodes.OfType<JsonObject>());
        else if (nodes.Count > 0)
        {
            var (sx, sy, w, h) = ComputeUiScale(response, cachedOnly);
            int index = 0;
            if ((string?)readRequest?["op"] == "oreui")
                MapOreUiTree(nodes, sx, sy, w, h, assignRefs, ref index, mapped);
            else
                MapJsonUiTree(nodes, sx, sy, w, h, ref index, mapped);
        }
        return new UiObservation(readRequest, scene, mapped, Convert.ToHexString(SHA256.HashData(buffer.WrittenSpan)));
    }

    private async Task<UiObservation?> ObserveUiAsync(JsonObject? readRequest, CancellationToken cancel, int? remainingMs = null)
    {
        try
        {
            if (readRequest is null)
                return ReadUiAutomator(remainingMs ?? 20000) is { } dump ? DescribeUi(dump) : null;
            var request = (JsonObject)readRequest.DeepClone();
            if (remainingMs is int left)
                request["timeoutMs"] = Math.Min(left, (int?)request["timeoutMs"] ?? left);
            var response = await TryForwardUpstreamAsync(request, cancel).ConfigureAwait(false);
            if (response is null || !GameClient.IsOk(response) || response["nodes"] is not JsonArray nodes ||
                (string?)response["sceneType"] == "unknown" || nodes.Any(n => n is not JsonObject))
                return null;
            return DescribeUi(nodes, response, readRequest, cachedOnly: remainingMs.HasValue);
        }
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            // Input may already have landed. A failed observation cannot invalidate dispatch.
            return null;
        }
    }

    private async Task<UiObservation?> ObserveUntilAsync(UiObservation before, int budgetMs, CancellationToken cancel)
    {
        long start = Stopwatch.GetTimestamp();
        int Remaining() => budgetMs - (int)Math.Ceiling(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        UiObservation? last = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var token = deadline.Token;
        deadline.CancelAfter(budgetMs);
        try
        {
            while (Remaining() > 0)
            {
                // ADB shell is synchronous. Limit both its process timeout and the wait for its result.
                var read = Task.Run(() =>
                {
                    int left = Remaining();
                    return left > 0 ? ObserveUiAsync(before.ReadRequest, token, left) : Task.FromResult<UiObservation?>(null);
                }, token);
                var next = await read.WaitAsync(token).ConfigureAwait(false);
                if (next is null)
                    break;
                last = next;
                if (before.Scene != next.Scene || before.Digest != next.Digest)
                    break;
                int pause = Math.Min(30, Remaining());
                if (pause <= 0)
                    break;
                await Task.Delay(pause, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        return last;
    }

    private async Task<JsonObject> ExecuteUiActionAsync(UiSession ui, JsonObject req, string source, string? nodeRef, int cx, int cy,
        JsonObject? node, UiObservation? before, CancellationToken cancel)
    {
        // A scroll without a target may not have needed a lookup.
        JsonObject? readRequest = before?.ReadRequest ?? source switch
        {
            "jsonui" => JsonUiReadRequest(req),
            "oreui" => OreUiReadRequest(req),
            _ => null,
        };
        before ??= await ObserveUiAsync(readRequest, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        var reply = GetTrimmedString(req, "action")?.Equals("scroll", StringComparison.OrdinalIgnoreCase) == true
            ? ExecuteUiScroll(req, source, nodeRef, cx, cy)
            : ExecuteUiTap(req, source, nodeRef!, cx, cy, node);
        if (!GameClient.IsOk(reply))
            return reply;

        int budget = TryGetCoord(req, "observeMs", out int ms) ? Math.Clamp(ms, 0, 5000) : 150;
        var after = before is null || budget == 0 ? null : await ObserveUntilAsync(before, budget, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        string outcome;
        if (before is null || after is null)
            outcome = "unverified";
        else if ((before.Nodes.Count > 0 && after.Nodes.Count == 0) ||
                 (before.Scene is { Length: > 0 } && after.Scene is { Length: > 0 } && before.Scene != after.Scene))
            outcome = "closed";
        else
            outcome = before.Digest == after.Digest ? "unchanged" : "changed";
        reply["outcome"] = outcome;
        reply["changed"] = outcome is "changed" or "closed";
        ui.Current = outcome == "closed" ? null : after ?? before;
        if (before is not null && after is not null)
            ui.History.Action(reply, Interlocked.Increment(ref _nextUiRevision), source, after.Scene,
                before.Nodes, after.Nodes, outcome == "closed");
        return reply;
    }

    private JsonObject ExecuteUiTap(JsonObject req, string source, string nodeRef, int cx, int cy, JsonObject? node)
    {
        int holdMs = TryGetCoord(req, "holdMs", out int h) || TryGetCoord(req, "durationMs", out h)
            ? Math.Max(0, h)
            : DefaultClickHoldMs;
        RunInputChecked(source == "uiautomator" || holdMs == 0
            ? $"input tap {cx} {cy}"
            : $"input swipe {cx} {cy} {cx} {cy} {holdMs}");

        var clickedNode = node?.DeepClone() ?? new JsonObject
        {
            ["ref"] = nodeRef,
            ["center"] = new JsonArray(cx, cy),
        };

        return new JsonObject
        {
            ["ok"] = true,
            ["source"] = source,
            ["ref"] = nodeRef,
            ["x"] = cx,
            ["y"] = cy,
            ["clicked"] = clickedNode,
        };
    }

    private JsonObject ExecuteUiScroll(JsonObject req, string source, string? nodeRef, int cx, int cy)
    {
        var (w, h) = TryGetScreenSize();
        int durationMs = TryGetCoord(req, "durationMs", out int d) ? Math.Clamp(d, 50, 2000) : 200;

        int dx = 0;
        int dy = 0;
        string? dir = GetTrimmedString(req, "direction")?.ToLowerInvariant();
        int distance = TryGetCoord(req, "distance", out int distVal) || TryGetCoord(req, "pixels", out distVal)
            ? Math.Abs(distVal)
            : 300;

        if (dir is not null)
        {
            switch (dir)
            {
                case "down":
                    dy = distance;
                    break;
                case "up":
                    dy = -distance;
                    break;
                case "right":
                    dx = distance;
                    break;
                case "left":
                    dx = -distance;
                    break;
                default:
                    return Error("invalid_arg", $"unsupported ui scroll direction '{dir}'");
            }
        }
        else
        {
            if (TryGetCoord(req, "deltaY", out int dyVal))
                dy = dyVal;
            else if (TryGetCoord(req, "delta", out int dVal))
                dy = dVal;
            else if (TryGetCoord(req, "notches", out int nVal))
                dy = -nVal * 120;
            else
                dy = 240;

            if (TryGetCoord(req, "deltaX", out int dxVal))
                dx = dxVal;

            if (dy != 0 && Math.Abs(dy) <= 20)
                dy *= 100;
            if (dx != 0 && Math.Abs(dx) <= 20)
                dx *= 100;
        }

        int halfX = Math.Abs(dx) / 2;
        if (dx != 0 && halfX == 0)
            halfX = 1;
        int halfY = Math.Abs(dy) / 2;
        if (dy != 0 && halfY == 0)
            halfY = 1;

        int x1 = dx >= 0 ? cx + halfX : cx - halfX;
        int x2 = dx >= 0 ? cx - halfX : cx + halfX;
        int y1 = dy >= 0 ? cy + halfY : cy - halfY;
        int y2 = dy >= 0 ? cy - halfY : cy + halfY;

        if (w > 0 && h > 0)
        {
            x1 = Math.Clamp(x1, 0, w - 1);
            x2 = Math.Clamp(x2, 0, w - 1);
            y1 = Math.Clamp(y1, 0, h - 1);
            y2 = Math.Clamp(y2, 0, h - 1);
        }

        if (x1 != x2 || y1 != y2)
            RunInputChecked($"input swipe {x1} {y1} {x2} {y2} {durationMs}");

        var reply = new JsonObject
        {
            ["ok"] = true,
            ["source"] = source,
            ["x"] = cx,
            ["y"] = cy,
            ["fromX"] = x1,
            ["fromY"] = y1,
            ["toX"] = x2,
            ["toY"] = y2,
            ["durationMs"] = durationMs,
        };
        if (nodeRef is { Length: > 0 })
            reply["ref"] = nodeRef;
        return reply;
    }

    private static bool IsExplicitlyAndroidOnlyLookup(JsonObject req)
    {
        if (GetTrimmedString(req, "resourceId") is not null)
            return true;

        string? id = GetTrimmedString(req, "id");
        if (id is not null && id.Contains(":id/", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private bool IsMinecraftForeground()
    {
        string focus = QueryCurrentFocus(out _, out _);
        return focus.Contains("com.mojang.minecraftpe", StringComparison.OrdinalIgnoreCase) ||
               focus.Contains("MinecraftActivity", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonArray FilterJsonUiNodes(List<JsonObject> nodes, JsonObject req)
    {
        string? find = req["find"] is JsonValue f && f.TryGetValue(out string? term) && term is { Length: > 0 } ? term : null;
        string? textFilter = GetTrimmedString(req, "text");
        string? queryFilter = GetTrimmedString(req, "query") ?? GetTrimmedString(req, "q");
        string? idFilter = GetTrimmedString(req, "id");
        string? nameFilter = GetTrimmedString(req, "name");
        bool clickableOnly = TryGetBool(req, "clickableOnly", out bool co) && co;

        var result = new JsonArray();
        // The native JSON UI walk is in preorder. Keep only the current branch so repeated
        // sibling names (and therefore identical paths) cannot pull in a previous sibling.
        var branch = new Stack<(int Index, int Depth, string? Path)>();
        var keep = new bool[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (find is not null)
            {
                string? path = (string?)node["path"];
                int depth = (int?)node["depth"] ?? path?.TrimStart('/').Count(c => c == '/') ?? 0;
                while (branch.TryPeek(out var parent) && (parent.Depth >= depth ||
                    (path is not null && parent.Path is not null && !path.StartsWith(parent.Path + "/", StringComparison.Ordinal))))
                    branch.Pop();
                branch.Push((i, depth, path));
            }
            if (clickableOnly && !((bool?)node["clickable"] ?? false))
                continue;

            string text = (string?)node["text"] ?? "";
            string ariaLabel = (string?)node["ariaLabel"] ?? "";
            string id = (string?)node["id"] ?? "";
            string name = (string?)node["name"] ?? "";

            if (textFilter is not null &&
                !text.Contains(textFilter, StringComparison.OrdinalIgnoreCase) &&
                !ariaLabel.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (queryFilter is not null &&
                !text.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !ariaLabel.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !name.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !id.Contains(queryFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (idFilter is not null && !id.Contains(idFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (nameFilter is not null && !name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            if (find is null)
                keep[i] = true;
            else if (text.Contains(find, StringComparison.OrdinalIgnoreCase) || name.Contains(find, StringComparison.OrdinalIgnoreCase) ||
                     (node["value"] is JsonValue v && v.TryGetValue(out string? value) && value.Contains(find, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var ancestor in branch)
                {
                    if (keep[ancestor.Index])
                        break;
                    keep[ancestor.Index] = true;
                }
            }
        }
        for (int i = 0; i < nodes.Count; i++)
            if (keep[i])
                result.Add(nodes[i].DeepClone());
        return result;
    }

    private static JsonArray FilterOreUiNodes(List<JsonObject> nodes, JsonObject req)
    {
        string? textFilter = GetTrimmedString(req, "text");
        string? queryFilter = GetTrimmedString(req, "query") ?? GetTrimmedString(req, "q");
        string? idFilter = GetTrimmedString(req, "id");
        string? testIdFilter = GetTrimmedString(req, "testId");
        bool clickableOnly = TryGetBool(req, "clickableOnly", out bool co) && co;

        var result = new JsonArray();
        foreach (var node in nodes)
        {
            if (clickableOnly && !((bool?)node["clickable"] ?? false))
                continue;

            string text = (string?)node["text"] ?? "";
            string ariaLabel = (string?)node["ariaLabel"] ?? "";
            string id = (string?)node["id"] ?? "";
            string testId = (string?)node["testId"] ?? "";

            if (textFilter is not null &&
                !text.Contains(textFilter, StringComparison.OrdinalIgnoreCase) &&
                !ariaLabel.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (queryFilter is not null &&
                !text.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !ariaLabel.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !testId.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !id.Contains(queryFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (idFilter is not null && !id.Contains(idFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (testIdFilter is not null && !testId.Contains(testIdFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            result.Add((JsonNode)node.DeepClone());
        }
        return result;
    }

    private static JsonArray FilterUiAutomatorNodes(JsonArray nodes, JsonObject req)
    {
        string? textFilter = GetTrimmedString(req, "text");
        string? queryFilter = GetTrimmedString(req, "query") ?? GetTrimmedString(req, "q");
        string? idFilter = GetTrimmedString(req, "id") ?? GetTrimmedString(req, "resourceId");
        bool clickableOnly = TryGetBool(req, "clickableOnly", out bool co) && co;

        if (textFilter is null && queryFilter is null && idFilter is null && !clickableOnly)
            return nodes;

        var result = new JsonArray();
        foreach (var item in nodes)
        {
            if (item is not JsonObject node)
                continue;
            if (clickableOnly && !((bool?)node["clickable"] ?? false))
                continue;

            string text = (string?)node["text"] ?? "";
            string desc = (string?)node["desc"] ?? "";
            string resId = (string?)node["resourceId"] ?? "";

            if (textFilter is not null &&
                !text.Contains(textFilter, StringComparison.OrdinalIgnoreCase) &&
                !desc.Contains(textFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (queryFilter is not null &&
                !text.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !desc.Contains(queryFilter, StringComparison.OrdinalIgnoreCase) &&
                !resId.Contains(queryFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (idFilter is not null && !resId.Contains(idFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            result.Add((JsonNode)node.DeepClone());
        }
        return result;
    }

    private static JsonObject? FindBestJsonUiNode(
        List<JsonObject> nodes,
        string? refFilter,
        string? nameFilter,
        string? idFilter,
        string? textFilter,
        string? ariaLabelFilter)
    {
        JsonObject? bestExact = null;
        JsonObject? bestSubstr = null;

        foreach (var node in nodes)
        {
            if (!TryReadBoundsNonEmpty(node))
                continue;

            string nodeRef = (string?)node["ref"] ?? "";
            string name = (string?)node["name"] ?? "";
            string id = (string?)node["id"] ?? "";
            string text = (string?)node["text"] ?? "";
            string ariaLabel = (string?)node["ariaLabel"] ?? "";
            bool clickable = (bool?)node["clickable"] ?? false;

            if (refFilter is not null && !string.Equals(nodeRef, refFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            bool exact = true;
            bool substr = true;

            if (nameFilter is not null)
            {
                bool eq = string.Equals(name, nameFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }
            if (idFilter is not null)
            {
                bool eq = string.Equals(id, idFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = id.Contains(idFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }
            if (ariaLabelFilter is not null)
            {
                bool eq = string.Equals(ariaLabel, ariaLabelFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = ariaLabel.Contains(ariaLabelFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }
            if (textFilter is not null)
            {
                bool eq = string.Equals(text, textFilter, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(ariaLabel, textFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = text.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ||
                           ariaLabel.Contains(textFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }

            if (exact)
            {
                if (bestExact is null || (clickable && !((bool?)bestExact["clickable"] ?? false)))
                    bestExact = node;
            }
            else if (substr)
            {
                if (bestSubstr is null || (clickable && !((bool?)bestSubstr["clickable"] ?? false)))
                    bestSubstr = node;
            }
        }

        return bestExact ?? bestSubstr;
    }

    private static JsonObject? FindBestOreUiNode(
        List<JsonObject> nodes,
        string? refFilter,
        string? testIdFilter,
        string? idFilter,
        string? textFilter,
        string? ariaLabelFilter)
    {
        JsonObject? bestExact = null;
        JsonObject? bestSubstr = null;

        foreach (var node in nodes)
        {
            if (!TryReadBoundsNonEmpty(node))
                continue;

            string nodeRef = (string?)node["ref"] ?? "";
            string testId = (string?)node["testId"] ?? "";
            string id = (string?)node["id"] ?? "";
            string text = (string?)node["text"] ?? "";
            string ariaLabel = (string?)node["ariaLabel"] ?? "";
            bool clickable = (bool?)node["clickable"] ?? false;

            if (refFilter is not null && !string.Equals(nodeRef, refFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            bool exact = true;
            bool substr = true;

            if (testIdFilter is not null)
            {
                bool eq = string.Equals(testId, testIdFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = testId.Contains(testIdFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }
            if (idFilter is not null)
            {
                bool eq = string.Equals(id, idFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = id.Contains(idFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }
            if (ariaLabelFilter is not null)
            {
                bool eq = string.Equals(ariaLabel, ariaLabelFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = ariaLabel.Contains(ariaLabelFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }
            if (textFilter is not null)
            {
                bool eq = string.Equals(text, textFilter, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(ariaLabel, textFilter, StringComparison.OrdinalIgnoreCase);
                bool sub = text.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ||
                           ariaLabel.Contains(textFilter, StringComparison.OrdinalIgnoreCase);
                exact &= eq;
                substr &= sub;
            }

            if (exact)
            {
                if (bestExact is null || (clickable && !((bool?)bestExact["clickable"] ?? false)))
                    bestExact = node;
            }
            else if (substr)
            {
                if (bestSubstr is null || (clickable && !((bool?)bestSubstr["clickable"] ?? false)))
                    bestSubstr = node;
            }
        }

        return bestExact ?? bestSubstr;
    }

    private static JsonObject? FindBestUiAutomatorNode(
        JsonArray nodes,
        string? textFilter,
        string? idFilter,
        string? descFilter)
    {
        JsonObject? bestExact = null;
        JsonObject? bestSubstr = null;

        foreach (var item in nodes)
        {
            if (item is not JsonObject node)
                continue;

            string text = (string?)node["text"] ?? "";
            string desc = (string?)node["desc"] ?? "";
            string resId = (string?)node["resourceId"] ?? "";
            bool clickable = (bool?)node["clickable"] ?? false;

            bool exact = true;
            bool substr = true;

            if (idFilter is not null)
            {
                exact &= string.Equals(resId, idFilter, StringComparison.OrdinalIgnoreCase);
                substr &= resId.Contains(idFilter, StringComparison.OrdinalIgnoreCase);
            }
            if (descFilter is not null)
            {
                exact &= string.Equals(desc, descFilter, StringComparison.OrdinalIgnoreCase);
                substr &= desc.Contains(descFilter, StringComparison.OrdinalIgnoreCase);
            }
            if (textFilter is not null)
            {
                exact &= string.Equals(text, textFilter, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(desc, textFilter, StringComparison.OrdinalIgnoreCase);
                substr &= text.Contains(textFilter, StringComparison.OrdinalIgnoreCase) ||
                          desc.Contains(textFilter, StringComparison.OrdinalIgnoreCase);
            }

            if (exact)
            {
                if (bestExact is null || (clickable && !((bool?)bestExact["clickable"] ?? false)))
                    bestExact = node;
            }
            else if (substr)
            {
                if (bestSubstr is null || (clickable && !((bool?)bestSubstr["clickable"] ?? false)))
                    bestSubstr = node;
            }
        }

        return bestExact ?? bestSubstr;
    }

    private static bool TryReadBoundsNonEmpty(JsonObject node)
    {
        if (node["bounds"] is JsonArray b && b.Count >= 4 &&
            b[0] is JsonValue b0 && TryIntValue(b0, out int x1) &&
            b[1] is JsonValue b1 && TryIntValue(b1, out int y1) &&
            b[2] is JsonValue b2 && TryIntValue(b2, out int x2) &&
            b[3] is JsonValue b3 && TryIntValue(b3, out int y2))
        {
            if (x2 > x1 && y2 > y1)
                return true;
        }
        return TryReadCenter(node, out int cx, out int cy) && (cx != 0 || cy != 0);
    }

    private static bool TryReadCenter(JsonObject node, out int cx, out int cy)
    {
        if (node["center"] is JsonArray c && c.Count >= 2 &&
            c[0] is JsonValue c0 && TryIntValue(c0, out cx) &&
            c[1] is JsonValue c1 && TryIntValue(c1, out cy))
        {
            return true;
        }
        cx = 0;
        cy = 0;
        return false;
    }

    private static string? GetTrimmedString(JsonObject obj, string name)
    {
        if (obj[name] is JsonValue jv && jv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        return null;
    }

    private static bool TryDoubleValue(JsonValue jv, out double value)
    {
        if (jv.TryGetValue(out double d))
        {
            value = d;
            return true;
        }
        if (jv.TryGetValue(out int i))
        {
            value = i;
            return true;
        }
        if (jv.TryGetValue(out long l))
        {
            value = l;
            return true;
        }
        if (jv.TryGetValue(out float f))
        {
            value = f;
            return true;
        }
        if (jv.TryGetValue(out decimal m))
        {
            value = (double)m;
            return true;
        }
        value = 0;
        return false;
    }

    internal static JsonArray ParseUiAutomatorXml(string xml) => TryParseUiAutomatorXml(xml) ?? new JsonArray();

    private static JsonArray? TryParseUiAutomatorXml(string xml)
    {
        var nodes = new JsonArray();
        if (string.IsNullOrWhiteSpace(xml))
            return null;

        string trimmed = xml.Trim();
        int xmlStart = trimmed.IndexOf("<?xml", StringComparison.Ordinal);
        if (xmlStart < 0)
            xmlStart = trimmed.IndexOf("<hierarchy", StringComparison.Ordinal);
        if (xmlStart > 0)
            trimmed = trimmed[xmlStart..];

        XDocument doc;
        try
        {
            doc = XDocument.Parse(trimmed);
        }
        catch (XmlException)
        {
            return null;
        }
        if (doc.Root?.Name != "hierarchy")
            return null;

        int index = 0;
        foreach (var el in doc.Descendants("node"))
        {
            if (string.Equals((string?)el.Attribute("visible-to-user"), "false", StringComparison.OrdinalIgnoreCase))
                continue;

            string? boundsStr = (string?)el.Attribute("bounds");
            if (string.IsNullOrWhiteSpace(boundsStr))
                continue;

            var m = BoundsRegex.Match(boundsStr.Trim());
            if (!m.Success)
                continue;

            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x1) ||
                !int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y1) ||
                !int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x2) ||
                !int.TryParse(m.Groups[4].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y2))
            {
                continue;
            }
            if (x2 <= x1 || y2 <= y1)
                continue;

            string text = (string?)el.Attribute("text") ?? "";
            string desc = (string?)el.Attribute("content-desc") ?? "";
            string resourceId = (string?)el.Attribute("resource-id") ?? "";
            string className = (string?)el.Attribute("class") ?? "";
            bool clickable = string.Equals((string?)el.Attribute("clickable"), "true", StringComparison.OrdinalIgnoreCase);

            if (!clickable &&
                string.IsNullOrWhiteSpace(text) &&
                string.IsNullOrWhiteSpace(desc) &&
                string.IsNullOrWhiteSpace(resourceId))
            {
                continue;
            }

            int cx = (x1 + x2) / 2;
            int cy = (y1 + y2) / 2;
            nodes.Add((JsonNode)new JsonObject
            {
                ["ref"] = $"n{index++}",
                ["text"] = text,
                ["desc"] = desc,
                ["resourceId"] = resourceId,
                ["class"] = className,
                ["role"] = className.Split('.').Last().ToLowerInvariant() switch
                {
                    "button" or "imagebutton" => "button",
                    "switch" or "checkbox" or "togglebutton" => "toggle",
                    "edittext" => "text_input",
                    "seekbar" => "slider",
                    "scrollview" or "horizontalscrollview" or "listview" or "recyclerview" => "scroll",
                    _ => clickable ? "button" : "text",
                },
                ["clickable"] = clickable,
                ["enabled"] = (string?)el.Attribute("enabled") != "false",
                ["checked"] = (string?)el.Attribute("checked") == "true",
                ["selected"] = (string?)el.Attribute("selected") == "true",
                ["bounds"] = new JsonArray(x1, y1, x2, y2),
                ["center"] = new JsonArray(cx, cy),
            });
        }

        return nodes;
    }

    // `steps`: the requests in order through DispatchOpAsync, as requests of their own, stopping at the
    // first that fails, then `observe` (world and/or ui). The same shape as the Windows mod's op.
    internal const int MaxSteps = 64;
    private const int MaxStepDelayMs = 2000;
    private const int MaxBudgetMs = 60000;

    // Propagate the deadline into nested reads and synchronous ADB calls without exposing it on the wire.
    private sealed class RequestDeadline(TimeProvider clock, int limitMs, CancellationToken cancel)
    {
        private static readonly AsyncLocal<RequestDeadline?> Active = new();
        public static RequestDeadline? Current => Active.Value;
        private readonly long _start = clock.GetTimestamp();
        private readonly RequestDeadline? _parent = Current;
        private volatile bool _expired;

        public long ElapsedMs => (long)clock.GetElapsedTime(_start).TotalMilliseconds;
        public int RemainingMs => _expired || cancel.IsCancellationRequested ? 0 :
            (int)Math.Clamp(limitMs - ElapsedMs, 0, _parent?.RemainingMs ?? limitMs);

        public void Check()
        {
            if (RemainingMs == 0)
                throw new OperationCanceledException(cancel);
        }

        public int Limit(int ms)
        {
            int left = RemainingMs;
            return left > 0 ? Math.Min(left, ms) : throw new OperationCanceledException(cancel);
        }

        public static int LimitCurrent(int ms) => Current?.Limit(ms) ?? ms;

        public async Task PauseAsync(int ms)
        {
            long wake = ElapsedMs + ms;
            while (true)
            {
                long pause = Math.Min(wake - ElapsedMs, RemainingMs);
                if (pause <= 0)
                    return;
                await Task.Delay((int)pause, cancel).ConfigureAwait(false);
            }
        }

        public async Task<JsonObject?> RunAsync(Func<CancellationToken, Task<JsonObject>> run)
        {
            int left = RemainingMs;
            if (left == 0)
                return null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stop.CancelAfter(left);
            var token = stop.Token;
            try
            {
                // Some ADB methods block even before the first await. Stop waiting for them at the deadline.
                var task = Task.Run(() =>
                {
                    Active.Value = this;
                    Check();
                    return run(token);
                }, token);
                var reply = await task.WaitAsync(token).ConfigureAwait(false);
                return RemainingMs > 0 && !token.IsCancellationRequested ? reply : null;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                // The timer can fire just before the clock reaches the next millisecond. Once
                // it fires, no later step or observation may reuse that fraction of the budget.
                if (stop.IsCancellationRequested)
                    _expired = true;
            }
        }
    }

    private static readonly HashSet<string> StepOps =
    [
        "key", "text", "mouse", "raw", "release", "flush", "focus", "ui", "look", "input", "slot", "action", "button", "settings",
        "send", "stack", "timescale", "join", "wait", "dig",
    ];
    private static readonly string[] StepKeep =
    [
        "code", "error", "outcome", "screen", "target", "ref", "diff", "view", "revision", "slot", "yaw", "pitch", "broken", "block",
        "reached", "moved", "ticks", "waitedMs", "line", "candidates", "matched",
    ];

    internal static string? CheckStep(JsonNode? node)
    {
        if (node is not JsonObject step)
            return "a step is an object {op, ...}";
        string op = GetTrimmedString(step, "op")?.ToLowerInvariant() ?? "";
        if (op.Length == 0)
            return "a step needs \"op\"";
        if (op == "steps")
            return "steps do not nest";
        if (!StepOps.Contains(op))
            return $"'{op}' is not a step (reads go in \"observe\")";
        if (op == "ui")
        {
            string action = GetTrimmedString(step, "action")?.ToLowerInvariant() ?? "";
            if (action is "" or "view" or "tree" or "list" or "read" or "find")
                return "a ui step acts: it needs \"action\" (reads go in \"observe\")";
        }
        return null;
    }

    private async Task<JsonObject> HandleStepsAsync(JsonObject req, WebSocket? callerWs, UiSession ui, CancellationToken cancel)
    {
        var deadline = new RequestDeadline(_options.Clock, MaxBudgetMs, cancel);
        if (req["steps"] is not JsonArray steps || steps.Count == 0)
            return Error("bad_args", "steps needs \"steps\": [{op, ...}, ...]");
        if (steps.Count > MaxSteps)
            return Error("bad_args", $"at most {MaxSteps} steps in one batch");
        int delayMs = 0;
        if (req.ContainsKey("delayMs") && (req["delayMs"] is not JsonValue delay || !delay.TryGetValue(out delayMs) || delayMs < 0 || delayMs > MaxStepDelayMs))
            return Error("bad_args", $"delayMs must be 0..{MaxStepDelayMs}");
        if (req.ContainsKey("observe") && req["observe"] is not JsonObject)
            return Error("bad_args", "observe must be {world?: {fields}, ui?: {...}}");
        for (int i = 0; i < steps.Count; i++)
        {
            if (CheckStep(steps[i]) is { } why)
            {
                var e = Error("bad_args", $"step {i}: {why}; nothing ran");
                e["failedStep"] = i;
                e["executed"] = 0;
                return e;
            }
        }

        static JsonObject BatchTimeout() => Error("timeout", "the batch ran out of its 60 s");
        async Task<JsonObject> RunAsync(JsonObject request)
        {
            request.Remove("id");
            return await deadline.RunAsync(async token =>
                (await DispatchOpAsync(request, callerWs, ui, token).ConfigureAwait(false)).Reply
            ).ConfigureAwait(false) ?? BatchTimeout();
        }

        bool verbose = TryGetBool(req, "verbose", out bool v) && v;
        var results = new JsonArray();
        JsonObject? failed = null;
        int executed = 0;
        for (; executed < steps.Count; executed++)
        {
            if (executed > 0 && delayMs > 0)
                await deadline.PauseAsync(delayMs).ConfigureAwait(false);
            if (deadline.RemainingMs == 0)
            {
                failed = Error("timeout", $"the batch ran out of its 60 s before step {executed}");
                failed["failedStep"] = executed;
                break;
            }
            var step = (JsonObject)steps[executed]!.DeepClone();
            var r = await RunAsync(step).ConfigureAwait(false);
            bool ok = GameClient.IsOk(r);
            JsonObject kept;
            if (verbose)
            {
                kept = (JsonObject)r.DeepClone();
                kept.Remove("id");
            }
            else
            {
                kept = new JsonObject { ["ok"] = ok };
                foreach (string k in StepKeep)
                    if (r[k] is { } value)
                        kept[k] = value.DeepClone();
            }
            results.Add((JsonNode)kept);
            if (!ok)
            {
                string op = (string?)step["op"] ?? "";
                failed = Error("failed", $"step {executed} ({op}) failed: {(string?)r["error"] ?? "no reason given"}");
                if ((string?)r["code"] is { Length: > 0 } code)
                    failed["code"] = code;
                failed["failedStep"] = executed;
                executed++;
                break;
            }
        }

        JsonObject? observation = null;
        if (req["observe"] is JsonObject spec && deadline.RemainingMs > 0)
        {
            observation = new JsonObject();
            foreach (string op in new[] { "world", "ui" })
            {
                if (!spec.ContainsKey(op))
                    continue;
                var read = spec[op] is JsonObject options ? (JsonObject)options.DeepClone() : new JsonObject();
                read.Remove("action");
                read["op"] = op;
                var observed = await RunAsync(read).ConfigureAwait(false);
                observed.Remove("id");
                observed.Remove("ok");
                observation[op] = observed;
            }
        }
        var reply = failed ?? (deadline.RemainingMs == 0 ? BatchTimeout() : new JsonObject { ["ok"] = true });
        reply["executed"] = executed;
        reply["results"] = results;
        reply["ms"] = deadline.ElapsedMs;
        if (observation is not null)
            reply["observation"] = observation;
        return reply;
    }

    // Internal UI reads must not replace the caller's current refs or publish a revision.
    private async Task<JsonObject> HandleWaitAsync(JsonObject req, CancellationToken cancel)
    {
        int timeoutMs = 5000;
        if (req.ContainsKey("timeoutMs") && (req["timeoutMs"] is not JsonValue timeout || !timeout.TryGetValue(out timeoutMs) || timeoutMs < 0))
            return Error("bad_args", "timeoutMs must be >= 0");
        var deadline = new RequestDeadline(_options.Clock, Math.Min(timeoutMs, MaxBudgetMs), cancel);
        if (req["until"] is not JsonObject until || until.Count == 0)
            return Error("bad_args", "wait needs \"until\": {screen, inLevel, ui:{find, present}, tick, ticks, ms}");
        foreach (var (k, _) in until)
        {
            if (k is not ("screen" or "inLevel" or "ui" or "tick" or "ticks" or "ms"))
                return Error("bad_args", $"unknown wait condition '{k}' (screen, inLevel, ui, tick, ticks, ms)");
        }
        bool checkLevel = until.ContainsKey("inLevel"), inLevel = false;
        if (checkLevel && !TryGetBool(until, "inLevel", out inLevel))
            return Error("bad_args", "until.inLevel must be true or false");
        bool relative = until.ContainsKey("ticks");
        if (relative && until.ContainsKey("tick"))
            return Error("bad_args", "until.tick and until.ticks are exclusive");
        bool checkTick = relative || until.ContainsKey("tick");
        ulong target = 0;
        if (checkTick && (until[relative ? "ticks" : "tick"] is not JsonValue count || !count.TryGetValue(out target)))
            return Error("bad_args", "until.tick and until.ticks must be non-negative integers");
        string? screen = null;
        if (until.ContainsKey("screen"))
        {
            screen = GetTrimmedString(until, "screen");
            if (screen is null)
                return Error("bad_args", "until.screen must be a screen name");
        }
        string? find = null;
        bool present = true;
        if (until.ContainsKey("ui"))
        {
            if (until["ui"] is not JsonObject ui || GetTrimmedString(ui, "find") is not { } f)
                return Error("bad_args", "until.ui must be {find: \"<text>\", present: true|false}");
            find = f;
            if (ui.ContainsKey("present") && !TryGetBool(ui, "present", out present))
                return Error("bad_args", "until.ui.present must be true or false");
        }
        int minMs = 0;
        if (until.ContainsKey("ms") && (until["ms"] is not JsonValue ms || !ms.TryGetValue(out minMs) || minMs < 0))
            return Error("bad_args", "until.ms must be >= 0");
        bool needWorld = checkLevel || checkTick;
        var last = new JsonObject();
        ulong? baseline = null;
        bool levelClock = false;
        while (deadline.RemainingMs > 0)
        {
            bool worldOk = !needWorld;
            bool screenOk = screen is null, uiOk = find is null;
            if (needWorld || (screen is not null && IsHybrid))
            {
                var world = await deadline.RunAsync(token => HandleHybridOnlyOpAsync("world",
                    new JsonObject { ["op"] = "world" }, token)).ConfigureAwait(false);
                if (world is null)
                    break;
                if (GameClient.IsOk(world))
                {
                    bool hasLevel = TryGetBool(world, "inLevel", out bool live);
                    if (hasLevel)
                    {
                        live &= !world.ContainsKey("player") || world["player"] is not null;
                        last["inLevel"] = live;
                    }
                    worldOk = !checkLevel || (hasLevel && live == inLevel);
                    if (world["topScreen"] is { } top)
                    {
                        last["topScreen"] = top.DeepClone();
                        screenOk |= string.Equals((string?)top, screen, StringComparison.OrdinalIgnoreCase);
                    }
                    if (world["tick"] is JsonValue value && value.TryGetValue(out ulong tick))
                    {
                        last["tick"] = tick;
                        // Level and update counters have different origins. Never subtract one from the other.
                        bool useLevel = world.ContainsKey("levelTick");
                        if (baseline is null || levelClock != useLevel)
                        {
                            levelClock = useLevel;
                            baseline = tick;
                        }
                        worldOk &= relative ? tick >= baseline.Value && tick - baseline.Value >= target : tick >= target;
                    }
                    else if (checkTick)
                        worldOk = false;
                }
                else if (needWorld && (string?)world["code"] != "timeout")
                    return world;
            }
            bool timeOk = deadline.ElapsedMs >= minMs;
            if (timeOk && worldOk && (!screenOk || find is not null))
            {
                var read = new JsonObject { ["op"] = "ui" };
                if (find is not null)
                    read["query"] = find;
                var r = await deadline.RunAsync(token => HandleUiAsync(new UiSession(), read, token)).ConfigureAwait(false);
                if (r is null)
                    break;
                if (GameClient.IsOk(r))
                {
                    string? current = (string?)r["screen"] ?? (string?)r["url"] ?? (string?)r["scene"] ?? (string?)r["title"];
                    if (current is not null)
                    {
                        last["screen"] = current;
                        screenOk |= string.Equals(current, screen, StringComparison.OrdinalIgnoreCase);
                    }
                    if (find is not null && r["nodes"] is JsonArray nodes)
                    {
                        last.Remove("line");
                        if (nodes.Count > 0 && (nodes[0]?["text"] ?? nodes[0]?["name"]) is { } line)
                            last["line"] = line.DeepClone();
                        uiOk = present == (nodes.Count > 0);
                    }
                }
            }
            long elapsed = deadline.ElapsedMs;
            if (timeOk && worldOk && screenOk && uiOk && deadline.RemainingMs > 0)
            {
                last["ok"] = true;
                last["waitedMs"] = elapsed;
                return last;
            }
            int pause = timeOk ? 50 : (int)Math.Max(0, minMs - elapsed);
            await deadline.PauseAsync(needWorld ? Math.Min(50, pause) : pause).ConfigureAwait(false);
        }
        var error = Error("timeout", "the game did not reach the state within timeoutMs");
        error["waitedMs"] = deadline.ElapsedMs;
        error["last"] = last;
        return error;
    }

    private async Task<JsonObject> HandleScreenshotAsync(JsonObject req, CancellationToken cancel)
    {
        string sourceReq = ((string?)req["source"] ?? "").Trim().ToLowerInvariant();
        bool preferNative = TryGetBool(req, "preferNative", out bool pn) && pn;
        // The base64 goes out once, in "data"; compact:false also repeats it in "base64" (older clients).
        bool compact = true;
        if (req.ContainsKey("compact") && !TryGetBool(req, "compact", out compact))
            return Error("invalid_arg", "compact must be a boolean");
        if (!TryParseImageRequest(req, out ImageRequest image, out JsonObject? invalid))
            return invalid!;

        if ((sourceReq == "egl" || preferNative) && IsHybrid && UpstreamConnected)
        {
            // Request the full frame. The proxy applies the crop and scale exactly once.
            var capture = new JsonObject { ["op"] = "screenshot", ["timeoutMs"] = req["timeoutMs"]?.DeepClone() };
            var forwarded = await TryForwardUpstreamAsync(capture, cancel).ConfigureAwait(false);
            if (forwarded is not null && GameClient.IsOk(forwarded))
            {
                string? b64 = (string?)forwarded["data"] ?? (string?)forwarded["base64"];
                if (!string.IsNullOrWhiteSpace(b64))
                {
                    string fmt = (string?)forwarded["format"] is { Length: > 0 } f ? f : "png";
                    byte[]? decoded = null;
                    try
                    {
                        decoded = Convert.FromBase64String(b64);
                    }
                    catch (FormatException)
                    {
                        // Retry with ADB; the original payload cannot be cropped or re-encoded.
                    }

                    if (decoded is { Length: > 0 })
                    {
                        if (!TryParsePngSize(decoded, out int nw, out int nh))
                        {
                            TryGetCoord(forwarded, "width", out nw);
                            TryGetCoord(forwarded, "height", out nh);
                        }
                        return BuildScreenshotReply(decoded, b64, nw, nh, fmt, source: "egl", compact, image);
                    }
                }
            }
        }

        byte[] png;
        try
        {
            png = _adb.ExecOutBytes(Serial, "screencap -p", 30000);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException)
        {
            return Error("unavailable", e.Message);
        }
        if (!TryParsePngSize(png, out int width, out int height))
            return Error("unavailable", "ADB screencap did not return a PNG");

        return BuildScreenshotReply(png, existingBase64: null, width, height, format: "png", source: "adb", compact, image);
    }

    internal static bool TryParseImageRequest(JsonObject req, out ImageRequest image, out JsonObject? error)
    {
        image = new ImageRequest
        {
            RequiresTransform = req.ContainsKey("format") || req.ContainsKey("quality") || req.ContainsKey("maxWidth") || req["region"] is not null,
        };
        error = null;
        if (req.ContainsKey("format"))
        {
            if (req["format"] is not JsonValue format || !format.TryGetValue(out string? fmt) || fmt is not ("png" or "jpeg"))
            {
                error = Error("invalid_arg", "format must be \"png\" or \"jpeg\"");
                return false;
            }
            image = image with { Png = fmt == "png" };
        }
        if (req.ContainsKey("quality"))
        {
            if (req["quality"] is not JsonValue quality || !quality.TryGetValue(out int q) || q is < 1 or > 100)
            {
                error = Error("invalid_arg", "quality must be 1..100");
                return false;
            }
            image = image with { Quality = q };
        }
        if (req.ContainsKey("maxWidth"))
        {
            if (req["maxWidth"] is not JsonValue width || !width.TryGetValue(out int mw) || mw is < 0 or > 1_000_000_000)
            {
                error = Error("invalid_arg", "maxWidth must be an integer in 0..1000000000 (0 = full size)");
                return false;
            }
            image = image with { MaxWidth = mw };
        }
        if (req["region"] is JsonNode regionNode)
        {
            if (regionNode is not JsonObject region)
            {
                error = Error("invalid_arg", "region must be {x,y,w,h} (pixels) or {rx,ry,rw,rh} (fractions)");
                return false;
            }
            bool px = region.ContainsKey("x") || region.ContainsKey("y") || region.ContainsKey("w") || region.ContainsKey("h");
            bool fr = region.ContainsKey("rx") || region.ContainsKey("ry") || region.ContainsKey("rw") || region.ContainsKey("rh");
            string[] keys = fr ? ["rx", "ry", "rw", "rh"] : ["x", "y", "w", "h"];
            var v = new double[4];
            bool ok = px != fr;
            for (int i = 0; ok && i < 4; i++)
                ok = region[keys[i]]?.GetValueKind() == JsonValueKind.Number && TryGetDouble(region, keys[i], out v[i]) &&
                    double.IsFinite(v[i]) && (fr || (v[i] == Math.Truncate(v[i]) && v[i] <= 1e9));
            ok = ok && v[0] >= 0 && v[1] >= 0 && v[2] > 0 && v[3] > 0 && (!fr || (v[0] + v[2] <= 1 + 1e-9 && v[1] + v[3] <= 1 + 1e-9));
            if (!ok)
            {
                error = Error("invalid_arg", "region must be {x,y,w,h} (pixels, w and h > 0) or {rx,ry,rw,rh} (fractions within 0..1)");
                return false;
            }
            image = image with { HasRegion = true, Fractions = fr, X = v[0], Y = v[1], W = v[2], H = v[3] };
        }
        return true;
    }

    private static JsonObject BuildScreenshotReply(
        byte[] bytes,
        string? existingBase64,
        int width,
        int height,
        string format,
        string source,
        bool compact,
        ImageRequest image)
    {
        TranscodedImage? shot;
        try
        {
            shot = WicTranscoder.Transcode(bytes, image);
        }
        catch (ArgumentException e)
        {
            return Error("invalid_arg", e.Message);
        }
        if (shot is null && image.RequiresTransform)
            return Error("unavailable", "the picture could not be transformed as requested");
        if (shot is not null)
        {
            bytes = shot.Bytes;
            existingBase64 = null;
            format = shot.Format;
            width = shot.Width;
            height = shot.Height;
        }

        string b64 = existingBase64 ?? Convert.ToBase64String(bytes);
        var reply = new JsonObject
        {
            ["ok"] = true,
            ["format"] = format,
            ["bytes"] = bytes.Length,
            ["width"] = width,
            ["height"] = height,
            ["data"] = b64,
            ["source"] = source,
        };
        if (!compact)
            reply["base64"] = b64;
        if (shot is not null)
        {
            if (shot.Width != shot.CropW || shot.Height != shot.CropH)
            {
                reply["origWidth"] = shot.CropW;
                reply["origHeight"] = shot.CropH;
            }
            reply["region"] = new JsonObject { ["x"] = shot.CropX, ["y"] = shot.CropY, ["w"] = shot.CropW, ["h"] = shot.CropH };
        }
        return reply;
    }

    private bool TryResolveMousePoint(
        JsonObject req,
        out int x,
        out int y,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        if (TryGetDouble(req, "rx", out double rx) && TryGetDouble(req, "ry", out double ry))
        {
            if (!double.IsFinite(rx) || !double.IsFinite(ry))
            {
                x = 0;
                y = 0;
                errorCode = "invalid_arg";
                errorMessage = "rx and ry must be finite numbers";
                return false;
            }
            var (w, h) = TryGetScreenSize();
            if (w <= 0 || h <= 0)
            {
                x = 0;
                y = 0;
                errorCode = "adb_error";
                errorMessage = "unable to determine screen size for relative coordinates";
                return false;
            }
            x = Math.Clamp((int)Math.Round(Math.Clamp(rx, 0.0, 1.0) * w), 0, w - 1);
            y = Math.Clamp((int)Math.Round(Math.Clamp(ry, 0.0, 1.0) * h), 0, h - 1);
            return true;
        }

        if (TryGetCoord(req, "x", out x) && TryGetCoord(req, "y", out y))
            return true;

        x = 0;
        y = 0;
        errorCode = "invalid_arg";
        errorMessage = "mouse requires numeric x/y, rx/ry, or ref";
        return false;
    }

    private JsonObject HandleMouse(JsonObject req)
    {
        string action = ((string?)req["action"] ?? "click").Trim().ToLowerInvariant();
        switch (action)
        {
            case "click":
            case "tap":
            {
                if (!TryResolveMousePoint(req, out int x, out int y, out string? errCode, out string? errMsg))
                    return Error(errCode!, errMsg!);
                int holdMs = TryGetCoord(req, "holdMs", out int h) || TryGetCoord(req, "durationMs", out h)
                    ? Math.Max(0, h)
                    : DefaultClickHoldMs;
                RunInputChecked(holdMs == 0
                    ? $"input tap {x} {y}"
                    : $"input swipe {x} {y} {x} {y} {holdMs}");
                return new JsonObject
                {
                    ["ok"] = true,
                    ["x"] = x,
                    ["y"] = y,
                };
            }
            case "drag":
            case "swipe":
            {
                if (!TryResolveMousePoint(req, out int x, out int y, out string? errCode, out string? errMsg))
                    return Error(errCode!, errMsg!);
                int x2;
                int y2;
                if (TryGetDouble(req, "rx2", out double rx2) && TryGetDouble(req, "ry2", out double ry2) &&
                    double.IsFinite(rx2) && double.IsFinite(ry2))
                {
                    var (w, h) = TryGetScreenSize();
                    if (w <= 0 || h <= 0)
                        return Error("adb_error", "unable to determine screen size for relative swipe end");
                    x2 = Math.Clamp((int)Math.Round(Math.Clamp(rx2, 0.0, 1.0) * w), 0, w - 1);
                    y2 = Math.Clamp((int)Math.Round(Math.Clamp(ry2, 0.0, 1.0) * h), 0, h - 1);
                }
                else
                {
                    if (!TryGetCoord(req, "x2", out x2) && !TryGetCoord(req, "toX", out x2) && !TryGetCoord(req, "endX", out x2))
                        return Error("invalid_arg", "mouse swipe requires numeric x2");
                    if (!TryGetCoord(req, "y2", out y2) && !TryGetCoord(req, "toY", out y2) && !TryGetCoord(req, "endY", out y2))
                        return Error("invalid_arg", "mouse swipe requires numeric y2");
                }
                int durationMs = TryGetCoord(req, "durationMs", out int d) || TryGetCoord(req, "duration", out d)
                    ? Math.Max(1, d)
                    : 300;
                RunInputChecked($"input swipe {x} {y} {x2} {y2} {durationMs}");
                return new JsonObject { ["ok"] = true };
            }
            case "wheel":
            {
                int cx;
                int cy;
                var (w, h) = TryGetScreenSize();
                bool hasExplicitPos = req["ref"] is not null ||
                                      req["rx"] is not null || req["ry"] is not null ||
                                      req["x"] is not null || req["y"] is not null;
                if (hasExplicitPos)
                {
                    if (!TryResolveMousePoint(req, out cx, out cy, out string? errCode, out string? errMsg))
                        return Error(errCode!, errMsg!);
                }
                else
                {
                    if (w <= 0 || h <= 0)
                        return Error("adb_error", "unable to determine screen size for wheel scroll");
                    cx = w / 2;
                    cy = h / 2;
                }

                int delta;
                if (TryGetCoord(req, "deltaY", out int dyVal))
                    delta = dyVal;
                else if (TryGetCoord(req, "delta", out int dVal))
                    delta = dVal;
                else if (TryGetCoord(req, "notches", out int nVal))
                    delta = -nVal * 120;
                else
                    delta = 120;

                int pixels = delta;
                if (pixels != 0 && Math.Abs(pixels) <= 20)
                    pixels *= 100;

                int durationMs = TryGetCoord(req, "durationMs", out int wd) ? Math.Clamp(wd, 50, 2000) : 200;
                int half = Math.Abs(pixels) / 2;
                if (pixels != 0 && half == 0)
                    half = 1;

                int y1 = pixels >= 0 ? cy + half : cy - half;
                int y2 = pixels >= 0 ? cy - half : cy + half;
                if (w > 0 && h > 0)
                {
                    cx = Math.Clamp(cx, 0, w - 1);
                    y1 = Math.Clamp(y1, 0, h - 1);
                    y2 = Math.Clamp(y2, 0, h - 1);
                }

                if (pixels != 0 && y1 != y2)
                    RunInputChecked($"input swipe {cx} {y1} {cx} {y2} {durationMs}");

                return new JsonObject
                {
                    ["ok"] = true,
                    ["x"] = cx,
                    ["y"] = cy,
                    ["fromY"] = y1,
                    ["toY"] = y2,
                    ["deltaY"] = delta,
                    ["durationMs"] = durationMs,
                };
            }
            case "down":
            {
                if (TryResolveMousePoint(req, out int x, out int y, out _, out _))
                {
                    lock (_stateLock)
                    {
                        _lastDownX = x;
                        _lastDownY = y;
                        _hasDown = true;
                    }
                }
                return new JsonObject { ["ok"] = true };
            }
            case "up":
            {
                bool hasReqPos = TryResolveMousePoint(req, out int x, out int y, out _, out _);
                lock (_stateLock)
                {
                    if (!hasReqPos)
                    {
                        if (!_hasDown)
                            return Error("invalid_arg", "mouse up requires numeric x and y (or a preceding down)");
                        x = _lastDownX;
                        y = _lastDownY;
                    }
                    _hasDown = false;
                }
                RunInputChecked($"input tap {x} {y}");
                return new JsonObject { ["ok"] = true };
            }
            case "move":
                return new JsonObject { ["ok"] = true };
            default:
                return Error("invalid_arg", $"unsupported mouse action '{action}'");
        }
    }

    private JsonObject HandleKey(JsonObject req)
    {
        if (!TryResolveAndroidKeyCode(req, out int keycode))
            return Error("invalid_arg", "key requires a known key name, vk, or numeric Android keycode");

        string action = ((string?)req["action"] ?? "press").Trim().ToLowerInvariant();
        string keyLabel = ResolveKeyLabel(req, keycode);
        int holdMs = TryGetCoord(req, "holdMs", out int h) ? Math.Max(0, h) : 0;

        switch (action)
        {
            case "press":
            {
                bool longPress = holdMs >= 400;
                RunInputChecked(longPress
                    ? $"input keyevent --longpress {keycode}"
                    : $"input keyevent {keycode}");
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "press",
                    ["keycode"] = keycode,
                    ["longpress"] = longPress,
                };
            }
            case "down":
            {
                lock (_stateLock)
                    _heldKeys.Add(keyLabel);
                RunInputChecked($"input keyevent {keycode}");
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "down",
                    ["key"] = keyLabel,
                    ["keycode"] = keycode,
                };
            }
            case "up":
            {
                bool removed;
                lock (_stateLock)
                {
                    removed = _heldKeys.Remove(keyLabel);
                    if (!removed && _heldKeys.Count > 0)
                    {
                        List<string>? toRemove = null;
                        foreach (string held in _heldKeys)
                        {
                            if (TryMapKeyNameToAndroidKeyCode(held, out int heldCode) && heldCode == keycode)
                            {
                                toRemove ??= [];
                                toRemove.Add(held);
                            }
                        }
                        if (toRemove is not null)
                        {
                            foreach (string held in toRemove)
                                removed |= _heldKeys.Remove(held);
                        }
                    }
                }
                return new JsonObject
                {
                    ["ok"] = true,
                    ["action"] = "up",
                    ["key"] = keyLabel,
                    ["keycode"] = keycode,
                    ["wasHeld"] = removed,
                };
            }
            default:
                return Error("invalid_arg", $"unsupported key action '{action}'");
        }
    }

    private JsonObject HandleText(JsonObject req)
    {
        string? text = (string?)req["text"];
        if (text is null)
            return Error("invalid_arg", "text requires a 'text' string");

        int delayMs = TryGetCoord(req, "delayMs", out int d) ? Math.Max(0, d) : 0;
        if (text.Length > 0)
        {
            if (delayMs > 0 && text.Length <= 64)
            {
                int stepDelay = Math.Min(delayMs, 500);
                for (int i = 0; i < text.Length; i++)
                {
                    string escapedChar = AdbClient.EscapeInputText(text[i].ToString());
                    if (escapedChar.Length > 0)
                        RunInputChecked($"input text {escapedChar}");
                    if (i + 1 < text.Length)
                        Thread.Sleep(stepDelay);
                }
            }
            else
            {
                string escaped = AdbClient.EscapeInputText(text);
                if (escaped.Length > 0)
                    RunInputChecked($"input text {escaped}");
            }
        }
        return new JsonObject { ["ok"] = true };
    }

    private JsonObject HandleRaw(JsonObject req)
    {
        double dx = TryGetDouble(req, "dx", out double dxVal) ? dxVal : 0.0;
        double dy = TryGetDouble(req, "dy", out double dyVal) ? dyVal : 0.0;
        if (!double.IsFinite(dx) || !double.IsFinite(dy))
            return Error("invalid_arg", "raw dx and dy must be finite numbers");

        var (w, h) = TryGetScreenSize();
        if (w <= 0 || h <= 0)
            return Error("adb_error", "unable to determine screen size for raw input");

        int x = TryGetCoord(req, "x", out int reqX) ? Math.Clamp(reqX, 0, w - 1) : w / 2;
        int y = TryGetCoord(req, "y", out int reqY) ? Math.Clamp(reqY, 0, h - 1) : h / 2;

        int durationMs;
        if (TryGetCoord(req, "durationMs", out int dMs))
            durationMs = Math.Clamp(dMs, 50, 2000);
        else if (TryGetCoord(req, "steps", out int steps) && steps > 0)
            durationMs = Math.Clamp(steps * 16, 50, 2000);
        else
            durationMs = 180;

        int tx = Math.Clamp((int)Math.Round(x + dx), 0, w - 1);
        int ty = Math.Clamp((int)Math.Round(y + dy), 0, h - 1);

        RunInputChecked($"input swipe {x} {y} {tx} {ty} {durationMs}");
        return new JsonObject
        {
            ["ok"] = true,
            ["dx"] = dx,
            ["dy"] = dy,
            ["from"] = new JsonArray(x, y),
            ["to"] = new JsonArray(tx, ty),
            ["durationMs"] = durationMs,
        };
    }

    private async Task<JsonObject> HandleReleaseAsync(JsonObject req, CancellationToken cancel)
    {
        string[] released;
        bool wasPointerDown;
        int cancelX;
        int cancelY;
        lock (_stateLock)
        {
            released = [.. _heldKeys];
            _heldKeys.Clear();
            _hasDown = false;
            wasPointerDown = _mgrPointerDown;
            cancelX = _mgrPointerX;
            cancelY = _mgrPointerY;
            _mgrPointerDown = false;
            _mgrMovedSinceDown = false;
            _mgrShiftDown = false;
            _mgrControl = 0;
            _mgrLastKeyDownVk = -1;
        }
        Array.Sort(released, StringComparer.Ordinal);
        if (wasPointerDown && TryGetActiveMotionSession())
        {
            ClampToDisplay(ref cancelX, ref cancelY);
            EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchCancel, cancelX, cancelY));
        }

        if (IsHybrid && UpstreamConnected)
        {
            try
            {
                await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        var releasedArr = new JsonArray();
        foreach (string k in released)
            releasedArr.Add((JsonNode)JsonValue.Create(k));

        return new JsonObject
        {
            ["ok"] = true,
            ["releasedKeys"] = releasedArr,
        };
    }

    private async Task<JsonObject> HandleFlushAsync(JsonObject req, CancellationToken cancel)
    {
        if (IsHybrid)
        {
            var forwarded = await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
            if (forwarded is not null && GameClient.IsOk(forwarded))
            {
                forwarded["source"] ??= "egl";
                return forwarded;
            }
        }

        _ = _adb.GetProp(Serial, "sys.boot_completed");
        return new JsonObject
        {
            ["ok"] = true,
            ["source"] = "adb",
        };
    }

    private JsonObject HandleFocus(JsonObject req)
    {
        string focus = QueryCurrentFocus(out _, out _, forceRefresh: true);
        bool hasRestoreFlag = TryGetBool(req, "restore", out bool restoreFlag);
        string? explicitPkg = ((string?)req["package"])?.Trim();

        bool shouldRestore = restoreFlag || (!string.IsNullOrEmpty(explicitPkg) && (!hasRestoreFlag || restoreFlag));
        string? targetPkg = !string.IsNullOrEmpty(explicitPkg)
            ? explicitPkg
            : _options.StopAppOnClose?.Trim();

        bool restored = false;
        if (shouldRestore && !string.IsNullOrEmpty(targetPkg))
        {
            RequestDeadline.Current?.Check();
            _adb.StartApp(Serial, targetPkg);
            restored = true;
            focus = QueryCurrentFocus(out _, out _, forceRefresh: true);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["focus"] = focus,
            ["restored"] = restored,
        };
    }

    private async Task<JsonObject> HandleWindowAsync(JsonObject req, CancellationToken cancel)
    {
        bool reset = TryGetBool(req, "reset", out bool resetFlag) && resetFlag;
        int reqW = TryGetCoord(req, "width", out int wVal)
            ? wVal
            : (TryGetCoord(req, "clientWidth", out int cwVal) ? cwVal : 0);
        int reqH = TryGetCoord(req, "height", out int hVal)
            ? hVal
            : (TryGetCoord(req, "clientHeight", out int chVal) ? chVal : 0);

        if (reset)
        {
            RunInputChecked("wm size reset");
            InvalidateScreenSizeCache();
        }
        else if (reqW > 0 && reqH > 0)
        {
            RunInputChecked($"wm size {reqW}x{reqH}");
            InvalidateScreenSizeCache();
        }

        int clientWidth = 0;
        int clientHeight = 0;
        if (IsHybrid)
        {
            var upstreamReq = reset || (reqW > 0 && reqH > 0)
                ? new JsonObject { ["op"] = "window" }
                : req;
            var forwarded = await TryForwardUpstreamAsync(upstreamReq, cancel).ConfigureAwait(false);
            if (forwarded is not null && GameClient.IsOk(forwarded))
            {
                if (TryGetCoord(forwarded, "clientWidth", out int uw) && uw > 0)
                    clientWidth = uw;
                else if (forwarded["client"] is JsonObject cObj &&
                         (TryGetCoord(cObj, "width", out uw) || TryGetCoord(cObj, "w", out uw)) && uw > 0)
                    clientWidth = uw;
                else if (TryGetCoord(forwarded, "width", out uw) && uw > 0)
                    clientWidth = uw;

                if (TryGetCoord(forwarded, "clientHeight", out int uh) && uh > 0)
                    clientHeight = uh;
                else if (forwarded["client"] is JsonObject cObj2 &&
                         (TryGetCoord(cObj2, "height", out uh) || TryGetCoord(cObj2, "h", out uh)) && uh > 0)
                    clientHeight = uh;
                else if (TryGetCoord(forwarded, "height", out uh) && uh > 0)
                    clientHeight = uh;
            }
        }

        if (clientWidth > 0 && clientHeight > 0)
        {
            CacheScreenSize(clientWidth, clientHeight, fromNative: true);
            return new JsonObject
            {
                ["ok"] = true,
                ["width"] = clientWidth,
                ["height"] = clientHeight,
                ["clientWidth"] = clientWidth,
                ["clientHeight"] = clientHeight,
            };
        }

        var (width, height) = TryGetScreenSize(refresh: true);
        if (clientWidth <= 0)
            clientWidth = width;
        if (clientHeight <= 0)
            clientHeight = height;
        if (width <= 0)
            width = clientWidth;
        if (height <= 0)
            height = clientHeight;

        return new JsonObject
        {
            ["ok"] = true,
            ["width"] = width,
            ["height"] = height,
            ["clientWidth"] = clientWidth,
            ["clientHeight"] = clientHeight,
        };
    }

    private async Task<JsonObject> HandleManagerAsync(JsonObject req, WebSocket? callerWs, CancellationToken cancel)
    {
        string action = ((string?)req["action"] ?? "status").Trim().ToLowerInvariant();
        switch (action)
        {
            case "attach":
            {
                bool attached = !TryGetBool(req, "attached", out bool attachFlag) || attachFlag;
                bool wasPointerDown = false;
                int cancelX = 0;
                int cancelY = 0;
                lock (_stateLock)
                {
                    _managerAttached = attached;
                    _managerWs = attached ? callerWs : null;
                    if (!attached)
                    {
                        wasPointerDown = _mgrPointerDown;
                        cancelX = _mgrPointerX;
                        cancelY = _mgrPointerY;
                        _mgrPointerDown = false;
                        _mgrMovedSinceDown = false;
                        _mgrShiftDown = false;
                        _mgrControl = 0;
                        _heldKeys.Clear();
                        _mgrLastKeyDownVk = -1;
                    }
                }
                if (wasPointerDown && TryGetActiveMotionSession())
                {
                    ClampToDisplay(ref cancelX, ref cancelY);
                    EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchCancel, cancelX, cancelY));
                }

                nint hwnd = 0;
                if (attached)
                {
                    hwnd = DiscoverEmulatorHwnd(cloakIfAttached: true);
                }
                else
                {
                    RestoreCloakedWindow();
                    hwnd = DiscoverEmulatorHwnd(cloakIfAttached: false);
                }

                if (IsHybrid && UpstreamConnected)
                {
                    try
                    {
                        await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                bool muted = IsAudioMuted();
                return new JsonObject
                {
                    ["ok"] = true,
                    ["attached"] = attached,
                    ["audioMuted"] = muted,
                    ["audio"] = !muted,
                    ["label"] = _options.Label,
                    ["platform"] = "android",
                    ["androidMode"] = TargetMode,
                    ["hwnd"] = (long)hwnd,
                    ["previewMode"] = "frame",
                };
            }
            case "detach":
            {
                bool wasPointerDown;
                int cancelX;
                int cancelY;
                lock (_stateLock)
                {
                    _managerAttached = false;
                    _managerWs = null;
                    wasPointerDown = _mgrPointerDown;
                    cancelX = _mgrPointerX;
                    cancelY = _mgrPointerY;
                    _mgrPointerDown = false;
                    _mgrMovedSinceDown = false;
                    _mgrShiftDown = false;
                    _mgrControl = 0;
                    _heldKeys.Clear();
                    _mgrLastKeyDownVk = -1;
                }
                if (wasPointerDown && TryGetActiveMotionSession())
                {
                    ClampToDisplay(ref cancelX, ref cancelY);
                    EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchCancel, cancelX, cancelY));
                }
                RestoreCloakedWindow();

                if (IsHybrid && UpstreamConnected)
                {
                    try
                    {
                        await TryForwardUpstreamAsync(req, cancel).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                bool muted = IsAudioMuted();
                return new JsonObject
                {
                    ["ok"] = true,
                    ["attached"] = false,
                    ["audioMuted"] = muted,
                    ["audio"] = !muted,
                    ["label"] = _options.Label,
                };
            }
            case "input":
            {
                // Only chords need device confirmation. Wait outside the batch lock so other
                // clients can still queue input or release held keys while the worker drains.
                var chords = new List<Task<bool>>();
                var reply = HandleManagerInput(req, chords);
                if (chords.Count != 0 && (await Task.WhenAll(chords).WaitAsync(cancel).ConfigureAwait(false)).Contains(false))
                    return Error("unsupported", "Android input keycombination failed or is unavailable; other events may have run");
                return reply;
            }
            case "audio":
            {
                bool muted;
                if (TryGetBool(req, "muted", out bool mVal))
                    muted = mVal;
                else if (TryGetBool(req, "on", out bool onVal))
                    muted = !onVal;
                else
                    return Error("invalid_arg", "manager audio requires boolean 'muted' or 'on'");

                lock (_stateLock)
                    _audioMuted = muted;

                if (IsHybrid && UpstreamConnected)
                {
                    try
                    {
                        var normalizedReq = new JsonObject
                        {
                            ["op"] = "manager",
                            ["action"] = "audio",
                            ["on"] = !muted,
                            ["muted"] = muted,
                        };
                        await TryForwardUpstreamAsync(normalizedReq, cancel).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                try
                {
                    int level = muted ? 0 : 8;
                    _adb.Shell(Serial, $"cmd media_session volume --stream 3 --set {level}", 10000);
                }
                catch (Exception)
                {
                }

                return new JsonObject
                {
                    ["ok"] = true,
                    ["attached"] = IsManagerAttached(),
                    ["audioMuted"] = muted,
                    ["muted"] = muted,
                    ["audio"] = !muted,
                };
            }
            case "status":
            {
                bool attached;
                bool muted;
                lock (_stateLock)
                {
                    attached = _managerAttached;
                    muted = _audioMuted;
                }
                nint hwnd = DiscoverEmulatorHwnd(cloakIfAttached: false);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["attached"] = attached,
                    ["audioMuted"] = muted,
                    ["audio"] = !muted,
                    ["label"] = _options.Label,
                    ["platform"] = "android",
                    ["androidMode"] = TargetMode,
                    ["hwnd"] = (long)hwnd,
                    ["previewMode"] = "frame",
                    ["bridgeMode"] = BridgeMode,
                    ["upstreamConnected"] = UpstreamConnected,
                };
            }
            default:
                return Error("invalid_arg", $"unsupported manager action '{action}'");
        }
    }

    private bool EnsureInputWorker(out IAndroidInputSession? session)
    {
        if (Volatile.Read(ref _stopped) != 0)
        {
            session = null;
            return false;
        }

        lock (_inputQueueLock)
        {
            if (_inputSession is not null)
            {
                session = _inputSession;
                return true;
            }
            if (_inputSessionProbed)
            {
                session = null;
                return false;
            }
            _inputSessionProbed = true;

            IAndroidInputSession? opened = null;
            try
            {
                opened = _adb.OpenInputSession(Serial);
            }
            catch (Exception ex)
            {
                _options.Log?.Invoke($"android input session open failed: {ex.Message}; falling back to adb shell");
                opened = null;
            }

            if (opened is null)
            {
                session = null;
                return false;
            }

            if (Volatile.Read(ref _stopped) != 0)
            {
                try { opened.Dispose(); } catch (Exception) { }
                session = null;
                return false;
            }

            _inputSession = opened;
            _inputWorkerTask = Task.Run(() => InputWorkerLoopAsync(opened, _stop.Token));
            session = opened;
            return true;
        }
    }

    private bool TryGetActiveMotionSession()
    {
        if (Volatile.Read(ref _stopped) != 0)
            return false;
        lock (_inputQueueLock)
            return _inputSession is { SupportsMotionEvent: true };
    }

    private bool EnqueueInputAction(ManagerInputAction action)
    {
        if (Volatile.Read(ref _stopped) != 0)
            return false;

        lock (_inputQueueLock)
        {
            if (_inputSession is null)
                return false;

            if (action.Kind == ManagerInputKind.TouchUp)
            {
                if (_hasPendingTouchMove)
                {
                    _hasPendingTouchMove = false;
                    _inputQueue.Enqueue(new ManagerInputAction(ManagerInputKind.TouchMove, _pendingTouchMoveX, _pendingTouchMoveY));
                }
            }
            else if (action.Kind == ManagerInputKind.TouchCancel)
            {
                _hasPendingTouchMove = false;
            }

            _inputQueue.Enqueue(action);
        }

        TryReleaseInputSignal();
        return true;
    }

    private bool EnqueueTouchMove(int x, int y)
    {
        if (Volatile.Read(ref _stopped) != 0)
            return false;

        bool shouldSignal;
        lock (_inputQueueLock)
        {
            if (_inputSession is null)
                return false;

            shouldSignal = !_hasPendingTouchMove;
            _hasPendingTouchMove = true;
            _pendingTouchMoveX = x;
            _pendingTouchMoveY = y;
        }

        if (shouldSignal)
            TryReleaseInputSignal();
        return true;
    }

    private void TryReleaseInputSignal()
    {
        try
        {
            _inputSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task InputWorkerLoopAsync(IAndroidInputSession session, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await _inputSignal.WaitAsync(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            while (!cancel.IsCancellationRequested)
            {
                ManagerInputAction action;
                bool hasAction = false;
                lock (_inputQueueLock)
                {
                    if (_inputQueue.Count > 0)
                    {
                        action = _inputQueue.Dequeue();
                        hasAction = true;
                    }
                    else if (_hasPendingTouchMove)
                    {
                        action = new ManagerInputAction(ManagerInputKind.TouchMove, _pendingTouchMoveX, _pendingTouchMoveY);
                        _hasPendingTouchMove = false;
                        hasAction = true;
                    }
                    else
                    {
                        action = default;
                    }
                }

                if (!hasAction)
                    break;

                try
                {
                    await ExecuteInputActionAsync(session, action, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _options.Log?.Invoke($"android input worker error: {ex.Message}");
                }
            }
        }
    }

    private async Task ExecuteInputActionAsync(IAndroidInputSession session, ManagerInputAction action, CancellationToken cancel)
    {
        switch (action.Kind)
        {
            case ManagerInputKind.TouchDown:
            {
                if (session.TryExecute($"cmd input touchscreen motionevent DOWN {action.X1} {action.Y1}"))
                {
                    _workerTouchIsDown = true;
                    _workerTouchDownTickMs = Environment.TickCount64;
                    Interlocked.Increment(ref _syntheticCount);
                }
                break;
            }
            case ManagerInputKind.TouchMove:
            {
                if (_workerTouchIsDown &&
                    session.TryExecute($"cmd input touchscreen motionevent MOVE {action.X1} {action.Y1}"))
                {
                    Interlocked.Increment(ref _syntheticCount);
                }
                break;
            }
            case ManagerInputKind.TouchUp:
            {
                if (_workerTouchIsDown)
                {
                    long elapsed = Environment.TickCount64 - _workerTouchDownTickMs;
                    if (elapsed < MinTapHoldMs)
                        await Task.Delay((int)(MinTapHoldMs - elapsed), cancel).ConfigureAwait(false);
                    _workerTouchIsDown = false;
                    if (session.TryExecute($"cmd input touchscreen motionevent UP {action.X1} {action.Y1}"))
                        Interlocked.Increment(ref _syntheticCount);
                }
                break;
            }
            case ManagerInputKind.TouchCancel:
            {
                if (_workerTouchIsDown)
                {
                    _workerTouchIsDown = false;
                    if (session.TryExecute($"cmd input touchscreen motionevent CANCEL {action.X1} {action.Y1}"))
                        Interlocked.Increment(ref _syntheticCount);
                }
                break;
            }
            case ManagerInputKind.Swipe:
            {
                if (session.TryExecute($"cmd input touchscreen swipe {action.X1} {action.Y1} {action.X2} {action.Y2} {action.Param}"))
                    Interlocked.Increment(ref _syntheticCount);
                break;
            }
            case ManagerInputKind.Scroll:
            {
                if (session.SupportsMouseScroll)
                {
                    if (session.TryExecute($"cmd input mouse scroll {action.X1} {action.Y1} --axis VSCROLL,{action.Param}"))
                        Interlocked.Increment(ref _syntheticCount);
                }
                else
                {
                    int x = action.X1;
                    int cy = action.Y1;
                    int notches = action.Param;
                    int half = Math.Max(60, Math.Min(300, Math.Abs(notches) * 60));
                    int y1 = notches < 0 ? cy + half : cy - half;
                    int y2 = notches < 0 ? cy - half : cy + half;
                    var (sw, sh) = GetDisplaySizeFast();
                    if (sw > 0 && sh > 0)
                    {
                        x = Math.Clamp(x, 0, sw - 1);
                        y1 = Math.Clamp(y1, 0, sh - 1);
                        y2 = Math.Clamp(y2, 0, sh - 1);
                    }
                    if (y1 != y2 && session.TryExecute($"cmd input touchscreen swipe {x} {y1} {x} {y2} 150"))
                        Interlocked.Increment(ref _syntheticCount);
                }
                break;
            }
            case ManagerInputKind.Chord:
            {
                bool ok = false;
                try
                {
                    ok = session.TryExecute($"cmd input keycombination {action.X1} {action.Param}");
                    if (ok)
                        Interlocked.Increment(ref _syntheticCount);
                }
                finally
                {
                    action.ChordResult!.TrySetResult(ok);
                }
                break;
            }
            case ManagerInputKind.KeyEvent:
            {
                bool ok;
                if (_useAsyncKeyEvent)
                {
                    ok = session.TryExecute($"cmd input keyevent --async {action.Param}");
                    if (!ok)
                    {
                        ok = session.TryExecute($"cmd input keyevent {action.Param}");
                        if (ok)
                            _useAsyncKeyEvent = false;
                    }
                }
                else
                {
                    ok = session.TryExecute($"cmd input keyevent {action.Param}");
                }
                if (ok)
                    Interlocked.Increment(ref _syntheticCount);
                break;
            }
            case ManagerInputKind.Text:
            {
                if (!string.IsNullOrEmpty(action.Text) &&
                    session.TryExecute($"cmd input text {action.Text}"))
                {
                    Interlocked.Increment(ref _syntheticCount);
                }
                break;
            }
        }
    }

    private (int Width, int Height) GetDisplaySizeFast()
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            if (_cachedScreenWidth > 0 && _cachedScreenHeight > 0 &&
                ((_cachedScreenFromNative && UpstreamConnected) ||
                 (_cachedScreenTickMs > 0 && (now - _cachedScreenTickMs) < NonNativeScreenCacheTtlMs)))
            {
                return (_cachedScreenWidth, _cachedScreenHeight);
            }
        }
        return TryGetScreenSize();
    }

    private void ClampToDisplay(ref int x, ref int y)
    {
        var (sw, sh) = GetDisplaySizeFast();
        if (sw > 0 && sh > 0)
        {
            x = Math.Clamp(x, 0, sw - 1);
            y = Math.Clamp(y, 0, sh - 1);
        }
    }

    private static bool IsRepeatableNavigationOrEditVk(int vk) =>
        vk is 0x08 or 0x0D or 0x20 or 0x21 or 0x22 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2E;

    private enum ManagerButtonAction { Invalid, TouchDown, TouchUp, Back, Forward, NavigationUp, Ignored }

    private readonly record struct ManagerEvent(string Type, JsonObject Data,
        ManagerButtonAction Button = default, int Notches = 0, int Delta = 0);

    private static ManagerButtonAction ParseManagerButton(JsonObject ev, string type)
    {
        bool down = type == "down";
        if (type == "button" && !TryGetBool(ev, "down", out down))
            return ManagerButtonAction.Invalid;
        string name = "left";
        if (ev.ContainsKey("button"))
        {
            if (ev["button"] is not JsonValue value || !value.TryGetValue<string>(out var button))
                return ManagerButtonAction.Invalid;
            name = button.Trim().ToLowerInvariant();
        }
        return name switch
        {
            "left" => down ? ManagerButtonAction.TouchDown : ManagerButtonAction.TouchUp,
            "right" or "x1" => down ? ManagerButtonAction.Back : ManagerButtonAction.NavigationUp,
            "x2" => down ? ManagerButtonAction.Forward : ManagerButtonAction.NavigationUp,
            "middle" => ManagerButtonAction.Ignored,
            _ => ManagerButtonAction.Invalid,
        };
    }

    private static bool TryManagerInt(JsonObject ev, string field, out int value)
    {
        value = 0;
        return ev[field] is JsonValue v && TryIntValue(v, out value);
    }

    private static bool ValidManagerKey(JsonObject ev)
    {
        if ((ev.ContainsKey("down") && !TryGetBool(ev, "down", out _)) ||
            (ev.ContainsKey("repeat") && !TryGetBool(ev, "repeat", out _)))
            return false;
        // Unmapped Windows keys (e.g. OEM punctuation) still have a corresponding WM_CHAR.
        if (ev.ContainsKey("vk") && (!TryManagerInt(ev, "vk", out int vk) || vk is < 1 or > 254))
            return false;
        if (ev.ContainsKey("code") && (!TryManagerInt(ev, "code", out int code) || code < 0))
            return false;
        if (ev.ContainsKey("key"))
        {
            if (ev["key"] is not JsonValue key)
                return false;
            if (TryIntValue(key, out int number))
                return number >= 0;
            return key.TryGetValue<string>(out var name) && TryMapKeyNameToAndroidKeyCode(name, out _);
        }
        return ev.ContainsKey("vk") || ev.ContainsKey("code");
    }

    private static bool TryManagerWheel(JsonObject ev, out int notches, out int delta)
    {
        notches = delta = 0;
        if (ev.ContainsKey("notches"))
        {
            if (!TryManagerInt(ev, "notches", out notches) || notches == 0 || Math.Abs((long)notches) > int.MaxValue / 120)
                return false;
            delta = -notches * 120;
            return true;
        }
        if (!TryManagerInt(ev, ev.ContainsKey("deltaY") ? "deltaY" : "delta", out delta) || delta is 0 or int.MinValue)
            return false;
        notches = Math.Sign(-delta) * Math.Max(1, Math.Abs(delta) / 120);
        return true;
    }

    private JsonObject HandleManagerInput(JsonObject req, List<Task<bool>> chords)
    {
        if (req["events"] is not JsonArray events)
            return Error("invalid_arg", "manager input requires an 'events' array");

        // Reserve the worst case (MOVE followed by UP) before changing any pointer state.
        // Other batches serialize here, while the worker remains free to drain the queue.
        if (events.Count > MaxInputQueueSize / 2)
            return Error("batch_too_large", $"send at most {MaxInputQueueSize / 2} input events per batch");
        lock (_batchLock)
        {
            lock (_inputQueueLock)
                if (_inputQueue.Count + 2 * events.Count > MaxInputQueueSize)
                    return Error("input_busy", "input queue full; retry this entire batch");
            bool knownPointer, pressed;
            lock (_stateLock)
            {
                knownPointer = _mgrHasPointer;
                pressed = _mgrPointerDown;
            }
            var batch = new List<ManagerEvent>(events.Count);
            foreach (var item in events)
            {
                if (item is not JsonObject ev || (ev["t"] ?? ev["type"]) is not JsonValue value ||
                    !value.TryGetValue<string>(out var kind))
                    return Error("invalid_arg", "unsupported manager input event");
                string type = kind.Trim().ToLowerInvariant();
                bool position = ev.ContainsKey("x") || ev.ContainsKey("y");
                if ((type == "move" || (position && type is "down" or "up" or "button" or "wheel")) &&
                    (!TryManagerInt(ev, "x", out _) || !TryManagerInt(ev, "y", out _)))
                    return Error("invalid_arg", "pointer coordinates require both integer x and y");
                switch (type)
                {
                    case "release":
                        pressed = false;
                        break;
                    case "raw":
                        break;
                    case "move":
                        knownPointer = true;
                        break;
                    case "button":
                    case "down":
                    case "up":
                        var button = ParseManagerButton(ev, type);
                        if (button == ManagerButtonAction.Invalid)
                            return Error("invalid_arg", "expected left/right/middle/x1/x2 and a boolean down for button");
                        if (button is ManagerButtonAction.TouchDown or ManagerButtonAction.TouchUp)
                        {
                            knownPointer |= position;
                            bool down = button == ManagerButtonAction.TouchDown;
                            if (!knownPointer || down == pressed)
                                return Error("invalid_arg", "left requires a position and alternating down/up edges");
                            pressed = down;
                        }
                        batch.Add(new ManagerEvent("button", ev, button));
                        continue;
                    case "wheel":
                        if (!TryManagerWheel(ev, out int notches, out int delta))
                            return Error("invalid_arg", "wheel requires nonzero integer notches, deltaY or delta in range");
                        batch.Add(new ManagerEvent(type, ev, Notches: notches, Delta: delta));
                        continue;
                    case "key":
                    case "keydown":
                    case "keyup":
                        if (!ValidManagerKey(ev))
                            return Error("invalid_arg", "key requires vk (1..254), key or code; down/repeat must be booleans");
                        break;
                    case "char":
                        if (ev.ContainsKey("c")
                            ? !TryManagerInt(ev, "c", out int c) || c is < 1 or > 65535
                            : ev["text"] is not JsonValue text || !text.TryGetValue<string>(out var s) || string.IsNullOrEmpty(s))
                            return Error("invalid_arg", "char requires a UTF-16 code unit c (1..65535) or nonempty text");
                        break;
                    default:
                        return Error("invalid_arg", "unsupported manager input event");
                }
                batch.Add(new ManagerEvent(type, ev));
            }
            return DispatchInputBatch(batch, chords);
        }
    }

    private JsonObject DispatchInputBatch(List<ManagerEvent> events, List<Task<bool>> chords)
    {
        IAndroidInputSession? session = null;
        if (events.Count > 0)
            EnsureInputWorker(out session);

        int dispatched = 0;
        int ignoredRaw = 0;
        int ignoredButtons = 0;

        foreach (var item in events)
        {
            JsonObject ev = item.Data;
            string t = item.Type;
            switch (t)
            {
                case "move":
                {
                    if (TryGetCoord(ev, "x", out int x) && TryGetCoord(ev, "y", out int y))
                    {
                        bool pointerDown;
                        lock (_stateLock)
                        {
                            _mgrPointerX = x;
                            _mgrPointerY = y;
                            _mgrHasPointer = true;
                            pointerDown = _mgrPointerDown;
                        }
                        if (pointerDown && session is { SupportsMotionEvent: true })
                        {
                            ClampToDisplay(ref x, ref y);
                            if (EnqueueTouchMove(x, y))
                            {
                                lock (_stateLock)
                                {
                                    if (_mgrPointerDown)
                                        _mgrMovedSinceDown = true;
                                }
                                dispatched++;
                            }
                        }
                    }
                    break;
                }
                case "button":
                {
                    if (item.Button == ManagerButtonAction.Ignored)
                        ignoredButtons++;
                    bool sent = item.Button switch
                    {
                        ManagerButtonAction.TouchDown => HandleManagerPointerDown(ev, session),
                        ManagerButtonAction.TouchUp => HandleManagerPointerUp(ev, session),
                        ManagerButtonAction.Back => DispatchManagerNavigationKey(session, 4),
                        ManagerButtonAction.Forward => DispatchManagerNavigationKey(session, 125),
                        _ => false, // Unsupported middle button or a navigation key release.
                    };
                    if (sent)
                        dispatched++;
                    break;
                }
                case "wheel":
                {
                    if (HandleManagerWheel(ev, session, item.Notches, item.Delta))
                        dispatched++;
                    break;
                }
                case "key":
                case "keydown":
                case "keyup":
                {
                    bool isDown = t == "keydown" || (t == "key" && TryGetBool(ev, "down", out bool kd) && kd);
                    if (isDown)
                    {
                        if (HandleManagerKeyDown(ev, session, chords))
                            dispatched++;
                    }
                    else
                    {
                        HandleManagerKeyUp(ev);
                    }
                    break;
                }
                case "char":
                {
                    if (HandleManagerChar(ev, session))
                        dispatched++;
                    break;
                }
                case "raw":
                    ignoredRaw++;
                    break;
                case "release":
                {
                    bool wasDown;
                    int px;
                    int py;
                    lock (_stateLock)
                    {
                        wasDown = _mgrPointerDown;
                        px = _mgrPointerX;
                        py = _mgrPointerY;
                        _mgrPointerDown = false;
                        _mgrMovedSinceDown = false;
                        _mgrShiftDown = false;
                        _mgrControl = 0;
                        _heldKeys.Clear();
                        _mgrLastKeyDownVk = -1;
                    }
                    if (wasDown && session is { SupportsMotionEvent: true })
                    {
                        ClampToDisplay(ref px, ref py);
                        EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchCancel, px, py));
                    }
                    break;
                }
            }
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["dispatched"] = dispatched,
            ["ignoredRaw"] = ignoredRaw,
            ["ignoredButtons"] = ignoredButtons,
            ["grabbed"] = false,
            ["stats"] = new JsonObject
            {
                ["synthetic"] = Interlocked.Read(ref _syntheticCount),
            },
        };
    }

    private bool DispatchManagerNavigationKey(IAndroidInputSession? session, int keycode)
    {
        if (session is not null)
            return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.KeyEvent, Param: keycode));
        RunInputChecked($"input keyevent {keycode}");
        return true;
    }

    private bool HandleManagerPointerDown(JsonObject ev, IAndroidInputSession? session)
    {
        bool hasX = TryGetCoord(ev, "x", out int x);
        bool hasY = TryGetCoord(ev, "y", out int y);
        int downX;
        int downY;
        lock (_stateLock)
        {
            if (hasX && hasY)
            {
                _mgrPointerX = x;
                _mgrPointerY = y;
                _mgrHasPointer = true;
            }
            else if (!_mgrHasPointer)
            {
                return false;
            }
            downX = _mgrPointerX;
            downY = _mgrPointerY;
            _mgrDownX = downX;
            _mgrDownY = downY;
            _mgrDownTimeMs = Environment.TickCount64;
            _mgrPointerDown = true;
            _mgrMovedSinceDown = false;
        }

        if (session is { SupportsMotionEvent: true })
        {
            ClampToDisplay(ref downX, ref downY);
            return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchDown, downX, downY));
        }
        return false;
    }

    private bool HandleManagerPointerUp(JsonObject ev, IAndroidInputSession? session)
    {
        bool hasX = TryGetCoord(ev, "x", out int x);
        bool hasY = TryGetCoord(ev, "y", out int y);
        int downX, downY, upX, upY;
        long downTimeMs;
        bool movedSinceDown;
        lock (_stateLock)
        {
            if (hasX && hasY)
            {
                _mgrPointerX = x;
                _mgrPointerY = y;
                _mgrHasPointer = true;
            }
            if (!_mgrPointerDown)
                return false;
            _mgrPointerDown = false;
            movedSinceDown = _mgrMovedSinceDown;
            _mgrMovedSinceDown = false;
            downX = _mgrDownX;
            downY = _mgrDownY;
            upX = _mgrPointerX;
            upY = _mgrPointerY;
            downTimeMs = _mgrDownTimeMs;
        }

        ClampToDisplay(ref downX, ref downY);
        ClampToDisplay(ref upX, ref upY);

        if (session is { SupportsMotionEvent: true })
        {
            if (!movedSinceDown && (upX != downX || upY != downY))
                EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchMove, upX, upY));
            return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.TouchUp, upX, upY));
        }

        double dist = double.Hypot(upX - downX, upY - downY);
        if (dist <= 12.0)
        {
            if (session is not null)
                return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Swipe, upX, upY, upX, upY, DefaultClickHoldMs));
            RunInputChecked($"input swipe {upX} {upY} {upX} {upY} {DefaultClickHoldMs}");
        }
        else
        {
            long elapsed = Environment.TickCount64 - downTimeMs;
            int durationMs = (int)Math.Clamp(elapsed, DefaultClickHoldMs, 2000);
            if (session is not null)
                return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Swipe, downX, downY, upX, upY, durationMs));
            RunInputChecked($"input swipe {downX} {downY} {upX} {upY} {durationMs}");
        }
        return true;
    }

    private bool HandleManagerWheel(JsonObject ev, IAndroidInputSession? session, int notches, int delta)
    {
        var (w, h) = GetDisplaySizeFast();
        int cx, cy;
        bool hasX = TryGetCoord(ev, "x", out int ex);
        bool hasY = TryGetCoord(ev, "y", out int ey);
        if (hasX && hasY)
        {
            cx = ex;
            cy = ey;
        }
        else
        {
            lock (_stateLock)
            {
                if (_mgrHasPointer)
                {
                    cx = _mgrPointerX;
                    cy = _mgrPointerY;
                }
                else if (w > 0 && h > 0)
                {
                    cx = w / 2;
                    cy = h / 2;
                }
                else
                {
                    return false;
                }
            }
        }

        if (session is not null)
        {
            if (w > 0 && h > 0)
            {
                cx = Math.Clamp(cx, 0, w - 1);
                cy = Math.Clamp(cy, 0, h - 1);
            }
            return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Scroll, cx, cy, Param: notches));
        }

        int pixels = delta;
        if (Math.Abs(pixels) <= 20)
            pixels *= 100;
        int half = Math.Max(1, Math.Abs(pixels) / 2);
        int y1 = pixels >= 0 ? cy + half : cy - half;
        int y2 = pixels >= 0 ? cy - half : cy + half;
        if (w > 0 && h > 0)
        {
            cx = Math.Clamp(cx, 0, w - 1);
            y1 = Math.Clamp(y1, 0, h - 1);
            y2 = Math.Clamp(y2, 0, h - 1);
        }
        if (y1 == y2)
            return false;

        RunInputChecked($"input swipe {cx} {y1} {cx} {y2} 200");
        return true;
    }

    private bool HandleManagerKeyDown(JsonObject ev, IAndroidInputSession? session, List<Task<bool>> chords)
    {
        bool isRepeat = TryGetBool(ev, "repeat", out bool r) && r;
        int matchedVk = -1;
        if (ev["vk"] is JsonValue vkv && TryIntValue(vkv, out int vk))
        {
            if (vk is 0x10 or 0xA0 or 0xA1)
            {
                lock (_stateLock)
                    _mgrShiftDown = true;
                return false;
            }
            if (vk is 0x11 or 0xA2 or 0xA3)
            {
                lock (_stateLock)
                    _mgrControl = vk == 0xA3 ? 114 : 113;
                return false;
            }
            if (vk is 0x12 or 0xA4 or 0xA5)
                return false;
            if (vk is (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A))
            {
                bool shiftDown;
                lock (_stateLock)
                    shiftDown = _mgrShiftDown;
                if (shiftDown)
                    return false;
            }
            if (isRepeat && !IsRepeatableNavigationOrEditVk(vk))
            {
                if (TryMapVkToAndroidKeyCode(vk, out _))
                {
                    lock (_stateLock)
                    {
                        _mgrLastKeyDownVk = vk;
                        _mgrLastKeyDownTickMs = Environment.TickCount64;
                    }
                }
                return false;
            }
            matchedVk = vk;
        }
        else if (isRepeat)
        {
            return false;
        }

        if (!TryResolveAndroidKeyCode(ev, out int keycode))
            return false;

        string label = ResolveKeyLabel(ev, keycode);
        int control;
        lock (_stateLock)
        {
            control = _mgrControl;
            _heldKeys.Add(label);
            if (matchedVk >= 0)
            {
                _mgrLastKeyDownVk = matchedVk;
                _mgrLastKeyDownTickMs = Environment.TickCount64;
            }
        }

        if (control != 0)
        {
            if (session is not null)
            {
                var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                chords.Add(result.Task);
                if (EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Chord, X1: control, Param: keycode, ChordResult: result)))
                    return true;
                result.TrySetResult(false);
                return false;
            }
            bool ok = _adb.Shell(Serial, $"input keycombination {control} {keycode}", 15000).ExitCode == 0;
            if (ok)
                Interlocked.Increment(ref _syntheticCount);
            chords.Add(Task.FromResult(ok));
            return ok;
        }
        // Send printable digits as text for editors. The direct key operation still provides
        // physical game shortcuts, and WM_CHAR duplicates are suppressed below.
        if (matchedVk is (>= 0x30 and <= 0x39) or (>= 0x60 and <= 0x69))
        {
            string digit = (matchedVk & 15).ToString(CultureInfo.InvariantCulture);
            if (session is not null)
                return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Text, Text: digit));
            RunInputChecked($"input text {digit}");
            return true;
        }
        if (session is not null)
            return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.KeyEvent, Param: keycode));

        RunInputChecked($"input keyevent {keycode}");
        return true;
    }

    private void HandleManagerKeyUp(JsonObject ev)
    {
        int vk = -1;
        if (ev["vk"] is JsonValue vkv && TryIntValue(vkv, out int parsedVk))
            vk = parsedVk;

        bool hasKeycode = TryResolveAndroidKeyCode(ev, out int keycode);
        string? label = hasKeycode ? ResolveKeyLabel(ev, keycode) : null;
        lock (_stateLock)
        {
            if (vk is 0x11 or 0xA2 or 0xA3)
                _mgrControl = 0;
            if (vk is 0x10 or 0xA0 or 0xA1)
                _mgrShiftDown = false;
            if (label is not null)
                _heldKeys.Remove(label);
            if (vk >= 0 && vk == _mgrLastKeyDownVk)
                _mgrLastKeyDownVk = -1;
        }
    }

    private bool HandleManagerChar(JsonObject ev, IAndroidInputSession? session)
    {
        int lastKeyDownVk = -1;
        lock (_stateLock)
        {
            if (_mgrLastKeyDownVk >= 0 && Environment.TickCount64 - _mgrLastKeyDownTickMs <= CharDedupWindowMs)
                lastKeyDownVk = _mgrLastKeyDownVk;
            _mgrLastKeyDownVk = -1;
        }

        int codePoint;
        if (ev["c"] is JsonValue cv && TryIntValue(cv, out int ci))
        {
            codePoint = ci;
        }
        else if (ev["text"] is JsonValue tv && tv.TryGetValue(out string? ts) && !string.IsNullOrEmpty(ts))
        {
            string escapedText = AdbClient.EscapeInputText(ts);
            if (escapedText.Length == 0)
                return false;
            if (session is not null)
                return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Text, Text: escapedText));
            RunInputChecked($"input text {escapedText}");
            return true;
        }
        else
        {
            return false;
        }

        if (codePoint < 0x20 || codePoint == 0x7F || codePoint > 0xFFFF)
            return false;

        char ch = (char)codePoint;
        if (lastKeyDownVk >= 0)
        {
            char upper = char.ToUpperInvariant(ch);
            if ((lastKeyDownVk == 0x20 && ch == ' ') ||
                (lastKeyDownVk is >= 0x60 and <= 0x69 && upper == lastKeyDownVk - 0x30) ||
                (lastKeyDownVk is >= 0x30 and <= 0x39 && upper == (char)lastKeyDownVk) ||
                (lastKeyDownVk is >= 0x41 and <= 0x5A && upper == (char)lastKeyDownVk))
            {
                return false;
            }
        }

        if (ch == ' ')
        {
            if (session is not null)
                return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.KeyEvent, Param: 62));
            RunInputChecked("input keyevent 62");
            return true;
        }

        string escaped = AdbClient.EscapeInputText(ch.ToString());
        if (escaped.Length == 0)
            return false;
        if (session is not null)
            return EnqueueInputAction(new ManagerInputAction(ManagerInputKind.Text, Text: escaped));
        RunInputChecked($"input text {escaped}");
        return true;
    }

    private void RunInputChecked(string shellCmd)
    {
        var (exit, _, stderr) = _adb.Shell(Serial, shellCmd, RequestDeadline.LimitCurrent(15000));
        if (exit != 0)
            throw new InvalidOperationException($"adb shell '{shellCmd}' failed (exit {exit}): {stderr.Trim()}");
        Interlocked.Increment(ref _syntheticCount);
    }

    private static JsonObject Error(string code, string message) => new()
    {
        ["ok"] = false,
        ["code"] = code,
        ["error"] = Diagnostics.Redact(message),
    };

    private static string ResolveKeyLabel(JsonObject req, int keycode)
    {
        if (req["key"] is JsonValue kv && kv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim().ToUpperInvariant();
        return keycode.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryGetBool(JsonObject obj, string name, out bool value)
    {
        if (obj[name] is JsonValue jv && jv.TryGetValue(out bool b))
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryGetDouble(JsonObject obj, string name, out double value)
    {
        if (obj[name] is JsonValue jv)
        {
            if (jv.TryGetValue(out double d))
            {
                value = d;
                return true;
            }
            if (jv.TryGetValue(out int i))
            {
                value = i;
                return true;
            }
            if (jv.TryGetValue(out long l))
            {
                value = l;
                return true;
            }
            if (jv.TryGetValue(out float f))
            {
                value = f;
                return true;
            }
            if (jv.TryGetValue(out decimal m))
            {
                value = (double)m;
                return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryGetCoord(JsonObject obj, string name, out int value)
    {
        if (obj[name] is JsonValue jv)
        {
            if (jv.TryGetValue(out int i))
            {
                value = i;
                return true;
            }
            if (jv.TryGetValue(out long l))
            {
                value = (int)l;
                return true;
            }
            if (jv.TryGetValue(out double d))
            {
                value = (int)Math.Round(d);
                return true;
            }
        }
        value = 0;
        return false;
    }

    internal static bool TryResolveAndroidKeyCode(JsonObject req, out int keycode)
    {
        if (req["code"] is JsonValue cv && TryIntValue(cv, out keycode))
            return keycode >= 0;

        if (req["vk"] is JsonValue vkv && TryIntValue(vkv, out int vk) && TryMapVkToAndroidKeyCode(vk, out keycode))
            return true;

        if (req["key"] is JsonValue kv)
        {
            if (TryIntValue(kv, out keycode))
                return keycode >= 0;
            if (kv.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                return TryMapKeyNameToAndroidKeyCode(s, out keycode);
        }

        keycode = 0;
        return false;
    }

    private static bool TryIntValue(JsonValue v, out int result)
    {
        if (v.TryGetValue(out result))
            return true;
        if (v.TryGetValue(out long l) && l is >= int.MinValue and <= int.MaxValue)
        {
            result = (int)l;
            return true;
        }
        if (v.TryGetValue(out double d) && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue)
        {
            result = (int)d;
            return true;
        }
        return false;
    }

    internal static bool TryMapKeyNameToAndroidKeyCode(string raw, out int keycode)
    {
        string s = raw.Trim();
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out keycode) && keycode >= 0)
            return true;

        string upper = s.ToUpperInvariant();
        if (upper.StartsWith("KEYCODE_", StringComparison.Ordinal))
            upper = upper[8..];
        else if (upper.StartsWith("VK_", StringComparison.Ordinal))
            upper = upper[3..];

        if (upper.Length == 1)
        {
            char c = upper[0];
            if (c is >= '0' and <= '9')
            {
                keycode = 7 + (c - '0'); // KEYCODE_0 .. KEYCODE_9
                return true;
            }
            if (c is >= 'A' and <= 'Z')
            {
                keycode = 29 + (c - 'A'); // KEYCODE_A .. KEYCODE_Z
                return true;
            }
        }

        keycode = upper switch
        {
            "HOME" => 3,
            "BACK" => 4,
            "UP" or "DPAD_UP" or "ARROWUP" => 19,
            "DOWN" or "DPAD_DOWN" or "ARROWDOWN" => 20,
            "LEFT" or "DPAD_LEFT" or "ARROWLEFT" => 21,
            "RIGHT" or "DPAD_RIGHT" or "ARROWRIGHT" => 22,
            "CENTER" or "DPAD_CENTER" => 23,
            "VOLUME_UP" or "VOLUMEUP" => 24,
            "VOLUME_DOWN" or "VOLUMEDOWN" => 25,
            "POWER" => 26,
            "ALT" or "LALT" or "ALT_LEFT" => 57,
            "RALT" or "ALT_RIGHT" => 58,
            "SHIFT" or "LSHIFT" or "SHIFT_LEFT" => 59,
            "RSHIFT" or "SHIFT_RIGHT" => 60,
            "TAB" => 61,
            "SPACE" => 62,
            "ENTER" or "RETURN" => 66,
            "BACKSPACE" or "BS" or "DEL" => 67,
            "MENU" => 82,
            "ESC" or "ESCAPE" => 111,
            "DELETE" or "FORWARD_DEL" => 112,
            "CTRL" or "CONTROL" or "LCTRL" or "CTRL_LEFT" => 113,
            "RCTRL" or "CTRL_RIGHT" => 114,
            "F1" => 131,
            "F2" => 132,
            "F3" => 133,
            "F4" => 134,
            "F5" => 135,
            "F6" => 136,
            "F7" => 137,
            "F8" => 138,
            "F9" => 139,
            "F10" => 140,
            "F11" => 141,
            "F12" => 142,
            _ => -1,
        };
        return keycode >= 0;
    }

    internal static bool TryMapVkToAndroidKeyCode(int vk, out int keycode)
    {
        if (vk is >= 0x60 and <= 0x69)
            vk -= 0x30;
        if (vk is >= 0x30 and <= 0x39)
        {
            keycode = 7 + (vk - 0x30);
            return true;
        }
        if (vk is >= 0x41 and <= 0x5A)
        {
            keycode = 29 + (vk - 0x41);
            return true;
        }
        if (vk is >= 0x70 and <= 0x7B)
        {
            keycode = 131 + (vk - 0x70);
            return true;
        }
        keycode = vk switch
        {
            0x08 => 67,  // VK_BACK -> KEYCODE_DEL
            0x09 => 61,  // VK_TAB
            0x0D => 66,  // VK_RETURN
            0x10 => 59,  // VK_SHIFT
            0x11 => 113, // VK_CONTROL
            0x12 => 57,  // VK_MENU (Alt)
            0x1B => 111, // VK_ESCAPE
            0x20 => 62,  // VK_SPACE
            0x21 => 92,  // VK_PRIOR -> KEYCODE_PAGE_UP
            0x22 => 93,  // VK_NEXT -> KEYCODE_PAGE_DOWN
            0x23 => 123, // VK_END -> KEYCODE_MOVE_END
            0x24 => 3,   // VK_HOME
            0x25 => 21,  // VK_LEFT
            0x26 => 19,  // VK_UP
            0x27 => 22,  // VK_RIGHT
            0x28 => 20,  // VK_DOWN
            0x2E => 112, // VK_DELETE -> KEYCODE_FORWARD_DEL
            0xA0 => 59,  // VK_LSHIFT
            0xA1 => 60,  // VK_RSHIFT
            0xA2 => 113, // VK_LCONTROL
            0xA3 => 114, // VK_RCONTROL
            0xA4 => 57,  // VK_LMENU
            0xA5 => 58,  // VK_RMENU
            0xA6 => 4,   // VK_BROWSER_BACK -> KEYCODE_BACK
            _ => -1,
        };
        return keycode >= 0;
    }

    internal static bool TryParsePngSize(byte[] data, out int width, out int height) =>
        TryParsePngSize(data.AsSpan(), out width, out height);

    internal static bool TryParsePngSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        if (data.Length >= 24 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A &&
            data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R')
        {
            width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
            if (width > 0 && height > 0)
                return true;
        }
        width = 0;
        height = 0;
        return false;
    }

    internal static string ParseFocusFromDumpsys(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return "";

        // mCurrentFocus=Window{1234abcd u0 com.mojang.minecraftpe/com.mojang.minecraftpe.MainActivity}
        var m = Regex.Match(output, @"mCurrentFocus=Window\{[^\}]*\s([^\s\}]+)\}");
        if (m.Success)
            return m.Groups[1].Value;

        // mFocusedApp=ActivityRecord{... u0 com.pkg/.MainActivity t12}
        m = Regex.Match(output, @"(?:mFocusedApp|topResumedActivity|mResumedActivity)[^\n]*?\s([a-zA-Z0-9_.]+\/[a-zA-Z0-9_.$]+)");
        if (m.Success)
            return m.Groups[1].Value;

        return "";
    }

    internal static (int Width, int Height) ParseDisplaySizeFromDumpsys(string output) =>
        AdbClient.ParseDisplaySizeFromDumpsys(output);
}
