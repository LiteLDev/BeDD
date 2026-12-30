using System.Buffers.Binary;
using BeDD.Gui;

namespace BeDD.Tests;

public class ScrcpyProtocolTests
{
    private sealed class OneByteStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    private static byte[] Handshake(uint width = 1920, uint height = 1080, uint codecId = 0x68323634u)
    {
        byte[] bytes = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), codecId);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(5), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(9), height);
        return bytes;
    }

    private static byte[] Header(ulong ptsAndFlags, uint length)
    {
        byte[] bytes = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, ptsAndFlags);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), length);
        return bytes;
    }

    [Fact]
    public void ServerArgsMatchVideoOnlyForwardTunnel()
    {
        string[] expected =
        [
            "3.3.4", "scid=0012ab34", "tunnel_forward=true", "video=true", "audio=false", "control=false",
            "cleanup=true", "video_codec=h264", "max_size=1280", "max_fps=30", "video_bit_rate=4000000",
            "send_dummy_byte=true", "send_device_meta=false", "send_codec_meta=true", "send_frame_meta=true",
        ];
        Assert.Equal(expected, ScrcpyProtocol.BuildServerArgs("0012ab34", 1280, 30));
        Assert.Contains("video_bit_rate=2500000", ScrcpyProtocol.BuildServerArgs("0012ab34", 1280, 30, 2_500_000));
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1, 8192)]
    [InlineData(8192, 1)]
    public async Task HandshakeReadsH264Dimensions(int width, int height)
    {
        using var stream = new MemoryStream(Handshake((uint)width, (uint)height));
        var meta = await ScrcpyProtocol.ReadHandshakeAsync(stream, TestContext.Current.CancellationToken);
        Assert.Equal(new ScrcpyCodecMeta(0x68323634u, width, height), meta);
    }

    [Fact]
    public async Task HandshakeRejectsH265()
    {
        using var stream = new MemoryStream(Handshake(codecId: 0x68323635u));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ScrcpyProtocol.ReadHandshakeAsync(stream, TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData(0u, 720u)]
    [InlineData(1280u, 0u)]
    [InlineData(8193u, 720u)]
    [InlineData(1280u, 8193u)]
    [InlineData(uint.MaxValue, 720u)]
    public async Task HandshakeRejectsInvalidDimensions(uint width, uint height)
    {
        using var stream = new MemoryStream(Handshake(width, height));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ScrcpyProtocol.ReadHandshakeAsync(stream, TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    public async Task IncompleteHandshakeThrows(int length)
    {
        using var stream = new MemoryStream(Handshake()[..length]);
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ScrcpyProtocol.ReadHandshakeAsync(stream, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task OneByteReadsPreservePacketBoundaries()
    {
        using var stream = new OneByteStream([.. Handshake(), .. Header(42, 3), 1, 2, 3, .. Header(43, 1), 4]);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(new ScrcpyCodecMeta(0x68323634u, 1920, 1080), await ScrcpyProtocol.ReadHandshakeAsync(stream, ct));
        Assert.Equal(new ScrcpyPacketHeader(false, false, 42, 3), await ScrcpyProtocol.ReadPacketHeaderAsync(stream, ct));
        byte[] payload = new byte[3];
        await ScrcpyProtocol.ReadExactlyAsync(stream, payload, ct);
        Assert.Equal(new byte[] { 1, 2, 3 }, payload);
        Assert.Equal(new ScrcpyPacketHeader(false, false, 43, 1), await ScrcpyProtocol.ReadPacketHeaderAsync(stream, ct));
        await ScrcpyProtocol.ReadExactlyAsync(stream, payload.AsMemory(0, 1), ct);
        Assert.Equal(4, payload[0]);
        Assert.Null(await ScrcpyProtocol.ReadPacketHeaderAsync(stream, ct));
    }

    [Theory]
    [InlineData(0x8000000000000000UL, true, false, 0L)]
    [InlineData(0x4000000102030405UL, false, true, 0x102030405L)]
    [InlineData(0x3FFFFFFFFFFFFFFFUL, false, false, 0x3FFFFFFFFFFFFFFFL)]
    [InlineData(ulong.MaxValue, true, true, 0x3FFFFFFFFFFFFFFFL)]
    public async Task HeaderSeparatesFlagsFromTimestamp(ulong ptsAndFlags, bool config, bool keyFrame, long ptsUs)
    {
        using var stream = new MemoryStream(Header(ptsAndFlags, 16_777_216));
        var header = await ScrcpyProtocol.ReadPacketHeaderAsync(stream, TestContext.Current.CancellationToken);
        Assert.Equal(new ScrcpyPacketHeader(config, keyFrame, ptsUs, 16_777_216), header);
    }

    [Fact]
    public async Task CleanEofReturnsNull()
    {
        using var stream = new MemoryStream();
        Assert.Null(await ScrcpyProtocol.ReadPacketHeaderAsync(stream, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(11)]
    public async Task PartialHeaderThrows(int length)
    {
        using var stream = new MemoryStream(Header(42, 1)[..length]);
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ScrcpyProtocol.ReadPacketHeaderAsync(stream, TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(16_777_217u)]
    [InlineData(uint.MaxValue)]
    public async Task HeaderRejectsInvalidPacketLength(uint length)
    {
        using var stream = new MemoryStream(Header(42, length));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ScrcpyProtocol.ReadPacketHeaderAsync(stream, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task TruncatedPayloadThrows()
    {
        using var stream = new OneByteStream([1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ScrcpyProtocol.ReadExactlyAsync(stream, new byte[3], TestContext.Current.CancellationToken).AsTask());
    }
}
