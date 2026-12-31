using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Media.KernelStreaming;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;

namespace PhoneBox.VirtualCam;

/// <summary>
/// FrameServer-compliant virtual camera stream (<see cref="IMFMediaStream2"/> + <see cref="IMFAttributes"/>).
/// Uses Windows 11 FrameServer's provided <see cref="IMFVideoSampleAllocatorEx"/> (GPU D3D11 or CPU buffers),
/// delivers NV12 frames cleanly from <see cref="VCamSharedRing"/> without ever blocking FrameServer callbacks,
/// and releases COM buffer/sample RCWs deterministically after each frame so the 10-sample pool never stalls.
/// </summary>
[ComVisible(true)]
[Guid("7A8E4B23-9C3D-4F18-B6E2-50484F4E4542")]
[ClassInterface(ClassInterfaceType.None)]
public sealed unsafe class VirtualCamMediaStream :
    IMFMediaStream2,
    IMFMediaStream,
    IMFMediaEventGenerator,
    IMFAttributes,
    IKsControl
{
    private const uint AllocatorSampleCount = 10;
    private const int HrSampleAllocatorEmpty = unchecked((int)0xC00D4A3E); // MF_E_SAMPLEALLOCATOR_EMPTY
    private long _emptyCount;

    private readonly VirtualCamMediaSource _source;
    private readonly IMFAttributes _attrs;
    private readonly IMFStreamDescriptor _descriptor;
    private readonly IMFMediaEventQueue _events;
    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<object?> _requests = new();
    private readonly AutoResetEvent _requestWake = new(false);

    private IMFVideoSampleAllocatorEx? _allocator;
    private bool _allocatorInitialized;
    private IMFMediaType? _activeMediaType;
    private VCamSharedRing? _ring;
    private Thread? _worker;
    private CancellationTokenSource? _workerCts;
    private MF_STREAM_STATE _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
    private volatile int _width = 1280;
    private volatile int _height = 720;
    private volatile int _fps = 30;
    private bool _shutdown;
    private long _lastDeliveredSeq;
    private long _deliveredCount;
    private byte[]? _nv12Scratch;

    public VirtualCamMediaStream(VirtualCamMediaSource source, uint streamIndex)
    {
        _source = source;
        PInvoke.MFCreateAttributes(out _attrs, 8).ThrowOnFailure();
        MfAttrHelpers.SetGuid(_attrs, PInvoke.MF_DEVICESTREAM_STREAM_CATEGORY, MfEvents.PinNameVideoCapture);
        MfAttrHelpers.SetUInt32(_attrs, PInvoke.MF_DEVICESTREAM_STREAM_ID, streamIndex);
        MfAttrHelpers.SetUInt32(_attrs, PInvoke.MF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
        MfAttrHelpers.SetUInt32(_attrs, PInvoke.MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, 1); // Color

        PInvoke.MFCreateEventQueue(out _events).ThrowOnFailure();

        var types = new[]
        {
            MfAttrHelpers.CreateNv12MediaType(1280, 720, 30),
            MfAttrHelpers.CreateNv12MediaType(1920, 1080, 30),
        };
        PInvoke.MFCreateStreamDescriptor(streamIndex, types, out _descriptor).ThrowOnFailure();
        _descriptor.GetMediaTypeHandler(out var handler);
        try { handler.SetCurrentMediaType(types[0]); }
        finally { MfAttrHelpers.ReleaseCom(handler); }
        _attrs.CopyAllItems(_descriptor);
        _activeMediaType = types[0];
        MfAttrHelpers.ReleaseCom(types[1]);
    }

    private void ThrowIfShutdown()
    {
        if (_shutdown) throw new COMException("Media stream is shut down", MfEvents.HrMfShutdown);
    }

    internal void SetAllocator(object? allocator)
    {
        if (allocator is null) throw new COMException("Null allocator", MfEvents.HrPointer);
        if (allocator is not IMFVideoSampleAllocatorEx aex)
            throw new COMException("Allocator does not implement IMFVideoSampleAllocatorEx", MfEvents.HrNoInterface);
        lock (_gate)
        {
            ThrowIfShutdown();
            _allocator = aex;
        }
    }

    internal void SetD3DManager(object? manager)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            if (_allocator is null || manager is null) return;
            try
            {
                _allocator.SetDirectXManager(manager);
                VCamDiag.Log("Stream.SetDirectXManager OK");
            }
            catch (Exception ex)
            {
                VCamDiag.Log($"Stream.SetDirectXManager error: {ex.Message}");
            }
        }
    }

    internal void StartStream(IMFMediaType? mediaType)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            var mt = mediaType ?? _activeMediaType;
            if (mt is not null)
            {
                try
                {
                    var keySize = PInvoke.MF_MT_FRAME_SIZE;
                    mt.GetUINT64(&keySize, out var packedSize);
                    MfAttrHelpers.UnpackRatio(packedSize, out var w, out var h);
                    if (w > 0 && h > 0) { _width = (int)w; _height = (int)h; }
                    var keyFps = PInvoke.MF_MT_FRAME_RATE;
                    mt.GetUINT64(&keyFps, out var packedFps);
                    MfAttrHelpers.UnpackRatio(packedFps, out var num, out var den);
                    if (num > 0 && den > 0) _fps = (int)Math.Clamp(num / den, 15, 60);
                }
                catch { }
            }

            if (_allocator is not null && mt is not null && (!_allocatorInitialized || mediaType is not null))
            {
                try
                {
                    if (_allocatorInitialized)
                    {
                        try { _allocator.UninitializeSampleAllocator(); } catch { }
                        _allocatorInitialized = false;
                    }
                    _allocator.InitializeSampleAllocator(AllocatorSampleCount, mt);
                    _allocatorInitialized = true;
                    VCamDiag.Log($"Allocator initialized ({_width}x{_height}@{_fps})");
                }
                catch (Exception ex)
                {
                    VCamDiag.Log($"InitializeSampleAllocator failed: {ex.Message}");
                    throw;
                }
            }

            _state = MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;
            _ring ??= VCamSharedRing.TryOpen(initializeHeader: true);
            _ring?.UpdateConsumerDemand(active: true, requestedWidth: _width, requestedHeight: _height);
            EnsureWorkerStartedLocked();

            var guidNull = Guid.Empty;
            var empty = default(PROPVARIANT);
            _events.QueueEventParamVar(MfEvents.MEStreamStarted, &guidNull, new HRESULT(0), in empty);
            VCamDiag.Log($"Stream started ({_width}x{_height}@{_fps})");
        }
        NotifyPipeOneShot(0x01);
    }

    internal void StopStream()
    {
        lock (_gate)
        {
            if (_shutdown) return;
            var wasStopped = _state == MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            _ring?.UpdateConsumerDemand(active: false);
            StopWorkerLocked();
            while (_requests.TryDequeue(out var pending)) MfAttrHelpers.ReleaseCom(pending);
            if (_allocator is not null && _allocatorInitialized)
            {
                try { _allocator.UninitializeSampleAllocator(); } catch { }
                _allocatorInitialized = false;
            }
            if (!wasStopped)
            {
                var guidNull = Guid.Empty;
                var empty = default(PROPVARIANT);
                _events.QueueEventParamVar(MfEvents.MEStreamStopped, &guidNull, new HRESULT(0), in empty);
            }
            VCamDiag.Log("Stream stopped");
        }
        NotifyPipeOneShot(0x02);
    }

    internal void ShutdownStream()
    {
        lock (_gate)
        {
            if (_shutdown) return;
            _shutdown = true;
            _state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            _ring?.UpdateConsumerDemand(active: false);
            StopWorkerLocked();
            while (_requests.TryDequeue(out _)) { }
            if (_allocator is not null && _allocatorInitialized)
            {
                try { _allocator.UninitializeSampleAllocator(); } catch { }
                _allocatorInitialized = false;
            }
            _allocator = null;
            try { _ring?.Dispose(); } catch { }
            _ring = null;
            try { _events.Shutdown(); } catch { }
            try { _attrs.DeleteAllItems(); } catch { }
            VCamDiag.Log("Stream shutdown");
        }
        NotifyPipeOneShot(0x02);
        try { _requestWake.Dispose(); } catch { }
    }

    private void EnsureWorkerStartedLocked()
    {
        if (_worker is { IsAlive: true }) return;
        _workerCts?.Cancel();
        _workerCts?.Dispose();
        var cts = new CancellationTokenSource();
        _workerCts = cts;
        _worker = new Thread(() => WorkerLoop(cts.Token))
        {
            IsBackground = true,
            Name = "PhoneBoxVCamStream",
            Priority = ThreadPriority.AboveNormal,
        };
        _worker.Start();
    }

    private void StopWorkerLocked()
    {
        var cts = _workerCts;
        _workerCts = null;
        try { cts?.Cancel(); } catch { }
        try { _requestWake.Set(); } catch { }
        _worker = null;
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private void WorkerLoop(CancellationToken ct)
    {
        var lastDeliverTick = 0L;
        var timerRaised = false;
        try { timerRaised = timeBeginPeriod(1) == 0; } catch { }
        try
        {
        while (!ct.IsCancellationRequested && !_shutdown)
        {
            if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING || !_requests.TryDequeue(out var token))
            {
                _requestWake.WaitOne(15);
                if (_state == MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                    _ring?.PulseConsumerHeartbeat();
                continue;
            }

            try
            {
                var ring = _ring ??= VCamSharedRing.TryOpen(initializeHeader: false);
                ring?.PulseConsumerHeartbeat();

                var frameIntervalMs = Math.Max(16, 1000 / Math.Max(15, _fps));
                var deadline = Environment.TickCount64 + frameIntervalMs;

                // Wait smoothly for a fresh frame from PhoneBoxAgent (max 1 frame interval) without any blocking pipes.
                while (!ct.IsCancellationRequested && !_shutdown && _state == MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                {
                    if (ring is not null && ring.WriteSeq != _lastDeliveredSeq && ring.WriteSeq > 0)
                        break;
                    var now = Environment.TickCount64;
                    var remain = (int)(deadline - now);
                    if (remain <= 0) break;
                    if (now - lastDeliverTick >= frameIntervalMs && (ring is null || ring.ProducerState != 2))
                        break;
                    Thread.Sleep(1);
                }

                if (ct.IsCancellationRequested || _shutdown || _state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                    break;

                DeliverSample(token, ring);
                lastDeliverTick = Environment.TickCount64;
            }
            catch (Exception ex)
            {
                VCamDiag.Log($"DeliverSample error: {ex.Message}");
                if (ct.IsCancellationRequested || _shutdown) break;
                Thread.Sleep(15);
            }
        }
        }
        finally
        {
            if (timerRaised) { try { _ = timeEndPeriod(1); } catch { } }
        }
    }

    private static void NotifyPipeOneShot(byte code)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", VCamSharedRing.PipeName, PipeDirection.Out);
                pipe.Connect(120);
                pipe.WriteByte(code);
                pipe.Flush();
            }
            catch { }
        });
    }

    private void DeliverSample(object? token, VCamSharedRing? ring)
    {
        var w = _width;
        var h = _height;
        var fps = Math.Max(15, _fps);
        var byteLen = (uint)(w * h * 3 / 2);

        IMFSample? sample = null;
        IMFMediaBuffer? buffer = null;
        var fromAllocator = false;

        try
        {
            // Allocate from FrameServer's pool; when it is momentarily empty, flush stale RCWs and retry
            // instead of dropping the request (a dropped request token stalls the FrameServer pipeline).
            for (var attempt = 0; ; attempt++)
            {
                lock (_gate)
                {
                    if (_shutdown || _state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING) return;
                    if (_allocator is null || !_allocatorInitialized) break;
                    try
                    {
                        _allocator.AllocateSample(out sample);
                        fromAllocator = true;
                        break;
                    }
                    catch (COMException ex) when (ex.HResult == HrSampleAllocatorEmpty && attempt < 40)
                    {
                        if (attempt == 0) _emptyCount++;
                    }
                }
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(3);
            }

            if (sample is null)
            {
                PInvoke.MFCreateSample(out sample).ThrowOnFailure();
                PInvoke.MFCreateMemoryBuffer(byteLen, out buffer).ThrowOnFailure();
                sample.AddBuffer(buffer);
            }
            else
            {
                uint bufCount = 0;
                try { sample.GetBufferCount(out bufCount); } catch { }
                if (bufCount > 0) sample.GetBufferByIndex(0, out buffer);
                else
                {
                    PInvoke.MFCreateMemoryBuffer(byteLen, out buffer).ThrowOnFailure();
                    sample.AddBuffer(buffer);
                }
            }

            if (buffer is not null)
            {
                WriteNv12ToMediaBuffer(buffer, ring, w, h, byteLen);
            }

            sample.SetSampleTime(PInvoke.MFGetSystemTime());
            sample.SetSampleDuration(10_000_000L / fps);

            if (token is not null)
            {
                var tokenKey = PInvoke.MFSampleExtension_Token;
                sample.SetUnknown(&tokenKey, token);
            }

            lock (_gate)
            {
                if (_shutdown || _state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING) return;
                var guidNull = Guid.Empty;
                _events.QueueEventParamUnk(MfEvents.MEMediaSample, &guidNull, new HRESULT(0), sample);
            }

            _deliveredCount++;
            if (_deliveredCount == 1)
                VCamDiag.Log($"First sample queued ({w}x{h}, allocator={fromAllocator})");
            else if (_deliveredCount % 900 == 0)
                VCamDiag.Log($"Delivered {_deliveredCount} samples (pool-empty waits={_emptyCount})");
        }
        finally
        {
            MfAttrHelpers.ReleaseCom(buffer);
            MfAttrHelpers.ReleaseCom(sample);
            // The request token RCW keeps FrameServer's tracked sample alive until GC: release it deterministically.
            MfAttrHelpers.ReleaseCom(token);
        }
        // Same as Microsoft/VCamNetSample: periodically collect so lingering RCWs never exhaust the 10-sample pool.
        if (fromAllocator && (_deliveredCount % (AllocatorSampleCount / 2)) == 0)
            GC.Collect();
    }

    private void WriteNv12ToMediaBuffer(IMFMediaBuffer buffer, VCamSharedRing? ring, int w, int h, uint byteLen)
    {
        // Fast path 1: IMF2DBuffer2 (works for both CPU 2D buffers and D3D11 DXGI surface buffers).
        if (buffer is IMF2DBuffer2 buf2d2)
        {
            try
            {
                byte* scan0 = null;
                int pitch = 0;
                byte* bufStart = null;
                uint bufLen = 0;
                buf2d2.Lock2DSize(MF2DBuffer_LockFlags.MF2DBuffer_LockFlags_Write, &scan0, out pitch, &bufStart, out bufLen);
                var wrote = false;
                try
                {
                    if (scan0 != null && pitch >= w)
                    {
                        CopyOrStandby(scan0, w, h, pitch, ring);
                        wrote = true;
                    }
                }
                finally { buf2d2.Unlock2D(); }
                if (wrote)
                {
                    try { buffer.SetCurrentLength(bufLen > 0 ? bufLen : (uint)(pitch * h * 3 / 2)); } catch { }
                    if (_deliveredCount == 0) VCamDiag.Log($"Buffer write path: IMF2DBuffer2 (pitch={pitch}, bufLen={bufLen})");
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_deliveredCount == 0) VCamDiag.Log($"Lock2DSize write fallback: {ex.Message}");
            }
        }

        // Fast path 2: IMF2DBuffer.Lock2D
        if (buffer is IMF2DBuffer buf2d)
        {
            try
            {
                byte* scan0 = null;
                int pitch = 0;
                buf2d.Lock2D(&scan0, out pitch);
                var wrote = false;
                try
                {
                    if (scan0 != null && pitch >= w)
                    {
                        CopyOrStandby(scan0, w, h, pitch, ring);
                        wrote = true;
                    }
                }
                finally { buf2d.Unlock2D(); }
                if (wrote)
                {
                    try { buffer.SetCurrentLength((uint)(pitch * h * 3 / 2)); } catch { }
                    if (_deliveredCount == 0) VCamDiag.Log($"Buffer write path: IMF2DBuffer (pitch={pitch})");
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_deliveredCount == 0) VCamDiag.Log($"Lock2D write fallback: {ex.Message}");
            }
        }

        // Path 3: Direct GPU ID3D11Texture2D upload via IMFDXGIBuffer + UpdateSubresource (for GPU-only textures).
        if (buffer is IMFDXGIBuffer dxgiBuf)
        {
            ID3D11Texture2D? tex = null;
            ID3D11Device? dev = null;
            ID3D11DeviceContext? ctx = null;
            try
            {
                var texGuid = typeof(ID3D11Texture2D).GUID;
                dxgiBuf.GetResource(&texGuid, out var texPtr);
                if (texPtr != null)
                {
                    try { tex = Marshal.GetObjectForIUnknown((nint)texPtr) as ID3D11Texture2D; }
                    finally { Marshal.Release((nint)texPtr); }
                }
                if (tex is not null)
                {
                    tex.GetDevice(out dev);
                    dev.GetImmediateContext(out ctx);
                    if (_nv12Scratch is null || _nv12Scratch.Length < (int)byteLen)
                        _nv12Scratch = new byte[byteLen];
                    fixed (byte* scratchPtr = _nv12Scratch)
                    {
                        CopyOrStandby(scratchPtr, w, h, w, ring);
                        ctx.UpdateSubresource((ID3D11Resource)tex, 0, null, scratchPtr, (uint)w, 0);
                    }
                    if (_deliveredCount == 0) VCamDiag.Log("Buffer write path: IMFDXGIBuffer.UpdateSubresource");
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_deliveredCount == 0) VCamDiag.Log($"IMFDXGIBuffer UpdateSubresource fallback: {ex.Message}");
            }
            finally
            {
                MfAttrHelpers.ReleaseCom(ctx);
                MfAttrHelpers.ReleaseCom(dev);
                MfAttrHelpers.ReleaseCom(tex);
            }
        }

        // Path 4: Flat linear IMFMediaBuffer.Lock
        byte* ptr = null;
        uint maxLen = 0;
        buffer.Lock(&ptr, &maxLen, null);
        try
        {
            if (ptr != null && maxLen >= byteLen)
                CopyOrStandby(ptr, w, h, w, ring);
        }
        finally { buffer.Unlock(); }
        buffer.SetCurrentLength(byteLen);
        if (_deliveredCount == 0) VCamDiag.Log($"Buffer write path: IMFMediaBuffer.Lock (maxLen={maxLen})");
    }

    private void CopyOrStandby(byte* dst, int w, int h, int stride, VCamSharedRing? ring)
    {
        if (ring is not null && ring.TryCopyLatestToBuffer(dst, w, h, stride, out var seq))
            _lastDeliveredSeq = seq;
        else
            VCamSharedRing.FillStandbyNv12(dst, w, h, stride);
    }

    // ---- IMFMediaEventGenerator ----
    public void GetEvent(MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS dwFlags, out IMFMediaEvent ppEvent)
    {
        lock (_gate) ThrowIfShutdown();
        _events.GetEvent((uint)dwFlags, out ppEvent);
    }

    public void BeginGetEvent(IMFAsyncCallback pCallback, object punkState)
    {
        lock (_gate) ThrowIfShutdown();
        _events.BeginGetEvent(pCallback, punkState);
    }

    public void EndGetEvent(IMFAsyncResult pResult, out IMFMediaEvent ppEvent)
    {
        lock (_gate) ThrowIfShutdown();
        _events.EndGetEvent(pResult, out ppEvent);
    }

    public void QueueEvent(uint met, Guid* guidExtendedType, HRESULT hrStatus, in PROPVARIANT pvValue)
    {
        lock (_gate) ThrowIfShutdown();
        _events.QueueEventParamVar(met, guidExtendedType, hrStatus, in pvValue);
    }

    // ---- IMFMediaStream ----
    public void GetMediaSource(out IMFMediaSource ppMediaSource)
    {
        lock (_gate) ThrowIfShutdown();
        ppMediaSource = _source;
    }

    public void GetStreamDescriptor(out IMFStreamDescriptor ppStreamDescriptor)
    {
        lock (_gate) ThrowIfShutdown();
        ppStreamDescriptor = _descriptor;
    }

    public void RequestSample(object pToken)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            if (_state == MF_STREAM_STATE.MF_STREAM_STATE_STOPPED)
                throw new COMException("Stream is stopped", MfEvents.HrMfInvalidRequest);
        }
        _requests.Enqueue(pToken);
        _requestWake.Set();
    }

    // ---- IMFMediaStream2 ----
    public void SetStreamState(MF_STREAM_STATE value)
    {
        VCamDiag.Log($"Stream.SetStreamState({value}) (cur={_state})");
        if (_state == value) return;
        switch (value)
        {
            case MF_STREAM_STATE.MF_STREAM_STATE_RUNNING:
                StartStream(null);
                break;
            case MF_STREAM_STATE.MF_STREAM_STATE_PAUSED:
                lock (_gate)
                {
                    ThrowIfShutdown();
                    if (_state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                        throw new COMException("Invalid pause transition", MfEvents.HrMfInvalidStateTransition);
                    _state = MF_STREAM_STATE.MF_STREAM_STATE_PAUSED;
                }
                break;
            case MF_STREAM_STATE.MF_STREAM_STATE_STOPPED:
                StopStream();
                break;
            default:
                throw new COMException("Invalid stream state", MfEvents.HrMfInvalidStateTransition);
        }
    }

    public void GetStreamState(MF_STREAM_STATE* value)
    {
        if (value != null) *value = _state;
    }

    // ---- IKsControl ----
    public void KsProperty(KSIDENTIFIER* Property, uint PropertyLength, void* PropertyData, uint DataLength, out uint BytesReturned)
    {
        BytesReturned = 0;
        throw new COMException("Property set not found", MfEvents.HrErrorSetNotFound);
    }

    public void KsMethod(KSIDENTIFIER* Method, uint MethodLength, void* MethodData, uint DataLength, out uint BytesReturned)
    {
        BytesReturned = 0;
        throw new COMException("Method set not found", MfEvents.HrErrorSetNotFound);
    }

    public void KsEvent(KSIDENTIFIER* Event, uint EventLength, void* EventData, uint DataLength, out uint BytesReturned)
    {
        BytesReturned = 0;
        throw new COMException("Event set not found", MfEvents.HrErrorSetNotFound);
    }

    // ---- IMFAttributes delegation ----
    public void GetItem(Guid* guidKey, PROPVARIANT_unmanaged* pValue) => _attrs.GetItem(guidKey, pValue);
    public void GetItemType(Guid* guidKey, MF_ATTRIBUTE_TYPE* pType) => _attrs.GetItemType(guidKey, pType);
    public void CompareItem(Guid* guidKey, in PROPVARIANT Value, BOOL* pbResult) => _attrs.CompareItem(guidKey, in Value, pbResult);
    public void Compare(IMFAttributes pTheirs, MF_ATTRIBUTES_MATCH_TYPE MatchType, BOOL* pbResult) => _attrs.Compare(pTheirs, MatchType, pbResult);
    public void GetUINT32(Guid* guidKey, out uint punValue) => _attrs.GetUINT32(guidKey, out punValue);
    public void GetUINT64(Guid* guidKey, out ulong punValue) => _attrs.GetUINT64(guidKey, out punValue);
    public void GetDouble(Guid* guidKey, out double pfValue) => _attrs.GetDouble(guidKey, out pfValue);
    public void GetGUID(Guid* guidKey, Guid* pguidValue) => _attrs.GetGUID(guidKey, pguidValue);
    public void GetStringLength(Guid* guidKey, out uint pcchLength) => _attrs.GetStringLength(guidKey, out pcchLength);
    public void GetString(Guid* guidKey, PWSTR pwszValue, uint cchBufSize, uint* pcchLength) => _attrs.GetString(guidKey, pwszValue, cchBufSize, pcchLength);
    public void GetAllocatedString(Guid* guidKey, PWSTR* ppwszValue, out uint pcchLength) => _attrs.GetAllocatedString(guidKey, ppwszValue, out pcchLength);
    public void GetBlobSize(Guid* guidKey, out uint pcbBlobSize) => _attrs.GetBlobSize(guidKey, out pcbBlobSize);
    public void GetBlob(Guid* guidKey, byte[] pBuf, uint cbBufSize, uint* pcbBlobSize) => _attrs.GetBlob(guidKey, pBuf, cbBufSize, pcbBlobSize);
    public void GetAllocatedBlob(Guid* guidKey, byte** ppBuf, out uint pcbSize) => _attrs.GetAllocatedBlob(guidKey, ppBuf, out pcbSize);
    public void GetUnknown(Guid* guidKey, Guid* riid, out void* ppv) => _attrs.GetUnknown(guidKey, riid, out ppv);
    public void SetItem(Guid* guidKey, in PROPVARIANT Value) => _attrs.SetItem(guidKey, in Value);
    public void DeleteItem(Guid* guidKey) => _attrs.DeleteItem(guidKey);
    public void DeleteAllItems() => _attrs.DeleteAllItems();
    public void SetUINT32(Guid* guidKey, uint unValue) => _attrs.SetUINT32(guidKey, unValue);
    public void SetUINT64(Guid* guidKey, ulong unValue) => _attrs.SetUINT64(guidKey, unValue);
    public void SetDouble(Guid* guidKey, double fValue) => _attrs.SetDouble(guidKey, fValue);
    public void SetGUID(Guid* guidKey, Guid* guidValue) => _attrs.SetGUID(guidKey, guidValue);
    public void SetString(Guid* guidKey, PCWSTR wszValue) => _attrs.SetString(guidKey, wszValue);
    public void SetBlob(Guid* guidKey, byte[] pBuf, uint cbBufSize) => _attrs.SetBlob(guidKey, pBuf, cbBufSize);
    public void SetUnknown(Guid* guidKey, object pUnknown) => _attrs.SetUnknown(guidKey, pUnknown);
    public void LockStore() => _attrs.LockStore();
    public void UnlockStore() => _attrs.UnlockStore();
    public void GetCount(out uint pcItems) => _attrs.GetCount(out pcItems);
    public void GetItemByIndex(uint unIndex, Guid* pguidKey, PROPVARIANT_unmanaged* pValue) => _attrs.GetItemByIndex(unIndex, pguidKey, pValue);
    public void CopyAllItems(IMFAttributes pDest) => _attrs.CopyAllItems(pDest);
}
