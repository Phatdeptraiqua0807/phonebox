using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace PhoneBox.Agent;

/// <summary>Plays PCM from a <see cref="PcmJitterBuffer"/> on one audio device until disposed or the device goes away.</summary>
public interface IPcmOutput : IDisposable
{
    string DeviceName { get; }
    bool Faulted { get; }
}

/// <summary>
/// The phone's microphone as a computer microphone:
/// Primary path receives 48 kHz Opus (64–96 kbps) directly from the PhoneBox Android app over USB/Wi-Fi WebSocket
/// (<see cref="PhoneMediaHub"/>), decodes with Concentus, runs optional RNNoise AI noise suppression, absorbs clock
/// drift smoothly via <see cref="PcmJitterBuffer"/>, and plays into a matched virtual cable (VB-CABLE "CABLE Input"
/// or Steam/AudioRelay virtual mic) using WASAPI Event-Sync.
/// Falls back to <c>scrcpy-server 5.0.1</c> over ADB only when the native Android app is not connected.
/// </summary>
public sealed class PhoneMic : BackgroundService
{
    public const string ActionId = "builtin:phone-mic";
    internal const int ReadTimeoutMs = 2500;
    internal const int ConfigCheckMs = 250;
    /// <summary>Fast on-demand check cadence (80 ms) so opening a call wakes the phone mic almost immediately.</summary>
    internal const int DemandPollMs = 80;

    private readonly ConfigStore _cfg;
    private readonly AdbReverse? _adb;
    private readonly PhoneMediaHub? _mediaHub;
    private readonly ILogger<PhoneMic> _log;
    private readonly Func<string, int, PcmJitterBuffer, IPcmOutput>? _outputFactory;
    private readonly Func<PhoneMicConfig, bool> _consumerActive;
    private readonly PhoneMicAudioProcessor _audioProc;
    private readonly SemaphoreSlim _outputWake = new(0, 1);
    private readonly SemaphoreSlim _loopWake = new(0, 1);
    private readonly HashSet<string> _pushed = [];
    private string? _verifiedServer;

    public PcmJitterBuffer Buffer { get; } = new();

    public PhoneMic(ConfigStore cfg, AdbReverse adb, PhoneMediaHub mediaHub, ILogger<PhoneMic> log)
        : this(cfg, adb, log, DefaultOutput(), DefaultConsumerActive, mediaHub) { }

    internal PhoneMic(ConfigStore cfg, AdbReverse? adb, ILogger<PhoneMic> log, Func<string, int, PcmJitterBuffer, IPcmOutput>? output,
        Func<PhoneMicConfig, bool>? consumerActive = null, PhoneMediaHub? mediaHub = null, IAudioDenoiser? denoiser = null)
    {
        _cfg = cfg;
        _adb = adb;
        _mediaHub = mediaHub;
        _log = log;
        _outputFactory = output;
        _consumerActive = consumerActive ?? DefaultConsumerActive;
        _audioProc = new PhoneMicAudioProcessor(denoiser)
        {
            NoiseSuppression = cfg.Get().PhoneMic.NoiseSuppression,
        };
        Buffer.Muted = cfg.Get().PhoneMic.StartMuted;
        if (_mediaHub is not null)
            _mediaHub.AudioPacketReceived += OnNativeAudioPacket;
    }

    internal static string? PairedCaptureNeedle(string? renderEndpoint)
    {
        var ep = (renderEndpoint ?? "").Trim();
        if (ep.Length == 0 || ep.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        if (ep.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)) return "CABLE Output";
        var open = ep.LastIndexOf('(');
        var close = ep.LastIndexOf(')');
        if (open >= 0 && close > open + 1)
        {
            var inner = ep[(open + 1)..close].Trim();
            if (inner.Length > 0) return inner;
        }
        return ep;
    }

