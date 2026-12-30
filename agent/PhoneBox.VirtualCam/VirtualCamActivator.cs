using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;

namespace PhoneBox.VirtualCam;

/// <summary>
/// COM Activator (<see cref="IMFActivate"/>) registered in HKLM via <c>regsvr32 PhoneBox.VirtualCam.comhost.dll</c>
/// and loaded by the Windows 11 Camera Frame Server (<c>svchost.exe</c> / <c>LOCAL SERVICE</c>).
/// Creates a fresh <see cref="VirtualCamMediaSource"/> per activation so reopening the camera across apps
/// (OBS, Windows Camera, Teams, Discord, Chrome) never reuses a shut-down media source.
/// </summary>
[ComVisible(true)]
[Guid("7A8E4B21-9C3D-4F18-B6E2-50484F4E4542")]
[ClassInterface(ClassInterfaceType.None)]
public sealed unsafe class VirtualCamActivator : IMFActivate, IMFAttributes
{
    private readonly IMFAttributes _attrs;

    public VirtualCamActivator()
    {
        PInvoke.MFCreateAttributes(out _attrs, 8).ThrowOnFailure();
        SetDefaultAttributes(_attrs);
        VCamDiag.Log("Activator created");
    }

    internal static void SetDefaultAttributes(IMFAttributes attrs)
    {
        MfAttrHelpers.SetUInt32(attrs, PInvoke.MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1);
        MfAttrHelpers.SetGuid(attrs, PInvoke.MFT_TRANSFORM_CLSID_Attribute, VCamSharedRing.MediaSourceClsid);
    }

    public void ActivateObject(Guid* riid, out void* ppv)
    {
        ppv = null;
        if (riid == null) throw new COMException("Null riid", unchecked((int)0x80004003));
        var iid = *riid;
        VCamDiag.Log($"ActivateObject riid={iid:B}");

        if (iid != typeof(IMFMediaSourceEx).GUID && iid != typeof(IMFMediaSource).GUID && iid != typeof(IMFAttributes).GUID)
        {
            throw new COMException($"Interface {iid} not supported", unchecked((int)0x80004002)); // E_NOINTERFACE
        }

        // Always create a fresh MediaSource per FrameServer activation (previous ones may have been ShutDown).
        var src = new VirtualCamMediaSource(_attrs);
        var unk = Marshal.GetIUnknownForObject(src);
        try
        {
            var hr = Marshal.QueryInterface(unk, in iid, out var iface);
            if (hr < 0) throw new COMException($"Interface {iid} not supported", hr);
            ppv = (void*)iface;
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public void ShutdownObject()
    {
        VCamDiag.Log("Activator.ShutdownObject");
    }

    public void DetachObject()
    {
        VCamDiag.Log("Activator.DetachObject");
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
