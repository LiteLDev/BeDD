using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Gui;

// Finds the games and keeps a connection to each: watches the run folder for discovery files, and
// for every game (kind "client") connects over WebSocket, attaches as its manager (the mod then
// keeps the game window hidden, and closes the game when this connection drops), puts it into a
// kill-on-close job and asks for its state every second. A game goes from the list when its
// connection closes or its process exits. Changed fires (on a worker thread) whenever the list or
// a game's state changes.
internal sealed class GameMonitor : IDisposable
{
    public const string PreviewModeEnvVar = "BEDD_PREVIEW_MODE";
    public bool Polling { get; }
    public const double DefaultPreviewFps = 4.0;
    public const double DefaultStreamFps = 30.0;
    public const double MinPreviewFps = 0.5;
    public const double MaxPreviewFps = 60.0;
    public const int DefaultPreviewWidth = 640;
    public const int MinPreviewWidth = 160;
    public const int MaxPreviewWidth = 1920;
    public const string PreviewFpsEnvVar = "BEDD_PREVIEW_FPS";
    public const string PreviewWidthEnvVar = "BEDD_PREVIEW_WIDTH";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(3);
    private const int MaxConnectAttempts = 5;

    private readonly string _runDir;
    private readonly bool _useJobs;
    private readonly bool _explicitPreviewFps;
    private readonly double _streamFps;
    private readonly int _previewPeriodMs;
    private readonly int _previewMaxWidth;
    private readonly List<Game> _games = [];
    private readonly Dictionary<string, (int Attempts, DateTime Next)> _failed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);
    private readonly List<(int Pid, KillJob Job)> _orphans = [];
    private readonly CancellationTokenSource _stop = new();
    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private int _scanning;
    private volatile bool _stopped;

    public GameMonitor(string? runDir = null, bool useJobs = true, double? previewFps = null, int? previewWidth = null, bool? polling = null)
    {
        _runDir = runDir ?? Paths.Run;
        _useJobs = useJobs;
        Polling = polling ?? string.Equals(Environment.GetEnvironmentVariable(PreviewModeEnvVar), "poll", StringComparison.OrdinalIgnoreCase);
        _explicitPreviewFps = HasExplicitPreviewFps(previewFps);
        _streamFps = _explicitPreviewFps ? ResolvePreviewFps(previewFps) : DefaultStreamFps;
        (_previewPeriodMs, _previewMaxWidth) = ResolvePreviewSettings(previewFps, previewWidth);
    }

    public int PreviewPeriodMs => _previewPeriodMs;
    public int PreviewMaxWidth => _previewMaxWidth;
    public double StreamFps => _streamFps;

    private static bool HasExplicitPreviewFps(double? fpsOverride)
    {
        if (fpsOverride.HasValue && double.IsFinite(fpsOverride.Value))
            return true;

        return Environment.GetEnvironmentVariable(PreviewFpsEnvVar) is { Length: > 0 } rawFps &&
               double.TryParse(rawFps.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double envFps) &&
               double.IsFinite(envFps);
    }

    public static double ResolvePreviewFps(double? fpsOverride = null)
    {
        if (fpsOverride.HasValue)
            return double.IsFinite(fpsOverride.Value) ? Math.Clamp(fpsOverride.Value, MinPreviewFps, MaxPreviewFps) : DefaultPreviewFps;

        if (Environment.GetEnvironmentVariable(PreviewFpsEnvVar) is { Length: > 0 } rawFps &&
            double.TryParse(rawFps.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double envFps) &&
            double.IsFinite(envFps))
        {
            return Math.Clamp(envFps, MinPreviewFps, MaxPreviewFps);
        }

        return DefaultPreviewFps;
    }

    public static int ResolvePreviewWidth(int? widthOverride = null)
    {
        if (widthOverride.HasValue)
            return Math.Clamp(widthOverride.Value, MinPreviewWidth, MaxPreviewWidth);

        if (Environment.GetEnvironmentVariable(PreviewWidthEnvVar) is { Length: > 0 } rawWidth &&
            int.TryParse(rawWidth.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int envWidth))
        {
            return Math.Clamp(envWidth, MinPreviewWidth, MaxPreviewWidth);
        }

        return DefaultPreviewWidth;
    }

    public static (int TargetPeriodMs, int MaxPreviewWidth) ResolvePreviewSettings(
        double? fpsOverride = null,
        int? widthOverride = null)
    {
        double fps = ResolvePreviewFps(fpsOverride);
        int width = ResolvePreviewWidth(widthOverride);
        int targetPeriodMs = Math.Max(1, (int)Math.Round(1000.0 / fps));
        return (targetPeriodMs, width);
    }

    // Guards the games and their fields.
    public object Sync { get; } = new();

    public event Action? Changed;
    public event Action<Game>? FrameUpdated;

    // The games, oldest first. Read under Sync.
    public IReadOnlyList<Game> Games => _games;

    public Game[] Snapshot()
    {
        lock (Sync)
            return [.. _games];
    }

    public void Start()
    {
        try
        {
            Directory.CreateDirectory(_runDir);
            _watcher = new FileSystemWatcher(_runDir, "*.json") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            _watcher.Created += (_, _) => Scan();
            _watcher.Changed += (_, _) => Scan();
            _watcher.Renamed += (_, _) => Scan();
            _watcher.Error += (_, e) => ManagerLog.Write("watcher: " + e.GetException().Message);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ManagerLog.Write("cannot watch " + _runDir + ": " + e.Message + "; polling only");
        }
        // The safety net: missed events, games whose process went, failed connects to retry.
        _timer = new Timer(_ => Scan(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    // One look at the run folder and the processes. Re-entrant calls are skipped.
    public void Scan()
    {
        if (_stopped || Interlocked.Exchange(ref _scanning, 1) != 0)
            return;
        try
        {
            ScanOnce();
        }
        catch (Exception e)
        {
            ManagerLog.Write("scan: " + e);
        }
        finally
        {
            Volatile.Write(ref _scanning, 0);
        }
    }

    private void ScanOnce()
    {
        var endpoints = Discovery.List(prune: true, runDir: _runDir);
        var now = DateTime.UtcNow;
        var added = new List<Game>();
        lock (Sync)
        {
            if (_stopped)
                return;
            foreach (var ep in endpoints)
            {
                if (ep.HideFromManager || !string.Equals(ep.Kind, "client", StringComparison.OrdinalIgnoreCase))
                    continue;
                string key = Key(ep);
                if (_dropped.Contains(key) || _games.Any(g => Key(g.Endpoint) == key))
                    continue;
                if (_failed.TryGetValue(key, out var f) && (f.Attempts >= MaxConnectAttempts || now < f.Next))
                    continue;
                // A game restarted under the same pid (a new token): the old entry is stale.
                var stale = _games.FirstOrDefault(g => g.Pid == ep.Pid);
                if (stale is not null)
                    RemoveLocked(stale, "replaced by a new discovery file");
                var game = new Game(ep);
                _games.Add(game);
                added.Add(game);
            }
        }
        foreach (var g in added)
        {
            ManagerLog.Write($"game {g.Pid} ({g.Endpoint.Instance}) found at {g.Endpoint.Url}");
            _ = Task.Run(() => RunGame(g));
        }

        foreach (var g in Snapshot())
            if (!Discovery.IsAlive(g.Pid))
                Remove(g, "exited");
        lock (Sync)
        {
            for (int i = _orphans.Count - 1; i >= 0; i--)
            {
                if (!Discovery.IsAlive(_orphans[i].Pid))
                {
                    _orphans[i].Job.Dispose();
                    _orphans.RemoveAt(i);
                }
            }
        }
        if (added.Count > 0)
            Changed?.Invoke();
    }

    private static string Key(GameEndpoint ep) => ep.Token.Length > 0 ? ep.Token : ep.Pid + "|" + ep.Url;

    private async Task RunGame(Game g)
    {
        GameClient client;
        try
        {
            client = await GameClient.ConnectAsync(g.Endpoint, ConnectTimeout, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameClientException or OperationCanceledException)
        {
            lock (Sync)
            {
                string key = Key(g.Endpoint);
                int attempts = _failed.TryGetValue(key, out var f) ? f.Attempts + 1 : 1;
                _failed[key] = (attempts, DateTime.UtcNow + TimeSpan.FromSeconds(1 << Math.Min(attempts, 5)));
                if (attempts >= MaxConnectAttempts)
                    ManagerLog.Write($"game {g.Pid}: giving up after {attempts} attempts");
            }
            Remove(g, e.Message);
            return;
        }
        bool keep;
        lock (Sync)
        {
            keep = _games.Contains(g) && !_stopped;
            if (keep)
            {
                g.Client = client;
                g.Connected = true;
                _failed.Remove(Key(g.Endpoint));
            }
        }
        if (!keep)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return;
        }
        client.Closed += (_, why) => OnClosed(g, why);
        if (!client.IsOpen)
        {
            OnClosed(g, client.CloseReason);
            return;
        }
        ManagerLog.Write($"game {g.Pid} connected");

        try
        {
            await TryAttach(g, client).ConfigureAwait(false);
            var ping = await client.CallAsync("ping", CallTimeout, _stop.Token).ConfigureAwait(false);
            lock (Sync)
                g.Apply(ping, DateTime.Now);
        }
        catch (GameClientException e)
        {
            ManagerLog.Write($"game {g.Pid}: {e.Message}");
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_useJobs)
        {
            var job = KillJob.Create(g.Pid, out string note);
            bool gone;
            lock (Sync)
            {
                gone = !_games.Contains(g);
                if (!gone)
                {
                    g.Job = job;
                    g.JobNote = note;
                }
            }
            if (gone)
                Adopt(g.Pid, job);
            ManagerLog.Write(job is not null ? $"game {g.Pid} in a kill-on-close job" : $"game {g.Pid}: {note}");
        }
        Changed?.Invoke();

        using var gameCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Task? frameTask = null;
        void EnsureFrameLoopStarted()
        {
            if (frameTask is not null && !frameTask.IsCompleted)
                return;
            bool usesFrames;
            lock (Sync)
                usesFrames = g.UsesFrameStream;
            if (usesFrames)
                frameTask = Task.Run(() => PollFramesAsync(g, client, gameCts.Token));
        }
        EnsureFrameLoopStarted();

        try
        {
            while (!_stop.IsCancellationRequested && client.IsOpen)
            {
                (nint, System.Drawing.Size, bool, long, bool, bool, bool, bool) before = default, after = default;
                try
                {
                    await Task.Delay(1000, _stop.Token).ConfigureAwait(false);
                    bool attached;
                    lock (Sync)
                        attached = g.Attached;
                    // A game busy loading may miss the first attach; it closes if none arrives in 30 s.
                    if (!attached)
                        await TryAttach(g, client).ConfigureAwait(false);
                    var state = await client.CallAsync("state", CallTimeout, _stop.Token).ConfigureAwait(false);
                    JsonObject? ping = null;
                    if (GameClient.IsOk(state) && state["hwnd"] is null && state["previewMode"] is null)
                        ping = await client.CallAsync("ping", CallTimeout, _stop.Token).ConfigureAwait(false);
                    lock (Sync)
                    {
                        before = Look(g);
                        if (GameClient.IsOk(state))
                        {
                            g.Failures = 0;
                            g.Apply(state, DateTime.Now);
                            if (ping is not null && GameClient.IsOk(ping))
                                g.Apply(ping, DateTime.Now);
                        }
                        else
                        {
                            g.Failures++;
                        }
                        after = Look(g);
                    }
                }
                catch (GameClientException e) when (e.Code == "timeout")
                {
                    bool first;
                    lock (Sync)
                    {
                        before = Look(g);
                        first = ++g.Failures == 3;
                        after = Look(g);
                    }
                    if (first)
                        ManagerLog.Write($"game {g.Pid} is not answering");
                }
                catch (GameClientException)
                {
                    break; // closed: OnClosed removes it
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                EnsureFrameLoopStarted();
                // The window repaints every second anyway (the status line); a layout is needed only
                // when something it depends on changed.
                if (before != after)
                    Changed?.Invoke();
            }
        }
        finally
        {
            gameCts.Cancel();
        }
    }

    // Preview frame loop for Android / frame-stream tiles with Hwnd == 0.
    // Prefers 30-60 FPS WebSocket binary push streaming (`op:"stream"` + `BDFR` JPEG/PNG frames)
    // with explicit opt-in for compact `screenshot` polling for older mods or ADB-only bridges.
    // Automatically stops/pauses when the tile is hidden, the manager window is minimized, or an emulator HWND appears.
    private async Task PollFramesAsync(Game g, GameClient client, CancellationToken ct)
    {
        int targetPeriodMs = _previewPeriodMs;
        int fallbackPeriodMs = Math.Max(250, targetPeriodMs);
        int maxPreviewWidth = _previewMaxWidth;
        int minDelayMs = Math.Min(10, targetPeriodMs);
        int streamFps = Math.Clamp((int)Math.Round(_streamFps), 1, 60);
        byte[]?[] bgraPool = new byte[]?[3];
        byte[]? spareEncoded = null;

        bool streamSupported = true;
        bool streamActive = false;
        bool sawUpstreamConnected = false;
        long lastStreamFrameAt = 0;
        long nextStreamAttemptAt = 0;

        void PreviewUnavailable()
        {
            bool hadFrame;
            lock (Sync)
            {
                hadFrame = g.FrameBgra is not null;
                g.FrameBgra = null;
                g.FrameW = g.FrameH = 0;
                g.FrameMode = "none";
                g.PreviewNote = Polling ? "screenshot unavailable" : !streamSupported ? "stream unsupported" :
                    g.IsAndroid && !g.UpstreamConnected ? "no native stream" : "stream unavailable, retrying";
            }
            // Frame-only invalidations skip empty tiles. Redraw the placeholder and caption too.
            if (hadFrame)
                Changed?.Invoke();
        }

        byte[]? PickDecodeBuffer()
        {
            lock (Sync)
            {
                for (int i = 0; i < bgraPool.Length; i++)
                {
                    var candidate = bgraPool[i];
                    if (candidate is not null &&
                        !ReferenceEquals(candidate, g.FrameBgra) &&
                        !ReferenceEquals(candidate, g.PaintedFrameBgra))
                    {
                        return candidate;
                    }
                }
            }
            return null;
        }

        void RetainBuffer(byte[]? previousCandidate, byte[] committed)
        {
            for (int i = 0; i < bgraPool.Length; i++)
            {
                if (ReferenceEquals(bgraPool[i], committed))
                    return;
            }
            for (int i = 0; i < bgraPool.Length; i++)
            {
                if (bgraPool[i] is null || ReferenceEquals(bgraPool[i], previousCandidate))
                {
                    bgraPool[i] = committed;
                    return;
                }
            }
            lock (Sync)
            {
                for (int i = 0; i < bgraPool.Length; i++)
                {
                    var candidate = bgraPool[i];
                    if (!ReferenceEquals(candidate, g.FrameBgra) && !ReferenceEquals(candidate, g.PaintedFrameBgra))
                    {
                        bgraPool[i] = committed;
                        return;
                    }
                }
            }
        }

        var frameSignal = new SemaphoreSlim(0, 1);
        object frameGate = new();
        BdfrFrameHeader pendingHeader = default;
        byte[]? pendingPayload = null;
        int pendingPayloadLen = 0;
        bool hasPendingFrame = false;
        bool signalDisposed = false;

        void OnBinary(GameClient _, ReadOnlyMemory<byte> data)
        {
            if (!WicImageDecoder.TryParseBdfrFrame(data.Span, out var header, out var payload))
                return;

            lock (frameGate)
            {
                if (signalDisposed)
                    return;
                byte[] buf = pendingPayload is not null && pendingPayload.Length >= payload.Length
                    ? pendingPayload
                    : new byte[payload.Length];
                payload.CopyTo(buf);
                pendingHeader = header;
                pendingPayload = buf;
                pendingPayloadLen = payload.Length;
                hasPendingFrame = true;
                if (frameSignal.CurrentCount == 0)
                    frameSignal.Release();
            }
        }

        client.Binary += OnBinary;
        try
        {
            while (!ct.IsCancellationRequested && client.IsOpen)
            {
                bool shouldPoll;
                bool usesFrameStream;
                bool clearSpare = false;
                bool isAndroid;
                lock (Sync)
                {
                    if (_stopped || !_games.Contains(g) || g.Closing)
                        return;
                    if (g.Hwnd != 0)
                    {
                        clearSpare = true;
                        if (g.FrameBgra is not null)
                        {
                            g.FrameBgra = null;
                            g.FrameW = 0;
                            g.FrameH = 0;
                            g.FrameMode = "none";
                        }
                    }
                    isAndroid = g.IsAndroid;
                    bool upstreamNow = g.UpstreamConnected;
                    if (upstreamNow && !sawUpstreamConnected)
                    {
                        streamSupported = true;
                        nextStreamAttemptAt = 0;
                    }
                    sawUpstreamConnected = upstreamNow;
                    usesFrameStream = g.UsesFrameStream;
                    shouldPoll = g.Connected && usesFrameStream && g.TileVisible;
                }
                if (clearSpare)
                    Array.Clear(bgraPool);

                if (!shouldPoll)
                {
                    if (streamActive)
                    {
                        streamActive = false;
                        lock (frameGate)
                        {
                            hasPendingFrame = false;
                            pendingPayloadLen = 0;
                        }
                        await StopStreamBestEffortAsync(client, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    }
                    if (!usesFrameStream)
                        return;
                    try
                    {
                        await Task.Delay(400, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    continue;
                }

                if (!Polling && streamSupported && !streamActive && Environment.TickCount64 >= nextStreamAttemptAt)
                {
                    try
                    {
                        var startReply = await client.CallAsync(
                            new JsonObject
                            {
                                ["op"] = "stream",
                                ["action"] = "start",
                                ["fps"] = streamFps,
                                ["maxWidth"] = maxPreviewWidth,
                                ["quality"] = 75,
                            },
                            TimeSpan.FromSeconds(3),
                            ct).ConfigureAwait(false);

                        if (GameClient.IsOk(startReply) &&
                            startReply["streaming"] is JsonValue sv &&
                            sv.TryGetValue(out bool streaming) &&
                            streaming)
                        {
                            streamActive = true;
                            lastStreamFrameAt = Environment.TickCount64;
                            continue;
                        }

                        if (IsUpstreamUnavailable(startReply))
                        {
                            nextStreamAttemptAt = Environment.TickCount64 + 1500;
                        }
                        else if (IsStreamPermanentlyUnsupported(startReply))
                        {
                            if (!isAndroid)
                                streamSupported = false;
                            else
                                nextStreamAttemptAt = Environment.TickCount64 + 4000;
                        }
                        else
                        {
                            nextStreamAttemptAt = Environment.TickCount64 + 500;
                        }
                    }
                    catch (GameClientException e) when (e.Code == "timeout")
                    {
                        nextStreamAttemptAt = Environment.TickCount64 + 500;
                    }
                    catch (GameClientException)
                    {
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                if (streamActive)
                {
                    try
                    {
                        await frameSignal.WaitAsync(400, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    BdfrFrameHeader header = default;
                    byte[]? encodedBuf = null;
                    int encodedLen = 0;
                    lock (frameGate)
                    {
                        if (hasPendingFrame && pendingPayload is not null && pendingPayloadLen > 0)
                        {
                            header = pendingHeader;
                            encodedBuf = pendingPayload;
                            encodedLen = pendingPayloadLen;
                            pendingPayload = spareEncoded;
                            pendingPayloadLen = 0;
                            hasPendingFrame = false;
                        }
                    }

                    if (encodedBuf is not null)
                    {
                        bool decodedOk = false;
                        byte[]? destBuf = PickDecodeBuffer();
                        byte[] bgra = [];
                        int fw = 0, fh = 0;
                        int origW = header.OrigWidth;
                        int origH = header.OrigHeight;
                        try
                        {
                            ReadOnlySpan<byte> payloadSpan = encodedBuf.AsSpan(0, encodedLen);
                            if (header.Format == WicImageDecoder.BdfrFormatJpeg)
                            {
                                decodedOk = WicImageDecoder.TryDecodeBgra(
                                    payloadSpan,
                                    destBuf,
                                    out bgra,
                                    out fw,
                                    out fh,
                                    out _,
                                    out _,
                                    maxPreviewWidth);
                            }
                            else if (header.Format == WicImageDecoder.BdfrFormatPng)
                            {
                                if (WicImageDecoder.TryDecodeBgra(
                                    payloadSpan,
                                    destBuf,
                                    out bgra,
                                    out fw,
                                    out fh,
                                    out int decOrigW,
                                    out int decOrigH,
                                    maxPreviewWidth))
                                {
                                    decodedOk = true;
                                    if (origW <= 0)
                                        origW = decOrigW;
                                    if (origH <= 0)
                                        origH = decOrigH;
                                }
                                else
                                {
                                    decodedOk = PngDecoder.TryDecodeBgra(
                                        payloadSpan,
                                        maxPreviewWidth,
                                        destBuf,
                                        out bgra,
                                        out fw,
                                        out fh,
                                        out int pngOrigW,
                                        out int pngOrigH);
                                    if (origW <= 0)
                                        origW = pngOrigW;
                                    if (origH <= 0)
                                        origH = pngOrigH;
                                }
                            }
                        }
                        finally
                        {
                            spareEncoded = encodedBuf;
                        }

                        lastStreamFrameAt = Environment.TickCount64;
                        if (decodedOk)
                        {
                            CommitFrame(g, bgra, fw, fh, origW, origH);
                            RetainBuffer(destBuf, bgra);
                        }
                    }
                    else if (Environment.TickCount64 - lastStreamFrameAt > 3000)
                    {
                        // Stream went quiet. Retry without switching to screenshots.
                        streamActive = false;
                        nextStreamAttemptAt = Environment.TickCount64 + 1500;
                    }

                    continue;
                }

                if (!Polling)
                {
                    PreviewUnavailable();
                    if (!streamSupported)
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                    else
                        await Task.Delay((int)Math.Clamp(nextStreamAttemptAt - Environment.TickCount64, 100, 1000), ct)
                            .ConfigureAwait(false);
                    continue;
                }

                // Explicit legacy screenshot mode.
                long started = Environment.TickCount64;
                bool ok = false;
                try
                {
                    var reply = await client.CallAsync(
                        new JsonObject
                        {
                            ["op"] = "screenshot",
                            ["preferNative"] = true,
                            ["maxWidth"] = maxPreviewWidth,
                            ["compact"] = true,
                        },
                        TimeSpan.FromSeconds(5),
                        ct).ConfigureAwait(false);

                    if (GameClient.IsOk(reply))
                    {
                        string? b64 = (string?)reply["data"] ?? (string?)reply["base64"];
                        if (!string.IsNullOrWhiteSpace(b64))
                        {
                            int maxBytes = ((b64.Length + 3) / 4) * 3;
                            byte[] imgBuf = ArrayPool<byte>.Shared.Rent(maxBytes);
                            bool decodedOk = false;
                            byte[]? destBuf = PickDecodeBuffer();
                            byte[] bgra = [];
                            int fw = 0, fh = 0, decodedOrigW = 0, decodedOrigH = 0;
                            try
                            {
                                if (Convert.TryFromBase64String(b64, imgBuf, out int imgLen))
                                {
                                    ReadOnlySpan<byte> imgSpan = imgBuf.AsSpan(0, imgLen);
                                    if (WicImageDecoder.TryDecodeBgra(
                                        imgSpan,
                                        destBuf,
                                        out bgra,
                                        out fw,
                                        out fh,
                                        out decodedOrigW,
                                        out decodedOrigH,
                                        maxPreviewWidth))
                                    {
                                        decodedOk = true;
                                    }
                                    else
                                    {
                                        decodedOk = PngDecoder.TryDecodeBgra(
                                            imgSpan,
                                            maxPreviewWidth,
                                            destBuf,
                                            out bgra,
                                            out fw,
                                            out fh,
                                            out decodedOrigW,
                                            out decodedOrigH);
                                    }
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(imgBuf);
                            }

                            if (decodedOk)
                            {
                                int origW = 0, origH = 0;
                                if (reply["origWidth"] is JsonValue ow && ow.TryGetValue(out int replyOrigW) &&
                                    reply["origHeight"] is JsonValue oh && oh.TryGetValue(out int replyOrigH) &&
                                    replyOrigW > 0 && replyOrigH > 0)
                                {
                                    origW = replyOrigW;
                                    origH = replyOrigH;
                                }
                                else if (reply["source"] is JsonValue srcVal &&
                                    srcVal.TryGetValue(out string? source) &&
                                    string.Equals(source, "adb", StringComparison.OrdinalIgnoreCase))
                                {
                                    origW = decodedOrigW;
                                    origH = decodedOrigH;
                                }
                                CommitFrame(g, bgra, fw, fh, origW, origH);
                                RetainBuffer(destBuf, bgra);
                                ok = true;
                            }
                        }
                    }
                }
                catch (FormatException)
                {
                }
                catch (GameClientException e) when (e.Code == "timeout")
                {
                }
                catch (GameClientException)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                int delayMs = ok
                    ? Math.Max(minDelayMs, fallbackPeriodMs - (int)(Environment.TickCount64 - started))
                    : 1000;
                if (!ok)
                    PreviewUnavailable();
                try
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
        finally
        {
            client.Binary -= OnBinary;
            if (streamActive && client.IsOpen)
                await StopStreamBestEffortAsync(client, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            lock (frameGate)
            {
                signalDisposed = true;
                hasPendingFrame = false;
                pendingPayload = null;
                pendingPayloadLen = 0;
            }
            frameSignal.Dispose();
        }
    }

    private void CommitFrame(Game g, byte[] bgra, int fw, int fh, int origW, int origH)
    {
        bool layoutChanged = false;
        bool frameUpdated = false;
        lock (Sync)
        {
            if (_games.Contains(g) && !g.Closing && g.Hwnd == 0)
            {
                byte[]? prevBgra = g.FrameBgra;
                int prevW = g.FrameW;
                int prevH = g.FrameH;
                var prevClient = g.ClientSize;

                g.FrameBgra = bgra;
                g.FrameW = fw;
                g.FrameH = fh;
                g.FrameMode = Polling ? "poll" : "stream";
                g.FrameSeq++;
                if (origW > 0 && origH > 0 && (g.ClientSize.Width != origW || g.ClientSize.Height != origH))
                    g.ClientSize = new System.Drawing.Size(origW, origH);
                else if (g.ClientSize.Width <= 0 || g.ClientSize.Height <= 0)
                    g.ClientSize = new System.Drawing.Size(fw, fh);

                layoutChanged = prevBgra is null || prevW != fw || prevH != fh || prevClient != g.ClientSize;
                frameUpdated = !layoutChanged;
            }
        }
        if (layoutChanged)
            Changed?.Invoke();
        else if (frameUpdated)
            FrameUpdated?.Invoke(g);
    }

    private static bool IsUpstreamUnavailable(JsonObject reply)
    {
        string code = ((string?)reply["code"] ?? "").Trim();
        string error = ((string?)reply["error"] ?? "").Trim();
        return code.Equals("upstream_unavailable", StringComparison.OrdinalIgnoreCase) ||
               error.Equals("upstream_unavailable", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStreamPermanentlyUnsupported(JsonObject reply)
    {
        string code = ((string?)reply["code"] ?? "").Trim();
        string error = ((string?)reply["error"] ?? "").Trim();
        return IsPermanentStreamErrorToken(code) || IsPermanentStreamErrorToken(error);
    }

    private static bool IsPermanentStreamErrorToken(string token) =>
        token.Equals("unsupported", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("unavailable", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("unknown_op", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("unknown op", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("ERR_HYBRID_REQUIRED", StringComparison.OrdinalIgnoreCase);

    private static async Task StopStreamBestEffortAsync(GameClient client, TimeSpan timeout)
    {
        if (!client.IsOpen)
            return;
        try
        {
            await client.CallAsync(
                new JsonObject
                {
                    ["op"] = "stream",
                    ["action"] = "stop",
                },
                timeout).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GameClientException or OperationCanceledException)
        {
        }
    }

    // What the window's layout, thumbnail and pointer depend on.
    private static (nint, System.Drawing.Size, bool, long, bool, bool, bool, bool) Look(Game g) =>
        (g.Hwnd, g.ClientSize, g.Failures >= 3, g.Synthetic, g.Attached, g.Grabbed, g.Audio, g.UsesFrameStream);

    private async Task TryAttach(Game g, GameClient client)
    {
        JsonObject attach;
        try
        {
            attach = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "attach" }, CallTimeout, _stop.Token)
                .ConfigureAwait(false);
        }
        catch (GameClientException e) when (e.Code == "timeout")
        {
            lock (Sync)
                g.AttachNote = "no answer to attach";
            ManagerLog.Write($"game {g.Pid}: attach not answered");
            return;
        }
        bool ok = GameClient.IsOk(attach);
        lock (Sync)
        {
            g.Attached = ok;
            g.AttachNote = ok ? "" : GameClient.Error(attach);
        }
        ManagerLog.Write(ok ? $"game {g.Pid} attached" : $"game {g.Pid}: attach refused: {GameClient.Error(attach)}");
    }

    private void OnClosed(Game g, string why)
    {
        lock (Sync)
        {
            if (!_games.Contains(g))
                return;
            _dropped.Add(Key(g.Endpoint));
        }
        Remove(g, "connection closed: " + why);
    }

    private void Remove(Game g, string why)
    {
        bool removed;
        lock (Sync)
            removed = RemoveLocked(g, why);
        if (removed)
            Changed?.Invoke();
    }

    private bool RemoveLocked(Game g, string why)
    {
        if (!_games.Remove(g))
            return false;
        g.Connected = false;
        g.Client?.Dispose();
        g.Client = null;
        if (g.Job is { } job)
        {
            g.Job = null;
            // Still running (its connection dropped, so the mod closes it): the job stays until it
            // exits, so that it still goes with the manager.
            if (Discovery.IsAlive(g.Pid))
                _orphans.Add((g.Pid, job));
            else
                job.Dispose();
        }
        ManagerLog.Write($"game {g.Pid} ({g.Endpoint.Instance}) removed: {why}");
        return true;
    }

    private void Adopt(int pid, KillJob? job)
    {
        if (job is null)
            return;
        lock (Sync)
        {
            if (Discovery.IsAlive(pid))
                _orphans.Add((pid, job));
            else
                job.Dispose();
        }
    }

    // Plays the game's sound on this PC, or silences it again ({op:"manager", action:"audio"}).
    public void SetAudio(Game g, bool on)
    {
        GameClient? client;
        lock (Sync)
            client = _games.Contains(g) && g.Attached ? g.Client : null;
        if (client is null)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                var r = await client.CallAsync(new JsonObject { ["op"] = "manager", ["action"] = "audio", ["on"] = on }, CallTimeout, _stop.Token)
                    .ConfigureAwait(false);
                if (!GameClient.IsOk(r))
                {
                    ManagerLog.Write($"game {g.Pid}: sound {(on ? "on" : "off")} refused: {GameClient.Error(r)}");
                    return;
                }
                lock (Sync)
                    g.Apply(r, DateTime.Now);
                ManagerLog.Write($"game {g.Pid}: sound {(on ? "on" : "off")}");
                Changed?.Invoke();
            }
            catch (Exception e) when (e is GameClientException or OperationCanceledException)
            {
                ManagerLog.Write($"game {g.Pid}: sound {(on ? "on" : "off")}: {e.Message}");
            }
        });
    }

    // A forwarder of the user's input to the game, or null while it is not attached.
    public InputForwarder? Forwarder(Game g)
    {
        GameClient? client;
        lock (Sync)
            client = _games.Contains(g) && g.Attached && g.Client is { IsOpen: true } c ? c : null;
        if (client is null)
            return null;
        return new InputForwarder(client, reply =>
        {
            bool changed;
            lock (Sync)
            {
                bool before = g.Grabbed;
                if (GameClient.IsOk(reply))
                    g.Apply(reply, DateTime.Now);
                changed = before != g.Grabbed;
            }
            if (changed)
                Changed?.Invoke();
        });
    }

    // Asks one game to close ({op:"close"}) and kills it if it is still there after 10 s.
    public void CloseGame(Game g)
    {
        GameClient? client;
        lock (Sync)
        {
            if (g.Closing || !_games.Contains(g))
                return;
            g.Closing = true;
            client = g.Client;
        }
        ManagerLog.Write($"closing game {g.Pid} ({g.Endpoint.Instance})");
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            using var process = OpenProcess(g.Pid);
            await AskToClose(g, client).ConfigureAwait(false);
            if (process is not null && !await WaitForExit(process, TimeSpan.FromSeconds(10)).ConfigureAwait(false))
            {
                ManagerLog.Write($"game {g.Pid} did not close; killing it");
                Kill(process);
            }
        });
    }

    // Closes every game: {op:"close"} to each, a kill for those still there after 10 s. The monitor
    // stops looking for games first. Blocks until done.
    public void CloseAll()
    {
        Game[] all;
        lock (Sync)
        {
            _stopped = true;
            all = [.. _games];
            foreach (var g in all)
                g.Closing = true;
        }
        _timer?.Dispose();
        if (_watcher is not null)
            _watcher.EnableRaisingEvents = false;
        if (all.Length > 0)
            ManagerLog.Write($"closing {all.Length} game(s)");
        var processes = all.Select(g => (Game: g, Process: OpenProcess(g.Pid))).ToArray();
        try
        {
            var asks = all.Select(g => AskToClose(g, g.Client)).ToArray();
            Task.WaitAll(asks, TimeSpan.FromSeconds(4));
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            foreach (var (g, p) in processes)
            {
                if (p is null)
                    continue;
                var left = deadline - DateTime.UtcNow;
                if (left > TimeSpan.Zero && p.WaitForExit(left))
                    continue;
                if (!p.HasExited)
                {
                    ManagerLog.Write($"game {g.Pid} did not close in time; killing it");
                    Kill(p);
                }
            }
        }
        finally
        {
            foreach (var (_, p) in processes)
                p?.Dispose();
            _stop.Cancel();
            DisposeAll(); // kills what is left of them
        }
        Changed?.Invoke();
    }

    private static async Task AskToClose(Game g, GameClient? client)
    {
        if (client is null || !client.IsOpen)
            return;
        try
        {
            var r = await client.CallAsync("close", CallTimeout).ConfigureAwait(false);
            if (!GameClient.IsOk(r))
                ManagerLog.Write($"game {g.Pid}: close refused: {GameClient.Error(r)}");
        }
        catch (GameClientException)
        {
            // It may close the connection before it answers.
        }
    }

    private static Process? OpenProcess(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<bool> WaitForExit(Process p, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return p.HasExited;
        }
    }

    private static void Kill(Process p)
    {
        try
        {
            p.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            ManagerLog.Write($"cannot kill {p.Id}: {e.Message}");
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _timer?.Dispose();
        _watcher?.Dispose();
        _stop.Cancel();
        DisposeAll();
    }

    // Drops every connection and closes every job (which kills the games still in them). The lists
    // are emptied first: a dropped connection calls OnClosed, which must find nothing to remove.
    private void DisposeAll()
    {
        Game[] games;
        (int Pid, KillJob Job)[] orphans;
        lock (Sync)
        {
            games = [.. _games];
            orphans = [.. _orphans];
            foreach (var g in games)
                g.Connected = false;
            _games.Clear();
            _orphans.Clear();
        }
        foreach (var g in games)
        {
            g.Client?.Dispose();
            g.Job?.Dispose();
            g.Job = null;
        }
        foreach (var (_, job) in orphans)
            job.Dispose();
    }
}
