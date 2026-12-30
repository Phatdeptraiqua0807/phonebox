using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PhoneBox.VirtualCam;

/// <summary>
/// Lock-free triple-buffered NV12 shared memory ring backed by a page-cached file in
/// <c>C:\ProgramData\PhoneBox\vcam\framebuf.bin</c> so Session 0 Windows FrameServer
/// (<c>NT AUTHORITY\LOCAL SERVICE</c>) and Session 1 non-elevated <c>PhoneBoxAgent.exe</c>
/// exchange 720p/1080p NV12 frames with zero <c>SeCreateGlobalPrivilege</c> requirement and zero marshalling copies.
/// </summary>
public sealed unsafe class VCamSharedRing : IDisposable
{
    public const uint MagicValue = 0x50425643; // "PBVC"
    public const int FormatVersion = 1;
    public const int HeaderSize = 256;
    public const int SlotHeaderSize = 32;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const int MaxNv12Bytes = MaxWidth * MaxHeight * 3 / 2; // 3,110,400
    public const int SlotStride = (SlotHeaderSize + MaxNv12Bytes + 4095) & ~4095; // 3,112,960
    public const int SlotCount = 3;
    public const long TotalFileBytes = HeaderSize + (long)SlotStride * SlotCount;

    public const string PipeName = "PhoneBoxVCamSignal";
    public static readonly Guid MediaSourceClsid = new("7A8E4B21-9C3D-4F18-B6E2-50484F4E4542");
    public const string FriendlyName = "PhoneBox Camera";

    public static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PhoneBox", "vcam");

    public static string DefaultRingPath => Path.Combine(DefaultDataDir, "framebuf.bin");

    // Header field byte offsets
    private const int OffMagic = 0;
    private const int OffVersion = 4;
    private const int OffWriteSeq = 8;
    private const int OffActiveSlot = 16;
    private const int OffWidth = 20;
    private const int OffHeight = 24;
    private const int OffFps = 28;
    private const int OffTimestampHns = 32;
    private const int OffProducerBeat = 40;
    private const int OffProducerState = 48; // 0=idle, 1=connecting, 2=live
    private const int OffConsumerActive = 52;
    private const int OffConsumerBeat = 56;
    private const int OffRequestedWidth = 64;
    private const int OffRequestedHeight = 68;

    // Per-slot header offsets
    private const int OffSlotSeq = 0;
    private const int OffSlotWidth = 8;
    private const int OffSlotHeight = 12;
    private const int OffSlotTimestampHns = 16;
    private const int OffSlotLength = 24;

    private FileStream? _fs;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _headerView;
    private byte* _basePtr;
    private readonly Lock _frameGate = new();
    private MemoryMappedViewAccessor? _frameView;
    private byte* _frameBasePtr;
    private bool _disposed;

    public bool IsOpen => _basePtr != null && !_disposed;
    public bool IsFrameViewMapped { get { lock (_frameGate) return _frameBasePtr != null && !_disposed; } }
    public string RingPath { get; }

    private VCamSharedRing(string path, bool initializeHeader)
    {
        RingPath = path;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            TryGrantSharedAcl(dir);
        }

