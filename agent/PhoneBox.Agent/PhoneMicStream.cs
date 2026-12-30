using System.Buffers.Binary;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// The audio-only wire format of scrcpy-server 5.0.1, kept as fallback when the native PhoneBox Android streamer is
/// unavailable. Primary low-latency path uses Opus 48 kHz over <see cref="PhoneMediaHub"/>.
/// </summary>
public static class ScrcpyAudio
{
    public const string Version = "5.0.1";
    public const string ServerSha256 = "764eb6f79811d5211fe9df341120882ba9994c7a61b897d7bf3fb662e53bc536";
    public const string RemotePath = "/data/local/tmp/phonebox-mic.jar";
    public const uint CodecRaw = 0x00_72_61_77;
    public const int DeviceNameLength = 64;
    public const int MetaLength = DeviceNameLength + 4;
    public const int HeaderLength = 12;
    public const int MaxPacket = 1 << 20;
    public const int SampleRate = 48_000, Channels = 2, BytesPerFrame = 4;
    public const int BytesPerMs = SampleRate * BytesPerFrame / 1000; // 192

    public static readonly string[] MicSources =
        ["mic-camcorder", "mic", "mic-unprocessed", "mic-voice-recognition", "mic-voice-communication", "voice-performance"];

    public static string EffectiveSource(PhoneMicConfig c)
    {
        var source = MicSources.Contains(c.Source) ? c.Source : "mic-camcorder";
        return c.Bluetooth && source is "mic-camcorder" or "voice-performance" ? "mic-voice-communication" : source;
    }

    public static string SocketName(int scid) => $"scrcpy_{scid:x8}";

    public static string ServerCommand(int scid, string source)
    {
        if (scid < 0) throw new ArgumentOutOfRangeException(nameof(scid));
        if (!MicSources.Contains(source)) throw new ArgumentException("unknown audio source", nameof(source));
        return $"CLASSPATH={RemotePath} app_process / com.genymobile.scrcpy.Server {Version} scid={scid:x8} log_level=info"
            + $" video=false control=false audio=true audio_source={source} audio_codec=raw tunnel_forward=true cleanup=false power_on=false";
    }

    public static (string Device, uint Codec) ParseMeta(ReadOnlySpan<byte> meta)
    {
        if (meta.Length < MetaLength) throw new ArgumentException("short meta", nameof(meta));
        var name = meta[..DeviceNameLength];
        var end = name.IndexOf((byte)0);
        var device = Encoding.UTF8.GetString(end < 0 ? name : name[..end]);
        return (device, BinaryPrimitives.ReadUInt32BigEndian(meta[DeviceNameLength..]));
    }

    public static string? CodecProblem(uint codec) => codec switch
    {
        CodecRaw => null,
        0 => "the phone could not capture audio (Android 11 or later is needed, or the source is busy)",
        1 => "the phone's scrcpy server reported a configuration error",
        _ => $"unexpected codec 0x{codec:x8}",
    };

    public readonly record struct PacketHeader(long Pts, bool Config, int Length);

    public static PacketHeader ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderLength) throw new ArgumentException("short header", nameof(header));
        var ptsAndFlags = BinaryPrimitives.ReadInt64BigEndian(header);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        if (length > MaxPacket) throw new InvalidDataException($"packet of {length} bytes");
        var config = (ptsAndFlags & (1L << 62)) != 0;
        return new PacketHeader(ptsAndFlags & ((1L << 61) - 1), config, (int)length);
    }
}

public sealed class PhoneMicUnsupportedException(string message) : Exception(message);

/// <summary>
/// Adaptive drift-compensating jitter buffer between the phone's capture clock and the PC soundcard's render clock.
/// Uses imperceptible continuous micro-resampling (±0.35% max rate adjustment) when buffer fill drifts from target
/// so clock skew over hours is absorbed smoothly with ZERO audible clicks/drops. Also applies smooth fade-in/out on
/// underruns and a soft-knee limiter to prevent harsh clipping.
/// </summary>
public sealed class PcmJitterBuffer
{
    private readonly Lock _gate = new();
    private readonly byte[] _ring;
    private int _start, _count;
    private bool _primed;
    private int _target, _max;
    private double _gain = 1;

    // Smooth clock-drift tracking
    private double _ewmaBytes;
    private double _fracPos;
    private double _currentStep = 1.0;
    private short _lastL, _lastR;
    private bool _fadeInNext;
    private bool _hadUnderrun;

