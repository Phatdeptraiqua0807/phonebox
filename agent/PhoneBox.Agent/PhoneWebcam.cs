using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace PhoneBox.Agent;

/// <summary>
/// Turns the connected Android phone into a native Windows 11 Virtual Camera ("PhoneBox Camera" via
/// <c>MFCreateVirtualCamera</c>, with automatic fallback to "OBS Virtual Camera").
/// Primary path receives low-latency H.264 Annex-B frames from the PhoneBox Android app's native Camera2
/// streamer over USB (1080p30) or Wi-Fi (720p30), decodes them in-process with GPU Media Foundation
/// (<see cref="MfH264Decoder"/> — zero <c>ffmpeg.exe</c>), and supports true Auto On-Demand: when any Windows
/// app opens "PhoneBox Camera", the phone wakes in ~300 ms and shuts off completely 4 s after the app closes.
/// </summary>
public sealed class PhoneWebcam : BackgroundService
{
    private const string RemoteJarPath = "/data/local/tmp/c.jar";
    private const int FallbackWidth = 1280;
    private const int FallbackHeight = 720;
    private const int Fps = 30;
    private const int PreviewIntervalMs = 100;
    private const int AutoIdleReleaseMs = 4000;

    private readonly ConfigStore _cfg;
    private readonly AdbReverse? _adb;
    private readonly PrivacyMonitor _privacy;
    private readonly PhoneMediaHub _mediaHub;
#if WINDOWS
    private readonly Win11VirtualCamHost? _win11Vcam;
    private MfH264Decoder? _decoder;
#endif
    private readonly ILogger<PhoneWebcam> _log;
    private readonly Lock _gate = new();
    private readonly Lock _decodeGate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    private volatile bool _manualEnabled;
    private volatile bool _autoDemanded;
    private volatile bool _suppressedByUser;
    private volatile string _facing = "front";
    private volatile bool _viewfinder = true;
    private volatile bool _mirror = true;
    private volatile string _state = "off";
    private volatile string? _error;
    private volatile bool _virtualCam;
    private volatile string _virtualCamKind = "none"; // "win11", "obs", "none"
    private volatile string _transportMode = "native"; // "native", "scrcpy"
    private volatile bool _hwDecoded;
    private volatile bool _restartRequested;
    private volatile int _activeRotationCw;
    private volatile int _streamWidth = 1280;
    private volatile int _streamHeight = 720;
    private volatile int _rotationOverride = -1; // -1 = auto, else 0/90/180/270
    private bool? _mirrorOverride; // null = auto, else forced mirror/no-mirror
    private long _lastConsumerDemandAt;
    private long _lastNativeFrameAt;
    private long _sessionStartedAt;
    private long _firstFrameMs = -1;
    private long _lastDecodeUs;
    private long _lastPreviewPollAt;
    private long _lastKeyFrameReqAt;
    private readonly Channel<(MediaPacketHeader Hdr, byte[] Buf, int Len)> _videoQueue =
        Channel.CreateBounded<(MediaPacketHeader, byte[], int)>(new BoundedChannelOptions(2)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

    private byte[]? _nv12WorkBuf;
    private byte[]? _previewCopyBuf;
    private int _previewEncoding;
    private ObsVirtualCamWriter? _obsVcam;
    private byte[]? _phoneJpeg;
    private long _phoneSeq;
    private long _phoneFrameAt;

    // Cached scrcpy fallback metadata (avoid redundant SHA-256 & dumpsys on fallback)
    private string? _verifiedServerKey;
    private readonly HashSet<string> _pushedFallbackSerials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sensorOrientations = new(StringComparer.Ordinal);

    // On-demand preview of the PC's own physical webcam when another Windows app uses it while Phone Webcam is off.
    private Process? _pcCamProc;
    private byte[]? _pcJpeg;
    private long _pcSeq;
    private long _pcFrameAt;
    private long _pcWantedUntil;
    private volatile string _pcCamState = "off";
    private string? _cachedPcCamName;
    private bool _pcCamLookedUp;

    public PhoneWebcam(
        ConfigStore cfg,
        AdbReverse adb,
        PrivacyMonitor privacy,
        PhoneMediaHub mediaHub,
#if WINDOWS
        Win11VirtualCamHost win11Vcam,
#endif
        ILogger<PhoneWebcam> log)
    {
        _cfg = cfg;
        _adb = adb;
        _privacy = privacy;
        _mediaHub = mediaHub;
#if WINDOWS
        _win11Vcam = win11Vcam;
        _win11Vcam.ConsumerDemandChanged += OnWin11ConsumerDemand;
#endif
        _log = log;
        _viewfinder = cfg.Get().PhoneWebcam.Viewfinder;
        _facing = cfg.Get().PhoneWebcam.Facing == "back" ? "back" : "front";
        _rotationOverride = cfg.Get().PhoneWebcam.RotationOverride;
        _mirrorOverride = cfg.Get().PhoneWebcam.MirrorOverride;
        _mirror = _mirrorOverride ?? true;
        _mediaHub.DecodeMsProvider = () => Interlocked.Read(ref _lastDecodeUs) / 1000.0;
        _mediaHub.VideoPacketReceived += OnNativeVideoPacket;
    }

    public bool Enabled => _manualEnabled || _autoDemanded;
    public bool ManualEnabled => _manualEnabled;
    public bool AutoDemanded => _autoDemanded;
    public string Facing => _facing;
    public bool Viewfinder => _viewfinder;
    public string State => _state;

    public object Snapshot()
    {
        long seq;
        bool hasFrame;
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (Enabled)
            {
                seq = _phoneSeq;
                hasFrame = (_phoneJpeg is not null && now - _phoneFrameAt <= 5000) || (now - Interlocked.Read(ref _lastNativeFrameAt) <= 3000);
            }
            else
            {
                seq = _pcSeq;
                hasFrame = _pcJpeg is not null && now - _pcFrameAt <= 5000;
            }
        }
        var cfgCam = _cfg.Get().PhoneWebcam;
#if WINDOWS
        var win11Reg = _win11Vcam?.IsComRegistered ?? false;
        var win11Active = _win11Vcam?.IsStarted ?? false;
        var win11Err = _win11Vcam?.LastError;
#else
        var win11Reg = false;
        var win11Active = false;
        string? win11Err = null;
#endif
        return new
        {
            enabled = Enabled,
            manual = _manualEnabled,
            autoDemanded = _autoDemanded,
            autoOnDemand = cfgCam.AutoOnDemand,
            suppressed = _suppressedByUser,
            consumerActive =
#if WINDOWS
                _win11Vcam?.IsConsumerDemanding ?? false,
#else
                false,
#endif
            state = _state,
            facing = _facing,
            viewfinder = _viewfinder,
            quality = cfgCam.Quality,
            route = _mediaHub.ActiveRoute,
            directLane = _mediaHub.DirectLane,
            transport = _transportMode,
            width = _streamWidth,
            height = _streamHeight,
            fps = _mediaHub.ActualFps,
            kbps = _mediaHub.VideoKbps,
            hwDecode = _hwDecoded,
            decodeMs = Math.Round(Interlocked.Read(ref _lastDecodeUs) / 1000.0, 2),
            startupMs = Interlocked.Read(ref _firstFrameMs),
            virtualCam = _virtualCam || win11Active,
            virtualCamKind = win11Active ? "win11" : _virtualCamKind,
            win11Registered = win11Reg,
            win11Active,
            win11Error = win11Err,
            rotation = _activeRotationCw,
            mirrored = _mirror,
            hasFrame,
            frameSeq = seq,
            error = _error,
            pcCamState = _pcCamState,
        };
    }

