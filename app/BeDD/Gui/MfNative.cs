using System.Runtime.InteropServices;

namespace BeDD.Gui;

// Raw Media Foundation interop for NativeAOT. Callers own returned COM references and
// balance successful buffer locks, CoInitializeEx and MFStartup calls on their own.
internal static unsafe partial class MfNative
{
    internal const uint MF_VERSION = 0x00020070u;
    internal const uint MFSTARTUP_FULL = 0;
    internal const uint COINIT_MULTITHREADED = 0;
    internal const uint CLSCTX_INPROC_SERVER = 1;

    internal const int S_OK = 0;
    internal const int S_FALSE = 1;
    internal const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    internal const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    internal const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    internal const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);

    internal const uint MFT_MESSAGE_COMMAND_FLUSH = 0;
    internal const uint MFT_MESSAGE_COMMAND_DRAIN = 1;
    internal const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    internal const uint MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    internal const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    internal const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;
    internal const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;

    // Windows SDK 10.0.26100.0: wmcodecdsp.h, mftransform.h and mfobjects.h.
    internal static readonly Guid CLSID_CMSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    internal static readonly Guid IID_IMFTransform = new("BF94C121-5B05-4E6F-8000-BA598961414D");
    internal static readonly Guid IID_IMFMediaType = new("44AE0FA8-EA31-4109-8D2E-4CAE4997C555");
    internal static readonly Guid IID_IMFAttributes = new("2CD2D921-C447-44A7-A13C-4ADABFC247E3");
    internal static readonly Guid IID_IMFSample = new("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4");
    internal static readonly Guid IID_IMFMediaBuffer = new("045FA593-8799-42B8-BC8D-8968C6453507");
    internal static readonly Guid IID_IMF2DBuffer = new("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB");

    // mfapi.h uses the little-endian FOURCC as Data1 for video subtypes.
    internal static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    internal static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    internal static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    internal static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    internal static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    internal static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    internal static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    internal static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
    internal static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    internal static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("D7388766-18FE-48C6-A177-EE894867C8C4");
    internal static readonly Guid MF_MT_YUV_MATRIX = new("3E23D450-2C75-4D25-A00E-B91670D12327");
    internal static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new("C21B8EE5-B956-4071-8DAF-325EDF5CAB11");
    internal static readonly Guid MF_LOW_LATENCY = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    internal static readonly Guid CODECAPI_AVLowLatencyMode = MF_LOW_LATENCY;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public void* pSample;
        public uint dwStatus;
        public void* pEvents;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFOffset
    {
        public ushort fract;
        public short value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MFVideoArea
    {
        public MFOffset OffsetX;
        public MFOffset OffsetY;
        public SIZE Area;
    }

    [LibraryImport("mfplat.dll")]
    internal static partial int MFStartup(uint version, uint dwFlags);

    [LibraryImport("mfplat.dll")]
    internal static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    internal static partial int MFCreateMediaType(void** ppMFType);

    [LibraryImport("mfplat.dll")]
    internal static partial int MFCreateSample(void** ppIMFSample);

    [LibraryImport("mfplat.dll")]
    internal static partial int MFCreateMemoryBuffer(uint cbMaxLength, void** ppBuffer);

    [LibraryImport("mfplat.dll")]
    internal static partial int MFCreateAttributes(void** ppMFAttributes, uint cInitialSize);

    [LibraryImport("ole32.dll")]
    internal static partial int CoInitializeEx(void* pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    internal static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    internal static partial int CoCreateInstance(Guid* rclsid, void* pUnkOuter, uint dwClsContext, Guid* riid, void** ppv);

    private static void** Vtbl(void* p) => *(void***)p;

    // IUnknown
    internal static int QueryInterface(void* p, Guid iid, void** result) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(p)[0])(p, &iid, result);

    internal static void Release(void* p)
    {
        if (p is null)
            return;
        var release = (delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(p)[2];
        release(p);
    }

    // IMFAttributes (also the base of IMFMediaType and IMFSample)
    internal static int GetUINT32(void* p, Guid key, uint* value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, uint*, int>)Vtbl(p)[7])(p, &key, value);

    internal static int GetUINT64(void* p, Guid key, ulong* value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong*, int>)Vtbl(p)[8])(p, &key, value);

    internal static int GetGUID(void* p, Guid key, Guid* value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)Vtbl(p)[10])(p, &key, value);

    internal static int GetBlob(void* p, Guid key, byte* buffer, uint bufferSize, uint* blobSize) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, byte*, uint, uint*, int>)Vtbl(p)[15])(p, &key, buffer, bufferSize, blobSize);

    internal static int SetUINT32(void* p, Guid key, uint value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, uint, int>)Vtbl(p)[21])(p, &key, value);

    internal static int SetUINT64(void* p, Guid key, ulong value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, ulong, int>)Vtbl(p)[22])(p, &key, value);

    internal static int SetGUID(void* p, Guid key, Guid value) =>
        ((delegate* unmanaged[Stdcall]<void*, Guid*, Guid*, int>)Vtbl(p)[24])(p, &key, &value);

    // IMFTransform (mftransform.h)
    internal static int GetStreamLimits(void* p, uint* inputMin, uint* inputMax, uint* outputMin, uint* outputMax) =>
        ((delegate* unmanaged[Stdcall]<void*, uint*, uint*, uint*, uint*, int>)Vtbl(p)[3])(p, inputMin, inputMax, outputMin, outputMax);

    internal static int GetStreamIDs(void* p, uint inputCount, uint* inputIds, uint outputCount, uint* outputIds) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, uint*, uint, uint*, int>)Vtbl(p)[5])(p, inputCount, inputIds, outputCount, outputIds);

    internal static int GetOutputStreamInfo(void* p, uint streamId, MFT_OUTPUT_STREAM_INFO* info) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, MFT_OUTPUT_STREAM_INFO*, int>)Vtbl(p)[7])(p, streamId, info);

    internal static int GetAttributes(void* p, void** attributes) =>
        ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(p)[8])(p, attributes);

    internal static int GetOutputAvailableType(void* p, uint streamId, uint typeIndex, void** type) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, int>)Vtbl(p)[14])(p, streamId, typeIndex, type);

    internal static int SetInputType(void* p, uint streamId, void* type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(p)[15])(p, streamId, type, flags);

    internal static int SetOutputType(void* p, uint streamId, void* type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(p)[16])(p, streamId, type, flags);

    internal static int GetOutputCurrentType(void* p, uint streamId, void** type) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(p)[18])(p, streamId, type);

    internal static int ProcessMessage(void* p, uint message, nuint param) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, nuint, int>)Vtbl(p)[23])(p, message, param);

    internal static int ProcessInput(void* p, uint streamId, void* sample, uint flags) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void*, uint, int>)Vtbl(p)[24])(p, streamId, sample, flags);

    internal static int ProcessOutput(void* p, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* buffers, uint* status) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)Vtbl(p)[25])(p, flags, count, buffers, status);

    // IMFSample (mfobjects.h): slots 0..32 are inherited from IMFAttributes.
    internal static int SetSampleTime(void* p, long time) =>
        ((delegate* unmanaged[Stdcall]<void*, long, int>)Vtbl(p)[36])(p, time);

    internal static int SetSampleDuration(void* p, long duration) =>
        ((delegate* unmanaged[Stdcall]<void*, long, int>)Vtbl(p)[38])(p, duration);

    internal static int GetBufferByIndex(void* p, uint index, void** buffer) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Vtbl(p)[40])(p, index, buffer);

    internal static int ConvertToContiguousBuffer(void* p, void** buffer) =>
        ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(p)[41])(p, buffer);

    internal static int AddBuffer(void* p, void* buffer) =>
        ((delegate* unmanaged[Stdcall]<void*, void*, int>)Vtbl(p)[42])(p, buffer);

    internal static int GetTotalLength(void* p, uint* length) =>
        ((delegate* unmanaged[Stdcall]<void*, uint*, int>)Vtbl(p)[45])(p, length);

    // IMFMediaBuffer
    internal static int Lock(void* p, byte** data, uint* maxLength, uint* currentLength) =>
        ((delegate* unmanaged[Stdcall]<void*, byte**, uint*, uint*, int>)Vtbl(p)[3])(p, data, maxLength, currentLength);

    internal static int Unlock(void* p) =>
        ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(p)[4])(p);

    internal static int GetCurrentLength(void* p, uint* length) =>
        ((delegate* unmanaged[Stdcall]<void*, uint*, int>)Vtbl(p)[5])(p, length);

    internal static int SetCurrentLength(void* p, uint length) =>
        ((delegate* unmanaged[Stdcall]<void*, uint, int>)Vtbl(p)[6])(p, length);

    internal static int GetMaxLength(void* p, uint* length) =>
        ((delegate* unmanaged[Stdcall]<void*, uint*, int>)Vtbl(p)[7])(p, length);

    // IMF2DBuffer is a separate IUnknown interface. Query it before using these slots.
    internal static int Lock2D(void* p, byte** scanline0, int* pitch) =>
        ((delegate* unmanaged[Stdcall]<void*, byte**, int*, int>)Vtbl(p)[3])(p, scanline0, pitch);

    internal static int Unlock2D(void* p) =>
        ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(p)[4])(p);
}
