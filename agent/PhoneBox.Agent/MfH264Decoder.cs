#if WINDOWS
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

namespace PhoneBox.Agent;

/// <summary>
/// In-process Windows Media Foundation H.264 decoder (<c>CLSID_CMSH264DecoderMFT</c>) with D3D11VA hardware
/// acceleration (Intel UHD / NVIDIA Quadro) and automatic software fallback. Decodes Annex-B H.264 NAL units from
/// the Android native camera directly into tightly packed NV12 frames with zero <c>ffmpeg.exe</c> subprocess or
/// inter-process pipe overhead, plus fast unsafe NV12 rotation/mirror/cover-crop.
/// </summary>
internal sealed unsafe class MfH264Decoder : IDisposable
{
    // CLSID_CMSH264DecoderMFT = {62CE7E72-4C71-4D20-B15D-452831A87D9D}
    private static readonly Guid ClsidH264DecoderMft = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
    // MF_MT_MINIMUM_DISPLAY_APERTURE = {D7388766-18FE-48C6-A177-EE894867C8C4}
    private static readonly Guid MfMtMinimumDisplayAperture = new("D7388766-18FE-48C6-A177-EE894867C8C4");
    // CODECAPI_AVLowLatencyMode = {9C27891A-ED7A-40E1-88E8-B22727A024EE}
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");
    private const uint MfVersion = 0x00020070;

    private readonly Lock _gate = new();
    private readonly bool _enableHardwareAcceleration;
    private bool _mfStarted;
    private bool _disposed;
    private ID3D11Device? _d3dDevice;
    private IMFDXGIDeviceManager? _dxgiManager;
    private IMFTransform? _mft;
    private IMFSample? _outSample;
    private IMFMediaBuffer? _outBuffer;
    private uint _outBufferSize;
    private byte[]? _codecConfig; // cached SPS/PPS Annex-B
    private bool _sentKeyFrame;
    private int _configuredW;
    private int _configuredH;

    public int CodedWidth { get; private set; }
    public int CodedHeight { get; private set; }
    public int DisplayWidth { get; private set; }
    public int DisplayHeight { get; private set; }
    public int DefaultStride { get; private set; }
    public bool HardwareAccelerated { get; private set; }
    public string DiagnosticInfo { get; private set; } = "";

