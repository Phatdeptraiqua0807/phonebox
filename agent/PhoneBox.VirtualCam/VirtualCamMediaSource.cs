using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.KernelStreaming;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace PhoneBox.VirtualCam;

internal static class VCamDiag
{
    private static readonly Lock Gate = new();
    private static readonly string LogPath = Path.Combine(VCamSharedRing.DefaultDataDir, "vcam.log");

    public static void Log(string msg)
    {
        try
        {
            lock (Gate)
            {
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 64 * 1024)
                    File.WriteAllText(LogPath, "");
                File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] [pid={Environment.ProcessId}] {msg}\n");
            }
        }
        catch { }
    }
}

internal static class MfEvents
{
    // Exact Windows SDK mfobjects.h MediaEventType values (DO NOT guess!).
    public const uint MESourceStarted = 201;
    public const uint MEStreamStarted = 202;
    public const uint MENewStream = 205;
    public const uint MEUpdatedStream = 206;
    public const uint MESourceStopped = 207;
    public const uint MEStreamStopped = 208;
    public const uint MESourcePaused = 209;
    public const uint MEStreamPaused = 210;
    public const uint MEMediaSample = 213;

    // Exact Windows SDK winerror.h / mferror.h HRESULT values.
    public const int HrErrorSetNotFound = unchecked((int)0x80070492);       // HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND = 1170)
    public const int HrMfShutdown = unchecked((int)0xC00D3E85);             // MF_E_SHUTDOWN
    public const int HrMfInvalidStateTransition = unchecked((int)0xC00D3E82); // MF_E_INVALID_STATE_TRANSITION
    public const int HrMfUnsupportedService = unchecked((int)0xC00D36BA);   // MF_E_UNSUPPORTED_SERVICE
    public const int HrMfInvalidStreamNumber = unchecked((int)0xC00D36B3);  // MF_E_INVALIDSTREAMNUMBER
    public const int HrMfInvalidRequest = unchecked((int)0xC00D36B2);       // MF_E_INVALIDREQUEST
    public const int HrNoInterface = unchecked((int)0x80004002);            // E_NOINTERFACE
    public const int HrInvalidArg = unchecked((int)0x80070057);             // E_INVALIDARG
    public const int HrPointer = unchecked((int)0x80004003);                // E_POINTER
    // PINNAME_VIDEO_CAPTURE ({FB6C4281-0353-11D1-905F-0000C0CC16BA})
    public static readonly Guid PinNameVideoCapture = new("FB6C4281-0353-11D1-905F-0000C0CC16BA");
    // KSCAMERAPROFILE_Legacy ({B4C49F6E-391C-4B21-A53E-D62E8823A094})
    public static readonly Guid KsCameraProfileLegacy = new("B4C49F6E-391C-4B21-A53E-D62E8823A094");
}

internal static unsafe class MfAttrHelpers
{
    public static ulong PackRatio(uint high, uint low) => ((ulong)high << 32) | low;

    public static void UnpackRatio(ulong packed, out uint high, out uint low)
    {
        high = (uint)(packed >> 32);
        low = (uint)(packed & 0xFFFFFFFF);
    }

    public static void SetGuid(IMFAttributes attrs, Guid key, Guid value) => attrs.SetGUID(&key, &value);
    public static void SetUInt32(IMFAttributes attrs, Guid key, uint value) => attrs.SetUINT32(&key, value);
    public static void SetUInt64(IMFAttributes attrs, Guid key, ulong value) => attrs.SetUINT64(&key, value);
    public static void SetUnknown(IMFAttributes attrs, Guid key, object value) => attrs.SetUnknown(&key, value);

    public static void SetString(IMFAttributes attrs, Guid key, string value)
    {
        fixed (char* p = value) attrs.SetString(&key, new PCWSTR(p));
    }

    public static PROPVARIANT MakeInt64PropVariant(long value)
    {
        var pv = default(PROPVARIANT);
        pv.Anonymous.Anonymous.vt = VARENUM.VT_I8;
        pv.Anonymous.Anonymous.Anonymous.hVal = value;
        return pv;
    }

