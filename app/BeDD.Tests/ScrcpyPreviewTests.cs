using BeDD.Gui;
using Packet = (BeDD.Gui.ScrcpyPacketHeader Header, byte[] Payload);
using PacketSource = BeDD.Gui.ScrcpyPreviewSession.PacketSource;

namespace BeDD.Tests;

public class ScrcpyPreviewTests
{
    private static readonly ScrcpyCodecMeta Meta = new(ScrcpyProtocol.CodecH264, 640, 360);
    private static readonly TimeSpan TimeoutLimit = TimeSpan.FromSeconds(10);

    private static Packet Config(byte[] data) => (new ScrcpyPacketHeader(true, false, 0, data.Length), data);
    private static Packet Frame(long pts, bool key, byte[] data) => (new ScrcpyPacketHeader(false, key, pts, data.Length), data);

    private static Task<PacketSource> Source(params Packet[] packets)
    {
        int index = 0;
        return Task.FromResult(new PacketSource(Meta,
            _ => ValueTask.FromResult<Packet?>(index < packets.Length ? packets[index++] : null),
            () => ValueTask.CompletedTask));
    }

    private sealed class Decoder : ScrcpyPreviewSession.IDecoder
    {
        private readonly byte[] _scratch = [0, 0, 0, 255];
        public List<(byte[] Data, long Pts, bool Key)> Input { get; } = [];
        public List<Thread> Threads { get; } = [Thread.CurrentThread];
        public bool Flushed { get; private set; }
        public bool Disposed { get; private set; }

        public void Decode(byte[] data, long ptsUs, bool keyFrame, Action<byte[], int, int> onFrame)
        {
            Threads.Add(Thread.CurrentThread);
            Input.Add((data, ptsUs, keyFrame));
            _scratch[0] = data[^1];
            onFrame(_scratch, 1, 1);
        }

        public void Flush()
        {
            Threads.Add(Thread.CurrentThread);
            Flushed = true;
        }

        public void Dispose()
        {
            Threads.Add(Thread.CurrentThread);
            Disposed = true;
        }
    }