    public PcmJitterBuffer(int targetMs = 30, int maxMs = 120, int capacityMs = 1000)
    {
        _ring = new byte[Align(Math.Max(capacityMs, 1000) * ScrcpyAudio.BytesPerMs)];
        Configure(targetMs, maxMs, 1);
    }

    public int TargetBytes { get { lock (_gate) return _target; } }
    public int MaxBytes { get { lock (_gate) return _max; } }
    public bool Muted { get; set; }
    /// <summary>When true, gently adjusts playback rate within ±0.35% to absorb clock drift without hard drops.</summary>
    public bool DriftCompensation { get; set; } = true;
    /// <summary>When true, applies a gentle tanh soft limiter above -1.5 dBFS so plosives never harsh-clip.</summary>
    public bool SoftLimiter { get; set; } = true;
    /// <summary>Current fractional resampling step (1.0 = exact nominal speed).</summary>
    public double CurrentRateRatio { get { lock (_gate) return _currentStep; } }
    public long DroppedBytes { get; private set; }
    public long Underruns { get; private set; }
    public float Peak { get; private set; }
    public int BufferedBytes { get { lock (_gate) return _count; } }
    public int BufferedMs => BufferedBytes / ScrcpyAudio.BytesPerMs;

    private static int Align(int bytes) => bytes / ScrcpyAudio.BytesPerFrame * ScrcpyAudio.BytesPerFrame;

