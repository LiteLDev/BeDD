using System.Runtime.InteropServices;

namespace BeDD.Core;

// What a screenshot request asks of the picture: the crop (client pixels, or fractions when
// Fractions), the largest width (0 = full size), PNG or JPEG and the JPEG quality. The same
// defaults as the Windows mod's screenshot op (Screenshot.cpp): JPEG, quality 80, at most 960 px.
internal sealed record ImageRequest
{
    public bool RequiresTransform { get; init; }
    public bool Png { get; init; }
    public int Quality { get; init; } = 80;
    public int MaxWidth { get; init; } = 960;
    public bool HasRegion { get; init; }
    public bool Fractions { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double W { get; init; }
    public double H { get; init; }
}

internal sealed record TranscodedImage(byte[] Bytes, string Format, int Width, int Height, int OrigWidth, int OrigHeight, int CropX, int CropY, int CropW, int CropH);

// Decodes an image (PNG, JPEG, anything WIC reads), crops, scales down and encodes it again with
// WIC, through raw COM vtables (NativeAOT, no marshalling). Returns null when WIC cannot read the
// bytes; throws ArgumentException for a region outside the picture.
internal static unsafe partial class WicTranscoder
{
    private const uint COINIT_MULTITHREADED = 0;
    private const uint CLSCTX_INPROC_SERVER = 1;
    private const uint WICDecodeMetadataCacheOnDemand = 0;
    private const uint WICBitmapEncoderNoCache = 2;
    private const uint WICBitmapInterpolationModeFant = 3;
    private const ushort VT_R4 = 4;

