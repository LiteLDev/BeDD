using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using BeDD.Core;
using Packet = (BeDD.Gui.ScrcpyPacketHeader Header, byte[] Payload);

namespace BeDD.Gui;

internal interface IAndroidPreviewSession : IDisposable
{
    void Start();
    Task StopAsync();
}

internal delegate IAndroidPreviewSession AndroidPreviewSessionFactory(
    string serial,
    int maxSize,
    int maxFps,
    Action<byte[], int, int> onFrame,
    Action<string> onStatus);

internal sealed class ScrcpyPreviewSession : IAndroidPreviewSession
{
    internal static readonly TimeSpan DefaultFirstFrameTimeout = TimeSpan.FromSeconds(10);

    internal sealed record PacketSource(
        ScrcpyCodecMeta Meta,
        Func<CancellationToken, ValueTask<Packet?>> Read,
        Func<ValueTask> Close);

    internal interface IDecoder : IDisposable
    {
        bool TransfersFrameOwnership => false;
        void Decode(byte[] data, long ptsUs, bool keyFrame, Action<byte[], int, int> onFrame);
        void Flush();
    }

    private sealed class NativeDecoder(ScrcpyCodecMeta meta, int fps) : IDecoder
    {
        private readonly MfH264Decoder _decoder = new(meta.Width, meta.Height, fps);

        // ConvertSample allocates a new BGRA array for each output sample.
        public bool TransfersFrameOwnership => true;
        public void Decode(byte[] data, long ptsUs, bool keyFrame, Action<byte[], int, int> onFrame) =>
            _decoder.DecodeAccessUnit(data, ptsUs, keyFrame, onFrame);
        public void Flush() => _decoder.Flush();
        public void Dispose() => _decoder.Dispose();
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _worker;
    private readonly Action<byte[], int, int> _onFrame;
    private readonly Action<string> _onStatus;
    private readonly Func<CancellationToken, Task<PacketSource>> _connect;
    private readonly Func<ScrcpyCodecMeta, IDecoder> _createDecoder;
    private readonly Func<int, CancellationToken, Task> _delay;
    private readonly TimeSpan _firstFrameTimeout;
    private bool _started;
    private Task? _stopping;

    public ScrcpyPreviewSession(string serial, int maxSize, int maxFps,
        Action<byte[], int, int> onFrame, Action<string> onStatus, AdbClient? adb = null)
        : this(serial, onFrame, onStatus, async ct =>
        {
            var session = await ScrcpySession.StartAsync(adb ?? new AdbClient(), serial, maxSize, maxFps, ct)
                .ConfigureAwait(false);
            return new PacketSource(session.CodecMeta, session.ReadNextPacketAsync, session.DisposeAsync);
        }, meta => new NativeDecoder(meta, maxFps))
    {
    }

    internal ScrcpyPreviewSession(string serial, Action<byte[], int, int> onFrame, Action<string> onStatus,
        Func<CancellationToken, Task<PacketSource>> connect, Func<ScrcpyCodecMeta, IDecoder> createDecoder,
        Func<int, CancellationToken, Task>? delay = null, TimeSpan? firstFrameTimeout = null)
    {
        TimeSpan timeout = firstFrameTimeout ?? DefaultFirstFrameTimeout;
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(firstFrameTimeout), "First-frame timeout must be positive or infinite.");
        _onFrame = onFrame;
        _onStatus = onStatus;
        _connect = connect;
        _createDecoder = createDecoder;
        _delay = delay ?? Task.Delay;
        _firstFrameTimeout = timeout;
        _worker = new Thread(Run) { IsBackground = true, Name = $"bedd-scrcpy-{serial}" };
        _worker.SetApartmentState(ApartmentState.MTA);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _stopping is not null)
                return;
            _worker.Start();
            _started = true;
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
            return _stopping ??= StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        try
        {
            Task cancellation = _stop.CancelAsync();
            var timeout = TimeSpan.FromSeconds(5);
            var joined = _started ? Task.Run(() => _worker.Join(timeout)) : Task.FromResult(true);
            await Task.WhenAll(cancellation, joined).WaitAsync(timeout).ConfigureAwait(false);
            if (await joined.ConfigureAwait(false))
                _stop.Dispose();
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        Task stopping = StopAsync();
        if (Thread.CurrentThread != _worker)
            stopping.GetAwaiter().GetResult();
    }