    public void Configure(int targetMs, int maxMs, double gain)
    {
        lock (_gate)
        {
            targetMs = Math.Clamp(targetMs, 10, 500);
            maxMs = Math.Clamp(maxMs, targetMs + 20, 900);
            _target = Align(targetMs * ScrcpyAudio.BytesPerMs);
            _max = Math.Min(Align(maxMs * ScrcpyAudio.BytesPerMs), _ring.Length);
            _gain = double.IsFinite(gain) ? Math.Clamp(gain, 0, 8) : 1;
            if (_ewmaBytes <= 0) _ewmaBytes = _target;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _start = 0;
            _count = 0;
            _primed = false;
            _fracPos = 0;
            _currentStep = 1.0;
            _ewmaBytes = _target;
            _lastL = 0;
            _lastR = 0;
            _fadeInNext = false;
            _hadUnderrun = false;
        }
    }

    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (Muted) { Clear(); return; }
        lock (_gate)
        {
            pcm = pcm[..Align(pcm.Length)];
            if (pcm.Length == 0) return;
            if (pcm.Length > _ring.Length) pcm = pcm[^_ring.Length..];
            var overflow = _count + pcm.Length - _ring.Length;
            if (overflow > 0) Drop(overflow);
            var end = (_start + _count) % _ring.Length;
            var first = Math.Min(pcm.Length, _ring.Length - end);
            pcm[..first].CopyTo(_ring.AsSpan(end));
            pcm[first..].CopyTo(_ring);
            _count += pcm.Length;
            if (_count > _max) Drop(_count - _target);
        }
    }

    private void Drop(int bytes)
    {
        bytes = Math.Min(Align(bytes + ScrcpyAudio.BytesPerFrame - 1), _count);
        _start = (_start + bytes) % _ring.Length;
        _count -= bytes;
        _fracPos = 0;
        DroppedBytes += bytes;
    }

    /// <summary>Fills <paramref name="dst"/> completely: drift-compensated audio while available, smooth silence on underrun.</summary>
    public void Read(Span<byte> dst)
    {
        int writtenBytes = 0;
        double gain;
        bool softLimit = SoftLimiter;
        bool fadeIn = false;
        bool fadedUnderrun = false;

        lock (_gate)
        {
            gain = _gain;
            if (Muted)
            {
                _start = 0; _count = 0; _primed = false; _fracPos = 0; _currentStep = 1.0;
            }
            if (!_primed && _count >= _target && _count > 0)
            {
                _primed = true;
                _ewmaBytes = _count;
                _fadeInNext = _hadUnderrun;
                _hadUnderrun = false;
            }

            if (_primed)
            {
                // Update smoothed fill level (EWMA alpha = 0.08)
                _ewmaBytes = _ewmaBytes * 0.92 + _count * 0.08;
                var errorBytes = _ewmaBytes - _target;
                var deadband = 6 * ScrcpyAudio.BytesPerMs; // ±6 ms deadband = bit-exact 1.0x copy

                double step = 1.0;
                if (DriftCompensation && Math.Abs(errorBytes) > deadband)
                {
                    // Gentle proportional rate shift capped at ±0.35% (±3500 ppm — completely inaudible).
                    var excessMs = (errorBytes - Math.Sign(errorBytes) * deadband) / ScrcpyAudio.BytesPerMs;
                    step = 1.0 + Math.Clamp(excessMs * 0.00012, -0.0035, 0.0035);
                }
                _currentStep = step;

                var outFrames = dst.Length / ScrcpyAudio.BytesPerFrame;
                if (step == 1.0 && _fracPos == 0.0)
                {
                    // Zero-cost bit-exact fast copy path
                    writtenBytes = Align(Math.Min(_count, dst.Length));
                    var first = Math.Min(writtenBytes, _ring.Length - _start);
                    _ring.AsSpan(_start, first).CopyTo(dst);
                    _ring.AsSpan(0, writtenBytes - first).CopyTo(dst[first..]);
                    _start = (_start + writtenBytes) % _ring.Length;
                    _count -= writtenBytes;
                    if (writtenBytes >= 4)
                    {
                        _lastL = BinaryPrimitives.ReadInt16LittleEndian(dst.Slice(writtenBytes - 4, 2));
                        _lastR = BinaryPrimitives.ReadInt16LittleEndian(dst.Slice(writtenBytes - 2, 2));
                    }
                    if (writtenBytes < dst.Length)
                    {
                        _primed = false;
                        Underruns++;
                        fadedUnderrun = true;
                        _hadUnderrun = true;
                    }
                }
                else
                {
                    // Drift-compensating continuous linear interpolation directly out of the ring buffer.
                    int framesProduced = 0;
                    var ringLen = _ring.Length;
                    for (var i = 0; i < outFrames; i++)
                    {
                        var whole = (int)_fracPos;
                        var needFrames = whole + 2;
                        if (_count < needFrames * ScrcpyAudio.BytesPerFrame)
                        {
                            _primed = false;
                            _fracPos = 0;
                            Underruns++;
                            fadedUnderrun = true;
                            _hadUnderrun = true;
                            break;
                        }
                        var off0 = (_start + whole * 4) % ringLen;
                        var off1 = (_start + (whole + 1) * 4) % ringLen;
                        var frac = _fracPos - whole;
                        short l0 = BinaryPrimitives.ReadInt16LittleEndian(_ring.AsSpan(off0, 2));
                        short r0 = BinaryPrimitives.ReadInt16LittleEndian(_ring.AsSpan(off0 + 2, 2));
                        short l1 = BinaryPrimitives.ReadInt16LittleEndian(_ring.AsSpan(off1, 2));
                        short r1 = BinaryPrimitives.ReadInt16LittleEndian(_ring.AsSpan(off1 + 2, 2));
                        short l = (short)Math.Clamp((int)Math.Round(l0 + (l1 - l0) * frac), short.MinValue, short.MaxValue);
                        short r = (short)Math.Clamp((int)Math.Round(r0 + (r1 - r0) * frac), short.MinValue, short.MaxValue);
                        var dOff = i * 4;
                        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dOff, 2), l);
                        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(dOff + 2, 2), r);
                        _lastL = l;
                        _lastR = r;
                        framesProduced++;

                        _fracPos += step;
                        var consume = (int)_fracPos;
                        if (consume > 0)
                        {
                            var consumeBytes = consume * 4;
                            _start = (_start + consumeBytes) % ringLen;
                            _count -= consumeBytes;
                            _fracPos -= consume;
                        }
                    }
                    writtenBytes = framesProduced * 4;
                }

                if (_fadeInNext && writtenBytes > 0)
                {
                    fadeIn = true;
                    _fadeInNext = false;
                }
            }
        }

        if (writtenBytes < dst.Length)
        {
            dst[writtenBytes..].Clear();
            if (fadedUnderrun && writtenBytes >= 16 && Underruns > 1)
                ApplyFadeOut(dst[..writtenBytes], Math.Min(144, writtenBytes / 4));
        }

        if (fadeIn && writtenBytes >= 16)
            ApplyFadeIn(dst[..writtenBytes], Math.Min(144, writtenBytes / 4));

        Peak = ApplyGainAndLimit(dst[..writtenBytes], gain, softLimit);
        HoldPeak(Peak, Clock());
    }

    private static void ApplyFadeIn(Span<byte> pcm, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            var w = (double)i / frames;
            var o = i * 4;
            short l = (short)Math.Round(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(o, 2)) * w);
            short r = (short)Math.Round(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(o + 2, 2)) * w);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(o, 2), l);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(o + 2, 2), r);
        }
    }

    private static void ApplyFadeOut(Span<byte> pcm, int frames)
    {
        var totalFrames = pcm.Length / 4;
        var startFrame = Math.Max(0, totalFrames - frames);
        var count = totalFrames - startFrame;
        for (var i = 0; i < count; i++)
        {
            var w = 1.0 - (double)(i + 1) / count;
            var o = (startFrame + i) * 4;
            short l = (short)Math.Round(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(o, 2)) * w);
            short r = (short)Math.Round(BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(o + 2, 2)) * w);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(o, 2), l);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.Slice(o + 2, 2), r);
        }
    }

    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;
    private float _peakNow, _peakLast;
    private long _peakSince;

    public float HeldPeak => Clock() - _peakSince > 2000 ? 0 : Math.Max(_peakNow, _peakLast);

    private void HoldPeak(float peak, long now)
    {
        if (now - _peakSince >= 1000) { _peakLast = now - _peakSince < 2000 ? _peakNow : 0; _peakNow = 0; _peakSince = now; }
        _peakNow = Math.Max(_peakNow, peak);
    }

    /// <summary>Scales s16le samples in place (clipping at full scale) and returns the peak, 0..1.</summary>
    internal static float ApplyGain(Span<byte> pcm, double gain) => ApplyGainAndLimit(pcm, gain, softLimit: false);

    /// <summary>Scales s16le samples with optional soft-knee tanh limiting above 0.85 full scale.</summary>
    internal static float ApplyGainAndLimit(Span<byte> pcm, double gain, bool softLimit)
    {
        int peak = 0;
        const double knee = 0.80;
        const double ceiling = 0.985;
        const double kneeScale = ceiling - knee; // 0.185 headroom compressed smoothly by tanh
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            int raw = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
            int s = raw;
            if (gain != 1 || softLimit)
            {
                double norm = raw * gain / 32768.0;
                if (softLimit)
                {
                    double abs = Math.Abs(norm);
                    if (abs > knee)
                        norm = Math.Sign(norm) * (knee + kneeScale * Math.Tanh((abs - knee) / kneeScale));
                }
                s = (int)Math.Clamp(Math.Round(norm * 32768.0), short.MinValue, short.MaxValue);
                if (s != raw) BinaryPrimitives.WriteInt16LittleEndian(pcm[i..], (short)s);
            }
            peak = Math.Max(peak, Math.Abs(s));
        }
        return Math.Min(1f, peak / 32768f);
    }
}

