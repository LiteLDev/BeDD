using System.Buffers.Binary;

namespace BeDD.Gui;

internal readonly record struct ScrcpyCodecMeta(uint CodecId, int Width, int Height);
internal readonly record struct ScrcpyPacketHeader(bool IsConfig, bool IsKeyFrame, long PtsUs, int Length);

internal static class ScrcpyProtocol
{
    public const string ServerVersion = "3.3.4";
    public const uint CodecH264 = 0x68323634u;
    public const ulong FlagConfig = 1UL << 63;
    public const ulong FlagKeyFrame = 1UL << 62;
    public const ulong PtsMask = (1UL << 62) - 1UL;
    public const int MaxPacketSize = 16 * 1024 * 1024;
    public const int MaxDimension = 8192;

    public static string[] BuildServerArgs(string scid, int maxSize, int maxFps, int bitRate = 4_000_000) =>
    [
        ServerVersion,
        $"scid={scid}",
        "tunnel_forward=true",
        "video=true",
        "audio=false",
        "control=false",
        "cleanup=true",
        "video_codec=h264",
        $"max_size={maxSize}",
        $"max_fps={maxFps}",
        $"video_bit_rate={bitRate}",
        "send_dummy_byte=true",
        "send_device_meta=false",
        "send_codec_meta=true",
        "send_frame_meta=true",
    ];

    public static async ValueTask<ScrcpyCodecMeta> ReadHandshakeAsync(Stream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[13];
        await ReadExactlyAsync(stream, buffer, ct).ConfigureAwait(false);

        // The forward tunnel sends a dummy byte before the codec metadata.
        uint codecId = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(1));
        uint width = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(5));
        uint height = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(9));
        if (codecId != CodecH264)
            throw new InvalidDataException($"Unexpected scrcpy video codec: 0x{codecId:X8}.");
        if (width is 0 or > MaxDimension || height is 0 or > MaxDimension)
            throw new InvalidDataException($"Invalid scrcpy video dimensions: {width}x{height}.");

        return new ScrcpyCodecMeta(codecId, (int)width, (int)height);
    }

    public static async ValueTask<ScrcpyPacketHeader?> ReadPacketHeaderAsync(Stream stream, CancellationToken ct)
    {
        byte[] buffer = new byte[12];
        int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read < buffer.Length)
            await ReadExactlyAsync(stream, buffer.AsMemory(read), ct).ConfigureAwait(false);

        ulong ptsAndFlags = BinaryPrimitives.ReadUInt64BigEndian(buffer);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(8));
        if (length is 0 or > MaxPacketSize)
            throw new InvalidDataException($"Invalid scrcpy packet length: {length}.");

        return new ScrcpyPacketHeader(
            (ptsAndFlags & FlagConfig) != 0,
            (ptsAndFlags & FlagKeyFrame) != 0,
            (long)(ptsAndFlags & PtsMask),
            (int)length);
    }

    public static ValueTask ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct) =>
        stream.ReadExactlyAsync(buffer, ct);
}