    public object SetEnabled(bool? on = null, string? facing = null)
    {
        var next = on ?? !Enabled;
        if (facing is "front" or "back" && _facing != facing)
        {
            _facing = facing;
        }
        if (next)
        {
            _suppressedByUser = false;
            _manualEnabled = true;
            _error = null;
            StopPcCam();
            Interlocked.Exchange(ref _sessionStartedAt, Environment.TickCount64);
            Interlocked.Exchange(ref _firstFrameMs, -1);
            if (_state != "live") _state = "connecting";
        }
        else
        {
            var consumerActive = _autoDemanded;
#if WINDOWS
            consumerActive |= _win11Vcam?.IsConsumerDemanding ?? false;
            _win11Vcam?.SetProducerState(0);
#endif
            _manualEnabled = false;
            _autoDemanded = false;
            // If a Windows app (OBS/Teams/Camera) is currently holding PhoneBox Camera, suppress Auto On-Demand
            // until that consumer actually closes, so tapping Turn Off stays off instead of immediately waking back up.
            _suppressedByUser = consumerActive;
            Interlocked.Exchange(ref _lastConsumerDemandAt, consumerActive ? Environment.TickCount64 : 0);
            _state = "off";
            _error = null;
            lock (_gate) { _phoneJpeg = null; }
        }
        PushDemandNow(forceKeyFrame: next);
        SignalWake();
        StateSignal.Poke();
        return Snapshot();
    }

    public object SetFacing(string? facing = null)
    {
        var next = facing is "front" or "back" ? facing : (_facing == "front" ? "back" : "front");
        if (_facing != next)
        {
            _facing = next;
            if (Enabled)
            {
                // Native Android switches Camera2 lens in ~200 ms without tearing down the WebSocket or virtual cam.
                if (_transportMode == "scrcpy") _restartRequested = true;
                PushDemandNow(forceKeyFrame: true);
                SignalWake();
            }
            StateSignal.Poke();
        }
        return Snapshot();
    }

    public object SetViewfinder(bool? on = null)
    {
        _viewfinder = on ?? !_viewfinder;
        if (Enabled) PushDemandNow(forceKeyFrame: false);
        StateSignal.Poke();
        return Snapshot();
    }

    public object SetMirror(bool? on = null)
    {
        _mirror = on ?? !_mirror;
        if (Enabled) PushDemandNow(forceKeyFrame: false);
        StateSignal.Poke();
        return Snapshot();
    }

    public object SetQuality(string? quality)
    {
        var norm = (quality ?? "auto").Trim().ToLowerInvariant();
        if (norm is not ("auto" or "720p" or "1080p" or "fast" or "stable" or "quality")) norm = "auto";
        _cfg.SetPhoneWebcamQuality(norm);
        if (Enabled) PushDemandNow(forceKeyFrame: true);
        StateSignal.Poke();
        return Snapshot();
    }

