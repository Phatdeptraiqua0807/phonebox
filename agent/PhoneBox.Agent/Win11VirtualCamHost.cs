#if WINDOWS
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using PhoneBox.VirtualCam;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PhoneBox.Agent;

/// <summary>
/// Manages the Windows 11 Native Virtual Camera (<c>PhoneBox Camera</c>) via <c>MFCreateVirtualCamera</c>,
/// hosts the cross-session <see cref="VCamSharedRing"/> + Named Pipe server (<c>\\.\pipe\PhoneBoxVCamSignal</c>),
/// and notifies <see cref="PhoneWebcam"/> in &lt;1 ms whenever any Windows app (Windows Camera, New Teams,
/// Discord, Zoom, Chrome, OBS) opens or closes the virtual camera for true Auto On-Demand wake.
/// </summary>
public sealed class Win11VirtualCamHost : IDisposable
{
    private const uint MfVersion = 0x00020070;

    private readonly ILogger<Win11VirtualCamHost> _log;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<int, NamedPipeServerStream> _clients = new();
    private readonly CancellationTokenSource _cts = new();

    private VCamSharedRing? _ring;
    private IMFVirtualCamera? _vcam;
    private bool _mfStarted;
    private int _nextClientId;
    private volatile bool _registered;
    private volatile bool _started;
    private volatile string? _error;
    private volatile bool _pipeConsumerActive;

    public event Action<bool, int, int>? ConsumerDemandChanged;

    public Win11VirtualCamHost(ILogger<Win11VirtualCamHost> log)
    {
        _log = log;
    }

    public bool IsComRegistered => _registered;
    public bool IsStarted => _started;
    public string? LastError => _error;

    public bool IsConsumerDemanding
    {
        get
        {
            if (_pipeConsumerActive) return true;
            var ring = _ring;
            return ring is not null && ring.IsConsumerDemanding(Environment.TickCount64, staleTimeoutMs: 4000);
        }
    }

    public (int Width, int Height) RequestedResolution =>
        _ring is { } r ? (r.RequestedWidth, r.RequestedHeight) : (0, 0);

    public static bool CheckComRegistration()
    {
        try
        {
            var clsidKey = $@"CLSID\{VCamSharedRing.MediaSourceClsid:B}\InprocServer32";
            using var k = Registry.ClassesRoot.OpenSubKey(clsidKey);
            var dll = k?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(dll) && File.Exists(dll);
        }
        catch
        {
            return false;
        }
    }

    public bool TryStart()
    {
        lock (_gate)
        {
            if (_started) return true;
            _registered = CheckComRegistration();
            _ring ??= VCamSharedRing.TryOpen(initializeHeader: true);
            if (_ring is null)
            {
                _error = "Could not open virtual camera shared ring in ProgramData\\PhoneBox\\vcam";
                return false;
            }

            StartPipeServerLocked();

            if (!_registered)
            {
                _error = "PhoneBox Camera COM server not registered yet (run setup-phone-media-drivers.ps1 once as Admin)";
                return false;
            }

            try
            {
                if (!_mfStarted)
                {
                    PInvoke.MFStartup(MfVersion, 0).ThrowOnFailure();
                    _mfStarted = true;
                }

                var clsid = VCamSharedRing.MediaSourceClsid.ToString("B").ToUpperInvariant();
                var hr = PInvoke.MFCreateVirtualCamera(
                    MFVirtualCameraType.MFVirtualCameraType_SoftwareCameraSource,
                    MFVirtualCameraLifetime.MFVirtualCameraLifetime_Session,
                    MFVirtualCameraAccess.MFVirtualCameraAccess_CurrentUser,
                    VCamSharedRing.FriendlyName,
                    clsid,
                    ReadOnlySpan<Guid>.Empty,
                    out var vcam);

                if (hr.Failed || vcam is null)
                {
                    _error = $"MFCreateVirtualCamera failed: 0x{hr.Value:X8}";
                    _log.LogWarning("win11 vcam: {Err}", _error);
                    return false;
                }

                vcam.Start(null);
                _vcam = vcam;
                _started = true;
                _error = null;
                _log.LogInformation("win11 vcam: started native Windows 11 virtual camera \"{Name}\" ({Clsid})",
                    VCamSharedRing.FriendlyName, clsid);
                return true;
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                _log.LogWarning("win11 vcam: failed to start ({Msg})", ex.Message);
                return false;
            }
        }
    }

    public void SetProducerState(int state, int width = 0, int height = 0, int fps = 0)
    {
        _ring?.SetProducerState(state, width, height, fps);
    }

    public void ReleaseFrameMapping()
    {
        _ring?.ReleaseFrameView();
    }

    public void WriteNv12Frame(ReadOnlySpan<byte> nv12, int width, int height, int fps, long timestampHns)
    {
        // Lock-free write directly to shared ring; never do blocking Named Pipe writes on the video decode thread.
        _ring?.WriteNv12(nv12, width, height, fps, timestampHns);
    }

    private bool _pipeStarted;
    private void StartPipeServerLocked()
    {
        if (_pipeStarted) return;
        _pipeStarted = true;
        _ = Task.Run(() => AcceptPipeLoopAsync(_cts.Token), _cts.Token);
    }

    private async Task AcceptPipeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                var ps = new PipeSecurity();
                ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null),
                    PipeAccessRights.ReadWrite, AccessControlType.Allow));
                ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    PipeAccessRights.FullControl, AccessControlType.Allow));
                ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    PipeAccessRights.ReadWrite, AccessControlType.Allow));

                server = NamedPipeServerStreamAcl.Create(
                    VCamSharedRing.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 256,
                    outBufferSize: 256,
                    ps);

                await server.WaitForConnectionAsync(ct);
                var id = Interlocked.Increment(ref _nextClientId);
                var client = server;
                server = null;
                _ = Task.Run(() => HandlePipeClientAsync(id, client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogDebug("win11 vcam pipe accept: {Msg}", ex.Message);
                try { server?.Dispose(); } catch { }
                try { await Task.Delay(300, ct); } catch { break; }
            }
        }
    }

    private async Task HandlePipeClientAsync(int id, NamedPipeServerStream pipe, CancellationToken ct)
    {
        _clients[id] = pipe;
        var buf = new byte[16];
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(2000);
            var n = await pipe.ReadAsync(buf, readCts.Token);
            for (var i = 0; i < n; i++)
            {
                if (buf[i] == 0x01)
                {
                    _pipeConsumerActive = true;
                    var (rw, rh) = RequestedResolution;
                    ConsumerDemandChanged?.Invoke(true, rw, rh);
                }
                else if (buf[i] == 0x02)
                {
                    _pipeConsumerActive = false;
                    ConsumerDemandChanged?.Invoke(false, 0, 0);
                }
            }
        }
        catch { }
        finally
        {
            _clients.TryRemove(id, out _);
            try { pipe.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        foreach (var kv in _clients)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _clients.Clear();

        lock (_gate)
        {
            _started = false;
            if (_vcam is not null)
            {
                try { _vcam.Stop(); } catch { }
                try { _vcam.Shutdown(); } catch { }
                try { Marshal.ReleaseComObject(_vcam); } catch { }
                _vcam = null;
            }
            if (_mfStarted)
            {
                try { PInvoke.MFShutdown(); } catch { }
                _mfStarted = false;
            }
            try { _ring?.SetProducerState(0); } catch { }
            try { _ring?.Dispose(); } catch { }
            _ring = null;
        }
        _cts.Dispose();
    }
}
#endif
