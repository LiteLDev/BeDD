using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BeDD.Gui;

public readonly record struct BdfrFrameHeader(
    byte Version,
    byte Format,
    int Width,
    int Height,
    int OrigWidth,
    int OrigHeight,
    ushort Flags);

// Pure NativeAOT-safe Windows Imaging Component (WIC) JPEG/PNG -> top-down 32bpp BGRA decoder
// plus BDFR binary frame header parser. Uses raw COM vtable calls directly against ole32.dll and
// windowscodecs.dll (zero RCW, zero reflection, zero System.Drawing / GDI+ dependency).
public static unsafe partial class WicImageDecoder
{
    public const byte BdfrFormatJpeg = 1;
    public const byte BdfrFormatPng = 2;
    public const int BdfrHeaderSize = 16;

    private const int MaxDimension = 8192;
    private const int MaxEncodedBytes = 64 * 1024 * 1024;
    private const uint COINIT_MULTITHREADED = 0x0;
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    private const uint WICDecodeMetadataCacheOnDemand = 0x0;
    private const int WICBitmapDitherTypeNone = 0;
    private const int WICBitmapPaletteTypeCustom = 0;
    private const int WICBitmapInterpolationModeFant = 3;

    // Windows SDK wincodec.h GUIDs.
    private static readonly Guid ClsidWicImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
    private static readonly Guid IidWicImagingFactory = new("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
    private static readonly Guid GuidPixelFormat32bppBgra = new("6FDDC324-4E03-4BFE-B185-3D77768DC90F");

    // Per-thread cached IWICImagingFactory* so 30-60 FPS decoding has zero CoCreateInstance overhead.
    [ThreadStatic]
    private static nint s_factory;

    public static bool TryParseBdfrFrame(
        ReadOnlySpan<byte> frame,
        out BdfrFrameHeader header,
        out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;

        if (frame.Length <= BdfrHeaderSize)
            return false;

        if (frame[0] != (byte)'B' ||
            frame[1] != (byte)'D' ||
            frame[2] != (byte)'F' ||
            frame[3] != (byte)'R')
        {
            return false;
        }

        byte version = frame[4];
        if (version != 1)
            return false;

        byte format = frame[5];
        if (format is not (BdfrFormatJpeg or BdfrFormatPng))
            return false;

        int width = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(6, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(8, 2));
        if (width <= 0 || height <= 0)
            return false;

        int origWidth = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(10, 2));
        int origHeight = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(12, 2));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(14, 2));

        header = new BdfrFrameHeader(version, format, width, height, origWidth, origHeight, flags);
        payload = frame[BdfrHeaderSize..];
        return true;
    }

    public static bool TryDecodeBgra(
        ReadOnlySpan<byte> encodedBytes,
        byte[]? reuseBuffer,
        out byte[] bgra,
        out int width,
        out int height) =>
        TryDecodeBgra(encodedBytes, reuseBuffer, out bgra, out width, out height, out _, out _, maxWidth: 0);

    public static bool TryDecodeBgra(
        ReadOnlySpan<byte> encodedBytes,
        byte[]? reuseBuffer,
        out byte[] bgra,
        out int width,
        out int height,
        out int origWidth,
        out int origHeight,
        int maxWidth = 0)
    {
        bgra = [];
        width = 0;
        height = 0;
        origWidth = 0;
        origHeight = 0;

        if (!OperatingSystem.IsWindows())
            return false;

        if (encodedBytes.IsEmpty || encodedBytes.Length > MaxEncodedBytes)
            return false;

        void* factory = GetOrCreateFactory();
        if (factory is null)
            return false;

        void* stream = null;
        void* decoder = null;
        void* frame = null;
        void* converter = null;
        void* scaler = null;

        // Pin encodedBytes across the entire lifetime of IWICStream (including its Release in finally).
        fixed (byte* srcPtr = encodedBytes)
        {
            try
            {
                void** factoryVtbl = *(void***)factory;

                // IWICImagingFactory::CreateStream (slot 14)
                var createStream = (delegate* unmanaged[Stdcall]<void*, void**, int>)factoryVtbl[14];
                if (createStream(factory, &stream) < 0 || stream is null)
                    return false;

                // IWICStream::InitializeFromMemory (slot 16: IUnknown 0..2, ISequentialStream 3..4, IStream 5..13, IWICStream 14..16)
                void** streamVtbl = *(void***)stream;
                var initFromMemory = (delegate* unmanaged[Stdcall]<void*, byte*, uint, int>)streamVtbl[16];
                if (initFromMemory(stream, srcPtr, (uint)encodedBytes.Length) < 0)
                    return false;

                // IWICImagingFactory::CreateDecoderFromStream (slot 4)
                var createDecoderFromStream = (delegate* unmanaged[Stdcall]<void*, void*, Guid*, uint, void**, int>)factoryVtbl[4];
                if (createDecoderFromStream(factory, stream, null, WICDecodeMetadataCacheOnDemand, &decoder) < 0 || decoder is null)
                    return false;

                // IWICBitmapDecoder::GetFrame (slot 13)
                void** decoderVtbl = *(void***)decoder;
                var getFrame = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)decoderVtbl[13];
                if (getFrame(decoder, 0u, &frame) < 0 || frame is null)
                    return false;

                // IWICBitmapSource::GetSize (slot 3)
                void** frameVtbl = *(void***)frame;
                var getSize = (delegate* unmanaged[Stdcall]<void*, uint*, uint*, int>)frameVtbl[3];
                uint srcW = 0, srcH = 0;
                if (getSize(frame, &srcW, &srcH) < 0 || srcW == 0 || srcH == 0 || srcW > MaxDimension || srcH > MaxDimension)
                    return false;

                bool needScale = maxWidth > 0 && srcW > (uint)maxWidth;
                uint dstW = needScale ? (uint)maxWidth : srcW;
                uint dstH = needScale
                    ? (uint)Math.Max(1, (int)Math.Round((double)srcH * maxWidth / srcW))
                    : srcH;

                long requiredLong = (long)dstW * dstH * 4L;
                if (requiredLong <= 0 || requiredLong > int.MaxValue)
                    return false;
                int requiredBytes = (int)requiredLong;
                uint stride = dstW * 4u;

                // IWICBitmapSource::GetPixelFormat (slot 4)
                Guid srcFormat = default;
                var getPixelFormat = (delegate* unmanaged[Stdcall]<void*, Guid*, int>)frameVtbl[4];
                bool alreadyBgra = getPixelFormat(frame, &srcFormat) >= 0 && srcFormat == GuidPixelFormat32bppBgra;

                void* pixelSource = frame;
                if (!alreadyBgra)
                {
                    // IWICImagingFactory::CreateFormatConverter (slot 10)
                    var createConverter = (delegate* unmanaged[Stdcall]<void*, void**, int>)factoryVtbl[10];
                    if (createConverter(factory, &converter) < 0 || converter is null)
                        return false;

                    // IWICFormatConverter::Initialize (slot 8: IUnknown 0..2, IWICBitmapSource 3..7, Initialize 8)
                    void** converterVtbl = *(void***)converter;
                    var initConverter = (delegate* unmanaged[Stdcall]<void*, void*, Guid*, int, void*, double, int, int>)converterVtbl[8];
                    Guid dstFormat = GuidPixelFormat32bppBgra;
                    if (initConverter(converter, frame, &dstFormat, WICBitmapDitherTypeNone, null, 0.0, WICBitmapPaletteTypeCustom) < 0)
                        return false;

                    pixelSource = converter;
                }

                if (needScale)
                {
                    // IWICImagingFactory::CreateBitmapScaler (slot 11)
                    var createScaler = (delegate* unmanaged[Stdcall]<void*, void**, int>)factoryVtbl[11];
                    if (createScaler(factory, &scaler) < 0 || scaler is null)
                        return false;

                    // IWICBitmapScaler::Initialize (slot 8: IUnknown 0..2, IWICBitmapSource 3..7, Initialize 8)
                    void** scalerVtbl = *(void***)scaler;
                    var initScaler = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, int, int>)scalerVtbl[8];
                    if (initScaler(scaler, pixelSource, dstW, dstH, WICBitmapInterpolationModeFant) < 0)
                        return false;

                    pixelSource = scaler;
                }

                byte[] dst = reuseBuffer is not null && reuseBuffer.Length >= requiredBytes
                    ? reuseBuffer
                    : new byte[requiredBytes];

                // IWICBitmapSource::CopyPixels (slot 7)
                void** sourceVtbl = *(void***)pixelSource;
                var copyPixels = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, byte*, int>)sourceVtbl[7];
                fixed (byte* dstPtr = dst)
                {
                    if (copyPixels(pixelSource, null, stride, (uint)requiredBytes, dstPtr) < 0)
                        return false;
                }

                bgra = dst;
                width = (int)dstW;
                height = (int)dstH;
                origWidth = (int)srcW;
                origHeight = (int)srcH;
                return true;
            }
            finally
            {
                ReleaseCom(scaler);
                ReleaseCom(converter);
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(stream);
            }
        }
    }

    private static void* GetOrCreateFactory()
    {
        nint cached = s_factory;
        if (cached != 0)
            return (void*)cached;

        int hrInit = CoInitializeEx(null, COINIT_MULTITHREADED);
        if (hrInit < 0 && hrInit != RPC_E_CHANGED_MODE)
            return null;

        Guid clsid = ClsidWicImagingFactory;
        Guid iid = IidWicImagingFactory;
        void* factory = null;
        int hr = CoCreateInstance(&clsid, null, CLSCTX_INPROC_SERVER, &iid, &factory);
        if (hr < 0 || factory is null)
        {
            // Never uninitialize COM when the thread was already initialized in STA (RPC_E_CHANGED_MODE).
            if (hrInit >= 0)
                CoUninitialize();
            return null;
        }

        s_factory = (nint)factory;
        return factory;
    }

    private static void ReleaseCom(void* unk)
    {
        if (unk is null)
            return;
        void** vtbl = *(void***)unk;
        var release = (delegate* unmanaged[Stdcall]<void*, uint>)vtbl[2];
        release(unk);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(void* pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* rclsid, void* pUnkOuter, uint dwClsContext, Guid* riid, void** ppv);
}
