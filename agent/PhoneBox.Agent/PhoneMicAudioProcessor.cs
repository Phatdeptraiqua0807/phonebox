using System.Buffers.Binary;
using Concentus;

namespace PhoneBox.Agent;

public interface IAudioDenoiser : IDisposable
{
    bool Available { get; }
    /// <summary>Denoises one 48 kHz mono PCM16 buffer in place; returns average VAD probability [0..1].</summary>
    float ProcessMono48k(Span<short> pcm);
}

#if WINDOWS
/// <summary>
/// Real-time AI voice denoiser backed by Mozilla RNNoise (<c>rnnoise.dll</c> via <c>YellowDogMan.RRNoise.NET</c>).
/// Processes 480-sample (10 ms @ 48 kHz) mono blocks with zero per-frame heap allocations.
/// </summary>
internal sealed unsafe class RnNoiseDenoiser : IAudioDenoiser
{
    public const int FrameSize = 480; // 10 ms at 48 kHz
    private readonly Lock _gate = new();
    private IntPtr _state;
    private readonly float[] _inBuf = new float[FrameSize];
    private readonly float[] _outBuf = new float[FrameSize];
    private readonly short[] _pending = new short[FrameSize];
    private int _pendingCount;
    private bool _disposed;

    public bool Available => _state != IntPtr.Zero && !_disposed;

    public RnNoiseDenoiser()
    {
        try
        {
            _state = RNNoise.NET.Native.rnnoise_create(IntPtr.Zero);
        }
        catch
        {
            _state = IntPtr.Zero;
        }
    }

    public float ProcessMono48k(Span<short> pcm)
    {
        if (pcm.IsEmpty) return 0f;
        lock (_gate)
        {
            if (_state == IntPtr.Zero || _disposed) return 1f;
            float vadSum = 0f;
            int blocks = 0;

            // Fast path when caller gives exact multiples of 480 samples (e.g., 960 samples = 20 ms Opus frame).
            if (_pendingCount == 0 && pcm.Length % FrameSize == 0)
            {
                for (var off = 0; off < pcm.Length; off += FrameSize)
                {
                    vadSum += RunBlockLocked(pcm.Slice(off, FrameSize));
                    blocks++;
                }
                return blocks > 0 ? vadSum / blocks : 0f;
            }

            // General framing path for arbitrary chunk sizes.
            var writeIdx = 0;
            for (var i = 0; i < pcm.Length; i++)
            {
                _pending[_pendingCount++] = pcm[i];
                if (_pendingCount == FrameSize)
                {
                    vadSum += RunBlockLocked(_pending);
                    blocks++;
                    var copyLen = Math.Min(FrameSize, pcm.Length - writeIdx);
                    _pending.AsSpan(0, copyLen).CopyTo(pcm.Slice(writeIdx, copyLen));
                    writeIdx += copyLen;
                    _pendingCount = 0;
                }
            }
            return blocks > 0 ? vadSum / blocks : 0f;
        }
    }

    private float RunBlockLocked(Span<short> block)
    {
        for (var i = 0; i < FrameSize; i++) _inBuf[i] = block[i];
        float vad;
        fixed (float* pIn = _inBuf)
        fixed (float* pOut = _outBuf)
        {
            vad = RNNoise.NET.Native.rnnoise_process_frame(_state, pOut, pIn);
        }
        for (var i = 0; i < FrameSize; i++)
        {
            var v = _outBuf[i];
            block[i] = v >= short.MaxValue ? short.MaxValue : v <= short.MinValue ? short.MinValue : (short)MathF.Round(v);
        }
        return vad;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_state != IntPtr.Zero)
            {
                try { RNNoise.NET.Native.rnnoise_destroy(_state); } catch { }
                _state = IntPtr.Zero;
            }
        }
    }
}
#endif

internal sealed class PassthroughDenoiser : IAudioDenoiser
{
    public bool Available => false;
    public float ProcessMono48k(Span<short> pcm) => 1f;
    public void Dispose() { }
}

/// <summary>
/// Decodes incoming native phone mic packets (Opus 48 kHz mono/stereo via Concentus, or PCM16 fallback),
/// optionally applies real-time AI noise suppression (<see cref="IAudioDenoiser"/>), and outputs interleaved
/// 48 kHz stereo s16le bytes ready for <see cref="PcmJitterBuffer"/>.
/// </summary>
public sealed class PhoneMicAudioProcessor : IDisposable
{
    private readonly Lock _gate = new();
    private readonly IAudioDenoiser? _injectedDenoiser;
    private IAudioDenoiser? _lazyDenoiser;
    private bool _denoiserFailed;
    private IOpusDecoder? _opus;
    private int _opusChannels;
    private short[]? _pcmScratch;
    private byte[]? _stereoOut;
    private bool _disposed;

    public bool NoiseSuppression { get; set; } = true;
    public bool DenoiserAvailable => _injectedDenoiser?.Available ?? (OperatingSystem.IsWindows() && !_denoiserFailed);
    public float LastVadProbability { get; private set; }

    public PhoneMicAudioProcessor(IAudioDenoiser? denoiser = null)
    {
        _injectedDenoiser = denoiser;
    }

