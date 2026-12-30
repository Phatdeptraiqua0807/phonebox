using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// Writes NV12 frames directly into OBS Studio's Windows Virtual Camera shared memory queue
/// (<c>OBSVirtualCamVideo</c>, matching <c>plugins/win-dshow/shared-memory-queue.c</c>), exposing the phone's
/// camera as the DirectShow webcam "OBS Virtual Camera" without opening OBS Studio.
/// Uses direct unmanaged pointer copy (<c>Buffer.MemoryCopy</c>) for zero marshalling overhead, and serves as
/// automatic fallback whenever the Windows 11 Native Virtual Camera (<c>PhoneBox Camera</c>) is not registered yet.
/// </summary>
internal sealed unsafe class ObsVirtualCamWriter : IDisposable
{
    private const string SharedMemoryName = "OBSVirtualCamVideo";
    private const int FrameHeaderSize = 32;
    private const uint StateStarting = 1;
    private const uint StateReady = 2;
    private const uint StateStopping = 3;

    // Exact field offsets of OBS's `struct queue_header` (MSVC x64/x86 alignment):
    // 0: write_idx, 4: read_idx, 8: state, 12..20: offsets[3], 24: type, 28: cx, 32: cy,
    // [36..39 pad], 40: interval (uint64), 48..79: reserved[8] -> sizeof = 80 -> aligned(32) = 96.
    private const int OffWriteIdx = 0;
    private const int OffReadIdx = 4;
    private const int OffState = 8;
    private const int OffOffsets = 12;
    private const int OffType = 24;
    private const int OffCx = 28;
    private const int OffCy = 32;
    private const int OffInterval = 40;
    private const int HeaderAlignedSize = 96;

    private readonly int _width;
    private readonly int _height;
    private readonly int _frameSize;
    private readonly int[] _offsets = new int[3];
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private byte* _ptr;
    private uint _writeIdx;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public bool IsActive => _ptr != null && !_disposed;

    private ObsVirtualCamWriter(int width, int height, int fps)
    {
        _width = width;
        _height = height;
        _frameSize = width * height * 3 / 2;

        var size = HeaderAlignedSize;
        for (var i = 0; i < 3; i++)
        {
            _offsets[i] = size;
            size += _frameSize + FrameHeaderSize;
            size = (size + 31) & ~31;
        }

#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // Refuse to clobber an active OBS Studio Virtual Camera session.
            try
            {
                using var existing = MemoryMappedFile.OpenExisting(SharedMemoryName, MemoryMappedFileRights.Read);
                return;
            }
            catch (FileNotFoundException) { }
            catch (UnauthorizedAccessException) { return; }

            _mmf = MemoryMappedFile.CreateNew(SharedMemoryName, size, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, size, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _ptr = p + _view.PointerOffset;

            new Span<byte>(_ptr, HeaderAlignedSize).Clear();
            *(uint*)(_ptr + OffState) = StateStarting;
            *(uint*)(_ptr + OffOffsets) = (uint)_offsets[0];
            *(uint*)(_ptr + OffOffsets + 4) = (uint)_offsets[1];
            *(uint*)(_ptr + OffOffsets + 8) = (uint)_offsets[2];
            *(uint*)(_ptr + OffType) = 0u;
            *(uint*)(_ptr + OffCx) = (uint)width;
            *(uint*)(_ptr + OffCy) = (uint)height;
            *(ulong*)(_ptr + OffInterval) = (ulong)(10_000_000L / Math.Max(1, fps));
            Thread.MemoryBarrier();
        }
        catch
        {
            Dispose();
        }
#endif
    }

    public static ObsVirtualCamWriter? TryCreate(int width, int height, int fps)
    {
        var w = new ObsVirtualCamWriter(width, height, fps);
        if (!w.IsActive)
        {
            w.Dispose();
            return null;
        }
        return w;
    }

