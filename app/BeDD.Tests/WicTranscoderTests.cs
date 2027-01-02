using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using BeDD.Core;

namespace BeDD.Tests;

public class WicTranscoderTests
{
    // A real RGB PNG of w x h (a gradient), built without an encoder.
    internal static byte[] Png(int w, int h)
    {
        using var raw = new MemoryStream();
        for (int y = 0; y < h; y++)
        {
            raw.WriteByte(0); // filter: none
            for (int x = 0; x < w; x++)
            {
                raw.WriteByte((byte)(x * 4));
                raw.WriteByte((byte)(y * 8));
                raw.WriteByte(128);
            }
        }
        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(raw.ToArray());

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // truecolour

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", idat.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
        s.Write(typed);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            c ^= b;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return ~c;
    }

    [Fact]
    public void DefaultsScaleDownToJpeg()
    {
        var shot = WicTranscoder.Transcode(Png(64, 32), new ImageRequest { MaxWidth = 16 });
        Assert.NotNull(shot);
        Assert.Equal("jpeg", shot.Format);
        Assert.Equal(16, shot.Width);
        Assert.Equal(8, shot.Height);
        Assert.Equal(64, shot.OrigWidth);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, shot.Bytes[..2]);
    }

    [Fact]
    public void RegionInFractionsCropsBeforeScaling()
    {
        var shot = WicTranscoder.Transcode(Png(64, 32), new ImageRequest
        {
            Png = true,
            MaxWidth = 0,
            HasRegion = true,
            Fractions = true,
            X = 0.5,
            Y = 0,
            W = 0.5,
            H = 0.5,
        });
        Assert.NotNull(shot);
        Assert.Equal("png", shot.Format);
        Assert.Equal((32, 0, 32, 16), (shot.CropX, shot.CropY, shot.CropW, shot.CropH));
        Assert.Equal((32, 16), (shot.Width, shot.Height));
        Assert.Equal(0x89, shot.Bytes[0]);
    }

    [Fact]
    public void NeverScalesUp()
    {
        var shot = WicTranscoder.Transcode(Png(10, 10), new ImageRequest { MaxWidth = 960 });
        Assert.NotNull(shot);
        Assert.Equal((10, 10), (shot.Width, shot.Height));
    }

    [Fact]
    public void RegionOutsideThePictureThrows() =>
        Assert.Throws<ArgumentException>(() => WicTranscoder.Transcode(Png(10, 10),
            new ImageRequest { HasRegion = true, X = 20, Y = 20, W = 5, H = 5 }));

    [Fact]
    public void UnreadableBytesGiveNull() =>
        Assert.Null(WicTranscoder.Transcode([1, 2, 3, 4], new ImageRequest()));

    [Fact]
    public void RequestParsingFollowsTheModsDefaults()
    {
        Assert.True(AndroidProxyServer.TryParseImageRequest(new JsonObject(), out var image, out _));
        Assert.NotNull(image);
        Assert.False(image.Png);
        Assert.Equal((80, 960), (image.Quality, image.MaxWidth));

        Assert.False(image.RequiresTransform);
        Assert.True(AndroidProxyServer.TryParseImageRequest(new JsonObject { ["maxWidth"] = 0 }, out image, out _));
        Assert.True(image.RequiresTransform);
        Assert.Equal(0, image.MaxWidth);
    }

    [Theory]
    [InlineData("format", "42")]
    [InlineData("format", "null")]
    [InlineData("format", "{}")]
    [InlineData("format", "\"jpg\"")]
    [InlineData("format", "\"PNG\"")]
    [InlineData("quality", "0")]
    [InlineData("quality", "101")]
    [InlineData("quality", "80.5")]
    [InlineData("quality", "\"80\"")]
    [InlineData("quality", "true")]
    [InlineData("maxWidth", "-1")]
    [InlineData("maxWidth", "1000000001")]
    [InlineData("maxWidth", "0.5")]
    [InlineData("maxWidth", "\"640\"")]
    [InlineData("maxWidth", "null")]
    [InlineData("region", "{\"x\":0,\"y\":0,\"w\":1.1,\"h\":1}")]
    public void RejectsInvalidImageOptions(string key, string json)
    {
        var req = new JsonObject { [key] = JsonNode.Parse(json) };
        Assert.False(AndroidProxyServer.TryParseImageRequest(req, out _, out var error));
        Assert.Equal("invalid_arg", (string?)error!["code"]);
    }

    [Fact]
    public void RoundsFractionalEdgesAndRejectsPartialPixelCrops()
    {
        var png = Png(5, 5);
        var shot = WicTranscoder.Transcode(png, new ImageRequest { HasRegion = true, Fractions = true, X = .5, W = .5, H = 1 });
        Assert.Equal((3, 2), (shot!.CropX, shot.CropW));
        Assert.Throws<ArgumentException>(() => WicTranscoder.Transcode(png, new ImageRequest { HasRegion = true, X = 4, W = 2, H = 1 }));
    }
}