    [Fact]
    public async Task PrependsLatestConfigResyncsAtKeyFramesAndDeliversOrderedOwnedBuffers()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] config = [0, 0, 1, 0x67, 0, 0, 1, 0x68];
        byte[] idr = [0, 0, 1, 0x65];
        byte[] combined = [.. config, .. idr];
        Packet[] packets =
        [
            Frame(1, false, [1]), Config([9]), Config(config), Frame(2, false, [2]), Frame(3, true, idr),
            .. Enumerable.Range(4, 20).Select(i => Frame(i, false, [(byte)i])),
            Config(config), Frame(24, false, [24]), Frame(25, true, combined),
        ];
        var output = new List<(byte[] Buffer, int Width, int Height)>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Decoder? decoder = null;
        ApartmentState apartment = ApartmentState.Unknown;
        bool background = false;
        using var preview = new ScrcpyPreviewSession("device", (b, w, h) => output.Add((b, w, h)), _ => { },
            _ => Source(packets), _ =>
            {
                apartment = Thread.CurrentThread.GetApartmentState();
                background = Thread.CurrentThread.IsBackground;
                return decoder = new Decoder();
            }, (_, token) =>
            {
                finished.TrySetResult();
                return Task.Delay(Timeout.Infinite, token);
            });

        preview.Start();
        await finished.Task.WaitAsync(TimeoutLimit, ct);
        await preview.StopAsync().WaitAsync(TimeoutLimit, ct);

        Assert.NotNull(decoder);
        Assert.True(background);
        Assert.Equal(ApartmentState.MTA, apartment);
        Assert.Equal("bedd-scrcpy-device", decoder.Threads[0].Name);
        Assert.All(decoder.Threads, thread => Assert.Same(decoder.Threads[0], thread));
        Assert.True(decoder.Flushed);
        Assert.True(decoder.Disposed);
        Assert.Equal(Enumerable.Range(3, 21).Select(i => (long)i).Append(25), decoder.Input.Select(p => p.Pts));
        Assert.True(decoder.Input[0].Key);
        Assert.Equal(combined, decoder.Input[0].Data);
        Assert.False(decoder.Input[1].Key);
        Assert.Equal(combined, decoder.Input[^1].Data);
        Assert.Equal(decoder.Input.Count, output.Count);
        Assert.NotSame(output[0].Buffer, output[1].Buffer);
        Assert.All(output, (frame, i) =>
        {
            Assert.Equal((1, 1), (frame.Width, frame.Height));
            Assert.Equal(new byte[] { decoder.Input[i].Data[^1], 0, 0, 255 }, frame.Buffer);
        });
    }

    [Fact]
    public async Task EofBacksOffUntilDecodedFrameAndReportsStreamingAgainAfterReconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        var notes = new List<string>();
        var delays = new List<int>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        int frames = 0;
        using var preview = new ScrcpyPreviewSession("device", (_, _, _) => frames++, notes.Add,
            _ => ++attempts <= 6 ? Source() : Source(Frame(1, true, [1])), _ => new Decoder(),
            (ms, token) =>
            {
                delays.Add(ms);
                if (attempts < 8)
                    return Task.CompletedTask;
                finished.TrySetResult();
                return Task.Delay(Timeout.Infinite, token);
            });

        preview.Start();
        await finished.Task.WaitAsync(TimeoutLimit, ct);
        await preview.StopAsync().WaitAsync(TimeoutLimit, ct);

        Assert.Equal(new[] { 500, 1000, 2000, 4000, 5000, 5000, 500, 500 }, delays);
        Assert.Equal(2, frames);
        Assert.Equal("connecting scrcpy", notes[0]);
        Assert.Contains("EOF", notes[1]);
        Assert.Contains("retrying in 500 ms", notes[1]);
        Assert.Equal("streaming", notes[^5]);
        Assert.Contains("EOF", notes[^4]);
        Assert.Equal("connecting scrcpy", notes[^3]);
        Assert.Equal("streaming", notes[^2]);
    }

    [Fact]
    public async Task StopCancelsAndClosesBlockedReadOnceThenJoinsDecoder()
    {
        var ct = TestContext.Current.CancellationToken;
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource<Packet?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int closes = 0;
        Decoder? decoder = null;
        var source = new PacketSource(Meta, token =>
        {
            reading.TrySetResult(token);
            return new ValueTask<Packet?>(blocked.Task);
        }, () =>
        {
            Interlocked.Increment(ref closes);
            blocked.TrySetResult(null);
            return ValueTask.CompletedTask;
        });
        using var preview = new ScrcpyPreviewSession("device", (_, _, _) => { }, _ => { },
            _ => Task.FromResult(source), _ => decoder = new Decoder());
        preview.Start();
        CancellationToken readToken = await reading.Task.WaitAsync(TimeoutLimit, ct);
        Assert.False(readToken.IsCancellationRequested);
        await Task.WhenAll(preview.StopAsync(), preview.StopAsync()).WaitAsync(TimeoutLimit, ct);

        Assert.True(readToken.IsCancellationRequested);
        Assert.Equal(1, closes);
        Assert.NotNull(decoder);
        Assert.True(decoder.Flushed);
        Assert.True(decoder.Disposed);
        Assert.False(decoder.Threads[0].IsAlive);
    }

    [Fact]
    public async Task MissingDecoderClosesSourceAndReportsActionableFailureWithoutRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closed = false;
        bool retried = false;
        var source = new PacketSource(Meta, _ => throw new InvalidOperationException("Unexpected read"), () =>
        {
            closed = true;
            return ValueTask.CompletedTask;
        });
        using var preview = new ScrcpyPreviewSession("device", (_, _, _) => { }, note =>
        {
            if (note != "connecting scrcpy")
                failure.TrySetResult(note);
        }, _ => Task.FromResult(source), _ => throw new PlatformNotSupportedException("Install Media Feature Pack."),
            (_, token) =>
            {
                retried = true;
                return Task.Delay(Timeout.Infinite, token);
            });

        preview.Start();
        string status = await failure.Task.WaitAsync(TimeoutLimit, ct);
        await preview.StopAsync().WaitAsync(TimeoutLimit, ct);
        Assert.Contains("H.264 decoder unavailable", status);
        Assert.Contains("Install Media Feature Pack", status);
        Assert.True(closed);
        Assert.False(retried);
    }
}
