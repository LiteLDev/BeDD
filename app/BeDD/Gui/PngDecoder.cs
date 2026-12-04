using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace BeDD.Gui;

// Minimal pure-managed PNG -> top-down BGRA32 decoder for NativeAOT (zero external dependencies).
// Supports standard non-interlaced 8-bit/16-bit Grayscale, RGB, Indexed (PLTE+tRNS), Gray+Alpha,
// and RGBA PNGs (e.g. Android `screencap -p` and native EGL screenshots), with optional downscaling.
internal static class PngDecoder
{
    private const int MaxDimension = 8192;
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool TryDecodeBgra(
        ReadOnlySpan<byte> png,
        int maxWidth,
        out byte[] bgra,
        out int width,
        out int height,
        out int origWidth,
        out int origHeight) =>
        TryDecodeBgra(png, maxWidth, reusableOutput: null, out bgra, out width, out height, out origWidth, out origHeight);

    public static bool TryDecodeBgra(
        ReadOnlySpan<byte> png,
        int maxWidth,
        byte[]? reusableOutput,
        out byte[] bgra,
        out int width,
        out int height,
        out int origWidth,
        out int origHeight)
    {
        bgra = [];
        width = 0;
        height = 0;
        origWidth = 0;
        origHeight = 0;

        if (png.Length < 33 || !png[..8].SequenceEqual(Signature))
            return false;

        bool sawIhdr = false;
        int bitDepth = 0;
        int colorType = 0;
        int paletteStart = -1;
        int paletteLen = 0;
        int trnsStart = -1;
        int trnsLen = 0;

        byte[]? idatBuf = null;
        int idatLen = 0;
        byte[]? prevBuf = null;
        byte[]? currBuf = null;
        byte[]? rowBgraBuf = null;

        try
        {
            int pos = 8;
            while (pos + 12 <= png.Length)
            {
                uint lenU = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(pos, 4));
                if (lenU > int.MaxValue)
                    return false;
                int len = (int)lenU;
                int dataStart = pos + 8;
                if (dataStart + len + 4 > png.Length)
                    return false;

                ReadOnlySpan<byte> type = png.Slice(pos + 4, 4);
                ReadOnlySpan<byte> data = png.Slice(dataStart, len);

                if (type.SequenceEqual("IHDR"u8))
                {
                    if (len < 13)
                        return false;
                    origWidth = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                    origHeight = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                    bitDepth = data[8];
                    colorType = data[9];
                    byte compression = data[10];
                    byte filter = data[11];
                    byte interlace = data[12];
                    if (origWidth <= 0 || origHeight <= 0 || origWidth > MaxDimension || origHeight > MaxDimension)
                        return false;
                    if (compression != 0 || filter != 0 || interlace != 0)
                        return false;
                    if (bitDepth is not (8 or 16))
                        return false;
                    if (colorType == 3 && bitDepth != 8)
                        return false;
                    sawIhdr = true;
                }
                else if (type.SequenceEqual("PLTE"u8))
                {
                    paletteStart = dataStart;
                    paletteLen = len;
                }
                else if (type.SequenceEqual("tRNS"u8))
                {
                    trnsStart = dataStart;
                    trnsLen = len;
                }
                else if (type.SequenceEqual("IDAT"u8))
                {
                    if (len > 0)
                    {
                        idatBuf ??= ArrayPool<byte>.Shared.Rent(png.Length - dataStart);
                        if (idatLen + len > idatBuf.Length)
                            return false;
                        data.CopyTo(idatBuf.AsSpan(idatLen));
                        idatLen += len;
                    }
                }
                else if (type.SequenceEqual("IEND"u8))
                {
                    break;
                }

                pos = dataStart + len + 4;
            }

            if (!sawIhdr || idatLen == 0 || idatBuf is null)
                return false;

            int channels = colorType switch
            {
                0 => 1, // Grayscale
                2 => 3, // RGB
                3 => 1, // Indexed
                4 => 2, // Grayscale + Alpha
                6 => 4, // RGBA
                _ => 0,
            };
            if (channels == 0)
                return false;
            if (colorType == 3 && (paletteStart < 0 || paletteLen < 3))
                return false;

            ReadOnlySpan<byte> palette = paletteStart >= 0 ? png.Slice(paletteStart, paletteLen) : default;
            ReadOnlySpan<byte> trns = trnsStart >= 0 ? png.Slice(trnsStart, trnsLen) : default;

            int bytesPerSample = bitDepth / 8;
            int bpp = channels * bytesPerSample;
            int stride = checked(origWidth * bpp);

            prevBuf = ArrayPool<byte>.Shared.Rent(stride);
            currBuf = ArrayPool<byte>.Shared.Rent(stride);
            Array.Clear(prevBuf, 0, stride);

            int targetW = maxWidth > 0 && origWidth > maxWidth ? maxWidth : origWidth;
            int targetH = targetW == origWidth
                ? origHeight
                : Math.Max(1, (int)Math.Round(origHeight * (targetW / (double)origWidth)));

            int outLen = checked(targetW * targetH * 4);
            byte[] outBgra = reusableOutput is not null && reusableOutput.Length >= outLen
                ? reusableOutput
                : new byte[outLen];

            try
            {
                using var idat = new MemoryStream(idatBuf, 0, idatLen, writable: false);
                using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
                if (targetW == origWidth && targetH == origHeight)
                {
                    for (int y = 0; y < origHeight; y++)
                    {
                        Span<byte> prev = prevBuf.AsSpan(0, stride);
                        Span<byte> curr = currBuf.AsSpan(0, stride);
                        if (!ReadFilteredRow(zlib, prev, curr, bpp))
                            return false;
                        ConvertRowToBgra(curr, outBgra.AsSpan(y * origWidth * 4, origWidth * 4), origWidth, colorType, bytesPerSample, palette, trns);
                        (prevBuf, currBuf) = (currBuf, prevBuf);
                    }
                    bgra = outBgra;
                    width = origWidth;
                    height = origHeight;
                    return true;
                }

                // Stream-downscale directly during scanline decode so we never allocate a full-res 4K RGBA buffer.
                int rowBgraLen = checked(origWidth * 4);
                rowBgraBuf = ArrayPool<byte>.Shared.Rent(rowBgraLen);
                Span<byte> rowBgra = rowBgraBuf.AsSpan(0, rowBgraLen);
                int nextOutY = 0;
                int nextSrcY = 0;
                for (int y = 0; y < origHeight; y++)
                {
                    Span<byte> prev = prevBuf.AsSpan(0, stride);
                    Span<byte> curr = currBuf.AsSpan(0, stride);
                    if (!ReadFilteredRow(zlib, prev, curr, bpp))
                        return false;
                    if (nextOutY < targetH && y == nextSrcY)
                    {
                        ConvertRowToBgra(curr, rowBgra, origWidth, colorType, bytesPerSample, palette, trns);
                        while (nextOutY < targetH && nextSrcY == y)
                        {
                            Span<byte> dstRow = outBgra.AsSpan(nextOutY * targetW * 4, targetW * 4);
                            for (int x = 0; x < targetW; x++)
                            {
                                int sx = (int)((long)x * origWidth / targetW);
                                int sOff = sx * 4;
                                int dOff = x * 4;
                                dstRow[dOff] = rowBgra[sOff];
                                dstRow[dOff + 1] = rowBgra[sOff + 1];
                                dstRow[dOff + 2] = rowBgra[sOff + 2];
                                dstRow[dOff + 3] = rowBgra[sOff + 3];
                            }
                            nextOutY++;
                            nextSrcY = nextOutY < targetH ? (int)((long)nextOutY * origHeight / targetH) : origHeight;
                        }
                    }
                    (prevBuf, currBuf) = (currBuf, prevBuf);
                }

                bgra = outBgra;
                width = targetW;
                height = targetH;
                return true;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OverflowException)
            {
                return false;
            }
        }
        finally
        {
            if (rowBgraBuf is not null)
                ArrayPool<byte>.Shared.Return(rowBgraBuf);
            if (currBuf is not null)
                ArrayPool<byte>.Shared.Return(currBuf);
            if (prevBuf is not null)
                ArrayPool<byte>.Shared.Return(prevBuf);
            if (idatBuf is not null)
                ArrayPool<byte>.Shared.Return(idatBuf);
        }
    }

    private static bool ReadFilteredRow(Stream stream, Span<byte> prev, Span<byte> curr, int bpp)
    {
        int filter = stream.ReadByte();
        if (filter < 0)
            return false;
        if (!ReadExact(stream, curr))
            return false;

        switch (filter)
        {
            case 0: // None
                return true;
            case 1: // Sub
                for (int i = bpp; i < curr.Length; i++)
                    curr[i] = (byte)(curr[i] + curr[i - bpp]);
                return true;
            case 2: // Up
                for (int i = 0; i < curr.Length; i++)
                    curr[i] = (byte)(curr[i] + prev[i]);
                return true;
            case 3: // Average
                for (int i = 0; i < curr.Length; i++)
                {
                    int left = i >= bpp ? curr[i - bpp] : 0;
                    int up = prev[i];
                    curr[i] = (byte)(curr[i] + ((left + up) >> 1));
                }
                return true;
            case 4: // Paeth
                for (int i = 0; i < curr.Length; i++)
                {
                    int a = i >= bpp ? curr[i - bpp] : 0;
                    int b = prev[i];
                    int c = i >= bpp ? prev[i - bpp] : 0;
                    curr[i] = (byte)(curr[i] + Paeth(a, b, c));
                }
                return true;
            default:
                return false;
        }
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer[offset..]);
            if (n <= 0)
                return false;
            offset += n;
        }
        return true;
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
            return a;
        return pb <= pc ? b : c;
    }

    private static void ConvertRowToBgra(
        ReadOnlySpan<byte> src,
        Span<byte> dst,
        int width,
        int colorType,
        int bps,
        ReadOnlySpan<byte> palette,
        ReadOnlySpan<byte> trns)
    {
        switch (colorType)
        {
            case 6: // RGBA
                for (int x = 0; x < width; x++)
                {
                    int s = x * 4 * bps;
                    int d = x * 4;
                    dst[d] = src[s + 2 * bps];     // B
                    dst[d + 1] = src[s + bps];     // G
                    dst[d + 2] = src[s];           // R
                    dst[d + 3] = src[s + 3 * bps]; // A
                }
                break;
            case 2: // RGB
                for (int x = 0; x < width; x++)
                {
                    int s = x * 3 * bps;
                    int d = x * 4;
                    dst[d] = src[s + 2 * bps]; // B
                    dst[d + 1] = src[s + bps]; // G
                    dst[d + 2] = src[s];       // R
                    dst[d + 3] = 255;          // A
                }
                break;
            case 0: // Grayscale
                for (int x = 0; x < width; x++)
                {
                    byte v = src[x * bps];
                    int d = x * 4;
                    dst[d] = v;
                    dst[d + 1] = v;
                    dst[d + 2] = v;
                    dst[d + 3] = 255;
                }
                break;
            case 4: // Grayscale + Alpha
                for (int x = 0; x < width; x++)
                {
                    int s = x * 2 * bps;
                    byte v = src[s];
                    byte a = src[s + bps];
                    int d = x * 4;
                    dst[d] = v;
                    dst[d + 1] = v;
                    dst[d + 2] = v;
                    dst[d + 3] = a;
                }
                break;
            case 3: // Indexed
                for (int x = 0; x < width; x++)
                {
                    int idx = src[x];
                    int pOff = idx * 3;
                    int d = x * 4;
                    if (!palette.IsEmpty && pOff + 2 < palette.Length)
                    {
                        dst[d] = palette[pOff + 2];     // B
                        dst[d + 1] = palette[pOff + 1]; // G
                        dst[d + 2] = palette[pOff];     // R
                        dst[d + 3] = !trns.IsEmpty && idx < trns.Length ? trns[idx] : (byte)255;
                    }
                    else
                    {
                        dst[d] = 0;
                        dst[d + 1] = 0;
                        dst[d + 2] = 0;
                        dst[d + 3] = 255;
                    }
                }
                break;
        }
    }
}
