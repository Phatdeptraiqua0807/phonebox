using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class PhoneMediaOptimizationTests
{
    [Fact]
    public void MediaPacketHeader_RoundTripsVideoFlagsAndRotation()
    {
        var flags = MediaPacketHeader.PackVideoFlags(keyFrame: true, codecConfig: false, backFacing: true, mirrored: false, rotationCwDeg: 270);
        var orig = new MediaPacketHeader(MediaPacketKind.VideoH264, flags, 1920, 1080, 123_456_789L);
        Span<byte> wire = stackalloc byte[MediaPacketHeader.Size];
        orig.WriteTo(wire);

        Assert.True(MediaPacketHeader.TryParse(wire, out var parsed));
        Assert.Equal(MediaPacketKind.VideoH264, parsed.Kind);
        Assert.True(parsed.IsKeyFrame);
        Assert.False(parsed.IsCodecConfig);
        Assert.True(parsed.IsBackFacing);
        Assert.False(parsed.IsMirrored);
        Assert.Equal(270, parsed.RotationCwDegrees);
        Assert.Equal((ushort)1920, parsed.Param1);
        Assert.Equal((ushort)1080, parsed.Param2);
        Assert.Equal(123_456_789L, parsed.TimestampUs);
    }

    [Fact]
    public void MediaPacketHeader_RejectsBadMagicOrShortBuffer()
    {
        byte[] bad = new byte[16];
        bad[0] = 0x00;
        Assert.False(MediaPacketHeader.TryParse(bad, out _));
        Assert.False(MediaPacketHeader.TryParse(new byte[8], out _));
    }

    [Theory]
    [InlineData("auto", true, 0, 0, 1920, 1080, 7_000_000)]
    [InlineData("auto", false, 0, 0, 1280, 720, 3_200_000)]
    [InlineData("auto", true, 1280, 720, 1280, 720, 5_000_000)]
    [InlineData("720p", true, 0, 0, 1280, 720, 4_500_000)]
    [InlineData("720p", false, 0, 0, 1280, 720, 3_000_000)]
    [InlineData("1080p", true, 0, 0, 1920, 1080, 7_000_000)]
    [InlineData("1080p", false, 0, 0, 1920, 1080, 4_500_000)]
    public void MediaQualityProfile_ResolvesAutoUsbAndWifi(string mode, bool isUsb, int reqW, int reqH, int expW, int expH, int expBitrate)
    {
        var p = MediaQualityProfile.Resolve(mode, isUsb, reqW, reqH);
        Assert.Equal(expW, p.Width);
        Assert.Equal(expH, p.Height);
        Assert.Equal(30, p.Fps);
        Assert.Equal(expBitrate, p.BitrateBps);
    }

    [Fact]
    public void OpusProcessor_EncodesAndDecodes48kMonoWithFakeDenoiser()
    {
        var denoiser = new CountingFakeDenoiser();
        using var proc = new PhoneMicAudioProcessor(denoiser) { NoiseSuppression = true };

        // Generate 20 ms 440 Hz sine wave at 48 kHz mono (960 samples), encode with Concentus Opus, decode via processor.
        var enc = OpusCodecFactory.CreateEncoder(48_000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        enc.Bitrate = 64_000;
        var src = new short[960];
        for (var i = 0; i < src.Length; i++)
            src[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48_000.0) * 14_000);
        var opusBytes = new byte[1275];
        var opusLen = enc.Encode(src.AsSpan(), 960, opusBytes.AsSpan(), opusBytes.Length);
        Assert.InRange(opusLen, 20, 400); // ~160 bytes vs 3840 bytes raw stereo!

        byte[]? stereoOut = null;
        var decoded = proc.DecodeOpus(opusBytes.AsSpan(0, opusLen), stereo: false, expectedFrameSamples: 960, pcm => stereoOut = pcm.ToArray());

        Assert.Equal(960, decoded);
        Assert.NotNull(stereoOut);
        Assert.Equal(960 * 4, stereoOut!.Length);
        Assert.Equal(1, denoiser.Calls);
        // Mono duplicated identically to L & R channels
        var l = BinaryPrimitives.ReadInt16LittleEndian(stereoOut.AsSpan(400, 2));
        var r = BinaryPrimitives.ReadInt16LittleEndian(stereoOut.AsSpan(402, 2));
        Assert.Equal(l, r);
    }

    [Fact]
    public void DriftCompensatingJitterBuffer_AbsorbsPositiveClockDriftWithoutHardDrops()
    {
        var buf = new PcmJitterBuffer(targetMs: 30, maxMs: 120) { DriftCompensation = true };
        // Simulate phone clock running +0.2% faster than PC soundcard over 150 iterations (~3 seconds).
        // Without drift compensation, extra bytes accumulate and eventually cause hard drops.
        var writeChunk = new byte[ScrcpyAudio.BytesPerMs * 20 + 16]; // 20 ms + 4 extra frames (~0.21% fast)
        var readChunk = new byte[ScrcpyAudio.BytesPerMs * 20];
        FillSine(writeChunk);

        // Prime target
        buf.Write(writeChunk);
        buf.Write(writeChunk);

        for (var i = 0; i < 150; i++)
        {
            buf.Write(writeChunk);
            buf.Read(readChunk);
        }

        Assert.Equal(0, buf.DroppedBytes);
        Assert.Equal(0, buf.Underruns);
        Assert.True(buf.CurrentRateRatio > 1.0, $"Expected rate > 1.0 to absorb fast clock, got {buf.CurrentRateRatio}");
        Assert.InRange(buf.BufferedMs, 20, 65);
    }

    [Fact]
    public void SoftLimiter_PreventsHarshFullScaleClipping()
    {
        var pcm = new byte[40];
        for (var i = 0; i < pcm.Length; i += 2)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i, 2), 25_000);

        var peak = PcmJitterBuffer.ApplyGainAndLimit(pcm, gain: 2.0, softLimit: true);
        var limited = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(0, 2));

        Assert.InRange(limited, 28_000, short.MaxValue - 1);
        Assert.InRange(peak, 0.85f, 1.0f);
    }

    [Fact]
    public void PhoneMediaHub_PushesDemandChangesWithMonotonicSequence()
    {
        var hub = new PhoneMediaHub(NullLogger<PhoneMediaHub>.Instance);
        MediaDemandPayload? last = null;
        hub.DemandChanged += d => last = d;

        hub.UpdateCameraDemand(true, "back", "auto", viewfinder: false);
        Assert.NotNull(last);
        Assert.True(last!.Cam);
        Assert.False(last.Mic);
        Assert.Equal("back", last.Facing);
        Assert.False(last.Viewfinder);
        Assert.Equal(1280, last.Width); // Wi-Fi/default auto = 720p30
        Assert.Equal(720, last.Height);
        var seq1 = last.Seq;

        hub.UpdateMicDemand(true, "mic-voice-communication");
        Assert.True(last.Cam);
        Assert.True(last.Mic);
        Assert.Equal("mic-voice-communication", last.MicSource);
        Assert.Equal("opus", last.MicCodec);
        Assert.True(last.Seq > seq1);
    }

    [Fact]
    public async Task PhoneMediaHub_NotifyPhysicalUsbState_PushesRouteHintAndTearsDownStaleUsb()
    {
        var hub = new PhoneMediaHub(NullLogger<PhoneMediaHub>.Instance);
        var usbPresent = false;
        hub.UsbHintProvider = () => usbPresent;
        hub.DirectRawTcpPort = 8767;

        // Inject an open fake Wi-Fi WebSocket and verify NotifyPhysicalUsbState(true) sends route-hint.
        var wifiWs = new FakeMediaWebSocket();
        SetActiveSocket(hub, wifiWs, "wifi");
        usbPresent = true;
        hub.NotifyPhysicalUsbState(true);
        await wifiWs.WaitForSendAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("\"type\":\"route-hint\"", wifiWs.LastText);
        Assert.Contains("\"usbReady\":true", wifiWs.LastText);

        // Now simulate active USB socket, unplug cable -> NotifyPhysicalUsbState(false) clears route & aborts stale socket.
        var usbWs = new FakeMediaWebSocket();
        SetActiveSocket(hub, usbWs, "usb");
        Assert.Equal("usb", hub.ActiveRoute);
        usbPresent = false;
        hub.NotifyPhysicalUsbState(false);
        Assert.Equal("none", hub.ActiveRoute);
        await usbWs.WaitForAbortAsync(TimeSpan.FromSeconds(2));
        Assert.True(usbWs.Aborted);
    }

    private static void SetActiveSocket(PhoneMediaHub hub, System.Net.WebSockets.WebSocket ws, string route)
    {
        typeof(PhoneMediaHub).GetField("_activeSocket", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(hub, ws);
        typeof(PhoneMediaHub).GetField("_activeRoute", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(hub, route);
    }

    private sealed class FakeMediaWebSocket : System.Net.WebSockets.WebSocket
    {
        private readonly TaskCompletionSource<bool> _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private System.Net.WebSockets.WebSocketState _state = System.Net.WebSockets.WebSocketState.Open;

        public string LastText { get; private set; } = "";
        public bool Aborted { get; private set; }
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override System.Net.WebSockets.WebSocketState State => _state;
        public override string? SubProtocol => null;

        public Task WaitForSendAsync(TimeSpan timeout) => _sent.Task.WaitAsync(timeout);
        public Task WaitForAbortAsync(TimeSpan timeout) => _aborted.Task.WaitAsync(timeout);

        public override void Abort()
        {
            Aborted = true;
            _state = System.Net.WebSockets.WebSocketState.Aborted;
            _aborted.TrySetResult(true);
        }

        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = System.Net.WebSockets.WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() { }

        public override Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith<System.Net.WebSockets.WebSocketReceiveResult>(_ => throw new OperationCanceledException());

        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (messageType == System.Net.WebSockets.WebSocketMessageType.Text && buffer.Array is not null)
            {
                LastText = System.Text.Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
                _sent.TrySetResult(true);
            }
            return Task.CompletedTask;
        }
    }

    private static void FillSine(byte[] stereoPcm)
    {
        for (var i = 0; i < stereoPcm.Length; i += 4)
        {
            var s = (short)(Math.Sin(i * 0.02) * 12_000);
            BinaryPrimitives.WriteInt16LittleEndian(stereoPcm.AsSpan(i, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(stereoPcm.AsSpan(i + 2, 2), s);
        }
    }

    private sealed class CountingFakeDenoiser : IAudioDenoiser
    {
        public int Calls { get; private set; }
        public bool Available => true;
        public float ProcessMono48k(Span<short> pcm) { Calls++; return 0.9f; }
        public void Dispose() { }
    }
}