    public (int Status, byte[]? Jpeg, long Seq, string Source) GetPreviewFrame(long? afterSeq = null)
    {
        var now = Environment.TickCount64;
        if (Enabled)
        {
            Interlocked.Exchange(ref _lastPreviewPollAt, now);
            lock (_gate)
            {
                if (_phoneJpeg is null || now - _phoneFrameAt > 5000)
                    return (404, null, _phoneSeq, "phone");
                if (afterSeq is { } s && s == _phoneSeq)
                    return (204, null, _phoneSeq, "phone");
                return (200, _phoneJpeg, _phoneSeq, "phone");
            }
        }

        if (_privacy.Snapshot()?.Camera == true)
        {
            // When the active Windows camera is our own virtual camera (which the user explicitly turned off),
            // do not hijack the panel with a fallback PC-webcam probe.
#if WINDOWS
            if (_suppressedByUser || (_win11Vcam?.IsConsumerDemanding ?? false))
            {
                StopPcCam();
                return (404, null, 0, "none");
            }
#endif
            Interlocked.Exchange(ref _pcWantedUntil, now + 6000);
            EnsurePcCamRunning();
            lock (_gate)
            {
                if (_pcJpeg is null || now - _pcFrameAt > 5000)
                    return (404, null, _pcSeq, "pc");
                if (afterSeq is { } s && s == _pcSeq)
                    return (204, null, _pcSeq, "pc");
                return (200, _pcJpeg, _pcSeq, "pc");
            }
        }

        StopPcCam();
        return (404, null, 0, "none");
    }

#if WINDOWS
    private void OnWin11ConsumerDemand(bool active, int reqW, int reqH)
    {
        if (!_cfg.Get().PhoneWebcam.AutoOnDemand) return;
        var now = Environment.TickCount64;
        if (active)
        {
            Interlocked.Exchange(ref _lastConsumerDemandAt, now);
            if (_suppressedByUser) return;
            if (!_autoDemanded)
            {
                _autoDemanded = true;
                StopPcCam();
                Interlocked.Exchange(ref _sessionStartedAt, now);
                Interlocked.Exchange(ref _firstFrameMs, -1);
                if (_state != "live") _state = "connecting";
                _log.LogInformation("phone webcam: Auto On-Demand woke camera ({W}x{H} requested by Windows app)", reqW, reqH);
                PushDemandNow(forceKeyFrame: true, reqW, reqH);
                SignalWake();
                StateSignal.Poke();
            }
        }
        else
        {
            // Keep brief grace window so quick app reopen (e.g. preview -> join call) stays instant.
            Interlocked.Exchange(ref _lastConsumerDemandAt, now);
            SignalWake();
        }
    }
#endif

    private void PushDemandNow(bool forceKeyFrame, int reqW = 0, int reqH = 0)
    {
        var cfgCam = _cfg.Get().PhoneWebcam;
#if WINDOWS
        if (reqW <= 0 && _win11Vcam is not null)
        {
            var (rw, rh) = _win11Vcam.RequestedResolution;
            reqW = rw;
            reqH = rh;
        }
#endif
        _mediaHub.UpdateCameraDemand(
            active: Enabled,
            facing: _facing,
            qualityMode: cfgCam.Quality,
            viewfinder: _viewfinder,
            requestedWidth: reqW,
            requestedHeight: reqH,
            forceKeyFrame: forceKeyFrame,
            mirror: _mirror);
    }

    private void SignalWake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private void SetState(string state, string? error = null, bool? virtualCam = null)
    {
        var vc = virtualCam ?? _virtualCam;
        if (_state == state && _error == error && _virtualCam == vc) return;
        _state = state;
        _error = error;
        _virtualCam = vc;
        if (error is not null) _log.LogWarning("phone webcam: {State}: {Error}", state, error);
        StateSignal.Poke();
    }

    /// <summary>
    /// Enqueues incoming H.264 packets without blocking the WebSocket receive loop (keeping audio latency 0 ms even
    /// while GPU decode runs). Never drops SPS/PPS codec config packets; if the decode queue saturates, flushes
    /// stale delta frames and requests an immediate IDR keyframe to keep latency tight.
    /// </summary>
    private void OnNativeVideoPacket(MediaPacketHeader hdr, ReadOnlyMemory<byte> payload)
    {
        if (!Enabled || payload.IsEmpty) return;
#if WINDOWS
        var len = payload.Length;
        var rented = ArrayPool<byte>.Shared.Rent(len);
        payload.Span.CopyTo(rented.AsSpan(0, len));
        if (!_videoQueue.Writer.TryWrite((hdr, rented, len)))
        {
            // Decode queue full (max 2 frames): drop older non-config frames to keep live latency near 0-1 frame.
            var dropped = false;
            (MediaPacketHeader Hdr, byte[] Buf, int Len)? savedConfig = null;
            while (_videoQueue.Reader.TryRead(out var stale))
            {
                if (stale.Hdr.IsCodecConfig)
                {
                    if (savedConfig is { } prevCfg) ArrayPool<byte>.Shared.Return(prevCfg.Buf);
                    savedConfig = stale;
                }
                else
                {
                    ArrayPool<byte>.Shared.Return(stale.Buf);
                    dropped = true;
                }
            }
            if (savedConfig is { } cfgItem && !_videoQueue.Writer.TryWrite(cfgItem))
                ArrayPool<byte>.Shared.Return(cfgItem.Buf);
            if (!_videoQueue.Writer.TryWrite((hdr, rented, len)))
                ArrayPool<byte>.Shared.Return(rented);
            if (dropped && !hdr.IsKeyFrame && !hdr.IsCodecConfig)
                RequestKeyFrameThrottled(450);
        }
#endif
    }