    public static IMFMediaType CreateNv12MediaType(uint width, uint height, uint fps)
    {
        PInvoke.MFCreateMediaType(out var mt).ThrowOnFailure();
        SetGuid(mt, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
        SetGuid(mt, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_NV12);
        SetUInt64(mt, PInvoke.MF_MT_FRAME_SIZE, PackRatio(width, height));
        SetUInt64(mt, PInvoke.MF_MT_FRAME_RATE, PackRatio(fps, 1));
        SetUInt64(mt, PInvoke.MF_MT_FRAME_RATE_RANGE_MIN, PackRatio(15, 1));
        SetUInt64(mt, PInvoke.MF_MT_FRAME_RATE_RANGE_MAX, PackRatio(fps, 1));
        SetUInt64(mt, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, PackRatio(1, 1));
        SetUInt32(mt, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        SetUInt32(mt, PInvoke.MF_MT_DEFAULT_STRIDE, width);
        SetUInt32(mt, PInvoke.MF_MT_SAMPLE_SIZE, width * height * 3 / 2);
        SetUInt32(mt, PInvoke.MF_MT_AVG_BITRATE, (uint)Math.Min(uint.MaxValue, (ulong)width * height * 3 / 2 * 8 * fps));
        SetUInt32(mt, PInvoke.MF_MT_FIXED_SIZE_SAMPLES, 1);
        SetUInt32(mt, PInvoke.MF_MT_ALL_SAMPLES_INDEPENDENT, 1);
        return mt;
    }

    public static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }
}

/// <summary>
/// Custom Media Foundation Virtual Camera Media Source (<see cref="IMFMediaSourceEx"/>) hosted by Windows 11
/// FrameServer. Strictly follows the FrameServer allocator (<see cref="IMFSampleAllocatorControl"/> with
/// <c>UsesProvidedAllocator</c>), sensor profile, and event sequencing contract so DirectShow (OBS) and
/// Media Foundation clients (Windows Camera, Teams, Discord, Zoom, Chrome) open smoothly with zero stalls.
/// </summary>
[ComVisible(true)]
[Guid("7A8E4B22-9C3D-4F18-B6E2-50484F4E4542")]
[ClassInterface(ClassInterfaceType.None)]
public sealed unsafe class VirtualCamMediaSource :
    IMFMediaSourceEx,
    IMFMediaSource,
    IMFMediaEventGenerator,
    IMFAttributes,
    IMFGetService,
    IKsControl,
    IMFSampleAllocatorControl
{
    private readonly Lock _gate = new();
    private readonly IMFAttributes _attrs;
    private readonly IMFMediaEventQueue _events;
    private readonly IMFPresentationDescriptor _presentationDescriptor;
    private readonly VirtualCamMediaStream _stream;
    private bool _shutdown;

    public VirtualCamMediaSource(IMFAttributes? activatorAttrs)
    {
        PInvoke.MFCreateAttributes(out _attrs, 16).ThrowOnFailure();
        if (activatorAttrs is not null)
        {
            try { activatorAttrs.CopyAllItems(_attrs); } catch { }
        }
        VirtualCamActivator.SetDefaultAttributes(_attrs);
        MfAttrHelpers.SetGuid(_attrs, PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, PInvoke.MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
        MfAttrHelpers.SetString(_attrs, PInvoke.MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, VCamSharedRing.FriendlyName);

        // Register sensor profile collection (required by Windows 11 FrameServer for virtual camera enumeration).
        try
        {
            var legacyGuid = MfEvents.KsCameraProfileLegacy;
            PInvoke.MFCreateSensorProfile(&legacyGuid, 0, null, out var legacyProfile).ThrowOnFailure();
            legacyProfile.AddProfileFilter(0, "((RES==;FRT<=30,1;SUT==))");
            PInvoke.MFCreateSensorProfileCollection(out var collection).ThrowOnFailure();
            collection.AddProfile(legacyProfile);
            MfAttrHelpers.SetUnknown(_attrs, PInvoke.MF_DEVICEMFT_SENSORPROFILE_COLLECTION, collection);
        }
        catch (Exception ex)
        {
            VCamDiag.Log($"SensorProfile warning: {ex.Message}");
        }

        _stream = new VirtualCamMediaStream(this, 0);
        _stream.GetStreamDescriptor(out var streamDesc);

        // Presentation descriptor starts deselected (FrameServer selects the stream inside Start()).
        PInvoke.MFCreatePresentationDescriptor([streamDesc], out _presentationDescriptor).ThrowOnFailure();
        PInvoke.MFCreateEventQueue(out _events).ThrowOnFailure();
        VCamDiag.Log("MediaSource created");
    }

    private void ThrowIfShutdown()
    {
        if (_shutdown) throw new COMException("Media source is shut down", MfEvents.HrMfShutdown);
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

    // ---- IMFMediaSource ----
    public void GetCharacteristics(out uint pdwCharacteristics)
    {
        lock (_gate) ThrowIfShutdown();
        pdwCharacteristics = (uint)MFMEDIASOURCE_CHARACTERISTICS.MFMEDIASOURCE_IS_LIVE;
    }

    public void CreatePresentationDescriptor(out IMFPresentationDescriptor ppPresentationDescriptor)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            _presentationDescriptor.Clone(out ppPresentationDescriptor);
        }
    }

    public void Start(IMFPresentationDescriptor pPresentationDescriptor, Guid* pguidTimeFormat, in PROPVARIANT pvarStartPosition)
    {
        if (pguidTimeFormat != null && *pguidTimeFormat != Guid.Empty)
            throw new COMException("Unsupported time format", MfEvents.HrInvalidArg);

        lock (_gate)
        {
            ThrowIfShutdown();
            VCamDiag.Log("MediaSource.Start enter");

            bool selected = true;
            IMFMediaType? selectedType = null;
            if (pPresentationDescriptor is not null)
            {
                pPresentationDescriptor.GetStreamDescriptorCount(out var count);
                if (count != 1) throw new COMException("Invalid stream count", MfEvents.HrInvalidArg);

                BOOL isSel = default;
                pPresentationDescriptor.GetStreamDescriptorByIndex(0, &isSel, out var sd);
                selected = isSel;
                try
                {
                    sd.GetMediaTypeHandler(out var handler);
                    try { handler.GetCurrentMediaType(out selectedType); }
                    finally { MfAttrHelpers.ReleaseCom(handler); }
                }
                finally { MfAttrHelpers.ReleaseCom(sd); }
            }

            BOOL curSel = default;
            _presentationDescriptor.GetStreamDescriptorByIndex(0, &curSel, out var ownSd);
            MfAttrHelpers.ReleaseCom(ownSd);
            bool thisSelected = curSel;

            MF_STREAM_STATE curState = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            _stream.GetStreamState(&curState);
            if (thisSelected && curState == MF_STREAM_STATE.MF_STREAM_STATE_STOPPED) thisSelected = false;
            else if (!thisSelected && curState != MF_STREAM_STATE.MF_STREAM_STATE_STOPPED) thisSelected = true;

            var guidNull = Guid.Empty;
            if (selected != thisSelected)
            {
                if (selected)
                {
                    _presentationDescriptor.SelectStream(0);
                    _events.QueueEventParamUnk(MfEvents.MENewStream, &guidNull, new HRESULT(0), _stream);
                    _stream.StartStream(selectedType);
                }
                else
                {
                    _presentationDescriptor.DeselectStream(0);
                    _stream.StopStream();
                }
            }
            else if (selected)
            {
                _events.QueueEventParamUnk(MfEvents.MEUpdatedStream, &guidNull, new HRESULT(0), _stream);
                _stream.StartStream(selectedType);
            }

            MfAttrHelpers.ReleaseCom(selectedType);

            var timePv = MfAttrHelpers.MakeInt64PropVariant(PInvoke.MFGetSystemTime());
            _events.QueueEventParamVar(MfEvents.MESourceStarted, &guidNull, new HRESULT(0), in timePv);
            VCamDiag.Log($"MediaSource.Start done (selected={selected})");
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            VCamDiag.Log("MediaSource.Stop");
            _stream.StopStream();
            _presentationDescriptor.DeselectStream(0);
            var guidNull = Guid.Empty;
            var timePv = MfAttrHelpers.MakeInt64PropVariant(PInvoke.MFGetSystemTime());
            _events.QueueEventParamVar(MfEvents.MESourceStopped, &guidNull, new HRESULT(0), in timePv);
        }
    }

    public void Pause()
    {
        // Live camera sources do not support Pause.
        throw new COMException("Live capture source cannot pause", MfEvents.HrMfInvalidStateTransition);
    }

    public void Shutdown()
    {
        lock (_gate)
        {
            if (_shutdown) return;
            _shutdown = true;
            VCamDiag.Log("MediaSource.Shutdown");
            _stream.ShutdownStream();
            try { _events.Shutdown(); } catch { }
            try { _attrs.DeleteAllItems(); } catch { }
        }
    }

    // ---- IMFMediaSourceEx ----
    public void GetSourceAttributes(out IMFAttributes ppAttributes)
    {
        lock (_gate) ThrowIfShutdown();
        ppAttributes = this;
    }

    public void GetStreamAttributes(uint dwStreamIdentifier, out IMFAttributes ppAttributes)
    {
        lock (_gate) ThrowIfShutdown();
        if (dwStreamIdentifier != 0) throw new COMException("Invalid stream id", MfEvents.HrMfInvalidStreamNumber);
        ppAttributes = _stream;
    }

    public void SetD3DManager(object pManager)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            VCamDiag.Log($"MediaSource.SetD3DManager ({pManager?.GetType().Name ?? "null"})");
            _stream.SetD3DManager(pManager);
        }
    }

    // ---- IMFGetService ----
    public void GetService(Guid* guidService, Guid* riid, out void* ppvObject)
    {
        ppvObject = null;
        throw new COMException("Interface not supported", MfEvents.HrNoInterface);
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

    // ---- IMFSampleAllocatorControl ----
    public void SetDefaultAllocator(uint dwOutputStreamID, object pAllocator)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            if (dwOutputStreamID != 0) throw new COMException("Invalid stream id", MfEvents.HrMfInvalidStreamNumber);
            VCamDiag.Log($"MediaSource.SetDefaultAllocator ({pAllocator?.GetType().Name ?? "null"})");
            _stream.SetAllocator(pAllocator);
        }
    }

    public void GetAllocatorUsage(uint dwOutputStreamID, out uint pdwInputStreamID, MFSampleAllocatorUsage* peUsage)
    {
        lock (_gate)
        {
            ThrowIfShutdown();
            if (dwOutputStreamID != 0) throw new COMException("Invalid stream id", MfEvents.HrMfInvalidStreamNumber);
            pdwInputStreamID = 0;
            // CRITICAL for Windows 11 FrameServer: always use FrameServer's provided cross-process sample allocator!
            if (peUsage != null) *peUsage = MFSampleAllocatorUsage.MFSampleAllocatorUsage_UsesProvidedAllocator;
        }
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