    // Windows SDK wincodec.h.
    private static readonly Guid CLSID_WICImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
    private static readonly Guid IID_IWICImagingFactory = new("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
    private static readonly Guid GUID_ContainerFormatPng = new("1B7CFAF4-713F-473C-BBCD-6137425FAEAF");
    private static readonly Guid GUID_ContainerFormatJpeg = new("19E4A5AA-5662-4FC5-A0C0-1758028E1057");
    private static readonly Guid GUID_WICPixelFormat24bppBGR = new("6FDDC324-4E03-4BFE-B185-3D77768DC90C");

    [StructLayout(LayoutKind.Sequential)]
    private struct WICRect
    {
        public int X, Y, Width, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPBAG2
    {
        public uint dwType;
        public ushort vt;
        public ushort cfType;
        public uint dwHint;
        public char* pstrName;
        public Guid clsid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public float fltVal;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(void* pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* rclsid, void* pUnkOuter, uint dwClsContext, Guid* riid, void** ppv);

    [LibraryImport("ole32.dll")]
    private static partial int CreateStreamOnHGlobal(nint hGlobal, int fDeleteOnRelease, void** ppstm);

    private static void** Vtbl(void* p) => *(void***)p;

    private static void Release(void* p)
    {
        if (p is not null)
            ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(p)[2])(p);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
            throw new COMException(what, hr);
    }

    public static TranscodedImage? Transcode(byte[] input, ImageRequest req)
    {
        if (input.Length == 0)
            return null;
        int co = -1;
        try
        {
            co = CoInitializeEx(null, COINIT_MULTITHREADED);
            return TranscodeCore(input, req);
        }
        catch (Exception e) when (e is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            // RPC_E_CHANGED_MODE: the thread already runs COM in another apartment, which WIC accepts.
            if (co >= 0)
                CoUninitialize();
        }
    }

    private static TranscodedImage TranscodeCore(byte[] input, ImageRequest req)
    {
        void* factory = null, inStream = null, decoder = null, frame = null, clipper = null, scaler = null,
            converter = null, outStream = null, encoder = null, frameEncode = null, props = null;
        try
        {
            Guid clsid = CLSID_WICImagingFactory, iid = IID_IWICImagingFactory;
            Check(CoCreateInstance(&clsid, null, CLSCTX_INPROC_SERVER, &iid, &factory), "CoCreateInstance(WICImagingFactory)");
            fixed (byte* data = input)
            {
                // IWICImagingFactory::CreateStream (14), IWICStream::InitializeFromMemory (16).
                Check(((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(factory)[14])(factory, &inStream), "CreateStream");
                Check(((delegate* unmanaged[Stdcall]<void*, byte*, uint, int>)Vtbl(inStream)[16])(inStream, data, (uint)input.Length), "InitializeFromMemory");
                // CreateDecoderFromStream (4), IWICBitmapDecoder::GetFrame (13).
                Check(((delegate* unmanaged[Stdcall]<void*, void*, Guid*, uint, void**, int>)Vtbl(factory)[4])(
                    factory, inStream, null, WICDecodeMetadataCacheOnDemand, &decoder), "CreateDecoderFromStream");
                Check(((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(decoder)[13])(decoder, 0, &frame), "GetFrame");

                uint w, h;
                Check(((delegate* unmanaged[Stdcall]<void*, uint*, uint*, int>)Vtbl(frame)[3])(frame, &w, &h), "GetSize");
                WICRect crop = Crop(req, (int)w, (int)h);
                void* source = frame;
                if (crop.X != 0 || crop.Y != 0 || crop.Width != (int)w || crop.Height != (int)h)
                {
                    // CreateBitmapClipper (12), IWICBitmapClipper::Initialize (8).
                    Check(((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(factory)[12])(factory, &clipper), "CreateBitmapClipper");
                    Check(((delegate* unmanaged[Stdcall]<void*, void*, WICRect*, int>)Vtbl(clipper)[8])(clipper, source, &crop), "Clipper.Initialize");
                    source = clipper;
                }
                int outW = crop.Width, outH = crop.Height;
                if (req.MaxWidth > 0 && outW > req.MaxWidth)
                {
                    outW = req.MaxWidth;
                    outH = Math.Max(1, (int)Math.Round((double)crop.Height * req.MaxWidth / crop.Width, MidpointRounding.AwayFromZero));
                    // CreateBitmapScaler (11), IWICBitmapScaler::Initialize (8).
                    Check(((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(factory)[11])(factory, &scaler), "CreateBitmapScaler");
                    Check(((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, int>)Vtbl(scaler)[8])(
                        scaler, source, (uint)outW, (uint)outH, WICBitmapInterpolationModeFant), "Scaler.Initialize");
                    source = scaler;
                }
                // CreateFormatConverter (10), IWICFormatConverter::Initialize (8): 24-bit BGR, as the mod encodes.
                Check(((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(factory)[10])(factory, &converter), "CreateFormatConverter");
                Guid bgr = GUID_WICPixelFormat24bppBGR;
                Check(((delegate* unmanaged[Stdcall]<void*, void*, Guid*, uint, void*, double, uint, int>)Vtbl(converter)[8])(
                    converter, source, &bgr, 0, null, 0.0, 0), "Converter.Initialize");

                Check(CreateStreamOnHGlobal(0, 1, &outStream), "CreateStreamOnHGlobal");
                Guid container = req.Png ? GUID_ContainerFormatPng : GUID_ContainerFormatJpeg;
                // CreateEncoder (8), IWICBitmapEncoder::Initialize (3), CreateNewFrame (10).
                Check(((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, void**, int>)Vtbl(factory)[8])(factory, &container, null, &encoder), "CreateEncoder");
                Check(((delegate* unmanaged[Stdcall]<void*, void*, uint, int>)Vtbl(encoder)[3])(encoder, outStream, WICBitmapEncoderNoCache), "Encoder.Initialize");
                Check(((delegate* unmanaged[Stdcall]<void*, void**, void**, int>)Vtbl(encoder)[10])(encoder, &frameEncode, &props), "CreateNewFrame");
                if (!req.Png && props is not null)
                {
                    fixed (char* name = "ImageQuality")
                    {
                        var bag = new PROPBAG2 { pstrName = name };
                        var value = new VARIANT { vt = VT_R4, fltVal = Math.Clamp(req.Quality, 1, 100) / 100f };
                        // IPropertyBag2::Write (4).
                        Check(((delegate* unmanaged[Stdcall]<void*, uint, PROPBAG2*, VARIANT*, int>)Vtbl(props)[4])(props, 1, &bag, &value), "ImageQuality");
                    }
                }
                // IWICBitmapFrameEncode: Initialize (3), SetSize (4), SetPixelFormat (6), WriteSource (11), Commit (12).
                Check(((delegate* unmanaged[Stdcall]<void*, void*, int>)Vtbl(frameEncode)[3])(frameEncode, props), "Frame.Initialize");
                Check(((delegate* unmanaged[Stdcall]<void*, uint, uint, int>)Vtbl(frameEncode)[4])(frameEncode, (uint)outW, (uint)outH), "Frame.SetSize");
                Guid pixel = GUID_WICPixelFormat24bppBGR;
                Check(((delegate* unmanaged[Stdcall]<void*, Guid*, int>)Vtbl(frameEncode)[6])(frameEncode, &pixel), "Frame.SetPixelFormat");
                Check(((delegate* unmanaged[Stdcall]<void*, void*, WICRect*, int>)Vtbl(frameEncode)[11])(frameEncode, converter, null), "Frame.WriteSource");
                Check(((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(frameEncode)[12])(frameEncode), "Frame.Commit");
                // IWICBitmapEncoder::Commit (11).
                Check(((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(encoder)[11])(encoder), "Encoder.Commit");

                byte[] bytes = ReadAll(outStream);
                return new TranscodedImage(bytes, req.Png ? "png" : "jpeg", outW, outH, (int)w, (int)h, crop.X, crop.Y, crop.Width, crop.Height);
            }
        }
        finally
        {
            Release(props);
            Release(frameEncode);
            Release(encoder);
            Release(outStream);
            Release(converter);
            Release(scaler);
            Release(clipper);
            Release(frame);
            Release(decoder);
            Release(inStream);
            Release(factory);
        }
    }

    private static WICRect Crop(ImageRequest req, int w, int h)
    {
        if (!req.HasRegion)
            return new WICRect { Width = w, Height = h };
        if (req.Fractions)
        {
            static int Round(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
            int x = Math.Min(w - 1, Round(req.X * w)), y = Math.Min(h - 1, Round(req.Y * h));
            int right = Math.Clamp(Round((req.X + req.W) * w), x + 1, w);
            int bottom = Math.Clamp(Round((req.Y + req.H) * h), y + 1, h);
            return new WICRect { X = x, Y = y, Width = right - x, Height = bottom - y };
        }
        if (req.X < 0 || req.Y < 0 || req.W <= 0 || req.H <= 0 || req.X + req.W > w || req.Y + req.H > h)
            throw new ArgumentException($"region {req.W}x{req.H} at {req.X},{req.Y} is outside the {w}x{h} picture");
        return new WICRect { X = (int)req.X, Y = (int)req.Y, Width = (int)req.W, Height = (int)req.H };
    }

    // IStream: Seek (5), Read (3).
    private static byte[] ReadAll(void* stream)
    {
        ulong end;
        Check(((delegate* unmanaged[Stdcall]<void*, long, uint, ulong*, int>)Vtbl(stream)[5])(stream, 0, 2, &end), "Seek(end)");
        ulong start;
        Check(((delegate* unmanaged[Stdcall]<void*, long, uint, ulong*, int>)Vtbl(stream)[5])(stream, 0, 0, &start), "Seek(begin)");
        var bytes = new byte[checked((int)end)];
        int got = 0;
        fixed (byte* p = bytes)
        {
            while (got < bytes.Length)
            {
                uint read;
                Check(((delegate* unmanaged[Stdcall]<void*, byte*, uint, uint*, int>)Vtbl(stream)[3])(stream, p + got, (uint)(bytes.Length - got), &read), "Read");
                if (read == 0)
                    throw new COMException("Incomplete encoded image");
                got += (int)read;
            }
        }
        return bytes.Length > 0 ? bytes : throw new COMException("Empty encoded image");
    }
}