    public void WriteNv12(ReadOnlySpan<byte> nv12)
    {
        var ptr = _ptr;
        if (ptr == null || _disposed || nv12.Length < _frameSize) return;
        var inc = ++_writeIdx;
        var slot = (int)(inc % 3);
        var baseOff = _offsets[slot];
        var tsNs = (ulong)((double)Stopwatch.GetTimestamp() * 1_000_000_000.0 / Stopwatch.Frequency);

        Volatile.Write(ref *(uint*)(ptr + OffWriteIdx), inc);
        *(ulong*)(ptr + baseOff) = tsNs;
        fixed (byte* src = nv12)
        {
            Buffer.MemoryCopy(src, ptr + baseOff + FrameHeaderSize, _frameSize, _frameSize);
        }
        Thread.MemoryBarrier();
        Volatile.Write(ref *(uint*)(ptr + OffReadIdx), inc);
        Volatile.Write(ref *(uint*)(ptr + OffState), StateReady);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_ptr != null)
            {
                Volatile.Write(ref *(uint*)(_ptr + OffState), StateStopping);
                Thread.MemoryBarrier();
            }
        }
        catch { }
        if (_ptr != null && _view != null)
        {
            try { _view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
            _ptr = null;
        }
        try { _view?.Dispose(); } catch { }
        try { _mmf?.Dispose(); } catch { }
        _view = null;
        _mmf = null;
    }

    /// <summary>
    /// Fast in-process NV12 -> downsampled JPEG converter for fallback preview (runs off the frame reader loop).
    /// </summary>
    public static byte[]? Nv12ToJpeg(byte[] nv12, int width, int height, int downscale = 2, bool mirror = false, long quality = 74)
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return null;
        var expected = width * height * 3 / 2;
        if (nv12.Length < expected || downscale < 1) return null;
        var dw = Math.Max(2, width / downscale);
        var dh = Math.Max(2, height / downscale);
        var yPlaneSize = width * height;
        try
        {
            using var bmp = new System.Drawing.Bitmap(dw, dh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var rect = new System.Drawing.Rectangle(0, 0, dw, dh);
            var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                var stride = data.Stride;
                var scan0 = (byte*)data.Scan0;
                fixed (byte* src = nv12)
                {
                    for (var dy = 0; dy < dh; dy++)
                    {
                        var sy = dy * downscale;
                        var yRow = src + sy * width;
                        var uvRow = src + yPlaneSize + (sy >> 1) * width;
                        var dstRow = scan0 + dy * stride;
                        for (var dx = 0; dx < dw; dx++)
                        {
                            var sx = (mirror ? (dw - 1 - dx) : dx) * downscale;
                            var yVal = yRow[sx];
                            var uvIdx = sx & ~1;
                            var uVal = uvRow[uvIdx] - 128;
                            var vVal = uvRow[uvIdx + 1] - 128;
                            var c = yVal - 16;
                            if (c < 0) c = 0;
                            var r = (298 * c + 409 * vVal + 128) >> 8;
                            var g = (298 * c - 100 * uVal - 208 * vVal + 128) >> 8;
                            var b = (298 * c + 516 * uVal + 128) >> 8;
                            var o = dx * 3;
                            dstRow[o] = (byte)(b < 0 ? 0 : b > 255 ? 255 : b);
                            dstRow[o + 1] = (byte)(g < 0 ? 0 : g > 255 ? 255 : g);
                            dstRow[o + 2] = (byte)(r < 0 ? 0 : r > 255 ? 255 : r);
                        }
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            using var ms = new MemoryStream(24 * 1024);
            var codec = JpegCodec;
            if (codec is not null)
            {
                using var ep = new System.Drawing.Imaging.EncoderParameters(1);
                ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(ms, codec, ep);
            }
            else
            {
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            }
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
#else
        return null;
#endif
    }

#if WINDOWS
    private static readonly System.Drawing.Imaging.ImageCodecInfo? JpegCodec =
        System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
#endif
}