    private static bool DefaultConsumerActive(PhoneMicConfig c)
    {
#if WINDOWS
        try
        {
            using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            using var all = en.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active);
            var needle = PairedCaptureNeedle(c.Endpoint);
            var matchedAnyDevice = false;
            var anyCaptureActive = false;
            foreach (var d in all)
            using (d)
            {
                var isPaired = needle is not null
                    ? d.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    : (d.FriendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
                       || d.FriendlyName.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase)
                       || d.FriendlyName.Contains("Virtual Mic for AudioRelay", StringComparison.OrdinalIgnoreCase));
                if (isPaired) matchedAnyDevice = true;
                try
                {
                    var list = d.AudioSessionManager.Sessions;
                    for (var i = 0; i < list.Count; i++)
                    using (var s = list[i])
                    {
                        try
                        {
                            if (s.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                            if (isPaired) return true;
                            anyCaptureActive = true;
                        }
                        catch (System.Runtime.InteropServices.COMException) { }
                    }
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
            }
            return !matchedAnyDevice && anyCaptureActive;
        }
        catch { return false; }
#else
        return true;
#endif
    }

    private static Func<string, int, PcmJitterBuffer, IPcmOutput>? DefaultOutput()
    {
#if WINDOWS
        return (name, latency, buffer) => new WasapiPcmOutput(name, latency, buffer);
#else
        return OperatingSystem.IsLinux() ? (_, latency, buffer) => new PipeWireMic(latency, buffer) : null;
#endif
    }

    // ------------------------------------------------------------ state
    private volatile string _state = "off";
    private volatile string? _problem;
    private volatile string? _outputDevice;
    private volatile string? _outputProblem;
    private volatile bool _demanded;
    private volatile string? _captured;
    private volatile string _transport = "native"; // "native", "scrcpy"
    private volatile string _codec = "opus";       // "opus", "pcm", "raw"
    private long _liveSince, _lostAt, _lastDemandAt, _demandStartedAt, _lastNativeAudioAt, _lastStartupMs = -1;
    public int Reconnects { get; private set; }
    public long LastRecoveryMs { get; private set; } = -1;

    public string State => _state;
    public string? OutputDevice => _outputDevice;
    public bool Muted => Buffer.Muted;
    public bool InUse => _demanded;
    public bool NoiseSuppression => _audioProc.NoiseSuppression;
    public bool DenoiserAvailable => _audioProc.DenoiserAvailable;

    public bool Toggle()
    {
        Buffer.Muted = !Buffer.Muted;
        _log.LogInformation("phone mic {State}", Buffer.Muted ? "muted" : "unmuted");
        StateSignal.Poke();
        return Buffer.Muted;
    }

    public void SetMuted(bool muted)
    {
        Buffer.Muted = muted;
        StateSignal.Poke();
    }

    public bool SetNoiseSuppression(bool? on)
    {
        var next = on ?? !_audioProc.NoiseSuppression;
        _audioProc.NoiseSuppression = next;
        _cfg.SetPhoneMicNoiseSuppression(next);
        _log.LogInformation("phone mic RNNoise {State}", next ? "on" : "off");
        StateSignal.Poke();
        return next;
    }

    public string StateText => _state switch
    {
        "off" => "Off",
        "standby" => "Standby",
        "waiting" => "No phone",
        "connecting" => "Connecting…",
        "error" => "Error",
        _ when _outputDevice is null => "No output device",
        _ => Buffer.Muted ? "Muted" : "Live",
    };

    public bool Enabled => _cfg.Get().PhoneMic.Enabled && _outputFactory is not null;

    internal const string SetupHint = "Set up the phone mic in Settings first";

    public string? SetEnabled(bool? on)
    {
        var c = _cfg.Get().PhoneMic;
        var next = on ?? !c.Enabled;
        if (next)
        {
            if (_outputFactory is null) return "The phone mic works on Windows and Linux only";
            if (_mediaHub is null && (ServerFile(c) is not { } file || !File.Exists(file))) return SetupHint;
        }
        return _cfg.SetPhoneMic(next);
    }