    private void Run()
    {
        CancellationToken ct = _stop.Token;
        int retryMs = 500;
        while (!ct.IsCancellationRequested)
        {
            string reason;
            try
            {
                Status("connecting scrcpy");
                var source = _connect(ct).GetAwaiter().GetResult();
                Stream(source, () =>
                {
                    retryMs = 500;
                    Status("streaming");
                }, ct);
                reason = "scrcpy stream ended (EOF)";
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException
                or COMException { HResult: unchecked((int)0x80040154) })
            {
                Status($"H.264 decoder unavailable: {ex.Message}");
                return;
            }
            catch (Exception ex)
            {
                reason = $"scrcpy: {ex.Message}";
            }

            if (ct.IsCancellationRequested)
                return;
            Status($"{reason}; retrying in {retryMs} ms");
            try { _delay(retryMs, ct).GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Status($"scrcpy retry stopped: {ex.Message}");
                return;
            }
            retryMs = Math.Min(5000, retryMs * 2);
        }
    }

    private void Status(string note)
    {
        if (!_stop.IsCancellationRequested)
        {
            try { _onStatus(note); } catch (Exception) { }
        }
    }

    private void Stream(PacketSource source, Action firstFrame, CancellationToken ct)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var firstFrameDeadline = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        // Closing the socket also wakes reads that are already in progress when cancellation arrives.
        var close = new Lazy<Task>(() => source.Close().AsTask());
        using var registration = ct.Register(() => _ = close.Value);
        int streamState = 0; // 0 = awaiting first frame, 1 = streaming, 2 = timed out
        using var timeoutRegistration = firstFrameDeadline.Token.Register(() =>
        {
            if (connection.IsCancellationRequested || ct.IsCancellationRequested)
                return;
            if (Interlocked.CompareExchange(ref streamState, 2, 0) != 0)
                return;
            _ = close.Value;
            try { connection.Cancel(); } catch (ObjectDisposedException) { }
        });

        void OnFirstFrame()
        {
            if (Interlocked.CompareExchange(ref streamState, 1, 0) != 0)
                return;
            try { firstFrameDeadline.CancelAfter(Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
            firstFrame();
        }

        Task producer = Task.CompletedTask;
        Exception? streamError = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var decoder = _createDecoder(source.Meta);
            var packets = Channel.CreateBounded<Packet>(new BoundedChannelOptions(8)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
            });
            if (_firstFrameTimeout != Timeout.InfiniteTimeSpan)
                firstFrameDeadline.CancelAfter(_firstFrameTimeout);
            producer = Task.Run(() => PumpAsync(source, packets.Writer, connection.Token));
            try
            {
                Decode(packets.Reader, decoder, OnFirstFrame, connection.Token);
            }
            finally
            {
                decoder.Flush();
            }
        }
        catch (Exception ex)
        {
            streamError = ex;
        }
        finally
        {
            timeoutRegistration.Dispose();
            connection.Cancel();
            Task.WhenAll(close.Value, producer).GetAwaiter().GetResult();
        }

        if (Volatile.Read(ref streamState) == 2 && !ct.IsCancellationRequested)
            throw new TimeoutException(
                $"timed out waiting for first frame after {_firstFrameTimeout.TotalSeconds:0.##}s",
                streamError);
        if (streamError is not null)
            ExceptionDispatchInfo.Capture(streamError).Throw();
    }

    private static async Task PumpAsync(PacketSource source, ChannelWriter<Packet> writer, CancellationToken ct)
    {
        try
        {
            while (await source.Read(ct).ConfigureAwait(false) is { } packet)
                await writer.WriteAsync(packet, ct).ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private void Decode(ChannelReader<Packet> reader, IDecoder decoder, Action firstFrame, CancellationToken ct)
    {
        bool streaming = false;
        void Deliver(byte[] bgra, int width, int height)
        {
            if (ct.IsCancellationRequested)
                return;
            if (!streaming)
            {
                streaming = true;
                firstFrame();
            }
            _onFrame(decoder.TransfersFrameOwnership ? bgra : (byte[])bgra.Clone(), width, height);
        }

        byte[]? config = null;
        bool needKeyFrame = true;
        while (reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var packet))
            {
                ct.ThrowIfCancellationRequested();
                var (header, payload) = packet;
                if (header.IsConfig)
                {
                    config = payload;
                    needKeyFrame = true;
                    continue;
                }
                if (needKeyFrame && !header.IsKeyFrame)
                    continue;
                if (needKeyFrame && config is not null && !payload.AsSpan().StartsWith(config))
                    payload = [.. config, .. payload];
                needKeyFrame = false;
                decoder.Decode(payload, header.PtsUs, header.IsKeyFrame, Deliver);
            }
        }
    }
}
