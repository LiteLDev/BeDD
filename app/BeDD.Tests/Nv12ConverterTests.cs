using BeDD.Gui;

namespace BeDD.Tests;

public class Nv12ConverterTests
{
    [Theory]
    [InlineData(true, false, 16, 128, 128, 0, 0, 0)]
    [InlineData(true, false, 235, 128, 128, 255, 255, 255)]
    [InlineData(true, false, 63, 102, 240, 255, 0, 0)]
    [InlineData(true, false, 173, 42, 26, 0, 255, 0)]
    [InlineData(true, false, 32, 240, 118, 0, 0, 255)]
    [InlineData(false, false, 16, 128, 128, 0, 0, 0)]
    [InlineData(false, false, 235, 128, 128, 255, 255, 255)]
    [InlineData(false, false, 81, 90, 240, 255, 0, 0)]
    [InlineData(false, false, 145, 54, 34, 0, 255, 0)]
    [InlineData(false, false, 41, 240, 110, 0, 0, 255)]
    [InlineData(true, true, 0, 128, 128, 0, 0, 0)]
    [InlineData(true, true, 255, 128, 128, 255, 255, 255)]
    [InlineData(true, true, 54, 99, 255, 255, 0, 0)]
    [InlineData(true, true, 182, 30, 12, 0, 255, 0)]
    [InlineData(true, true, 18, 255, 116, 0, 0, 255)]
    [InlineData(false, true, 0, 128, 128, 0, 0, 0)]
    [InlineData(false, true, 255, 128, 128, 255, 255, 255)]
    [InlineData(false, true, 76, 85, 255, 255, 0, 0)]
    [InlineData(false, true, 150, 44, 21, 0, 255, 0)]
    [InlineData(false, true, 29, 255, 107, 0, 0, 255)]
    public void ConvertsUniformColor(bool bt709, bool fullRange, int y, int u, int v, int r, int g, int b)
    {
        byte luma = (byte)y;
        byte[] nv12 = [luma, luma, luma, luma, (byte)u, (byte)v];
        byte[] bgra = new byte[16];
        Nv12Converter.ConvertToBgra(nv12, 2, 2, 2, bgra, bt709, fullRange);

        for (int i = 0; i < 4; i++)
            AssertPixel(bgra, i, r, g, b);
    }

    // 3x3, Y stride 5, two bytes between planes, UV stride 6 with no final row padding.
    private static byte[] PaddedFrame() =>
    [
        63, 63, 173, 0, 0,
        63, 63, 173, 0, 0,
        32, 32, 235, 0, 0,
        0, 0,
        102, 240, 42, 26, 0, 0,
        240, 118, 128, 128,
    ];

    [Fact]
    public void OddPaddedFrameIsTopDownAndTightlyPacked()
    {
        byte[] bgra = new byte[37];
        bgra[^1] = 77;
        Nv12Converter.ConvertToBgra(PaddedFrame(), 3, 3, 5, 6, 17, bgra);

        for (int row = 0; row < 2; row++)
        {
            AssertPixel(bgra, row * 3, 255, 0, 0);
            AssertPixel(bgra, row * 3 + 1, 255, 0, 0);
            AssertPixel(bgra, row * 3 + 2, 0, 255, 0);
        }
        AssertPixel(bgra, 6, 0, 0, 255);
        AssertPixel(bgra, 7, 0, 0, 255);
        AssertPixel(bgra, 8, 255, 255, 255);
        Assert.Equal(77, bgra[^1]);
    }

    [Fact]
    public void OddCropOriginCrossesBothChromaBoundaries()
    {
        byte[] bgra = new byte[16];
        Nv12Converter.ConvertToBgra(PaddedFrame(), 2, 2, 5, 6, 17, bgra, srcX: 1, srcY: 1);

        AssertPixel(bgra, 0, 255, 0, 0);
        AssertPixel(bgra, 1, 0, 255, 0);
        AssertPixel(bgra, 2, 0, 0, 255);
        AssertPixel(bgra, 3, 255, 255, 255);
    }

    [Fact]
    public void SingleStrideIncludesPaddingAndClampsOutOfRangeLuma()
    {
        byte[] nv12 = [0, 255, 0, 0, 128, 128];
        byte[] bgra = new byte[8];
        Nv12Converter.ConvertToBgra(nv12, 2, 1, 4, bgra);
        Assert.Equal(new byte[] { 0, 0, 0, 255, 255, 255, 255, 255 }, bgra);
    }

    [Theory]
    [InlineData(0, 2, 2, 2, 4, 0, 0)]
    [InlineData(2, -1, 2, 2, 4, 0, 0)]
    [InlineData(2, 2, -1, 2, 4, 0, 0)]
    [InlineData(2, 2, 2, -1, 4, 0, 0)]
    [InlineData(2, 2, 2, 2, -1, 0, 0)]
    [InlineData(2, 2, 2, 2, 4, -1, 0)]
    [InlineData(2, 2, 2, 2, 4, 0, -1)]
    [InlineData(2, 2, 2, 4, 8, 1, 0)]
    [InlineData(2, 2, 4, 3, 8, 1, 0)]
    [InlineData(3, 1, 3, 3, 3, 0, 0)]
    [InlineData(2, 2, 2, 2, 4, int.MaxValue, 0)]
    public void RejectsInvalidLayout(int width, int height, int yStride, int uvStride, int uvOffset, int srcX, int srcY)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Nv12Converter.ConvertToBgra(
            new byte[32], width, height, yStride, uvStride, uvOffset, new byte[32], srcX, srcY));
    }

    [Fact]
    public void RejectsShortBuffersAndOverlappingPlanesBeforeWriting()
    {
        byte[] frame = PaddedFrame();
        byte[] bgra = new byte[36];
        Assert.Throws<ArgumentException>(() => Nv12Converter.ConvertToBgra(frame[..^1], 3, 3, 5, 6, 17, bgra));
        Assert.Throws<ArgumentException>(() => Nv12Converter.ConvertToBgra(frame, 3, 3, 5, 6, 17, bgra.AsSpan(0, 35)));
        Assert.Throws<ArgumentException>(() => Nv12Converter.ConvertToBgra(frame, 3, 3, 5, 6, 12, bgra));
        Assert.Throws<ArgumentException>(() => Nv12Converter.ConvertToBgra(frame, 1, 1, 5, 6, 17, bgra, 0, int.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => Nv12Converter.ConvertToBgra(frame, 1, 2, int.MaxValue, bgra));
        Assert.Equal(new byte[36], bgra);
    }

    private static void AssertPixel(byte[] bgra, int index, int r, int g, int b)
    {
        int offset = index * 4;
        Assert.InRange((int)bgra[offset], b - 2, b + 2);
        Assert.InRange((int)bgra[offset + 1], g - 2, g + 2);
        Assert.InRange((int)bgra[offset + 2], r - 2, r + 2);
        Assert.Equal(255, bgra[offset + 3]);
    }
}