    public int LevelDb => Buffer.HeldPeak is var p and > 0 ? (int)Math.Round(Math.Max(-90, 20 * Math.Log10(p))) : -90;

    public object? PhoneState(bool captured = false) => !Enabled ? null : new
    {
        state = _state,
        text = StateText,
        muted = Buffer.Muted,
        bluetooth = _cfg.Get().PhoneMic.Bluetooth && captured,
        live = _state == "live" && _outputDevice is not null,
        inUse = _demanded,
        onDemand = _cfg.Get().PhoneMic.OnDemand,
        noiseSuppression = _audioProc.NoiseSuppression,
        denoiserAvailable = _audioProc.DenoiserAvailable,
        codec = _codec,
        transport = _transport,
        route = _mediaHub?.ActiveRoute ?? "adb",
        startupMs = Interlocked.Read(ref _lastStartupMs),
        level = LevelDb,
        peak = Math.Round(Buffer.Peak, 3),
        output = _outputDevice,
        problem = _problem ?? _outputProblem,
        reconnects = Reconnects,
        recoveryMs = LastRecoveryMs,
    };

    public object Snapshot() => new
    {
        enabled = _cfg.Get().PhoneMic.Enabled,
        onDemand = _cfg.Get().PhoneMic.OnDemand,
        inUse = _demanded,
        noiseSuppression = _audioProc.NoiseSuppression,
        denoiserAvailable = _audioProc.DenoiserAvailable,
        codec = _codec,
        transport = _transport,
        route = _mediaHub?.ActiveRoute ?? "adb",
        startupMs = Interlocked.Read(ref _lastStartupMs),
        driftRatio = Math.Round(Buffer.CurrentRateRatio, 5),
        level = LevelDb,
        state = _state,
        text = StateText,
        muted = Buffer.Muted,
        problem = _problem,
        output = _outputDevice,
        outputProblem = _outputProblem,
        bufferedMs = Buffer.BufferedMs,
        peak = Math.Round(Buffer.Peak, 3),
        underruns = Buffer.Underruns,
        droppedMs = Buffer.DroppedBytes / ScrcpyAudio.BytesPerMs,
        reconnects = Reconnects,
        lastRecoveryMs = LastRecoveryMs,
        liveForS = _state == "live" ? (Environment.TickCount64 - Interlocked.Read(ref _liveSince)) / 1000 : 0,
    };

    public bool IsCaptured(IReadOnlyCollection<string>? serials) =>
        _captured is { } serial && serials is not null && serials.Contains(serial, StringComparer.Ordinal);

    internal void CaptureForTest(string? serial) => _captured = serial;

    private void SetState(string state, string? problem = null)
    {
        if (state is "off" or "standby" or "waiting") _captured = null;
        if (state == _state && problem == _problem) return;
        _state = state; _problem = problem;
        if (problem is not null) _log.LogWarning("phone mic: {State}: {Problem}", state, problem);
        StateSignal.Poke();
    }

    internal bool UpdateDemand(PhoneMicConfig c, long? nowMs = null)
    {
        var now = nowMs ?? Environment.TickCount64;
        var active = c.Enabled && (!c.OnDemand || _consumerActive(c));
        if (active) Interlocked.Exchange(ref _lastDemandAt, now);
        if (active != _demanded)
        {
            _demanded = active;
            if (active)
            {
                Interlocked.Exchange(ref _demandStartedAt, now);
                Interlocked.Exchange(ref _lastStartupMs, -1);
            }
            WakeOutput();
            WakeLoop();
            StateSignal.Poke();
        }
        return active;
    }

    internal bool ShouldHoldSession(PhoneMicConfig c, long? nowMs = null)
    {
        if (!c.Enabled) return false;
        if (!c.OnDemand) return true;
        if (_demanded) return true;
        var last = Interlocked.Read(ref _lastDemandAt);
        if (last == 0) return false;
        var now = nowMs ?? Environment.TickCount64;
        return now - last < Math.Clamp(c.IdleReleaseSec, 1, 60) * 1000L;
    }