    private void RequestKeyFrameThrottled(long minIntervalMs)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastKeyFrameReqAt);
        if (now - last < minIntervalMs) return;
        if (Interlocked.CompareExchange(ref _lastKeyFrameReqAt, now, last) == last)
            _mediaHub.RequestKeyFrame();
    }

#if WINDOWS
    private async Task RunVideoDecodeLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in _videoQueue.Reader.ReadAllAsync(ct))
            {
                try
                {
                    if (Enabled) DecodeVideoItem(item.Hdr, item.Buf.AsSpan(0, item.Len));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(item.Buf);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private unsafe void DecodeVideoItem(MediaPacketHeader hdr, ReadOnlySpan<byte> payload)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            lock (_decodeGate)
            {
                _decoder ??= new MfH264Decoder(enableHardwareAcceleration: true);
                var targetProfile = MediaQualityProfile.Resolve(_cfg.Get().PhoneWebcam.Quality, _mediaHub.IsUsb);
                // Always feed the actual encoded H.264 dimensions to the decoder so rotating the phone to portrait
                // (90°/270°) never resets the Media Foundation MFT or stretches portrait frames across a 16:9 pin.
                // Nv12Transform rotates the decoded frame upright and pillarboxes 9:16 cleanly inside the 16:9 canvas.
                var encW = hdr.Param1 >= 320 ? hdr.Param1 : targetProfile.Width;
                var encH = hdr.Param2 >= 240 ? hdr.Param2 : targetProfile.Height;
                var dstW = encW;
                var dstH = encH;
                var needBytes = dstW * dstH * 3 / 2;
                if (_nv12WorkBuf is null || _nv12WorkBuf.Length < needBytes) _nv12WorkBuf = new byte[needBytes];

                var decoded = _decoder.Decode(
                    payload,
                    encW,
                    encH,
                    Fps,
                    hdr.IsCodecConfig,
                    hdr.IsKeyFrame,
                    hdr.TimestampUs,
                    (scan0, stride, codedH, visW, visH) =>
                    {
                        _hwDecoded = _decoder.HardwareAccelerated;
                        _activeRotationCw = hdr.RotationCwDegrees;
                        _streamWidth = dstW;
                        _streamHeight = dstH;

                        Nv12Transform.TransformToTightNv12(
                            (byte*)scan0, stride, codedH, visW, visH,
                            hdr.RotationCwDegrees, hdr.IsMirrored,
                            _nv12WorkBuf.AsSpan(0, needBytes), dstW, dstH);

                        PublishDecodedFrameLocked(_nv12WorkBuf.AsSpan(0, needBytes), dstW, dstH, hdr.TimestampUs * 10);
                    });

                if (decoded)
                {
                    sw.Stop();
                    Interlocked.Exchange(ref _lastDecodeUs, sw.ElapsedTicks * 1_000_000 / Stopwatch.Frequency);
                    var now = Environment.TickCount64;
                    var prev = Interlocked.Exchange(ref _lastNativeFrameAt, now);
                    if (Interlocked.Read(ref _firstFrameMs) < 0)
                    {
                        var startedAt = Interlocked.Read(ref _sessionStartedAt);
                        var ms = startedAt > 0 ? Math.Max(1, now - startedAt) : 0;
                        Interlocked.Exchange(ref _firstFrameMs, ms);
                        _transportMode = "native";
                        _log.LogInformation(
                            "phone webcam: native first frame in {Ms} ms ({W}x{H} via {Route}, HW={Hw}, decode={DecMs:F1} ms, {Diag})",
                            ms, dstW, dstH, _mediaHub.ActiveRoute, _hwDecoded, sw.Elapsed.TotalMilliseconds, _decoder.DiagnosticInfo);
                    }
                    var vcamLive = (_win11Vcam?.IsStarted ?? false) || (_obsVcam is { IsActive: true });
                    if (_state != "live" || _virtualCam != vcamLive || prev == 0)
                        SetState("live", null, vcamLive);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("phone webcam: native decode error (hr=0x{Hr:X8} {Msg} [{Diag}] at {At}), resetting MFT",
                ex.HResult, ex.Message, _decoder?.DiagnosticInfo ?? "?", ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "?");
            lock (_decodeGate) _decoder?.Reset();
            RequestKeyFrameThrottled(500);
        }
    }
#endif

#if WINDOWS
    private void PublishDecodedFrameLocked(ReadOnlySpan<byte> nv12, int width, int height, long tsHns)
    {
        var win11Active = _win11Vcam?.IsStarted ?? false;
        if (win11Active)
        {
            _win11Vcam!.WriteNv12Frame(nv12, width, height, Fps, tsHns);
            _virtualCamKind = "win11";
            if (_obsVcam is not null)
            {
                _obsVcam.Dispose();
                _obsVcam = null;
            }
        }
        else
        {
            // Automatic fallback to OBS Virtual Camera when Windows 11 Native VCam COM host is not registered yet.
            if (_obsVcam is null || _obsVcam.Width != width || _obsVcam.Height != height)
            {
                _obsVcam?.Dispose();
                _obsVcam = ObsVirtualCamWriter.TryCreate(width, height, Fps);
            }
            if (_obsVcam is not null)
            {
                _obsVcam.WriteNv12(nv12);
                _virtualCamKind = "obs";
            }
        }

        // Only encode JPEG preview if a browser/legacy panel polled /api/phone-webcam/frame in the last 3s.
        // Android uses its zero-bandwidth native TextureView viewfinder, so this stays 0% CPU normally.
        var now = Environment.TickCount64;
        var lastPoll = Interlocked.Read(ref _lastPreviewPollAt);
        if (lastPoll > 0 && now - lastPoll <= 3000 && now - _phoneFrameAt >= PreviewIntervalMs
            && Interlocked.CompareExchange(ref _previewEncoding, 1, 0) == 0)
        {
            if (_previewCopyBuf is null || _previewCopyBuf.Length < nv12.Length)
                _previewCopyBuf = new byte[nv12.Length];
            nv12.CopyTo(_previewCopyBuf);
            var copy = _previewCopyBuf;
            var w = width;
            var h = height;
            var mirror = _facing == "front";
            _ = Task.Run(() =>
            {
                try
                {
                    var jpg = ObsVirtualCamWriter.Nv12ToJpeg(copy, w, h, downscale: 2, mirror: mirror, quality: 72);
                    if (jpg is { Length: > 0 })
                    {
                        lock (_gate)
                        {
                            _phoneJpeg = jpg;
                            _phoneSeq++;
                            _phoneFrameAt = Environment.TickCount64;
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _previewEncoding, 0);
                }
            });
        }
    }
#endif

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
#if WINDOWS
        // Dedicated video decode loop decoupled from WebSocket receive thread so audio packets never stall behind video.
        var decodeTask = Task.Run(() => RunVideoDecodeLoopAsync(ct), ct);
        // Start native Windows 11 Virtual Camera ("PhoneBox Camera") at agent boot so Discord/Zoom/Teams/Windows Camera
        // can discover it anytime and trigger Auto On-Demand immediately when opened.
        _win11Vcam?.TryStart();
        StateSignal.Poke();
#endif
        var lastWin11Retry = Environment.TickCount64;

        while (!ct.IsCancellationRequested)
        {
            var now = Environment.TickCount64;

            // Reap idle PC webcam preview process if no panel asked recently or PC camera turned off.
            if (_pcCamProc is not null && (now > Interlocked.Read(ref _pcWantedUntil) || _privacy.Snapshot()?.Camera != true))
                StopPcCam();

#if WINDOWS
            // Poll shared-memory consumer heartbeat as belt-and-suspenders alongside Named Pipe demand events.
            if (_win11Vcam is not null)
            {
                if (!_win11Vcam.IsStarted && now - lastWin11Retry > 15_000)
                {
                    lastWin11Retry = now;
                    if (_win11Vcam.TryStart()) StateSignal.Poke();
                }

                if (_cfg.Get().PhoneWebcam.AutoOnDemand)
                {
                    var demanding = _win11Vcam.IsConsumerDemanding;
                    if (demanding)
                    {
                        Interlocked.Exchange(ref _lastConsumerDemandAt, now);
                        if (!_autoDemanded && !_suppressedByUser)
                        {
                            var (rw, rh) = _win11Vcam.RequestedResolution;
                            OnWin11ConsumerDemand(true, rw, rh);
                        }
                    }
                    else
                    {
                        var last = Interlocked.Read(ref _lastConsumerDemandAt);
                        if (last > 0 && now - last >= AutoIdleReleaseMs)
                        {
                            if (_suppressedByUser)
                            {
                                _suppressedByUser = false;
                                Interlocked.Exchange(ref _lastConsumerDemandAt, 0);
                                StateSignal.Poke();
                            }
                            if (_autoDemanded && !_manualEnabled)
                            {
                                _autoDemanded = false;
                                _log.LogInformation("phone webcam: Auto On-Demand released camera after {Sec}s idle", AutoIdleReleaseMs / 1000);
                                PushDemandNow(forceKeyFrame: false);
                                StateSignal.Poke();
                            }
                        }
                    }
                }
            }
#endif

            if (!Enabled)
            {
                CleanupActiveOutputs();
                SetState("off", null, false);
                try { await _wake.WaitAsync(400, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // Native path is active when Android streams over WebSocket (/api/media/stream).
            var nativeFresh = now - Interlocked.Read(ref _lastNativeFrameAt) <= 3000;
            if (nativeFresh || _mediaHub.IsConnected)
            {
                _transportMode = "native";
                if (!nativeFresh && now - Interlocked.Read(ref _sessionStartedAt) > 1200)
                    RequestKeyFrameThrottled(1500);
                try { await _wake.WaitAsync(250, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // Give the native Android app 2.5s after waking via SSE before trying legacy scrcpy-server ADB fallback.
            if (now - Interlocked.Read(ref _sessionStartedAt) < 2500)
            {
                PushDemandNow(forceKeyFrame: true);
                try { await _wake.WaitAsync(250, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // Legacy scrcpy-server fallback (only if native PhoneBox app isn't open/connected and ADB is available).
            var adb = AdbReverse.FindAdb(_cfg.Get().AdbPath);
            var serial = adb is not null ? await FindDeviceSerialAsync(adb, ct) : null;
            if (adb is null || serial is null)
            {
                SetState("connecting", "Waiting for PhoneBox app (USB or Wi-Fi)…", false);
                try { await _wake.WaitAsync(800, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            _restartRequested = false;
            _transportMode = "scrcpy";
            try
            {
                await RunScrcpyFallbackSessionAsync(adb, serial, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (Enabled && !_mediaHub.IsConnected) SetState("error", ex.Message, false);
            }

            if (Enabled && !_restartRequested && !_mediaHub.IsConnected)
            {
                try { await _wake.WaitAsync(1200, ct); } catch (OperationCanceledException) { break; }
            }
        }

        CleanupActiveOutputs();
        StopPcCam();
    }

    private void CleanupActiveOutputs()
    {
        var releasedHeavy = false;
        while (_videoQueue.Reader.TryRead(out var stale))
            ArrayPool<byte>.Shared.Return(stale.Buf);
#if WINDOWS
        lock (_decodeGate)
        {
            if (_decoder is not null)
            {
                _decoder.Dispose();
                _decoder = null;
                releasedHeavy = true;
            }
            if (_nv12WorkBuf is not null)
            {
                _nv12WorkBuf = null;
                releasedHeavy = true;
            }
            if (_previewCopyBuf is not null)
            {
                _previewCopyBuf = null;
                releasedHeavy = true;
            }
            _win11Vcam?.SetProducerState(0);
            _win11Vcam?.ReleaseFrameMapping();
            if (_obsVcam is not null)
            {
                _obsVcam.Dispose();
                _obsVcam = null;
                releasedHeavy = true;
            }
        }
#endif
        if (releasedHeavy) MemoryTrimmer.RequestTrim(1500);
    }

    /// <summary>
    /// Optimized legacy scrcpy-server fallback (only runs when native Android app isn't connected over WebSocket):
    /// caches SHA-256 + remote push, drops the 1.5s dumpsys polling spam, and decodes directly with GPU MfH264Decoder!
    /// </summary>
    private async Task RunScrcpyFallbackSessionAsync(string adb, string serial, CancellationToken ct)
    {
        SetState("connecting", null, false);
        var serverPath = await EnsureLocalServerAsync(ct);
        await EnsureRemoteServerAsync(adb, serial, serverPath, ct);

        var scid = RandomNumberGenerator.GetInt32(0x1000, 0xFFFF);
        var scidHex = scid.ToString("x4");
        var socketName = $"scrcpy_{scid:x8}";
        var facing = _facing == "back" ? "back" : "front";
        var sensorOrientation = await ReadSensorOrientationAsync(adb, serial, facing, ct);
        var rotationCw = ComputeCameraRotationCw(facing, sensorOrientation, 1);
        _activeRotationCw = rotationCw;
        var port = UsbLink.FreeLoopbackPort();

        await AdbReverse.Adb(adb, $"-s {serial} forward tcp:{port} localabstract:{socketName}", ct);
        Process? scrcpy = null;
        try
        {
            var serverCmd = $"CLASSPATH={RemoteJarPath} app_process / com.genymobile.scrcpy.Server {ScrcpyAudio.Version}"
                + $" scid={scidHex} video_source=camera camera_facing={facing} camera_size={FallbackWidth}x{FallbackHeight}"
                + " audio=false control=false tunnel_forward=true raw_stream=true cleanup=false";

            var scPsi = new ProcessStartInfo(adb)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = AppPaths.NeutralCwd,
            };
            scPsi.ArgumentList.Add("-s");
            scPsi.ArgumentList.Add(serial);
            scPsi.ArgumentList.Add("shell");
            scPsi.ArgumentList.Add(serverCmd);
            scrcpy = Process.Start(scPsi) ?? throw new IOException("Could not start adb scrcpy-server");
            scrcpy.BeginOutputReadLine();
            scrcpy.BeginErrorReadLine();

            using var socket = await ConnectRawAsync(port, scrcpy, ct);
            using var net = new NetworkStream(socket, ownsSocket: false);

            var buf = new byte[128 * 1024];
            var flags = MediaPacketHeader.PackVideoFlags(keyFrame: true, codecConfig: false, backFacing: facing == "back", mirrored: facing == "back", rotationCwDeg: rotationCw);
            while (!ct.IsCancellationRequested && Enabled && !_restartRequested && !_mediaHub.IsConnected)
            {
                var n = await net.ReadAsync(buf, ct);
                if (n <= 0) break;
                var hdr = new MediaPacketHeader(MediaPacketKind.VideoH264, flags, FallbackWidth, FallbackHeight, Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
                OnNativeVideoPacket(hdr, buf.AsMemory(0, n));
            }
        }
        finally
        {
            if (scrcpy is not null)
            {
                try { await AdbReverse.Adb(adb, $"-s {serial} shell pkill -f '[s]cid={scidHex}'", CancellationToken.None, anyExit: true); } catch { }
                try { if (!scrcpy.HasExited) scrcpy.Kill(); } catch { }
                scrcpy.Dispose();
            }
            try { await AdbReverse.Adb(adb, $"-s {serial} forward --remove tcp:{port}", CancellationToken.None, anyExit: true); } catch { }
        }
    }

    private async Task<Socket> ConnectRawAsync(int port, Process server, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 8000;
        var one = new byte[1];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!Enabled || _restartRequested || _mediaHub.IsConnected) throw new OperationCanceledException();
            if (server.HasExited) throw new IOException("Phone camera server exited before accepting");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(1200);
                if (await socket.ReceiveAsync(one, SocketFlags.Peek, wait.Token) == 1) return socket;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { }
            socket.Dispose();
            if (Environment.TickCount64 > deadline) throw new IOException("Phone camera server did not respond");
            await Task.Delay(50, ct);
        }
    }

    private async Task<string?> FindDeviceSerialAsync(string adb, CancellationToken ct)
    {
        var known = _adb?.DeviceList.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(known)) return known;
        var outText = await AdbReverse.Adb(adb, "devices", ct, anyExit: true);
        string? fallback = null;
        foreach (var raw in outText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("List of", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1] == "device")
            {
                if (!parts[0].Contains("._adb-tls-", StringComparison.Ordinal)) return parts[0];
                fallback ??= parts[0];
            }
        }
        return fallback;
    }

    private async Task<string> EnsureLocalServerAsync(CancellationToken ct)
    {
        var c = _cfg.Get().PhoneMic;
        string[] places =
        [
            c.ServerPath ?? "",
            PhoneDeviceSetup.ManagedServerPath(_cfg),
            Path.Combine(AppContext.BaseDirectory, "scrcpy-server"),
            Path.Combine(Path.GetDirectoryName(_cfg.Path) ?? "", "scrcpy-server"),
        ];
        foreach (var p in places)
        {
            if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) continue;
            var info = new FileInfo(p);
            var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            if (_verifiedServerKey == key) return p;
            if (PhoneMic.IsOfficialServer(p))
            {
                _verifiedServerKey = key;
                return p;
            }
        }
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
        var bytes = await PhoneDeviceSetup.DownloadAsync(http, PhoneDeviceSetup.ServerUrl, ct);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != ScrcpyAudio.ServerSha256)
            throw new InvalidDataException("Downloaded scrcpy-server SHA-256 mismatch");
        var target = PhoneDeviceSetup.ManagedServerPath(_cfg);
        var tmp = target + ".part";
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, target, overwrite: true);
        var fi = new FileInfo(target);
        _verifiedServerKey = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        return target;
    }

    private async Task EnsureRemoteServerAsync(string adb, string serial, string localPath, CancellationToken ct)
    {
        if (_pushedFallbackSerials.Contains(serial)) return;
        var remote = await AdbReverse.Adb(adb, $"-s {serial} shell sha256sum {RemoteJarPath}", ct, anyExit: true);
        if (!remote.StartsWith(ScrcpyAudio.ServerSha256, StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo(adb);
            foreach (var a in new[] { "-s", serial, "push", localPath, RemoteJarPath }) psi.ArgumentList.Add(a);
            var r = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(30), ct);
            if (r.ExitCode != 0) throw new IOException("Could not push scrcpy-server to phone");
        }
        _pushedFallbackSerials.Add(serial);
    }

    // ---------- PC physical webcam fallback preview ----------
    private void EnsurePcCamRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_gate)
        {
            if (_pcCamProc is not null && !_pcCamProc.HasExited) return;
            var ffmpeg = FindFfmpeg(_cfg.Get().Cameras.Ffmpeg);
            if (ffmpeg is null) { _pcCamState = "no-ffmpeg"; return; }
            var camName = DiscoverPcCameraName(ffmpeg);
            if (string.IsNullOrWhiteSpace(camName)) { _pcCamState = "none"; return; }
            try
            {
                var psi = new ProcessStartInfo(ffmpeg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = AppPaths.NeutralCwd,
                };
                foreach (var a in new[]
                {
                    "-hide_banner", "-loglevel", "error",
                    "-f", "dshow", "-video_size", "640x360", "-framerate", "10",
                    "-i", $"video={camName}",
                    "-vf", "hflip", "-q:v", "6", "-f", "mjpeg", "pipe:1",
                }) psi.ArgumentList.Add(a);

                var proc = Process.Start(psi);
                if (proc is null) { _pcCamState = "busy"; return; }
                _pcCamProc = proc;
                _pcCamState = "starting";
                proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _pcCamState = "busy"; };
                proc.BeginErrorReadLine();
                _ = Task.Run(() =>
                {
                    var splitter = new JpegSplitter(jpg =>
                    {
                        lock (_gate)
                        {
                            _pcJpeg = jpg;
                            _pcSeq++;
                            _pcFrameAt = Environment.TickCount64;
                            _pcCamState = "live";
                        }
                    });
                    var buf = new byte[32 * 1024];
                    try
                    {
                        var stream = proc.StandardOutput.BaseStream;
                        int n;
                        while ((n = stream.Read(buf, 0, buf.Length)) > 0) splitter.Push(buf.AsSpan(0, n));
                    }
                    catch { }
                    finally
                    {
                        lock (_gate)
                        {
                            if (ReferenceEquals(_pcCamProc, proc))
                            {
                                _pcCamProc = null;
                                if (_pcCamState != "live") _pcCamState = "busy";
                            }
                        }
                        try { proc.Dispose(); } catch { }
                    }
                });
            }
            catch { _pcCamState = "busy"; }
        }
    }

    private void StopPcCam()
    {
        Process? proc;
        lock (_gate)
        {
            proc = _pcCamProc;
            _pcCamProc = null;
            _pcJpeg = null;
            _pcCamState = "off";
        }
        if (proc is not null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
        }
    }

    private string? DiscoverPcCameraName(string ffmpeg)
    {
        if (_pcCamLookedUp) return _cachedPcCamName;
        _pcCamLookedUp = true;
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = AppPaths.NeutralCwd,
            };
            foreach (var a in new[] { "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(3000);
            foreach (Match m in Regex.Matches(err, "\"([^\"]+)\"\\s*\\(video\\)", RegexOptions.IgnoreCase))
            {
                var name = m.Groups[1].Value;
                if (name.Contains("OBS Virtual Camera", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("PhoneBox Camera", StringComparison.OrdinalIgnoreCase)) continue;
                _cachedPcCamName = name;
                return name;
            }
        }
        catch { }
        return null;
    }

    internal static int ComputeCameraRotationCw(string facing, int sensorOrientationDeg, int displayRotation)
    {
        var sensor = ((sensorOrientationDeg % 360) + 360) % 360;
        var displayDeg = ((displayRotation % 4) + 4) % 4 * 90;
        return facing == "front"
            ? (sensor + displayDeg) % 360
            : (sensor - displayDeg + 360) % 360;
    }

    internal static string BuildVideoFilter(int rotationCw, bool horizontalFlip, int width, int height)
    {
        var parts = new List<string>(3);
        var rot = ((rotationCw % 360) + 360) % 360;
        switch (rot)
        {
            case 90:
                parts.Add("transpose=1");
                if (horizontalFlip) parts.Add("hflip");
                break;
            case 180:
                if (horizontalFlip) parts.Add("vflip");
                else { parts.Add("hflip"); parts.Add("vflip"); }
                break;
            case 270:
                parts.Add("transpose=2");
                if (horizontalFlip) parts.Add("hflip");
                break;
            default:
                if (horizontalFlip) parts.Add("hflip");
                break;
        }
        parts.Add($"scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height}");
        return string.Join(',', parts);
    }

    internal static int? ParseDisplayRotation(string dump)
    {
        var m = Regex.Match(dump, @"(?:mCurrentOrientation|SurfaceOrientation)\s*[:=]\s*([0-3])\b");
        if (m.Success) return int.Parse(m.Groups[1].Value);
        m = Regex.Match(dump, @"mOverrideDisplayInfo=[^\n]*?\brotation\s+([0-3])\b");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    internal static int? ParseSensorOrientation(string dump, string facing)
    {
        var want = facing == "back" ? "Back" : "Front";
        var m = Regex.Match(dump, $@"Facing:\s*{want}\b[\s\S]{{0,120}}?Orientation:\s*(0|90|180|270)\b", RegexOptions.IgnoreCase);
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    private async Task<int> ReadSensorOrientationAsync(string adb, string serial, string facing, CancellationToken ct)
    {
        var key = $"{serial}:{facing}";
        lock (_gate)
            if (_sensorOrientations.TryGetValue(key, out var cached)) return cached;
        var fallback = facing == "back" ? 90 : 270;
        try
        {
            var dump = await AdbReverse.Adb(adb, $"-s {serial} shell dumpsys media.camera", ct, anyExit: true);
            if (ParseSensorOrientation(dump, facing) is { } deg)
            {
                lock (_gate) _sensorOrientations[key] = deg;
                return deg;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return fallback;
    }

    internal static string? FindFfmpeg(string? configured)
    {
        var found = CameraFeeds.FindFfmpeg(configured);
        if (!string.IsNullOrWhiteSpace(found)) return found;
        if (!OperatingSystem.IsWindows()) return null;
        string[] candidates =
        [
            @"C:\Program Files\ShareX\ffmpeg.exe",
            @"C:\Program Files\File Converter\ffmpeg.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Zalux\bin\ffmpeg.exe"),
            @"C:\ffmpeg\bin\ffmpeg.exe",
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public override void Dispose()
    {
        _mediaHub.VideoPacketReceived -= OnNativeVideoPacket;
#if WINDOWS
        if (_win11Vcam is not null) _win11Vcam.ConsumerDemandChanged -= OnWin11ConsumerDemand;
        lock (_decodeGate)
        {
            _decoder?.Dispose();
            _decoder = null;
        }
#endif
        CleanupActiveOutputs();
        base.Dispose();
    }
}
