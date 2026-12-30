using System.Runtime.InteropServices;
using static BeDD.Gui.MfNative;

namespace BeDD.Gui;

// Create, decode and dispose on the same thread. Each instance owns its COM and MF startup calls.
internal sealed unsafe class MfH264Decoder : IDisposable
{
    private static readonly Guid MFSampleExtension_CleanPoint = new("9CDF01D8-A0F0-43BA-B077-EAA06CBD728A");
    private static readonly Guid MF_MT_GEOMETRIC_APERTURE = new("66758743-7E5F-400D-980A-AA8596C85696");
    private const uint MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001;
    private const uint MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE = 0x300;

    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly long _duration;
    private bool _uninitializeCom;
    private bool _shutdownMf;
    private void* _transform;
    private MFT_OUTPUT_STREAM_INFO _outputInfo;
    private int _codedWidth, _codedHeight, _stride;
    private int _left, _top, _width, _height;
    private bool _bt709, _fullRange;

    public MfH264Decoder(int width = 0, int height = 0, int frameRate = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        ArgumentOutOfRangeException.ThrowIfNegative(frameRate);
        if ((width == 0) != (height == 0))
            throw new ArgumentException("Specify both H.264 dimensions or leave both unspecified.");
        _duration = frameRate > 0 ? TimeSpan.TicksPerSecond / frameRate : 0;

        try
        {
            int hr = CoInitializeEx(null, COINIT_MULTITHREADED);
            if (hr != RPC_E_CHANGED_MODE)
            {
                Check(hr, "CoInitializeEx");
                _uninitializeCom = true; // Both S_OK and S_FALSE need a matching CoUninitialize.
            }
            Check(MFStartup(MF_VERSION, MFSTARTUP_FULL), "MFStartup (check Windows Media Foundation availability)");
            _shutdownMf = true;

            Guid clsid = CLSID_CMSH264DecoderMFT, iid = IID_IMFTransform;
            void* transform = null;
            Check(CoCreateInstance(&clsid, null, CLSCTX_INPROC_SERVER, &iid, &transform),
                "CoCreateInstance(CMSH264DecoderMFT); check that the Windows H.264 decoder is installed");
            _transform = transform;
            ConfigureInput(width, height, frameRate);
            NegotiateOutput();
            Check(ProcessMessage(_transform, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "BEGIN_STREAMING");
            Check(ProcessMessage(_transform, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "START_OF_STREAM");
        }
        catch (Exception ex)
        {
            Dispose();
            if (ex is DllNotFoundException or EntryPointNotFoundException)
                throw new PlatformNotSupportedException(
                    "Windows Media Foundation is unavailable. Install Media Features (Media Feature Pack on Windows N).", ex);
            throw;
        }
    }

    private void ConfigureInput(int width, int height, int frameRate)
    {
        void* attributes = null;
        void* type = null;
        try
        {
            // MF_LOW_LATENCY and CODECAPI_AVLowLatencyMode share the same key.
            if (GetAttributes(_transform, &attributes) >= 0 && attributes != null)
                _ = SetUINT32(attributes, MF_LOW_LATENCY, 1);

            Check(MFCreateMediaType(&type), "MFCreateMediaType");
            Check(SetGUID(type, MF_MT_MAJOR_TYPE, MFMediaType_Video), "set video major type");
            Check(SetGUID(type, MF_MT_SUBTYPE, MFVideoFormat_H264), "set H.264 subtype");
            if (width > 0)
                Check(SetUINT64(type, MF_MT_FRAME_SIZE, ((ulong)width << 32) | (uint)height), "set frame size");
            if (frameRate > 0)
                Check(SetUINT64(type, MF_MT_FRAME_RATE, ((ulong)frameRate << 32) | 1UL), "set frame rate");
            Check(SetInputType(_transform, 0, type, 0), "SetInputType(H.264)");
        }
        finally
        {
            Release(type);
            Release(attributes);
        }
    }

    private void NegotiateOutput()
    {
        for (uint index = 0; ; index++)
        {
            void* type = null;
            void* current = null;
            try
            {
                Check(GetOutputAvailableType(_transform, 0, index, &type), "find NV12 output type");
                Guid subtype;
                Check(GetGUID(type, MF_MT_SUBTYPE, &subtype), "read output subtype");
                if (subtype != MFVideoFormat_NV12)
                    continue;

                Check(SetOutputType(_transform, 0, type, 0), "SetOutputType(NV12)");
                Check(GetOutputCurrentType(_transform, 0, &current), "GetOutputCurrentType");
                ReadLayout(current);
                MFT_OUTPUT_STREAM_INFO info;
                Check(GetOutputStreamInfo(_transform, 0, &info), "GetOutputStreamInfo");
                _outputInfo = info;
                return;
            }
            finally
            {
                Release(current);
                Release(type);
            }
        }
    }

    private void ReadLayout(void* type)
    {
        ulong size;
        Check(GetUINT64(type, MF_MT_FRAME_SIZE, &size), "read NV12 dimensions");
        _codedWidth = (int)(size >> 32);
        _codedHeight = (int)(uint)size;
        if (_codedWidth <= 0 || _codedHeight <= 0 || (long)_codedWidth * _codedHeight > Array.MaxLength / 4)
            throw new InvalidDataException($"Invalid NV12 dimensions: {_codedWidth}x{_codedHeight}.");

        _left = _top = 0;
        _width = _codedWidth;
        _height = _codedHeight;
        if (!TryReadAperture(type, MF_MT_MINIMUM_DISPLAY_APERTURE))
            TryReadAperture(type, MF_MT_GEOMETRIC_APERTURE);

        uint value;
        _stride = GetUINT32(type, MF_MT_DEFAULT_STRIDE, &value) >= 0 ? unchecked((int)value) : 0;
        if (_stride == 0)
            _stride = (_codedWidth + 1) & ~1;
        if (Math.Abs((long)_stride) < _codedWidth || _stride == int.MinValue)
            throw new InvalidDataException($"Invalid NV12 stride: {_stride}.");

        // MFVideoTransferMatrix: 1 = BT.709, 2 = BT.601. Assume limited range if unspecified.
        _bt709 = GetUINT32(type, MF_MT_YUV_MATRIX, &value) >= 0 && value is 1 or 2
            ? value == 1 : _height >= 720 || _width >= 1280;
        _fullRange = GetUINT32(type, MF_MT_VIDEO_NOMINAL_RANGE, &value) >= 0 && value == 1;
    }

    private bool TryReadAperture(void* type, Guid key)
    {
        MFVideoArea area;
        uint length;
        if (GetBlob(type, key, (byte*)&area, (uint)sizeof(MFVideoArea), &length) < 0 || length != sizeof(MFVideoArea))
            return false;
        int x = area.OffsetX.value, y = area.OffsetY.value;
        int w = area.Area.cx, h = area.Area.cy;
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || w > _codedWidth - x || h > _codedHeight - y)
            return false;
        (_left, _top, _width, _height) = (x, y, w, h);
        return true;
    }

    public void DecodeAccessUnit(ReadOnlySpan<byte> annexBData, long ptsUs, bool isKeyFrame,
        Action<byte[], int, int> onFrame)
    {
        EnsureActive();
        ArgumentNullException.ThrowIfNull(onFrame);
        if (annexBData.IsEmpty)
            return;

        void* sample = CreateSample((uint)annexBData.Length, annexBData);
        try
        {
            Check(SetSampleTime(sample, checked(ptsUs * 10L)), "SetSampleTime");
            if (_duration > 0)
                Check(SetSampleDuration(sample, _duration), "SetSampleDuration");
            if (isKeyFrame)
                Check(SetUINT32(sample, MFSampleExtension_CleanPoint, 1), "mark key frame");
            int hr = ProcessInput(_transform, 0, sample, 0);
            if (hr == MF_E_NOTACCEPTING)
            {
                Drain(onFrame);
                hr = ProcessInput(_transform, 0, sample, 0);
            }
            Check(hr, "ProcessInput");
        }
        finally
        {
            Release(sample);
        }
        Drain(onFrame);
    }

    private static void* CreateSample(uint capacity, ReadOnlySpan<byte> input = default)
    {
        void* sample = null;
        void* buffer = null;
        try
        {
            Check(MFCreateSample(&sample), "MFCreateSample");
            Check(MFCreateMemoryBuffer(capacity, &buffer), "MFCreateMemoryBuffer");
            if (!input.IsEmpty)
            {
                byte* data;
                uint max;
                Check(Lock(buffer, &data, &max, null), "lock H.264 buffer");
                try
                {
                    input.CopyTo(new Span<byte>(data, checked((int)max)));
                }
                finally
                {
                    Unlock(buffer);
                }
                Check(SetCurrentLength(buffer, (uint)input.Length), "set H.264 length");
            }
            Check(AddBuffer(sample, buffer), "AddBuffer");
            return sample;
        }
        catch
        {
            Release(sample);
            throw;
        }
        finally
        {
            Release(buffer);
        }
    }

    private void Drain(Action<byte[], int, int> onFrame)
    {
        while (true)
        {
            void* supplied = null;
            MFT_OUTPUT_DATA_BUFFER output = default;
            byte[] frame;
            try
            {
                if ((_outputInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
                {
                    uint size = _outputInfo.cbSize;
                    if (size == 0)
                        size = checked((uint)Math.Abs(_stride) * (uint)(_codedHeight + (_codedHeight + 1) / 2));
                    supplied = CreateSample(size);
                    output.pSample = supplied;
                }

                uint status;
                int hr = ProcessOutput(_transform, 0, 1, &output, &status);
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
                    return;
                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    NegotiateOutput();
                    continue;
                }
                Check(hr, "ProcessOutput");
                if ((output.dwStatus & MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE) == MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE)
                    continue;
                if (output.pSample == null)
                    throw new InvalidDataException("The H.264 decoder returned no NV12 sample.");
                frame = ConvertSample(output.pSample);
            }
            finally
            {
                Release(output.pEvents);
                if (output.pSample != supplied)
                    Release(output.pSample);
                Release(supplied);
            }

            onFrame(frame, _width, _height);
            EnsureActive();
        }
    }

    private byte[] ConvertSample(void* sample)
    {
        void* buffer = null;
        try
        {
            Check(ConvertToContiguousBuffer(sample, &buffer), "get contiguous NV12 buffer");
            byte* data;
            uint length;
            Check(Lock(buffer, &data, null, &length), "lock NV12 buffer");
            try
            {
                ReadOnlySpan<byte> nv12 = new(data, checked((int)length));
                int pitch = Math.Abs(_stride);
                int rows = _codedHeight + (_codedHeight + 1) / 2;
                // A 2D buffer exposed through IMFMediaBuffer::Lock may be tightly packed.
                int packed = (_codedWidth + 1) & ~1;
                if (length == (long)packed * rows)
                    pitch = packed;
                int uvOffset = checked(pitch * _codedHeight);
                if (_stride < 0)
                {
                    // Lock returns the allocation base. Reverse the two bottom-up planes independently.
                    if ((long)pitch * rows > length)
                        throw new InvalidDataException("Truncated bottom-up NV12 frame.");
                    byte[] topDown = new byte[pitch * rows];
                    for (int row = 0; row < rows; row++)
                    {
                        int source = row < _codedHeight ? _codedHeight - 1 - row : rows - 1 - (row - _codedHeight);
                        nv12.Slice(source * pitch, pitch).CopyTo(topDown.AsSpan(row * pitch));
                    }
                    nv12 = topDown;
                }

                byte[] bgra = new byte[checked(_width * _height * 4)];
                Nv12Converter.ConvertToBgra(nv12, _width, _height, pitch, pitch, uvOffset, bgra,
                    _left, _top, _bt709, _fullRange);
                return bgra;
            }
            finally
            {
                Unlock(buffer);
            }
        }
        finally
        {
            Release(buffer);
        }
    }

    public void Flush()
    {
        EnsureActive();
        Check(ProcessMessage(_transform, MFT_MESSAGE_COMMAND_FLUSH, 0), "FLUSH");
        Check(ProcessMessage(_transform, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "START_OF_STREAM");
    }

    private static void Check(int hr, string operation)
    {
        if (hr < 0)
            throw new COMException($"Media Foundation H.264: {operation} failed (HRESULT 0x{hr:X8}).", hr);
    }

    private void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_transform == null, this);
        EnsureThread();
    }

    private void EnsureThread()
    {
        if (Environment.CurrentManagedThreadId != _threadId)
            throw new InvalidOperationException("Use and dispose the H.264 decoder on its creating thread.");
    }

    public void Dispose()
    {
        EnsureThread();
        if (_transform != null)
        {
            ProcessMessage(_transform, MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            ProcessMessage(_transform, MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            Release(_transform);
            _transform = null;
        }
        if (_shutdownMf)
        {
            MFShutdown();
            _shutdownMf = false;
        }
        if (_uninitializeCom)
        {
            CoUninitialize();
            _uninitializeCom = false;
        }
    }
}