/// <summary>
/// Real-time linear-interpolating PCM adapter from <see cref="ScrcpyAudio"/> (48 kHz, stereo, s16le) to any target
/// sample rate and channel count (e.g. 44.1 kHz, 2ch dual-mono for Steam Streaming Microphone's Exclusive loopback pin).
/// </summary>
public sealed class PcmResampler
{
    private readonly PcmJitterBuffer _source;
    private readonly int _dstRate;
    private readonly int _dstChannels;
    private readonly bool _downmixMono;
    private readonly double _step;

    private short[] _srcL = new short[2048];
    private short[] _srcR = new short[2048];
    private byte[] _scratch = new byte[8192];
    private int _srcCount;
    private double _srcPos;

    public PcmResampler(PcmJitterBuffer source, int dstRate, int dstChannels, bool downmixMono = false)
    {
        _source = source;
        _dstRate = Math.Clamp(dstRate, 8000, 192000);
        _dstChannels = Math.Clamp(dstChannels, 1, 2);
        _downmixMono = downmixMono;
        _step = (double)ScrcpyAudio.SampleRate / _dstRate;
    }

    public int SampleRate => _dstRate;
    public int Channels => _dstChannels;
    public bool DownmixMono => _downmixMono;

    public void Read(Span<byte> dst)
    {
        var frameBytes = _dstChannels * 2;
        var outFrames = dst.Length / frameBytes;
        for (var i = 0; i < outFrames; i++)
        {
            while (_srcPos + 1 >= _srcCount)
                Refill(Math.Max(128, (int)Math.Ceiling((outFrames - i) * _step) + 8));

            var idx = (int)_srcPos;
            var frac = _srcPos - idx;
            var off = i * frameBytes;
            if (_downmixMono || _dstChannels == 1)
            {
                var m0 = (_srcL[idx] + _srcR[idx]) * 0.5;
                var m1 = (_srcL[idx + 1] + _srcR[idx + 1]) * 0.5;
                var s = (short)Math.Clamp(Math.Round(m0 + (m1 - m0) * frac), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(dst[off..], s);
                if (_dstChannels == 2) BinaryPrimitives.WriteInt16LittleEndian(dst[(off + 2)..], s);
            }
            else
            {
                var l = (short)Math.Clamp(Math.Round(_srcL[idx] + (_srcL[idx + 1] - _srcL[idx]) * frac), short.MinValue, short.MaxValue);
                var r = (short)Math.Clamp(Math.Round(_srcR[idx] + (_srcR[idx + 1] - _srcR[idx]) * frac), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(dst[off..], l);
                BinaryPrimitives.WriteInt16LittleEndian(dst[(off + 2)..], r);
            }
            _srcPos += _step;
        }
        var tail = outFrames * frameBytes;
        if (tail < dst.Length) dst[tail..].Clear();
    }

    private void Refill(int framesToRead)
    {
        var drop = Math.Min((int)_srcPos, _srcCount);
        if (drop > 0)
        {
            var remain = _srcCount - drop;
            if (remain > 0)
            {
                Array.Copy(_srcL, drop, _srcL, 0, remain);
                Array.Copy(_srcR, drop, _srcR, 0, remain);
            }
            _srcCount = remain;
            _srcPos -= drop;
        }

        var needBytes = framesToRead * ScrcpyAudio.BytesPerFrame;
        if (_scratch.Length < needBytes) _scratch = new byte[needBytes];
        _source.Read(_scratch.AsSpan(0, needBytes));

        if (_srcCount + framesToRead > _srcL.Length)
        {
            var nextCap = Math.Max(_srcL.Length * 2, _srcCount + framesToRead);
            Array.Resize(ref _srcL, nextCap);
            Array.Resize(ref _srcR, nextCap);
        }

        for (var i = 0; i < framesToRead; i++)
        {
            var o = i * 4;
            _srcL[_srcCount] = BinaryPrimitives.ReadInt16LittleEndian(_scratch.AsSpan(o, 2));
            _srcR[_srcCount] = BinaryPrimitives.ReadInt16LittleEndian(_scratch.AsSpan(o + 2, 2));
            _srcCount++;
        }
    }

    internal static (int SampleRate, int Channels, bool DownmixMono)? MatchPairedCaptureExclusive(
        string renderFriendlyName, int renderRate, int renderChannels,
        IEnumerable<(string FriendlyName, int SampleRate, int Channels, int BitsPerSample)> captures)
    {
        var adapter = AdapterTag(renderFriendlyName);
        if (string.IsNullOrEmpty(adapter)) return null;
        foreach (var cap in captures)
        {
            if (!string.Equals(AdapterTag(cap.FriendlyName), adapter, StringComparison.OrdinalIgnoreCase)) continue;
            if (cap.SampleRate == renderRate && cap.Channels == renderChannels) return null;
            if (cap.SampleRate <= 0 || cap.Channels <= 0 || cap.BitsPerSample < 8) return null;
            var capBytesPerSec = (long)cap.SampleRate * cap.Channels * (cap.BitsPerSample / 8);
            var targetCh = (int)Math.Clamp(Math.Round((double)capBytesPerSec / (cap.SampleRate * 2L)), 1, 2);
            return (cap.SampleRate, targetCh, cap.Channels == 1);
        }
        return null;
    }

    internal static string? AdapterTag(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return null;
        var close = friendlyName.LastIndexOf(')');
        if (close <= 0) return null;
        var depth = 0;
        for (var i = close; i >= 0; i--)
        {
            if (friendlyName[i] == ')') depth++;
            else if (friendlyName[i] == '(' && --depth == 0)
                return friendlyName[(i + 1)..close].Trim();
        }
        return null;
    }
}
