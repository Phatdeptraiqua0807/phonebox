using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Unified native WebSocket media hub (<c>/api/media/stream</c>) bridging the PhoneBox Android app's native
/// Camera2/H.264 + AudioRecord/Opus streamer directly to <see cref="PhoneWebcam"/> and <see cref="PhoneMic"/>.
/// Prefers USB (<c>adb reverse</c>) automatically whenever plugged in, fails over cleanly to Wi-Fi LAN without
/// depending on Wireless ADB, and pushes instant <c>media-demand</c> wake signals over both the active WebSocket
/// and the always-open <c>/api/stream</c> SSE link.
/// </summary>
public sealed class PhoneMediaHub
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly ILogger<PhoneMediaHub> _log;
    private readonly Lock _gate = new();

    private WebSocket? _activeSocket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private string _activeRoute = "none"; // "usb", "wifi", "none"
    private volatile string _directLane = "ws"; // "udp", "raw-tcp", "ws"
    private string _activeDevice = "";
    private long _directSessionToken;
    private long _lastPliAt;
    private long _connectedAt;
    private long _lastPacketAt;
    // Seed from UTC epoch ms so seq stays strictly monotonic even across PhoneBoxAgent restarts.
    private long _demandSeq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private bool _camDemanded;
    private bool _micDemanded;
    private string _facing = "front";
    private string _videoQuality = "auto";
    private string _micSource = "mic-camcorder";
    private bool _viewfinder = true;
    private bool _mirror = true;
    private bool _pendingKeyFrame;
    private int _requestedWidth;
    private int _requestedHeight;

    // Live telemetry from Android
    private volatile int _actualWidth;
    private volatile int _actualHeight;
    private volatile int _actualFps;
    private volatile string _audioCodec = "opus";
    private volatile int _videoKbps;
    private long _videoBytesWindow;
    private long _videoFramesWindow;
    private long _windowStartMs;

    /// <summary>Optional hint returning true when a physical USB cable is currently attached (prevents 720p->1080p double open).</summary>
    public Func<bool>? UsbHintProvider { get; set; }

    /// <summary>Optional provider returning the latest PC GPU decode+transform time in milliseconds for phone HUD telemetry.</summary>
    public Func<double>? DecodeMsProvider { get; set; }

    /// <summary>Raised whenever demand changes so <c>/api/stream</c> SSE wakes the phone in &lt;5 ms.</summary>
    public event Action<MediaDemandPayload>? DemandChanged;

    /// <summary>Invoked synchronously on incoming H.264 video packets from Android.</summary>
    public event Action<MediaPacketHeader, ReadOnlyMemory<byte>>? VideoPacketReceived;

    /// <summary>Invoked synchronously on incoming Opus or PCM audio packets from Android.</summary>
    public event Action<MediaPacketHeader, ReadOnlyMemory<byte>>? AudioPacketReceived;

    public PhoneMediaHub(ILogger<PhoneMediaHub> log)
    {
        _log = log;
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate) return _activeSocket is { State: WebSocketState.Open };
        }
    }

    public string ActiveRoute { get { lock (_gate) return _activeRoute; } }
    public string DirectLane => _directLane;
    public bool IsUsb => string.Equals(ActiveRoute, "usb", StringComparison.OrdinalIgnoreCase);
    public long LastPacketAt => Interlocked.Read(ref _lastPacketAt);
    public long DirectSessionToken => Volatile.Read(ref _directSessionToken);
    public int DirectUdpPort { get; set; }
    public int DirectRawTcpPort { get; set; }
    public int ActualWidth => _actualWidth;
    public int ActualHeight => _actualHeight;
    public int ActualFps => _actualFps;
    public int VideoKbps => _videoKbps;
    public string AudioCodec => _audioCodec;

    public MediaDemandPayload CurrentDemand()
    {
        lock (_gate) return BuildDemandLocked(consumeKeyFrame: false);
    }

    public void UpdateCameraDemand(bool active, string facing, string qualityMode, bool viewfinder, int requestedWidth = 0, int requestedHeight = 0, bool forceKeyFrame = false, bool mirror = true)
    {
        MediaDemandPayload payload;
        bool changed;
        lock (_gate)
        {
            var normFacing = facing == "back" ? "back" : "front";
            var normQuality = string.IsNullOrWhiteSpace(qualityMode) ? "auto" : qualityMode.Trim().ToLowerInvariant();
            changed = _camDemanded != active || _facing != normFacing || _videoQuality != normQuality
                      || _viewfinder != viewfinder || _mirror != mirror
                      || _requestedWidth != requestedWidth || _requestedHeight != requestedHeight
                      || forceKeyFrame;
            _camDemanded = active;
            _facing = normFacing;
            _videoQuality = normQuality;
            _viewfinder = viewfinder;
            _mirror = mirror;
            _requestedWidth = requestedWidth;
            _requestedHeight = requestedHeight;
            if (forceKeyFrame) _pendingKeyFrame = true;
            if (changed) _demandSeq++;
            payload = BuildDemandLocked(consumeKeyFrame: true);
        }
        if (changed) BroadcastDemand(payload);
    }

    public void UpdateMicDemand(bool active, string source)
    {
        MediaDemandPayload payload;
        bool changed;
        lock (_gate)
        {
            var normSrc = string.IsNullOrWhiteSpace(source) ? "mic-camcorder" : source;
            changed = _micDemanded != active || _micSource != normSrc;
            _micDemanded = active;
            _micSource = normSrc;
            if (changed) _demandSeq++;
            payload = BuildDemandLocked(consumeKeyFrame: false);
        }
        if (changed) BroadcastDemand(payload);
    }

    public void RequestKeyFrame()
    {
        MediaDemandPayload payload;
        lock (_gate)
        {
            if (!_camDemanded) return;
            _pendingKeyFrame = true;
            _demandSeq++;
            payload = BuildDemandLocked(consumeKeyFrame: true);
        }
        BroadcastDemand(payload);
    }

    private MediaDemandPayload BuildDemandLocked(bool consumeKeyFrame)
    {
        var isUsb = _activeRoute == "none"
            ? (UsbHintProvider?.Invoke() ?? false)
            : string.Equals(_activeRoute, "usb", StringComparison.OrdinalIgnoreCase);
        var profile = MediaQualityProfile.Resolve(_videoQuality, isUsb, _requestedWidth, _requestedHeight);
        var kf = _pendingKeyFrame;
        if (consumeKeyFrame) _pendingKeyFrame = false;
        return new MediaDemandPayload(
            Cam: _camDemanded,
            Mic: _micDemanded,
            Facing: _facing,
            Width: profile.Width,
            Height: profile.Height,
            Fps: profile.Fps,
            Bitrate: profile.BitrateBps,
            MicSource: _micSource,
            MicCodec: "opus",
            MicBitrate: isUsb ? 96_000 : 64_000,
            Viewfinder: _viewfinder,
            RequestKeyFrame: kf,
            Seq: _demandSeq,
            Mirror: _mirror,
            Quality: _videoQuality);
    }

    private void BroadcastDemand(MediaDemandPayload payload)
    {
        try { DemandChanged?.Invoke(payload); } catch { }
        StateSignal.Poke();
        _ = SendDemandOverSocketAsync(payload);
    }

    private async Task SendDemandOverSocketAsync(MediaDemandPayload payload)
    {
        WebSocket? ws;
        lock (_gate) ws = _activeSocket;
        if (ws is null || ws.State != WebSocketState.Open) return;
        var json = JsonSerializer.Serialize(new
        {
            type = "demand",
            cam = payload.Cam,
            mic = payload.Mic,
            facing = payload.Facing,
            width = payload.Width,
            height = payload.Height,
            fps = payload.Fps,
            bitrate = payload.Bitrate,
            micSource = payload.MicSource,
            micCodec = payload.MicCodec,
            micBitrate = payload.MicBitrate,
            viewfinder = payload.Viewfinder,
            mirror = payload.Mirror,
            quality = payload.Quality,
            requestKeyFrame = payload.RequestKeyFrame,
            seq = payload.Seq,
            route = ActiveRoute,
            directToken = DirectSessionToken,
            udpPort = DirectUdpPort,
            rawTcpPort = DirectRawTcpPort,
        }, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            await _sendLock.WaitAsync();
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { _sendLock.Release(); }
        }
        catch { }
    }

    /// <summary>
    /// Called by <see cref="AdbReverse"/> when physical USB reverse tunnels become ready (<c>true</c>) or
    /// when the physical USB cable is unplugged (<c>false</c>).
    /// </summary>
    public void NotifyPhysicalUsbState(bool ready)
    {
        if (ready)
        {
            WebSocket? ws;
            string route;
            lock (_gate)
            {
                ws = _activeSocket;
                route = _activeRoute;
            }
            if (ws is { State: WebSocketState.Open } && !string.Equals(route, "usb", StringComparison.OrdinalIgnoreCase))
            {
                _log.LogInformation("phone media: physical USB ready while on {Route}; pushing route-hint upgrade", route);
                _ = SendRouteHintAsync(ws, usbReady: true);
            }
            StateSignal.Poke();
            return;
        }

        // Physical USB cable was unplugged: immediately tear down any half-open USB socket so Wi-Fi failover
        // is never blocked by RejectRedundant and the HUD never stays stuck on "Wire".
        WebSocket? staleUsb = null;
        lock (_gate)
        {
            if (_activeSocket is not null && string.Equals(_activeRoute, "usb", StringComparison.OrdinalIgnoreCase))
            {
                staleUsb = _activeSocket;
                _activeSocket = null;
                _activeRoute = "none";
                _directLane = "ws";
                Volatile.Write(ref _directSessionToken, 0);
                _videoKbps = 0;
                _actualFps = 0;
            }
        }
        if (staleUsb is not null)
        {
            _log.LogInformation("phone media: physical USB detached; closing stale USB socket for instant Wi-Fi failover");
            _ = Task.Run(() =>
            {
                try { staleUsb.Abort(); } catch { }
            });
            StateSignal.Poke();
        }
    }

    private async Task SendRouteHintAsync(WebSocket ws, bool usbReady)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "route-hint",
            usbReady,
            rawTcpPort = DirectRawTcpPort,
        }, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            if (!await _sendLock.WaitAsync(200)) return;
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { _sendLock.Release(); }
        }
        catch { }
    }

    /// <summary>Handles an incoming Android native WebSocket connection at <c>/api/media/stream</c>.</summary>
    public async Task HandleWebSocketAsync(HttpContext ctx, string route, string deviceId, CancellationToken ct)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Verify claimed "usb" route against physical USB state so Wireless ADB reverse tunnels never masquerade as wired USB.
        if (string.Equals(route, "usb", StringComparison.OrdinalIgnoreCase) && UsbHintProvider is { } usbCheck && !usbCheck())
        {
            _log.LogInformation("phone media ws: downgrading claimed usb route to wifi (no physical USB attached)");
            route = "wifi";
        }

        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        WebSocket? replaced = null;
        MediaDemandPayload initialDemand;

        lock (_gate)
        {
            // USB wins over Wi-Fi ONLY while physical USB is still attached and recently active;
            // a stale/half-open USB socket after unplug yields immediately to the incoming Wi-Fi failover.
            if (_activeSocket is { State: WebSocketState.Open } existing)
            {
                var existingUsb = string.Equals(_activeRoute, "usb", StringComparison.OrdinalIgnoreCase);
                var incomingUsb = string.Equals(route, "usb", StringComparison.OrdinalIgnoreCase);
                var usbPhysicallyPresent = UsbHintProvider?.Invoke() ?? true;
                var lastActivityMs = Math.Max(_connectedAt, Interlocked.Read(ref _lastPacketAt));
                var usbRecentlyActive = Environment.TickCount64 - lastActivityMs < 1500;
                if (existingUsb && !incomingUsb && usbPhysicallyPresent && usbRecentlyActive)
                {
                    _log.LogDebug("phone media ws: ignoring redundant Wi-Fi socket while active USB socket is live");
                    replaced = null;
                    goto RejectRedundant;
                }
                replaced = existing;
            }
            _activeSocket = ws;
            _activeRoute = route;
            _directLane = "ws";
            _activeDevice = deviceId;
            _directSessionToken = GenerateSessionToken();
            _connectedAt = Environment.TickCount64;
            _windowStartMs = _connectedAt;
            _videoBytesWindow = 0;
            _videoFramesWindow = 0;
            if (_camDemanded) _pendingKeyFrame = true;
            _demandSeq++;
            initialDemand = BuildDemandLocked(consumeKeyFrame: true);
        }

        if (replaced is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await replaced.CloseAsync(WebSocketCloseStatus.NormalClosure, "route-upgraded", CancellationToken.None); }
                catch { try { replaced.Abort(); } catch { } }
            });
        }

        _log.LogInformation("phone media ws: connected via {Route} (device={Device})", route, string.IsNullOrEmpty(deviceId) ? "unknown" : deviceId);
        StateSignal.Poke();
        await SendDemandOverSocketAsync(initialDemand);

        var rent = ArrayPool<byte>.Shared.Rent(512 * 1024);
        try
        {
            var assembled = new MemoryStream(64 * 1024);
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                assembled.SetLength(0);
                ValueWebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(rent.AsMemory(), ct);
                    if (res.MessageType == WebSocketMessageType.Close) goto Done;
                    if (res.Count > 0)
                    {
                        if (assembled.Length + res.Count > 4 * 1024 * 1024)
                            throw new IOException("Oversized media frame");
                        assembled.Write(rent, 0, res.Count);
                    }
                }
                while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Binary && assembled.Length >= MediaPacketHeader.Size)
                {
                    var raw = assembled.GetBuffer().AsSpan(0, (int)assembled.Length);
                    if (MediaPacketHeader.TryParse(raw, out var hdr))
                    {
                        Interlocked.Exchange(ref _lastPacketAt, Environment.TickCount64);
                        var payload = assembled.GetBuffer().AsMemory(MediaPacketHeader.Size, (int)assembled.Length - MediaPacketHeader.Size);
                        DispatchPacket(hdr, payload);
                    }
                }
                else if (res.MessageType == WebSocketMessageType.Text && assembled.Length > 0)
                {
                    HandleTextTelemetry(Encoding.UTF8.GetString(assembled.GetBuffer(), 0, (int)assembled.Length));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(rent);
            var cleared = false;
            lock (_gate)
            {
                if (ReferenceEquals(_activeSocket, ws))
                {
                    _activeSocket = null;
                    _activeRoute = "none";
                    _directLane = "ws";
                    Volatile.Write(ref _directSessionToken, 0);
                    _videoKbps = 0;
                    _actualFps = 0;
                    cleared = true;
                }
            }
            if (cleared)
            {
                _log.LogInformation("phone media ws: disconnected ({Route})", route);
                StateSignal.Poke();
            }
        }
    Done:
        return;

    RejectRedundant:
        try { await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "usb-active", CancellationToken.None); } catch { }
    }

    /// <summary>Ingests a packet received over the zero-TLS Direct UDP or USB Raw TCP fast-path.</summary>
    internal void IngestDirectPacket(MediaPacketHeader hdr, ReadOnlyMemory<byte> payload, string lane)
    {
        if (!string.Equals(_directLane, lane, StringComparison.Ordinal))
        {
            _directLane = lane;
            _log.LogInformation("phone media direct fast-path active: {Lane}", lane);
            StateSignal.Poke();
        }
        Interlocked.Exchange(ref _lastPacketAt, Environment.TickCount64);
        DispatchPacket(hdr, payload);
    }

    /// <summary>Throttled PLI (Picture Loss Indication) triggered when UDP detects a missing fragment.</summary>
    internal void NotifyDirectPacketLoss()
    {
        var now = Environment.TickCount64;
        var prev = Interlocked.Read(ref _lastPliAt);
        if (now - prev < 450) return;
        if (Interlocked.CompareExchange(ref _lastPliAt, now, prev) == prev)
            RequestKeyFrame();
    }

    private static long GenerateSessionToken()
    {
        Span<byte> b = stackalloc byte[8];
        long token;
        do
        {
            RandomNumberGenerator.Fill(b);
            token = BinaryPrimitives.ReadInt64LittleEndian(b);
        } while (token == 0);
        return token;
    }

    private void DispatchPacket(MediaPacketHeader hdr, ReadOnlyMemory<byte> payload)
    {
        switch (hdr.Kind)
        {
            case MediaPacketKind.VideoH264:
                if (hdr.Param1 > 0 && hdr.Param2 > 0)
                {
                    _actualWidth = hdr.Param1;
                    _actualHeight = hdr.Param2;
                }
                TrackVideoStats(payload.Length, !hdr.IsCodecConfig);
                try { VideoPacketReceived?.Invoke(hdr, payload); } catch { }
                break;

            case MediaPacketKind.AudioOpus:
                _audioCodec = "opus";
                try { AudioPacketReceived?.Invoke(hdr, payload); } catch { }
                break;

            case MediaPacketKind.AudioPcm:
                _audioCodec = "pcm";
                try { AudioPacketReceived?.Invoke(hdr, payload); } catch { }
                break;

            case MediaPacketKind.Telemetry:
                HandleTextTelemetry(Encoding.UTF8.GetString(payload.Span));
                break;
        }
    }

    private void TrackVideoStats(int bytes, bool countFrame)
    {
        _videoBytesWindow += bytes;
        if (countFrame) _videoFramesWindow++;
        var now = Environment.TickCount64;
        var elapsed = now - _windowStartMs;
        if (elapsed >= 1000)
        {
            _videoKbps = (int)(_videoBytesWindow * 8 / elapsed);
            _actualFps = (int)Math.Round(_videoFramesWindow * 1000.0 / elapsed);
            _videoBytesWindow = 0;
            _videoFramesWindow = 0;
            _windowStartMs = now;
            _ = SendStatsOverSocketAsync(_actualFps, _videoKbps);
        }
    }

    private async Task SendStatsOverSocketAsync(int fps, int kbps)
    {
        WebSocket? ws;
        string route;
        string quality;
        bool mirror;
        lock (_gate)
        {
            ws = _activeSocket;
            route = _activeRoute;
            quality = _videoQuality;
            mirror = _mirror;
        }
        if (ws is null || ws.State != WebSocketState.Open) return;
        var decodeMs = Math.Round(DecodeMsProvider?.Invoke() ?? 0.0, 1);
        var json = JsonSerializer.Serialize(new
        {
            type = "stats",
            decodeMs,
            fps,
            kbps,
            route,
            lane = _directLane,
            quality,
            mirror,
        }, JsonOpts);
        var bytes = Encoding.UTF8.GetBytes(json);
        try
        {
            if (!await _sendLock.WaitAsync(150)) return;
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { _sendLock.Release(); }
        }
        catch { }
    }

    private void HandleTextTelemetry(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("audioCodec", out var ac) && ac.ValueKind == JsonValueKind.String)
                _audioCodec = ac.GetString() ?? _audioCodec;
        }
        catch { }
    }

    public object Snapshot()
    {
        var demand = CurrentDemand();
        return new
        {
            connected = IsConnected,
            route = ActiveRoute,
            directLane = _directLane,
            width = _actualWidth > 0 ? _actualWidth : demand.Width,
            height = _actualHeight > 0 ? _actualHeight : demand.Height,
            fps = _actualFps,
            videoKbps = _videoKbps,
            audioCodec = _audioCodec,
            demand,
        };
    }
}
