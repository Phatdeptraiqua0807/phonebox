#if WINDOWS
#pragma warning disable CS0618 // WasapiOut: plain shared/exclusive WASAPI render player
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PhoneBox.Agent;

/// <summary>
/// The phone mic's playback: WASAPI Event-Sync on the best active render endpoint matching the configured name
/// ("CABLE Input" for VB-CABLE 48 kHz matched loopback, or fallback "Steam Streaming Microphone", etc.).
/// Automatically upgrades to VB-CABLE when configured as "auto" or when the configured endpoint is missing, and
/// falls back to Exclusive mode + real-time resampler when Render/Capture mix formats disagree (e.g. Steam Mic).
/// </summary>
internal sealed class WasapiPcmOutput : IPcmOutput, IWaveProvider
{
    private readonly WasapiOut _out;
    private readonly MMDevice _device;
    private readonly PcmJitterBuffer _buffer;
    private readonly PcmResampler? _resampler;
    private volatile bool _faulted;

    public WaveFormat WaveFormat { get; }
    public string DeviceName { get; }
    public bool Faulted => _faulted;

    public WasapiPcmOutput(string name, int latencyMs, PcmJitterBuffer buffer)
    {
        _buffer = buffer;
        var effectiveLatency = Math.Clamp(latencyMs, 15, 200);
        using var devices = new MMDeviceEnumerator();
        var all = devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        var match = ResolveEndpoint(all, name);
        foreach (var d in all.Where(d => d != match)) d.Dispose();
        _device = match ?? throw new IOException($"no active playback device named like \"{name}\"");

        (int SampleRate, int Channels, bool DownmixMono)? exclusivePlan = null;
        try
        {
            var renderMix = _device.AudioClient.MixFormat;
            var captures = new List<(string FriendlyName, int SampleRate, int Channels, int BitsPerSample)>();
            foreach (var cap in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (cap)
                {
                    try
                    {
                        var cm = cap.AudioClient.MixFormat;
                        captures.Add((cap.FriendlyName, cm.SampleRate, cm.Channels, cm.BitsPerSample));
                    }
                    catch { }
                }
            }
            exclusivePlan = PcmResampler.MatchPairedCaptureExclusive(
                _device.FriendlyName, renderMix.SampleRate, renderMix.Channels, captures);
        }
        catch { }

        DeviceName = _device.FriendlyName;

        // Try Exclusive mode only when Render and paired Capture mix formats disagree (fixes Steam Mic 0.46x pitch bug).
        if (exclusivePlan is { } plan)
        {
            var targetFmt = new WaveFormat(plan.SampleRate, 16, plan.Channels);
            WasapiOut? exOut = null;
            try
            {
                if (_device.AudioClient.IsFormatSupported(AudioClientShareMode.Exclusive, targetFmt))
                {
                    WaveFormat = targetFmt;
                    _resampler = new PcmResampler(_buffer, plan.SampleRate, plan.Channels, plan.DownmixMono);
                    exOut = new WasapiOut(_device, AudioClientShareMode.Exclusive, false, effectiveLatency);
                    exOut.PlaybackStopped += (_, _) => _faulted = true;
                    exOut.Init(this);
                    exOut.Play();
                    _out = exOut;
                    return;
                }
            }
            catch
            {
                try { exOut?.Dispose(); } catch { }
                _resampler = null;
            }
        }

        // Standard Shared Mode Event-Sync path (VB-CABLE 48 kHz stereo <-> 48 kHz stereo: 20 ms crisp delivery).
        WaveFormat = new WaveFormat(ScrcpyAudio.SampleRate, 16, ScrcpyAudio.Channels);
        try
        {
            _out = new WasapiOut(_device, AudioClientShareMode.Shared, useEventSync: true, latency: effectiveLatency);
        }
        catch { _device.Dispose(); throw; }
        _out.PlaybackStopped += (_, _) => _faulted = true;
        try { _out.Init(this); _out.Play(); }
        catch { _out.Dispose(); _device.Dispose(); throw; }
    }

    private static MMDevice? ResolveEndpoint(List<MMDevice> all, string requested)
    {
        if (string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return PhoneDeviceSetup.FindPlaybackDevice(all, d => d.FriendlyName, "CABLE Input")
                ?? PhoneDeviceSetup.FindPlaybackDevice(all, d => d.FriendlyName, "Speakers (Steam Streaming Microphone)")
                ?? PhoneDeviceSetup.FindPlaybackDevice(all, d => d.FriendlyName, "Virtual Speakers for AudioRelay");
        }
        return PhoneDeviceSetup.FindPlaybackDevice(all, d => d.FriendlyName, requested)
            ?? PhoneDeviceSetup.FindPlaybackDevice(all, d => d.FriendlyName, "CABLE Input");
    }

    public int Read(Span<byte> buffer)
    {
        if (_resampler is not null) _resampler.Read(buffer);
        else _buffer.Read(buffer);
        return buffer.Length;
    }

    public static IReadOnlyList<string> PlaybackDeviceNames()
    {
        using var devices = new MMDeviceEnumerator();
        var names = new List<string>();
        foreach (var d in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) using (d) names.Add(d.FriendlyName);
        return names;
    }

    public void Dispose()
    {
        _faulted = true;
        try { _out.Stop(); } catch { }
        try { _out.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
    }
}
#endif
