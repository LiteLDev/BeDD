using System.Runtime.InteropServices;
using BeDD.Gui;

namespace BeDD.Tests;

public class MfH264DecoderTests
{
    // Annex B, constrained baseline, 30 fps, limited-range BT.601. Each unit includes SPS, PPS and IDR.
    private static readonly byte[] Red64 = Convert.FromHexString(
        "000000016742C00ADC426C05A81010320000030002000003" +
        "00791E244F0000000168CE0F2C8000000165888404BC4628" +
        "000A8BC7000128D8E0002FAD2727275D75D75D75D75D75D780");

    // Coded as 96x80 with an SPS crop to 90x70.
    private static readonly byte[] Blue90x70 = Convert.FromHexString(
        "000000016742C00ADC62F926C05A81010320000003002000" +
        "000791E244F00000000168CE0F2C8000000165888404BC46" +
        "28000CC4C700017D68E000224327272727275D75D75D75D7" +
        "5D75D75D75D75D75D75D75D780");

    [Fact]
    public void DecoderCanBeCreatedFlushedDisposedAndRecreated()
    {
        for (int i = 0; i < 3; i++)
        {
            using var decoder = new MfH264Decoder(64, 64, 30);
            decoder.Flush();
            decoder.Dispose();
            decoder.Dispose();
            Assert.Throws<ObjectDisposedException>(decoder.Flush);
        }
    }

    [Fact]
    public void DecodesIndependentBgraFramesAndRenegotiatesCroppedVideoAfterFlush()
    {
        using var decoder = new MfH264Decoder();
        byte[] red = DecodeFrames(decoder, Red64, 64, 64);
        AssertSolid(red, 0, 0, 255);

        decoder.Flush();
        byte[] blue = DecodeFrames(decoder, Blue90x70, 90, 70);
        AssertSolid(blue, 255, 0, 0);
        AssertSolid(red, 0, 0, 255);
    }

    [Fact]
    public void MalformedInputProducesNoFrameAndFlushAllowsRecovery()
    {
        using var decoder = new MfH264Decoder(64, 64, 30);
        int count = 0;
        try
        {
            decoder.DecodeAccessUnit([0, 0, 0, 1, 0xFF, 0xAB, 0xCD], 0, false, (_, _, _) => count++);
        }
        catch (COMException ex) when (ex.Message.Contains("ProcessInput") || ex.Message.Contains("ProcessOutput"))
        {
            // The transform can reject malformed units immediately or silently discard them.
        }
        Assert.Equal(0, count);
        decoder.Flush();
        AssertSolid(DecodeFrames(decoder, Red64, 64, 64), 0, 0, 255);
    }

    private static byte[] DecodeFrames(MfH264Decoder decoder, byte[] unit, int width, int height)
    {
        // Allow for decoder buffering on Windows versions that ignore the low-latency hint.
        var frames = new List<byte[]>();
        for (int i = 0; i < 32 && frames.Count < 2; i++)
        {
            decoder.DecodeAccessUnit(unit, i * 33_333L, true, (bgra, w, h) =>
            {
                Assert.Equal(width, w);
                Assert.Equal(height, h);
                Assert.Equal(w * h * 4, bgra.Length);
                frames.Add(bgra);
            });
        }
        Assert.True(frames.Count >= 2, $"Expected at least two decoded frames, got {frames.Count}.");
        Assert.NotSame(frames[0], frames[1]);
        return frames[0];
    }

    private static void AssertSolid(byte[] bgra, int b, int g, int r)
    {
        for (int i = 0; i < bgra.Length; i += 4)
        {
            Assert.InRange((int)bgra[i], b - 6, b + 6);
            Assert.InRange((int)bgra[i + 1], g - 6, g + 6);
            Assert.InRange((int)bgra[i + 2], r - 6, r + 6);
            Assert.Equal((byte)255, bgra[i + 3]);
        }
    }
}