    /// <summary>
    /// Creates a Media Foundation H.264 decoder. Defaults to CPU software decoding so the process never loads
    /// ~130 MB of vendor D3D11/DXVA GPU driver DLLs (igc64/igd11dxva64) into the resident tray agent.
    /// </summary>
    public MfH264Decoder(bool enableHardwareAcceleration = false)
    {
        _enableHardwareAcceleration = enableHardwareAcceleration;
        PInvoke.MFStartup(MfVersion, 0).ThrowOnFailure();
        _mfStarted = true;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _codecConfig = null;
            _sentKeyFrame = false;
            ReleaseMftLocked();
        }
    }

    /// <summary>
    /// Feeds one Annex-B H.264 access unit (or SPS/PPS config packet). If a decoded NV12 frame is ready, invokes
    /// <paramref name="onDecodedNv12"/> with raw NV12 pointer, stride, and visible dimensions.
    /// </summary>
    public bool Decode(ReadOnlySpan<byte> annexB, int width, int height, int fps, bool isConfig, bool isKeyFrame, long timestampUs,
        Action<nint, int, int, int, int> onDecodedNv12)
    {
        lock (_gate)
        {
            if (_disposed || annexB.IsEmpty) return false;
            if (isConfig)
            {
                _codecConfig = annexB.ToArray();
                if (_mft is null || (width > 0 && height > 0 && (width != _configuredW || height != _configuredH)))
                    InitMftLocked(width > 0 ? width : 1280, height > 0 ? height : 720, fps > 0 ? fps : 30);
                // Some Android encoders send SPS+PPS alone; feed it and also prepend to first IDR.
                FeedSampleLocked(annexB, timestampUs);
                return DrainOutputsLocked(onDecodedNv12);
            }

            if (_mft is null || (width > 0 && height > 0 && (width != _configuredW || height != _configuredH)))
            {
                InitMftLocked(width > 0 ? width : 1280, height > 0 ? height : 720, fps > 0 ? fps : 30);
                _sentKeyFrame = false;
            }

            if (!_sentKeyFrame && !isKeyFrame)
            {
                // Drop leading P-frames until an IDR arrives so the decoder never emits green corruption.
                return false;
            }

            if (isKeyFrame && _codecConfig is { Length: > 0 } cfg && !StartsWithSps(annexB))
            {
                var combined = new byte[cfg.Length + annexB.Length];
                Buffer.BlockCopy(cfg, 0, combined, 0, cfg.Length);
                annexB.CopyTo(combined.AsSpan(cfg.Length));
                FeedSampleLocked(combined, timestampUs);
            }
            else
            {
                FeedSampleLocked(annexB, timestampUs);
            }

            if (isKeyFrame) _sentKeyFrame = true;
            return DrainOutputsLocked(onDecodedNv12);
        }
    }

    private static bool StartsWithSps(ReadOnlySpan<byte> data)
    {
        if (data.Length < 5) return false;
        if (data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) return (data[4] & 0x1F) == 7;
        if (data[0] == 0 && data[1] == 0 && data[2] == 1) return (data[3] & 0x1F) == 7;
        return false;
    }

    private void InitMftLocked(int width, int height, int fps)
    {
        ReleaseMftLocked();
        _configuredW = width;
        _configuredH = height;
        CodedWidth = width;
        CodedHeight = height;
        DisplayWidth = width;
        DisplayHeight = height;
        DefaultStride = width;

        var type = Type.GetTypeFromCLSID(ClsidH264DecoderMft, throwOnError: true)!;
        _mft = (IMFTransform)Activator.CreateInstance(type)!;

        // Only attach D3D11VA hardware decode when explicitly opted in; CPU Media Foundation MFT keeps RAM tiny.
        HardwareAccelerated = _enableHardwareAcceleration && TryAttachD3D11Locked(_mft);

        try
        {
            _mft.GetAttributes(out var attrs);
            try
            {
                var lowLatency = CodecApiAvLowLatencyMode;
                attrs.SetUINT32(&lowLatency, 1);
            }
            finally { ReleaseCom(attrs); }
        }
        catch { }

        ConfigureTypesLocked(_mft, width, height, fps);

        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }

    private bool TryAttachD3D11Locked(IMFTransform mft)
    {
        try
        {
            mft.GetAttributes(out var attrs);
            uint aware = 0;
            try
            {
                var key11 = PInvoke.MF_SA_D3D11_AWARE;
                try { attrs.GetUINT32(&key11, out aware); } catch { }
            }
            finally { ReleaseCom(attrs); }
            if (aware == 0) return false;

            if (_d3dDevice is null)
            {
                D3D_FEATURE_LEVEL[] levels =
                [
                    D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1,
                    D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
                ];
                var flags = D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT;
                var hr = PInvoke.D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                    HMODULE.Null,
                    flags,
                    levels,
                    7, // D3D11_SDK_VERSION
                    out _d3dDevice,
                    out _,
                    out _);
                if (hr.Failed || _d3dDevice is null) return false;

                if (_d3dDevice is ID3D11Multithread mt)
                    mt.SetMultithreadProtected(true);
            }

            if (_dxgiManager is null)
            {
                PInvoke.MFCreateDXGIDeviceManager(out var resetToken, out _dxgiManager).ThrowOnFailure();
                _dxgiManager.ResetDevice(_d3dDevice, resetToken);
            }

            var mgrUnk = Marshal.GetIUnknownForObject(_dxgiManager);
            try
            {
                mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)mgrUnk);
                return true;
            }
            finally
            {
                Marshal.Release(mgrUnk);
            }
        }
        catch
        {
            return false;
        }
    }

    private void ConfigureTypesLocked(IMFTransform mft, int width, int height, int fps)
    {
        PInvoke.MFCreateMediaType(out var inType).ThrowOnFailure();
        try
        {
            SetGuid(inType, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
            SetGuid(inType, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);
            SetUInt64(inType, PInvoke.MF_MT_FRAME_SIZE, PackRatio((uint)width, (uint)height));
            SetUInt64(inType, PInvoke.MF_MT_FRAME_RATE, PackRatio((uint)Math.Max(15, fps), 1));
            SetUInt32(inType, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
            mft.SetInputType(0, inType, 0);
        }
        finally { ReleaseCom(inType); }

        SelectNv12OutputTypeLocked(mft);
    }

    private void SelectNv12OutputTypeLocked(IMFTransform mft)
    {
        for (uint i = 0; i < 32; i++)
        {
            IMFMediaType outType;
            try
            {
                mft.GetOutputAvailableType(0, i, out outType);
            }
            catch (COMException)
            {
                break;
            }
            try
            {
                var keySub = PInvoke.MF_MT_SUBTYPE;
                Guid sub = default;
                outType.GetGUID(&keySub, &sub);
                if (sub == PInvoke.MFVideoFormat_NV12)
                {
                    mft.SetOutputType(0, outType, 0);
                    RefreshOutputGeometryLocked(mft);
                    return;
                }
            }
            finally { ReleaseCom(outType); }
        }
        throw new InvalidOperationException("H.264 MFT did not expose NV12 output");
    }

    private void RefreshOutputGeometryLocked(IMFTransform mft)
    {
        mft.GetOutputCurrentType(0, out var cur);
        try
        {
            var keySize = PInvoke.MF_MT_FRAME_SIZE;
            cur.GetUINT64(&keySize, out var packed);
            CodedWidth = (int)(packed >> 32);
            CodedHeight = (int)(packed & 0xFFFFFFFF);
            DisplayWidth = CodedWidth;
            DisplayHeight = CodedHeight;
            DefaultStride = CodedWidth;

            try
            {
                var keyStride = PInvoke.MF_MT_DEFAULT_STRIDE;
                cur.GetUINT32(&keyStride, out var stride);
                if (stride > 0 && stride < 16384) DefaultStride = (int)stride;
            }
            catch { }

            try
            {
                var keyAp = MfMtMinimumDisplayAperture;
                cur.GetBlobSize(&keyAp, out var sz);
                if (sz >= 16)
                {
                    var blob = new byte[sz];
                    cur.GetBlob(&keyAp, blob, sz, null);
                    // MFVideoArea: OffsetX(4), OffsetY(4), Area.cx(4), Area.cy(4)
                    var aw = BitConverter.ToInt32(blob, 8);
                    var ah = BitConverter.ToInt32(blob, 12);
                    if (aw > 0 && aw <= CodedWidth && ah > 0 && ah <= CodedHeight)
                    {
                        DisplayWidth = aw;
                        DisplayHeight = ah;
                    }
                }
            }
            catch { }
        }
        finally { ReleaseCom(cur); }

        mft.GetOutputStreamInfo(0, out var info);
        // Only rely on MFT-provided samples when MFT_OUTPUT_STREAM_PROVIDES_SAMPLES (0x100) or CAN_PROVIDE_SAMPLES (0x200) is advertised.
        var providesSamples = (info.dwFlags & 0x100u) != 0 || (info.dwFlags & 0x200u) != 0;
        DiagnosticInfo = $"flags=0x{info.dwFlags:X} cbSize={info.cbSize} align={info.cbAlignment} prov={providesSamples} coded={CodedWidth}x{CodedHeight} vis={DisplayWidth}x{DisplayHeight} stride={DefaultStride}";
        if (providesSamples)
        {
            ReleaseCom(_outBuffer); _outBuffer = null;
            ReleaseCom(_outSample); _outSample = null;
            _outBufferSize = 0;
        }
        else
        {
            var need = Math.Max(info.cbSize, (uint)(Math.Max(DefaultStride, CodedWidth) * CodedHeight * 3 / 2));
            if (_outSample is null || _outBufferSize < need)
            {
                ReleaseCom(_outBuffer); _outBuffer = null;
                ReleaseCom(_outSample); _outSample = null;
                PInvoke.MFCreateSample(out _outSample).ThrowOnFailure();
                if (info.cbAlignment > 1)
                    PInvoke.MFCreateAlignedMemoryBuffer(need, info.cbAlignment, out _outBuffer).ThrowOnFailure();
                else
                    PInvoke.MFCreateMemoryBuffer(need, out _outBuffer).ThrowOnFailure();
                _outSample.AddBuffer(_outBuffer);
                _outBufferSize = need;
            }
        }
    }

    private void FeedSampleLocked(ReadOnlySpan<byte> bytes, long timestampUs)
    {
        if (_mft is null || bytes.IsEmpty) return;
        IMFSample? sample = null;
        IMFMediaBuffer? buf = null;
        try
        {
            PInvoke.MFCreateSample(out sample).ThrowOnFailure();
            PInvoke.MFCreateMemoryBuffer((uint)bytes.Length, out buf).ThrowOnFailure();
            byte* dst = null;
            buf.Lock(&dst, null, null);
            try
            {
                fixed (byte* src = bytes)
                    Buffer.MemoryCopy(src, dst, bytes.Length, bytes.Length);
            }
            finally
            {
                buf.Unlock();
            }
            buf.SetCurrentLength((uint)bytes.Length);
            sample.AddBuffer(buf);
            sample.SetSampleTime(timestampUs * 10);

            try
            {
                _mft.ProcessInput(0, sample, 0);
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xC00D36B5)) // MF_E_NOTACCEPTING
            {
                // Output queue full: caller's DrainOutputsLocked will clear it.
            }
        }
        finally
        {
            ReleaseCom(buf);
            ReleaseCom(sample);
        }
    }

    private bool DrainOutputsLocked(Action<nint, int, int, int, int> onDecodedNv12)
    {
        if (_mft is null) return false;
        var produced = false;
        for (var iter = 0; iter < 8; iter++)
        {
            if (_outSample is not null)
            {
                try { _outSample.DeleteAllItems(); } catch { }
                try { _outBuffer?.SetCurrentLength(0); } catch { }
            }
            var data = new MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = _outSample,
                dwStatus = 0,
                pEvents = null,
            };
            var buffers = new[] { data };
            try
            {
                _mft.ProcessOutput(0, buffers, out _);
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xC00D6D72)) // MF_E_TRANSFORM_NEED_MORE_INPUT
            {
                if (buffers[0].pEvents is not null) ReleaseCom(buffers[0].pEvents);
                break;
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xC00D6D61)) // MF_E_TRANSFORM_STREAM_CHANGE
            {
                if (buffers[0].pEvents is not null) ReleaseCom(buffers[0].pEvents);
                SelectNv12OutputTypeLocked(_mft);
                continue;
            }

            if (buffers[0].pEvents is not null) ReleaseCom(buffers[0].pEvents);
            var outSample = buffers[0].pSample;
            if (outSample is null) break;
            IMFMediaBuffer? mediaBuf = null;
            var ownsMediaBuf = false;
            try
            {
                if (ReferenceEquals(outSample, _outSample) && _outBuffer is not null)
                {
                    mediaBuf = _outBuffer;
                }
                else
                {
                    uint bufCount = 0;
                    try { outSample.GetBufferCount(out bufCount); } catch { }
                    if (bufCount == 1)
                        outSample.GetBufferByIndex(0, out mediaBuf);
                    else
                        outSample.ConvertToContiguousBuffer(out mediaBuf);
                    ownsMediaBuf = mediaBuf is not null && !ReferenceEquals(mediaBuf, _outBuffer);
                }

                if (mediaBuf is IMF2DBuffer2 buf2d2)
                {
                    byte* scan0 = null;
                    int pitch = 0;
                    byte* bufStart = null;
                    uint bufLen = 0;
                    buf2d2.Lock2DSize(MF2DBuffer_LockFlags.MF2DBuffer_LockFlags_Read, &scan0, out pitch, &bufStart, out bufLen);
                    try
                    {
                        if (scan0 != null && pitch > 0)
                        {
                            onDecodedNv12((nint)scan0, pitch, CodedHeight, DisplayWidth, DisplayHeight);
                            produced = true;
                        }
                    }
                    finally { buf2d2.Unlock2D(); }
                }
                else if (mediaBuf is IMF2DBuffer buf2d)
                {
                    byte* scan0 = null;
                    int pitch = 0;
                    buf2d.Lock2D(&scan0, out pitch);
                    try
                    {
                        if (scan0 != null && pitch > 0)
                        {
                            onDecodedNv12((nint)scan0, pitch, CodedHeight, DisplayWidth, DisplayHeight);
                            produced = true;
                        }
                    }
                    finally { buf2d.Unlock2D(); }
                }
                else if (mediaBuf is not null)
                {
                    byte* ptr = null;
                    uint curLen = 0;
                    mediaBuf.Lock(&ptr, null, &curLen);
                    try
                    {
                        if (ptr != null && curLen >= (uint)(DefaultStride * CodedHeight * 3 / 2))
                        {
                            onDecodedNv12((nint)ptr, DefaultStride, CodedHeight, DisplayWidth, DisplayHeight);
                            produced = true;
                        }
                    }
                    finally { mediaBuf.Unlock(); }
                }
            }
            finally
            {
                // CRITICAL for D3D11VA: deterministically release IMFDXGIBuffer BEFORE outSample so the underlying
                // ID3D11Texture2D returns immediately to the hardware decoder's fixed surface pool (never stalls waiting for GC).
                // Never call ReleaseComObject on our own cached _outBuffer when reusing caller-allocated _outSample!
                if (ownsMediaBuf)
                    ReleaseCom(mediaBuf);
                if (!ReferenceEquals(outSample, _outSample))
                    ReleaseCom(outSample);
            }
        }
        return produced;
    }

    private void ReleaseMftLocked()
    {
        ReleaseCom(_outBuffer);
        _outBuffer = null;
        ReleaseCom(_outSample);
        _outSample = null;
        _outBufferSize = 0;
        if (_mft is not null)
        {
            try { _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0); } catch { }
            ReleaseCom(_mft);
            _mft = null;
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    private static ulong PackRatio(uint hi, uint lo) => ((ulong)hi << 32) | lo;
    private static void SetGuid(IMFAttributes a, Guid k, Guid v) => a.SetGUID(&k, &v);
    private static void SetUInt32(IMFAttributes a, Guid k, uint v) => a.SetUINT32(&k, v);
    private static void SetUInt64(IMFAttributes a, Guid k, ulong v) => a.SetUINT64(&k, v);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseMftLocked();
            if (_dxgiManager is not null) { try { Marshal.ReleaseComObject(_dxgiManager); } catch { } _dxgiManager = null; }
            if (_d3dDevice is not null) { try { Marshal.ReleaseComObject(_d3dDevice); } catch { } _d3dDevice = null; }
            if (_mfStarted) { try { PInvoke.MFShutdown(); } catch { } _mfStarted = false; }
        }
    }
}

