using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeDD.Gui;

internal static class Nv12Converter
{
    public static void ConvertToBgra(ReadOnlySpan<byte> nv12, int width, int height, int stride,
        Span<byte> destBgra, bool bt709 = true, bool fullRange = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stride);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(stride, int.MaxValue / height);
        ConvertToBgra(nv12, width, height, stride, stride, checked(stride * height), destBgra, bt709, fullRange);
    }

    public static void ConvertToBgra(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvStride,
        int uvOffset, Span<byte> destBgra, bool bt709 = true, bool fullRange = false) =>
        ConvertToBgra(nv12, width, height, yStride, uvStride, uvOffset, destBgra, 0, 0, bt709, fullRange);

    // Width and height describe the output. Both planes are addressed from the uncropped source origin.
    public static void ConvertToBgra(ReadOnlySpan<byte> nv12, int width, int height, int yStride, int uvStride,
        int uvOffset, Span<byte> destBgra, int srcX, int srcY, bool bt709 = true, bool fullRange = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(srcX);
        ArgumentOutOfRangeException.ThrowIfNegative(srcY);
        ArgumentOutOfRangeException.ThrowIfNegative(uvOffset);

        // Check the last bytes accessed, including the complete UV pair for an odd right edge.
        long right = (long)srcX + width;
        long uvRight = (right + 1) & ~1L;
        long lastY = (long)srcY + height - 1;
        if (yStride < right)
            throw new ArgumentOutOfRangeException(nameof(yStride));
        if (uvStride < uvRight)
            throw new ArgumentOutOfRangeException(nameof(uvStride));
        if (lastY * yStride + right > uvOffset)
            throw new ArgumentException("The UV plane overlaps the requested Y rows.", nameof(uvOffset));
        if (uvOffset + (lastY >> 1) * uvStride + uvRight > nv12.Length)
            throw new ArgumentException("The NV12 buffer is too short.", nameof(nv12));
        if ((long)width * height > destBgra.Length / 4)
            throw new ArgumentException("The BGRA buffer is too short.", nameof(destBgra));

        // Q20, rounded from (Kr, Kb) = (.2126, .0722) or (.299, .114).
        // Limited range scales Y by 255/219 and both chroma differences by 255/224.
        var (yScale, bU, gU, gV, rV) = (bt709, fullRange) switch
        {
            (true, false) => (1220945, 2215014, 223607, 558796, 1879825),
            (false, false) => (1220945, 2115221, 410793, 852458, 1673555),
            (true, true) => (1048576, 1945738, 196424, 490864, 1651297),
            (false, true) => (1048576, 1858077, 360853, 748826, 1470104),
        };
        int bias = (1 << 19) - (fullRange ? 0 : 16 * yScale);
        Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(destBgra);
        int output = 0;
        for (int row = 0; row < height; row++)
        {
            int y = srcY + row;
            int luma = y * yStride;
            int chroma = uvOffset + (y >> 1) * uvStride;
            int x = srcX;
            while (x < (int)right)
            {
                int pair = chroma + (x & ~1);
                int u = nv12[pair] - 128;
                int v = nv12[pair + 1] - 128;
                int b = bias + bU * u;
                int g = bias - gU * u - gV * v;
                int r = bias + rV * v;

                pixels[output++] = Pack(nv12[luma + x++] * yScale, b, g, r);
                // An odd crop origin starts on the second pixel of a pair.
                if ((x & 1) != 0 && x < (int)right)
                    pixels[output++] = Pack(nv12[luma + x++] * yScale, b, g, r);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Pack(int y, int b, int g, int r)
    {
        // Windows stores 0xAARRGGBB in BGRA byte order.
        return 0xFF000000u | (uint)Math.Clamp((y + b) >> 20, 0, 255)
            | ((uint)Math.Clamp((y + g) >> 20, 0, 255) << 8)
            | ((uint)Math.Clamp((y + r) >> 20, 0, 255) << 16);
    }
}