    private IAudioDenoiser? GetOrCreateDenoiserLocked()
    {
        if (_injectedDenoiser is not null) return _injectedDenoiser;
        if (!OperatingSystem.IsWindows() || _denoiserFailed || _disposed) return null;
        if (_lazyDenoiser is not null) return _lazyDenoiser;
#if WINDOWS
        var d = new RnNoiseDenoiser();
        if (!d.Available)
        {
            d.Dispose();
            _denoiserFailed = true;
            return null;
        }
        _lazyDenoiser = d;
        return d;
#else
        return null;
#endif
    }

    /// <summary>Decodes one Opus packet into 48 kHz stereo s16le PCM written into <paramref name="onStereoPcm"/>.</summary>
    public int DecodeOpus(ReadOnlySpan<byte> opusPacket, bool stereo, int expectedFrameSamples, Action<ReadOnlySpan<byte>> onStereoPcm)
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            var ch = stereo ? 2 : 1;
            if (_opus is null || _opusChannels != ch)
            {
                _opus = OpusCodecFactory.CreateDecoder(ScrcpyAudio.SampleRate, ch);
                _opusChannels = ch;
            }

            var frameSize = Math.Clamp(expectedFrameSamples > 0 ? expectedFrameSamples : 960, 120, 5760);
            _pcmScratch ??= new short[5760 * 2];
            var samplesPerCh = opusPacket.IsEmpty
                ? _opus.Decode(ReadOnlySpan<byte>.Empty, _pcmScratch.AsSpan(0, frameSize * ch), frameSize, false)
                : _opus.Decode(opusPacket, _pcmScratch.AsSpan(0, _pcmScratch.Length), 5760, false);

            if (samplesPerCh <= 0) return 0;
            ProcessAndEmitLocked(_pcmScratch.AsSpan(0, samplesPerCh * ch), stereo, onStereoPcm);
            return samplesPerCh;
        }
    }

    /// <summary>Processes raw 48 kHz PCM16 (mono or stereo) through optional RNNoise and emits stereo s16le bytes.</summary>
    public int ProcessRawPcm(ReadOnlySpan<byte> pcmBytes, bool stereo, Action<ReadOnlySpan<byte>> onStereoPcm)
    {
        lock (_gate)
        {
            if (_disposed || pcmBytes.Length < 2) return 0;
            var ch = stereo ? 2 : 1;
            var sampleCount = pcmBytes.Length / 2;
            var samplesPerCh = sampleCount / ch;
            if (samplesPerCh <= 0) return 0;
            var totalSamples = samplesPerCh * ch;
            if (_pcmScratch is null || _pcmScratch.Length < totalSamples) _pcmScratch = new short[Math.Max(totalSamples, 5760 * 2)];
            for (var i = 0; i < totalSamples; i++)
                _pcmScratch[i] = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 2, 2));

            ProcessAndEmitLocked(_pcmScratch.AsSpan(0, totalSamples), stereo, onStereoPcm);
            return samplesPerCh;
        }
    }

    private void ProcessAndEmitLocked(Span<short> samples, bool stereo, Action<ReadOnlySpan<byte>> onStereoPcm)
    {
        var samplesPerCh = stereo ? samples.Length / 2 : samples.Length;
        var outBytes = samplesPerCh * ScrcpyAudio.BytesPerFrame;
        if (_stereoOut is null || _stereoOut.Length < outBytes) _stereoOut = new byte[Math.Max(outBytes, 5760 * 4)];

        if (!stereo)
        {
            if (NoiseSuppression && GetOrCreateDenoiserLocked() is { Available: true } denoiser)
                LastVadProbability = denoiser.ProcessMono48k(samples);

            var dst = _stereoOut.AsSpan(0, outBytes);
            for (var i = 0; i < samplesPerCh; i++)
            {
                var s = samples[i];
                var o = i * 4;
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(o, 2), s);
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(o + 2, 2), s);
            }
            onStereoPcm(dst);
            return;
        }

        // Stereo input: downmix to mono for RNNoise when enabled (voice mic is mono), else keep stereo clean.
        if (NoiseSuppression && GetOrCreateDenoiserLocked() is { Available: true } stereoDenoiser)
        {
            var mono = new short[samplesPerCh];
            for (var i = 0; i < samplesPerCh; i++)
                mono[i] = (short)((samples[i * 2] + samples[i * 2 + 1]) >> 1);
            LastVadProbability = stereoDenoiser.ProcessMono48k(mono);
            var dst = _stereoOut.AsSpan(0, outBytes);
            for (var i = 0; i < samplesPerCh; i++)
            {
                var s = mono[i];
                var o = i * 4;
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(o, 2), s);
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(o + 2, 2), s);
            }
            onStereoPcm(dst);
        }
        else
        {
            var dst = _stereoOut.AsSpan(0, outBytes);
            for (var i = 0; i < samplesPerCh; i++)
            {
                var o = i * 4;
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(o, 2), samples[i * 2]);
                BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(o + 2, 2), samples[i * 2 + 1]);
            }
            onStereoPcm(dst);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _opus = null;
            _opusChannels = 0;
            _pcmScratch = null;
            _stereoOut = null;
            if (_lazyDenoiser is not null)
            {
                _lazyDenoiser.Dispose();
                _lazyDenoiser = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _opus = null;
            _pcmScratch = null;
            _stereoOut = null;
            _lazyDenoiser?.Dispose();
            _lazyDenoiser = null;
            _injectedDenoiser?.Dispose();
        }
    }
}