        _fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, FileOptions.RandomAccess);
        if (_fs.Length < TotalFileBytes)
        {
            _fs.SetLength(TotalFileBytes);
        }
        TryGrantSharedAcl(path);

        // mapName: null avoids Global\ privilege restrictions while sharing OS RAM pages across Session 0 and Session 1.
        // Map ONLY the 4 KB header view at startup so idle RAM stays tiny; the 9.3 MB frame view is mapped on demand
        // when video frames are actually written or read, and unmapped via ReleaseFrameView() when camera stops.
        _mmf = MemoryMappedFile.CreateFromFile(_fs, mapName: null, TotalFileBytes, MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None, leaveOpen: true);
        _headerView = _mmf.CreateViewAccessor(0, 4096, MemoryMappedFileAccess.ReadWrite);
        byte* ptr = null;
        _headerView.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        _basePtr = ptr + _headerView.PointerOffset;

        if (initializeHeader)
        {
            var curMagic = Volatile.Read(ref *(uint*)(_basePtr + OffMagic));
            var curVer = Volatile.Read(ref *(int*)(_basePtr + OffVersion));
            if (curMagic != MagicValue || curVer != FormatVersion)
            {
                new Span<byte>(_basePtr, HeaderSize).Clear();
                Volatile.Write(ref *(int*)(_basePtr + OffVersion), FormatVersion);
                Volatile.Write(ref *(int*)(_basePtr + OffWidth), 1280);
                Volatile.Write(ref *(int*)(_basePtr + OffHeight), 720);
                Volatile.Write(ref *(int*)(_basePtr + OffFps), 30);
                Volatile.Write(ref *(uint*)(_basePtr + OffMagic), MagicValue);
            }
        }
    }

    private byte* EnsureFrameBaseLocked()
    {
        if (_disposed || _mmf is null) return null;
        if (_frameBasePtr != null) return _frameBasePtr;
        var view = _mmf.CreateViewAccessor(0, TotalFileBytes, MemoryMappedFileAccess.ReadWrite);
        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        _frameView = view;
        _frameBasePtr = ptr + view.PointerOffset;
        return _frameBasePtr;
    }

    /// <summary>Unmaps the 9.3 MB triple-buffered frame view while keeping the 4 KB control header mapped for Auto On-Demand.</summary>
    public void ReleaseFrameView()
    {
        lock (_frameGate)
        {
            if (_frameBasePtr != null && _frameView is not null)
            {
                try { _frameView.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                _frameBasePtr = null;
            }
            try { _frameView?.Dispose(); } catch { }
            _frameView = null;
        }
    }

    public static VCamSharedRing? TryOpen(string? path = null, bool initializeHeader = true)
    {
        try
        {
            return new VCamSharedRing(path ?? DefaultRingPath, initializeHeader);
        }
        catch
        {
            return null;
        }
    }

    public long WriteSeq => _basePtr == null ? 0 : Volatile.Read(ref *(long*)(_basePtr + OffWriteSeq));
    public int Width => _basePtr == null ? 1280 : Volatile.Read(ref *(int*)(_basePtr + OffWidth));
    public int Height => _basePtr == null ? 720 : Volatile.Read(ref *(int*)(_basePtr + OffHeight));
    public int Fps => _basePtr == null ? 30 : Volatile.Read(ref *(int*)(_basePtr + OffFps));
    public int ProducerState => _basePtr == null ? 0 : Volatile.Read(ref *(int*)(_basePtr + OffProducerState));
    public long ProducerHeartbeat => _basePtr == null ? 0 : Volatile.Read(ref *(long*)(_basePtr + OffProducerBeat));
    public int ConsumerActive => _basePtr == null ? 0 : Volatile.Read(ref *(int*)(_basePtr + OffConsumerActive));
    public long ConsumerHeartbeat => _basePtr == null ? 0 : Volatile.Read(ref *(long*)(_basePtr + OffConsumerBeat));
    public int RequestedWidth => _basePtr == null ? 0 : Volatile.Read(ref *(int*)(_basePtr + OffRequestedWidth));
    public int RequestedHeight => _basePtr == null ? 0 : Volatile.Read(ref *(int*)(_basePtr + OffRequestedHeight));

    public bool IsConsumerDemanding(long nowMs, int staleTimeoutMs = 4000)
    {
        if (_basePtr == null) return false;
        var active = Volatile.Read(ref *(int*)(_basePtr + OffConsumerActive));
        if (active <= 0) return false;
        var beat = Volatile.Read(ref *(long*)(_basePtr + OffConsumerBeat));
        return beat > 0 && nowMs - beat <= staleTimeoutMs;
    }

    public void SetProducerState(int state, int width = 0, int height = 0, int fps = 0)
    {
        if (_basePtr == null) return;
        if (width > 0) Volatile.Write(ref *(int*)(_basePtr + OffWidth), width);
        if (height > 0) Volatile.Write(ref *(int*)(_basePtr + OffHeight), height);
        if (fps > 0) Volatile.Write(ref *(int*)(_basePtr + OffFps), fps);
        // Clear heartbeat on idle (state==0) so FrameServer switches immediately to the standby frame instead of freezing on the last frame for 4s.
        Volatile.Write(ref *(long*)(_basePtr + OffProducerBeat), state == 0 ? 0 : Environment.TickCount64);
        Volatile.Write(ref *(int*)(_basePtr + OffProducerState), state);
    }

    public void UpdateConsumerDemand(bool active, int requestedWidth = 0, int requestedHeight = 0)
    {
        if (_basePtr == null) return;
        if (requestedWidth > 0) Volatile.Write(ref *(int*)(_basePtr + OffRequestedWidth), requestedWidth);
        if (requestedHeight > 0) Volatile.Write(ref *(int*)(_basePtr + OffRequestedHeight), requestedHeight);
        Volatile.Write(ref *(long*)(_basePtr + OffConsumerBeat), active ? Environment.TickCount64 : 0);
        Volatile.Write(ref *(int*)(_basePtr + OffConsumerActive), active ? 1 : 0);
    }

    public void PulseConsumerHeartbeat()
    {
        if (_basePtr == null) return;
        Volatile.Write(ref *(long*)(_basePtr + OffConsumerBeat), Environment.TickCount64);
        Volatile.Write(ref *(int*)(_basePtr + OffConsumerActive), 1);
    }

    /// <summary>Writes one NV12 frame into the next ring slot via direct unmanaged memory copy.</summary>
    public long WriteNv12(ReadOnlySpan<byte> nv12, int width, int height, int fps, long timestampHns)
    {
        if (_basePtr == null || _disposed) return 0;
        var expected = width * height * 3 / 2;
        if (width <= 0 || height <= 0 || expected > MaxNv12Bytes || nv12.Length < expected) return 0;

        lock (_frameGate)
        {
            var frameBase = EnsureFrameBaseLocked();
            if (frameBase == null) return 0;

            var nextSeq = Volatile.Read(ref *(long*)(_basePtr + OffWriteSeq)) + 1;
            var slot = (int)(nextSeq % SlotCount);
            var slotPtr = frameBase + HeaderSize + (long)slot * SlotStride;

            Volatile.Write(ref *(int*)(slotPtr + OffSlotWidth), width);
            Volatile.Write(ref *(int*)(slotPtr + OffSlotHeight), height);
            Volatile.Write(ref *(long*)(slotPtr + OffSlotTimestampHns), timestampHns);
            Volatile.Write(ref *(int*)(slotPtr + OffSlotLength), expected);

            fixed (byte* src = nv12)
            {
                Buffer.MemoryCopy(src, slotPtr + SlotHeaderSize, MaxNv12Bytes, expected);
            }

            Thread.MemoryBarrier();
            Volatile.Write(ref *(long*)(slotPtr + OffSlotSeq), nextSeq);
            Volatile.Write(ref *(int*)(_basePtr + OffWidth), width);
            Volatile.Write(ref *(int*)(_basePtr + OffHeight), height);
            Volatile.Write(ref *(int*)(_basePtr + OffFps), fps > 0 ? fps : 30);
            Volatile.Write(ref *(long*)(_basePtr + OffTimestampHns), timestampHns);
            Volatile.Write(ref *(int*)(_basePtr + OffActiveSlot), slot);
            Volatile.Write(ref *(long*)(_basePtr + OffProducerBeat), Environment.TickCount64);
            Volatile.Write(ref *(int*)(_basePtr + OffProducerState), 2);
            Volatile.Write(ref *(long*)(_basePtr + OffWriteSeq), nextSeq);
            return nextSeq;
        }
    }

    /// <summary>Reads the newest NV12 frame into <paramref name="dst"/> (zero-copy direct pointer copy).</summary>
    public bool TryReadLatestNv12(Span<byte> dst, out long seq, out int width, out int height, out long timestampHns)
    {
        seq = 0; width = 0; height = 0; timestampHns = 0;
        if (_basePtr == null || _disposed) return false;

        lock (_frameGate)
        {
            var frameBase = EnsureFrameBaseLocked();
            if (frameBase == null) return false;

            // Up to 2 attempts in case producer wrapped during copy (virtually impossible with 3 slots at 30fps).
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var curSeq = Volatile.Read(ref *(long*)(_basePtr + OffWriteSeq));
                if (curSeq <= 0) return false;
                var slot = Volatile.Read(ref *(int*)(_basePtr + OffActiveSlot));
                if ((uint)slot >= SlotCount) return false;

                var slotPtr = frameBase + HeaderSize + (long)slot * SlotStride;
                var sSeqBefore = Volatile.Read(ref *(long*)(slotPtr + OffSlotSeq));
                var w = Volatile.Read(ref *(int*)(slotPtr + OffSlotWidth));
                var h = Volatile.Read(ref *(int*)(slotPtr + OffSlotHeight));
                var ts = Volatile.Read(ref *(long*)(slotPtr + OffSlotTimestampHns));
                var len = Volatile.Read(ref *(int*)(slotPtr + OffSlotLength));

                if (w <= 0 || h <= 0 || len <= 0 || len > MaxNv12Bytes || len > dst.Length) return false;

                fixed (byte* d = dst)
                {
                    Buffer.MemoryCopy(slotPtr + SlotHeaderSize, d, dst.Length, len);
                }
                Thread.MemoryBarrier();
                var sSeqAfter = Volatile.Read(ref *(long*)(slotPtr + OffSlotSeq));
                if (sSeqBefore == sSeqAfter && sSeqAfter > 0)
                {
                    seq = sSeqAfter;
                    width = w;
                    height = h;
                    timestampHns = ts;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Reads directly into a native Media Foundation buffer pointer, scaling/centering if needed.</summary>
    public bool TryCopyLatestToBuffer(byte* dst, int dstWidth, int dstHeight, int dstStride, out long seq)
    {
        seq = 0;
        if (_basePtr == null || _disposed || dst == null) return false;
        var curSeq = Volatile.Read(ref *(long*)(_basePtr + OffWriteSeq));
        if (curSeq <= 0) return false;
        if (Volatile.Read(ref *(int*)(_basePtr + OffProducerState)) != 2) return false;
        var beat = Volatile.Read(ref *(long*)(_basePtr + OffProducerBeat));
        if (beat <= 0 || Environment.TickCount64 - beat > 4000) return false;

        lock (_frameGate)
        {
            var frameBase = EnsureFrameBaseLocked();
            if (frameBase == null) return false;

            var slot = Volatile.Read(ref *(int*)(_basePtr + OffActiveSlot));
            if ((uint)slot >= SlotCount) return false;
            var slotPtr = frameBase + HeaderSize + (long)slot * SlotStride;
            var srcW = Volatile.Read(ref *(int*)(slotPtr + OffSlotWidth));
            var srcH = Volatile.Read(ref *(int*)(slotPtr + OffSlotHeight));
            var srcLen = Volatile.Read(ref *(int*)(slotPtr + OffSlotLength));
            if (srcW <= 0 || srcH <= 0 || srcLen < srcW * srcH * 3 / 2) return false;

            var srcPtr = slotPtr + SlotHeaderSize;
            if (srcW == dstWidth && srcH == dstHeight && dstStride == dstWidth)
            {
                Buffer.MemoryCopy(srcPtr, dst, dstWidth * dstHeight * 3 / 2, dstWidth * dstHeight * 3 / 2);
                seq = curSeq;
                return true;
            }

            if (srcW == dstWidth && srcH == dstHeight)
            {
                // Same dimensions, padded stride: copy row-by-row.
                for (var y = 0; y < dstHeight; y++)
                    Buffer.MemoryCopy(srcPtr + (long)y * srcW, dst + (long)y * dstStride, dstStride, dstWidth);
                var srcUv = srcPtr + (long)srcW * srcH;
                var dstUv = dst + (long)dstStride * dstHeight;
                for (var y = 0; y < dstHeight / 2; y++)
                    Buffer.MemoryCopy(srcUv + (long)y * srcW, dstUv + (long)y * dstStride, dstStride, dstWidth);
                seq = curSeq;
                return true;
            }

            // Fast nearest-neighbor NV12 rescale when client negotiated a different size (e.g. 720p stream into 1080p pin or vice versa).
            var srcUvBase = srcPtr + (long)srcW * srcH;
            var dstUvBase = dst + (long)dstStride * dstHeight;
            for (var y = 0; y < dstHeight; y++)
            {
                var sy = y * srcH / dstHeight;
                var sRow = srcPtr + (long)sy * srcW;
                var dRow = dst + (long)y * dstStride;
                for (var x = 0; x < dstWidth; x++)
                    dRow[x] = sRow[x * srcW / dstWidth];
            }
            var halfDstH = dstHeight / 2;
            var halfSrcH = srcH / 2;
            var halfDstW = dstWidth / 2;
            var halfSrcW = srcW / 2;
            for (var y = 0; y < halfDstH; y++)
            {
                var sy = y * halfSrcH / halfDstH;
                var sRow = srcUvBase + (long)sy * srcW;
                var dRow = dstUvBase + (long)y * dstStride;
                for (var x = 0; x < halfDstW; x++)
                {
                    var sx = (x * halfSrcW / halfDstW) * 2;
                    var dx = x * 2;
                    dRow[dx] = sRow[sx];
                    dRow[dx + 1] = sRow[sx + 1];
                }
            }
            seq = curSeq;
            return true;
        }
    }

    /// <summary>Fills a clean dark neutral-slate NV12 placeholder frame while the phone camera wakes (~300ms).</summary>
    public static void FillStandbyNv12(byte* dst, int width, int height, int stride)
    {
        if (dst == null) return;
        // Y = 22 (deep charcoal), UV = 128 (neutral chroma)
        for (var y = 0; y < height; y++)
            Unsafe.InitBlockUnaligned(dst + (long)y * stride, 22, (uint)width);
        var uvBase = dst + (long)stride * height;
        for (var y = 0; y < height / 2; y++)
            Unsafe.InitBlockUnaligned(uvBase + (long)y * stride, 128, (uint)width);
    }

    private static void TryGrantSharedAcl(string path)
    {
        try
        {
            var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                var sec = di.GetAccessControl();
                sec.AddAccessRule(new FileSystemAccessRule(localService, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(sec);
            }
            else if (File.Exists(path))
            {
                var fi = new FileInfo(path);
                var sec = fi.GetAccessControl();
                sec.AddAccessRule(new FileSystemAccessRule(localService, FileSystemRights.Modify, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, AccessControlType.Allow));
                fi.SetAccessControl(sec);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseFrameView();
        if (_basePtr != null && _headerView != null)
        {
            try { _headerView.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            _basePtr = null;
        }
        try { _headerView?.Dispose(); } catch { }
        try { _mmf?.Dispose(); } catch { }
        try { _fs?.Dispose(); } catch { }
        _headerView = null;
        _mmf = null;
        _fs = null;
    }
}