    private void WakeOutput()
    {
        try { _outputWake.Release(); } catch (SemaphoreFullException) { }
    }

    private void WakeLoop()
    {
        try { _loopWake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Native WebSocket ingest: Opus or PCM16 -> optional RNNoise -> adaptive drift-compensating jitter buffer.</summary>
    private void OnNativeAudioPacket(MediaPacketHeader hdr, ReadOnlyMemory<byte> payload)
    {
        var c = _cfg.Get().PhoneMic;
        if (!c.Enabled || (c.OnDemand && !ShouldHoldSession(c))) return;

        _audioProc.NoiseSuppression = c.NoiseSuppression;
        try
        {
            int samples = hdr.Kind == MediaPacketKind.AudioOpus
                ? _audioProc.DecodeOpus(payload.Span, hdr.IsStereoAudio, hdr.AudioFrameSamples, pcm => Buffer.Write(pcm))
                : _audioProc.ProcessRawPcm(payload.Span, hdr.IsStereoAudio, pcm => Buffer.Write(pcm));

            if (samples <= 0) return;

            var now = Environment.TickCount64;
            Interlocked.Exchange(ref _lastNativeAudioAt, now);
            _transport = "native";
            _codec = hdr.Kind == MediaPacketKind.AudioOpus ? "opus" : "pcm";

            if (_state != "live")
            {
                var startAt = Interlocked.Read(ref _demandStartedAt);
                var startupMs = startAt > 0 ? Math.Max(1, now - startAt) : 0;
                Interlocked.Exchange(ref _lastStartupMs, startupMs);
                Interlocked.Exchange(ref _liveSince, now);
                SetState("live");
                WakeOutput();
                _log.LogInformation("phone mic: native {Codec} live via {Route} in {Ms} ms (RNNoise={Rn})",
                    _codec, _mediaHub?.ActiveRoute ?? "ws", startupMs, _audioProc.NoiseSuppression);
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug("phone mic: native decode error: {Msg}", ex.Message);
        }
    }

    // ------------------------------------------------------------ loops
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_outputFactory is null) { SetState("off", null); return; }
        var output = Task.Run(() => OutputLoop(ct), ct);
        var failures = 0;
        var refused = 0;

        while (!ct.IsCancellationRequested)
        {
            var c = _cfg.Get().PhoneMic;
            _audioProc.NoiseSuppression = c.NoiseSuppression;

            if (!c.Enabled)
            {
                if (_demanded) { _demanded = false; StateSignal.Poke(); }
                Interlocked.Exchange(ref _lastDemandAt, 0);
                _mediaHub?.UpdateMicDemand(false, ScrcpyAudio.EffectiveSource(c));
                SetState("off"); failures = 0; refused = 0; Interlocked.Exchange(ref _lostAt, 0);
                await WaitLoop(500, ct);
                continue;
            }
            if (AdbReverse.SessionEnding) { await WaitLoop(1000, ct); continue; }

            UpdateDemand(c);
            if (c.OnDemand && !ShouldHoldSession(c))
            {
                if (_state != "standby")
                {
                    Buffer.Clear();
                    _audioProc.Reset();
                    _mediaHub?.UpdateMicDemand(false, ScrcpyAudio.EffectiveSource(c));
                    SetState("standby");
                    WakeOutput();
                    MemoryTrimmer.RequestTrim(1500);
                    _log.LogInformation("phone mic: standby (no PC app using virtual mic; phone mic hardware off)");
                }
                failures = 0; refused = 0; Interlocked.Exchange(ref _lostAt, 0);
                await WaitLoop(DemandPollMs, ct);
                continue;
            }

            // Demand is active! Push immediate wake to native Android app over SSE + active WebSocket.
            var source = ScrcpyAudio.EffectiveSource(c);
            _mediaHub?.UpdateMicDemand(true, source);
            WakeOutput();

            var now = Environment.TickCount64;
            var nativeFresh = now - Interlocked.Read(ref _lastNativeAudioAt) <= 2000;
            if (nativeFresh)
            {
                await WaitLoop(DemandPollMs, ct);
                continue;
            }

            // Give the native Android app up to 2.0 s to connect & stream Opus before trying scrcpy-server ADB fallback.
            if (_mediaHub is not null)
            {
                var started = Interlocked.Read(ref _demandStartedAt);
                if (started == 0) Interlocked.Exchange(ref _demandStartedAt, now);
                if (_mediaHub.IsConnected || now - Interlocked.Read(ref _demandStartedAt) < 2000)
                {
                    if (_state is "standby" or "off" or "waiting") SetState("connecting");
                    await WaitLoop(DemandPollMs, ct);
                    continue;
                }
            }

            // Fallback path: scrcpy-server 5.0.1 over ADB (only when native Android app isn't connected).
            string? adb, serial;
            try
            {
                adb = AdbReverse.FindAdb(_cfg.Get().AdbPath);
                serial = _adb?.DeviceList.FirstOrDefault();
                if (serial is null && adb is not null && _adb is not null)
                    serial = await ResolveWirelessSerialAsync(adb, ct);
            }
            catch (Exception ex)
            {
                SetState("error", ex.Message);
                await WaitLoop(2000, ct);
                continue;
            }

            if (adb is null || serial is null || ServerFile(c) is null)
            {
                SetState("connecting", _mediaHub is not null ? "Waiting for PhoneBox app (USB or Wi-Fi)…" : (adb is null ? "adb not found" : null));
                await WaitLoop(400, ct);
                continue;
            }

            var liveMs = -1L;
            _captured = serial;
            _transport = "scrcpy";
            _codec = "raw";
            try { liveMs = await RunSession(adb, serial, c, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (PhoneMicUnsupportedException ex)
            {
                var wait = RefusedWaitMs(++refused);
                SetState("error", ex.Message + (wait < UnsupportedRetryMs
                    ? $" Trying again in {wait / 1000} s."
                    : " Trying again in a minute or when another phone is plugged in."));
                Buffer.Clear();
                await WaitUnlessChanged(wait, serial, c, ct);
                continue;
            }
            catch (Exception ex) { SetState("error", ex.Message); }
            Buffer.Clear();
            var after = _cfg.Get().PhoneMic;
            if (!after.Enabled || (after.OnDemand && !ShouldHoldSession(after)))
            {
                _mediaHub?.UpdateMicDemand(false, ScrcpyAudio.EffectiveSource(after));
                SetState(after.Enabled ? "standby" : "off");
                failures = 0; refused = 0; Interlocked.Exchange(ref _lostAt, 0);
                continue;
            }
            if (_state == "live") SetState("connecting");
            if (liveMs >= 0 || Interlocked.Read(ref _lostAt) == 0) Interlocked.Exchange(ref _lostAt, Environment.TickCount64);
            if (liveMs >= 0) refused = 0;
            failures = NextFailures(failures, liveMs);
            if (failures >= 3) ForgetPhone(serial);
            await WaitLoop(RetryDelayMs(failures), ct);
        }
        try { await output; } catch (OperationCanceledException) { }
    }

    internal const long MinLiveMs = 2000;
    internal const int UnsupportedRetryMs = 60_000;
    internal const int BusyRetryMs = 5000;

    internal static int RefusedWaitMs(int times) => times <= 1 ? BusyRetryMs : UnsupportedRetryMs;
    internal static int NextFailures(int failures, long liveMs) => liveMs >= MinLiveMs ? 0 : failures + 1;
    internal static int RetryDelayMs(int failures) =>
        failures == 0 ? 50 : failures <= 6 ? 100 : Math.Min(5000, 100 << Math.Min(failures - 6, 6));

    private async Task WaitUnlessChanged(int ms, string serial, PhoneMicConfig c, CancellationToken ct)
    {
        for (var waited = 0; waited < ms && !ct.IsCancellationRequested; waited += 500)
        {
            await WaitLoop(500, ct);
            if (Environment.TickCount64 - Interlocked.Read(ref _lastNativeAudioAt) <= 1500) return;
            var now = _cfg.Get().PhoneMic;
            var usbSerial = _adb?.DeviceList.FirstOrDefault();
            if (!now.Enabled || ScrcpyAudio.EffectiveSource(now) != ScrcpyAudio.EffectiveSource(c) || (usbSerial is not null && usbSerial != serial)) return;
        }
    }

    private async Task WaitLoop(int ms, CancellationToken ct)
    {
        try { await _loopWake.WaitAsync(ms, ct); } catch (OperationCanceledException) { }
    }

    internal static string OutputName(PhoneMicConfig c) =>
#if WINDOWS
        (c.Endpoint ?? "").Trim();
#else
        OperatingSystem.IsLinux() ? PipeWireMic.Name : (c.Endpoint ?? "").Trim();
#endif

    /// <summary>Event-woken WASAPI output loop: opens immediately when demand fires (0 ms polling lag).</summary>
    private async Task OutputLoop(CancellationToken ct)
    {
        IPcmOutput? output = null;
        string? name = null;
        int latency = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var c = _cfg.Get().PhoneMic;
                    var isWifi = string.Equals(_mediaHub?.ActiveRoute, "wifi", StringComparison.OrdinalIgnoreCase);
                    // On Wi-Fi (especially while 3.5 Mbps video shares the radio), give the jitter buffer enough
                    // headroom above one WASAPI pull chunk so bursts are absorbed smoothly via drift compensation
                    // with zero underruns and zero hard drops. On USB, stay razor-tight at configured LatencyMs.
                    var bufTarget = isWifi ? Math.Max(c.LatencyMs, 60) : c.LatencyMs;
                    var bufMax = isWifi ? Math.Max(c.MaxBufferMs, 260) : Math.Max(c.MaxBufferMs, bufTarget * 3);
                    Buffer.Configure(bufTarget, bufMax, c.Gain);
                    var want = c.Enabled && (!c.OnDemand || ShouldHoldSession(c)) ? OutputName(c) : "";
                    if (output is not null && (output.Faulted || want != name || c.LatencyMs != latency))
                    {
                        if (output.Faulted) _log.LogWarning("phone mic: playback on {Device} stopped; reopening", output.DeviceName);
                        var old = output;
                        output = null; _outputDevice = null;
                        old.Dispose();
                    }
                    if (output is null && want.Length > 0)
                    {
                        var wasapiLat = Math.Clamp(Math.Min(c.LatencyMs, 25), 15, 200);
                        output = _outputFactory!(want, wasapiLat, Buffer);
                        name = want; latency = c.LatencyMs;
                        _outputDevice = output.DeviceName; _outputProblem = null;
                        _log.LogInformation("phone mic: playing into {Device} ({Ms} ms jitter target, {WMs} ms WASAPI)", output.DeviceName, bufTarget, wasapiLat);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (_outputProblem != ex.Message) _log.LogWarning("phone mic: no output ({Message})", ex.Message);
                    _outputProblem = ex.Message;
                    if (output is not null) { try { output.Dispose(); } catch { } output = null; }
                    _outputDevice = null;
                }
                var waitMs = output is null ? 500 : 350;
                try { await _outputWake.WaitAsync(waitMs, ct); } catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            try { output?.Dispose(); } catch { }
            _outputDevice = null;
        }
    }

    private async Task<long> RunSession(string adb, string serial, PhoneMicConfig c, CancellationToken ct)
    {
        var source = ScrcpyAudio.EffectiveSource(c);
        SetState("connecting", _problem);
        await EnsureServer(adb, serial, c, ct);

        var scid = RandomNumberGenerator.GetInt32(0, int.MaxValue);
        var port = UsbLink.FreeLoopbackPort();
        await AdbReverse.Adb(adb, $"-s {serial} forward tcp:{port} localabstract:{ScrcpyAudio.SocketName(scid)}", ct);
        Process? server = null;
        var started = Environment.TickCount64;
        try
        {
            server = StartServer(adb, serial, scid, source);
            using var socket = await Connect(port, server, ct);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            var meta = new byte[ScrcpyAudio.MetaLength];
            await ReadExactly(stream, meta, ct);
            var (device, codec) = ScrcpyAudio.ParseMeta(meta);
            if (ScrcpyAudio.CodecProblem(codec) is { } problem) throw new PhoneMicUnsupportedException(problem);

            var lost = Interlocked.Exchange(ref _lostAt, 0);
            if (lost != 0) { LastRecoveryMs = Environment.TickCount64 - lost; Reconnects++; }
            Interlocked.Exchange(ref _liveSince, Environment.TickCount64);
            Interlocked.Exchange(ref _lastStartupMs, Environment.TickCount64 - started);
            SetState("live");
            _log.LogInformation("phone mic: scrcpy fallback live from {Device} ({Source}) after {Ms} ms", device, source,
                Environment.TickCount64 - started);

            var header = new byte[ScrcpyAudio.HeaderLength];
            var payload = new byte[64 * 1024];
            var checkedAt = Environment.TickCount64;
            while (!ct.IsCancellationRequested)
            {
                // Yield immediately if the native Android WebSocket came online.
                if (Environment.TickCount64 - Interlocked.Read(ref _lastNativeAudioAt) <= 1500) break;

                if (Environment.TickCount64 - checkedAt >= ConfigCheckMs)
                {
                    checkedAt = Environment.TickCount64;
                    var now = _cfg.Get().PhoneMic;
                    _audioProc.NoiseSuppression = now.NoiseSuppression;
                    UpdateDemand(now);
                    var usbSerial = _adb?.DeviceList.FirstOrDefault();
                    if (!now.Enabled || (now.OnDemand && !ShouldHoldSession(now)) || ScrcpyAudio.EffectiveSource(now) != ScrcpyAudio.EffectiveSource(c) || (usbSerial is not null && usbSerial != serial)) break;
                }
                if (!await ReadExactly(stream, header, ct, eofOk: true)) break;
                var h = ScrcpyAudio.ParseHeader(header);
                if (h.Length > payload.Length) payload = new byte[h.Length];
                await ReadExactly(stream, payload.AsMemory(0, h.Length), ct);
                if (!h.Config)
                {
                    if (_audioProc.NoiseSuppression && _audioProc.DenoiserAvailable)
                        _audioProc.ProcessRawPcm(payload.AsSpan(0, h.Length), stereo: true, pcm => Buffer.Write(pcm));
                    else
                        Buffer.Write(payload.AsSpan(0, h.Length));
                }
            }
            return LiveFor();
        }
        catch (IOException) when (_state == "live")
        {
            return LiveFor();
        }
        finally
        {
            if (server is not null)
            {
                if (!await Exited(server, 1500))
                {
                    try { await AdbReverse.Adb(adb, $"-s {serial} shell pkill -f '[s]cid={scid:x8}'", CancellationToken.None, anyExit: true); } catch { }
                    await Exited(server, 3000);
                }
                server.Dispose();
            }
            try { await AdbReverse.Adb(adb, $"-s {serial} forward --remove tcp:{port}", CancellationToken.None, anyExit: true); } catch { }
        }
    }

    private long LiveFor() => _state == "live" ? Environment.TickCount64 - Interlocked.Read(ref _liveSince) : -1;

    private static async Task<bool> Exited(Process p, int ms)
    {
        try
        {
            using var wait = new CancellationTokenSource(ms);
            await p.WaitForExitAsync(wait.Token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (InvalidOperationException) { return true; }
    }

    private Process StartServer(string adb, string serial, int scid, string source)
    {
        ToolProcess.RefuseAdbWhileSessionEnds(adb);
        var psi = new ProcessStartInfo(adb)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = AppPaths.NeutralCwd,
        };
        foreach (var a in new[] { "-s", serial, "shell", ScrcpyAudio.ServerCommand(scid, source) }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new IOException("could not start adb");
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        return p;
    }

    private static async Task<Socket> Connect(int port, Process server, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 8000;
        var one = new byte[1];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (server.HasExited) throw new IOException("the phone's scrcpy server exited before accepting");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(1200);
                if (await socket.ReceiveAsync(one, SocketFlags.None, wait.Token) == 1) return socket;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { }
            socket.Dispose();
            if (Environment.TickCount64 > deadline) throw new IOException("the phone's scrcpy server did not answer");
            await Task.Delay(50, ct);
        }
    }

    private static async Task<bool> ReadExactly(Stream stream, Memory<byte> buffer, CancellationToken ct, bool eofOk = false)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(ReadTimeoutMs);
            int n;
            try { n = await stream.ReadAsync(buffer[read..], wait.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("no audio from the phone for a while"); }
            if (n == 0)
            {
                if (read == 0 && eofOk) return false;
                throw new IOException("the stream ended");
            }
            read += n;
        }
        return true;
    }

    internal string? ServerFile(PhoneMicConfig c) =>
        !string.IsNullOrWhiteSpace(c.ServerPath) ? c.ServerPath
            : new[] { PhoneDeviceSetup.ManagedServerPath(_cfg), Path.Combine(AppContext.BaseDirectory, "scrcpy-server"), Path.Combine(Path.GetDirectoryName(_cfg.Path) ?? "", "scrcpy-server") }
                .FirstOrDefault(File.Exists);

    internal static bool IsOfficialServer(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(f)) == ScrcpyAudio.ServerSha256;
    }

    private async Task EnsureServer(string adb, string serial, PhoneMicConfig c, CancellationToken ct)
    {
        if (_pushed.Contains(serial)) return;
        var path = ServerFile(c);
        if (path is null || !File.Exists(path))
            throw new FileNotFoundException("scrcpy-server 5.0.1 not found");
        var info = new FileInfo(path);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        if (_verifiedServer != key)
        {
            if (!IsOfficialServer(path)) throw new InvalidDataException("the scrcpy-server file is not the official 5.0.1 (SHA-256 differs)");
            _verifiedServer = key;
        }
        var remote = await AdbReverse.Adb(adb, $"-s {serial} shell sha256sum {ScrcpyAudio.RemotePath}", ct, anyExit: true);
        if (!remote.StartsWith(ScrcpyAudio.ServerSha256, StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo(adb);
            foreach (var a in new[] { "-s", serial, "push", path, ScrcpyAudio.RemotePath }) psi.ArgumentList.Add(a);
            var r = await ToolProcess.RunAsync(psi, TimeSpan.FromSeconds(30), ct);
            if (r.ExitCode != 0) throw new IOException("could not copy scrcpy-server to the phone");
        }
        _pushed.Add(serial);
    }

    internal void ForgetPhone(string serial) => _pushed.Remove(serial);

    private static async Task<string?> ResolveWirelessSerialAsync(string adb, CancellationToken ct)
    {
        try
        {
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
        catch { return null; }
    }

    public override void Dispose()
    {
        if (_mediaHub is not null) _mediaHub.AudioPacketReceived -= OnNativeAudioPacket;
        _audioProc.Dispose();
        _outputWake.Dispose();
        _loopWake.Dispose();
        base.Dispose();
    }
}