/// <summary>
/// Fast unmanaged NV12 rotation (0/90/180/270° CW), optional horizontal flip, and 16:9 aspect-fill cover crop.
/// Runs in ~0.15 ms (passthrough copy) to ~1.2 ms (rotated 1080p) directly on CPU pointers with zero allocations.
/// </summary>
internal static unsafe class Nv12Transform
{
    public static void TransformToTightNv12(
        byte* srcBase, int srcStride, int srcCodedHeight, int srcW, int srcH,
        int rotationCwDeg, bool flipHorizontal,
        Span<byte> dstNv12, int dstW, int dstH)
    {
        var rot = ((rotationCwDeg % 360) + 360) % 360;
        var srcUvBase = srcBase + (long)srcStride * srcCodedHeight;

        fixed (byte* dstBase = dstNv12)
        {
            var dstUvBase = dstBase + (long)dstW * dstH;

            // Fast path 1: upright, unflipped, exact dimensions.
            if (rot == 0 && !flipHorizontal && srcW == dstW && srcH == dstH)
            {
                if (srcStride == dstW && srcCodedHeight == dstH)
                {
                    Buffer.MemoryCopy(srcBase, dstBase, dstW * dstH * 3 / 2, dstW * dstH * 3 / 2);
                    return;
                }
                for (var y = 0; y < dstH; y++)
                    Buffer.MemoryCopy(srcBase + (long)y * srcStride, dstBase + (long)y * dstW, dstW, dstW);
                for (var y = 0; y < dstH / 2; y++)
                    Buffer.MemoryCopy(srcUvBase + (long)y * srcStride, dstUvBase + (long)y * dstW, dstW, dstW);
                return;
            }

            // Fast path 2: upright, horizontally mirrored (front/selfie camera), exact dimensions.
            // Eliminates 2.5M floating-point clamp/coordinate calls per 1080p frame (~15 ms -> <1 ms).
            if (rot == 0 && flipHorizontal && srcW == dstW && srcH == dstH)
            {
                var lastX = dstW - 1;
                for (var y = 0; y < dstH; y++)
                {
                    var sRow = srcBase + (long)y * srcStride + lastX;
                    var dRow = dstBase + (long)y * dstW;
                    var end = dRow + dstW;
                    while (dRow < end)
                    {
                        *dRow++ = *sRow--;
                    }
                }
                var halfW = dstW >> 1;
                var halfH = dstH >> 1;
                for (var y = 0; y < halfH; y++)
                {
                    var sUv = (ushort*)(srcUvBase + (long)y * srcStride) + (halfW - 1);
                    var dUv = (ushort*)(dstUvBase + (long)y * dstW);
                    var endUv = dUv + halfW;
                    while (dUv < endUv)
                    {
                        *dUv++ = *sUv--;
                    }
                }
                return;
            }

            // Compute rotated source virtual dimensions.
            var rotW = (rot == 90 || rot == 270) ? srcH : srcW;
            var rotH = (rot == 90 || rot == 270) ? srcW : srcH;

            // When rotated orientation differs from canvas orientation (e.g. upright 9:16 portrait inside a 16:9
            // virtual camera frame), pillarbox/letterbox cleanly with aspect-fit so nothing gets cropped 3x or stretched.
            // When orientations match (e.g. 16:9 -> 16:9 or 9:16 -> 9:16), fill the frame with aspect-cover.
            var oppositeOrientation = (rotW < rotH) != (dstW < dstH);
            if (oppositeOrientation)
            {
                double fitScale = Math.Min((double)dstW / rotW, (double)dstH / rotH);
                int fitW = Math.Clamp((int)Math.Round(rotW * fitScale) & ~1, 2, dstW);
                int fitH = Math.Clamp((int)Math.Round(rotH * fitScale) & ~1, 2, dstH);
                int offX = ((dstW - fitW) / 2) & ~1;
                int offY = ((dstH - fitH) / 2) & ~1;

                // Clean dark pillarbox/letterbox background (Y=16 studio black, UV=128 neutral chroma)
                Unsafe.InitBlockUnaligned(dstBase, 16, (uint)(dstW * dstH));
                Unsafe.InitBlockUnaligned(dstUvBase, 128, (uint)(dstW * dstH / 2));

                double fStepX = (double)rotW / fitW;
                double fStepY = (double)rotH / fitH;

                for (var y = 0; y < fitH; y++)
                {
                    var ry = Math.Clamp((int)(y * fStepY), 0, rotH - 1);
                    var dRow = dstBase + (long)(offY + y) * dstW + offX;
                    for (var x = 0; x < fitW; x++)
                    {
                        var rx = Math.Clamp((int)(x * fStepX), 0, rotW - 1);
                        if (flipHorizontal) rx = rotW - 1 - rx;
                        MapRotatedToSource(rx, ry, rot, srcW, srcH, out var sx, out var sy);
                        dRow[x] = srcBase[(long)sy * srcStride + sx];
                    }
                }

                var halfFitH = fitH >> 1;
                var halfFitW = fitW >> 1;
                var halfOffY = offY >> 1;
                var uvFStepY = fStepY * 2.0;
                var uvFStepX = fStepX * 2.0;
                for (var y = 0; y < halfFitH; y++)
                {
                    var ry = Math.Clamp((int)(y * uvFStepY), 0, rotH - 1);
                    var dRow = dstUvBase + (long)(halfOffY + y) * dstW + offX;
                    for (var x = 0; x < halfFitW; x++)
                    {
                        var rx = Math.Clamp((int)(x * uvFStepX), 0, rotW - 1);
                        if (flipHorizontal) rx = rotW - 1 - rx;
                        MapRotatedToSource(rx, ry, rot, srcW, srcH, out var sx, out var sy);
                        var uvOff = (long)(sy >> 1) * srcStride + (sx & ~1);
                        var o = x << 1;
                        dRow[o] = srcUvBase[uvOff];
                        dRow[o + 1] = srcUvBase[uvOff + 1];
                    }
                }
                return;
            }

            // Cover-crop rectangle inside rotated virtual frame to preserve aspect ratio with zero stretching.
            double scale = Math.Max((double)dstW / rotW, (double)dstH / rotH);
            double cropW = dstW / scale;
            double cropH = dstH / scale;
            double cropX = (rotW - cropW) * 0.5;
            double cropY = (rotH - cropH) * 0.5;
            double stepX = cropW / dstW;
            double stepY = cropH / dstH;

            // Y plane
            for (var dy = 0; dy < dstH; dy++)
            {
                var ry = Math.Clamp((int)(cropY + dy * stepY), 0, rotH - 1);
                var dRow = dstBase + (long)dy * dstW;
                for (var dx = 0; dx < dstW; dx++)
                {
                    var rx = Math.Clamp((int)(cropX + dx * stepX), 0, rotW - 1);
                    if (flipHorizontal) rx = rotW - 1 - rx;
                    MapRotatedToSource(rx, ry, rot, srcW, srcH, out var sx, out var sy);
                    dRow[dx] = srcBase[(long)sy * srcStride + sx];
                }
            }

            // UV interleaved plane (4:2:0)
            var halfDstH = dstH >> 1;
            var halfDstW = dstW >> 1;
            var uvStepY = stepY * 2.0;
            var uvStepX = stepX * 2.0;
            for (var dy = 0; dy < halfDstH; dy++)
            {
                var ry = Math.Clamp((int)(cropY + dy * uvStepY), 0, rotH - 1);
                var dRow = dstUvBase + (long)dy * dstW;
                for (var dx = 0; dx < halfDstW; dx++)
                {
                    var rx = Math.Clamp((int)(cropX + dx * uvStepX), 0, rotW - 1);
                    if (flipHorizontal) rx = rotW - 1 - rx;
                    MapRotatedToSource(rx, ry, rot, srcW, srcH, out var sx, out var sy);
                    var uvOff = (long)(sy >> 1) * srcStride + (sx & ~1);
                    var o = dx << 1;
                    dRow[o] = srcUvBase[uvOff];
                    dRow[o + 1] = srcUvBase[uvOff + 1];
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MapRotatedToSource(int rx, int ry, int rot, int srcW, int srcH, out int sx, out int sy)
    {
        switch (rot)
        {
            case 90:
                // 90° CW: (sx, sy) -> (srcH - 1 - sy, sx), inverse: sx = ry, sy = srcH - 1 - rx
                sx = ry;
                sy = srcH - 1 - rx;
                break;
            case 180:
                sx = srcW - 1 - rx;
                sy = srcH - 1 - ry;
                break;
            case 270:
                // 270° CW: (sx, sy) -> (sy, srcW - 1 - sx), inverse: sx = srcW - 1 - ry, sy = rx
                sx = srcW - 1 - ry;
                sy = rx;
                break;
            default:
                sx = rx;
                sy = ry;
                break;
        }
        if ((uint)sx >= (uint)srcW) sx = Math.Clamp(sx, 0, srcW - 1);
        if ((uint)sy >= (uint)srcH) sy = Math.Clamp(sy, 0, srcH - 1);
    }
}
#endif
