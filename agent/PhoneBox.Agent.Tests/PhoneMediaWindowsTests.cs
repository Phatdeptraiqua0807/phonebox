#if WINDOWS
using PhoneBox.Agent;
using PhoneBox.VirtualCam;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class PhoneMediaWindowsTests
{
    [Fact]
    public void VCamSharedRing_RoundTripsNv12AndConsumerDemandState()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-vcam-test-{Guid.NewGuid():N}.bin");
        try
        {
            using var producer = VCamSharedRing.TryOpen(path, initializeHeader: true);
            using var consumer = VCamSharedRing.TryOpen(path, initializeHeader: false);
            Assert.NotNull(producer);
            Assert.NotNull(consumer);

            // Auto On-Demand signal from FrameServer consumer -> Agent producer
            Assert.False(producer!.IsConsumerDemanding(Environment.TickCount64));
            consumer!.UpdateConsumerDemand(active: true, requestedWidth: 1920, requestedHeight: 1080);
            Assert.True(producer.IsConsumerDemanding(Environment.TickCount64));
            Assert.Equal(1920, producer.RequestedWidth);
            Assert.Equal(1080, producer.RequestedHeight);

            // Triple-buffered NV12 frame write & zero-copy read
            const int w = 640, h = 360;
            var frame = new byte[w * h * 3 / 2];
            for (var i = 0; i < w * h; i++) frame[i] = (byte)(i & 0xFF);
            for (var i = w * h; i < frame.Length; i++) frame[i] = 128;

            var seq = producer.WriteNv12(frame, w, h, 30, 123_456L);
            Assert.Equal(1, seq);

            var readBack = new byte[frame.Length];
            Assert.True(consumer.TryReadLatestNv12(readBack, out var rSeq, out var rW, out var rH, out var rTs));
            Assert.Equal(1, rSeq);
            Assert.Equal(w, rW);
            Assert.Equal(h, rH);
            Assert.Equal(123_456L, rTs);
            Assert.Equal(frame[0], readBack[0]);
            Assert.Equal(frame[12345], readBack[12345]);
            Assert.Equal((byte)128, readBack[^1]);

            consumer.UpdateConsumerDemand(active: false);
            Assert.False(producer.IsConsumerDemanding(Environment.TickCount64));
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public unsafe void Nv12Transform_Rotates90AndPreservesDimensions()
    {
        const int srcW = 64, srcH = 32;
        var src = new byte[srcW * srcH * 3 / 2];
        // Paint top-left corner pixel bright white (Y=235)
        src[0] = 235;
        Array.Fill(src, (byte)128, srcW * srcH, srcW * srcH / 2);

        const int dstW = 32, dstH = 64;
        var dst = new byte[dstW * dstH * 3 / 2];
        fixed (byte* pSrc = src)
        {
            Nv12Transform.TransformToTightNv12(pSrc, srcW, srcH, srcW, srcH, rotationCwDeg: 90, flipHorizontal: false, dst, dstW, dstH);
        }

        // After 90° CW rotation, top-left (0,0) moves to top-right (dstW-1, 0)
        Assert.Equal((byte)235, dst[dstW - 1]);
        Assert.Equal((byte)128, dst[dstW * dstH]);
    }

    [Fact]
    public unsafe void Nv12Transform_Rotates90IntoLandscapeWithCleanPillarbox()
    {
        const int srcW = 64, srcH = 36;
        var src = new byte[srcW * srcH * 3 / 2];
        Array.Fill(src, (byte)200, 0, srcW * srcH);
        Array.Fill(src, (byte)140, srcW * srcH, srcW * srcH / 2);

        // Rotate 90° (portrait 36x64) into landscape 64x36 canvas: should pillarbox (20x36 centered at x=22)
        const int dstW = 64, dstH = 36;
        var dst = new byte[dstW * dstH * 3 / 2];
        fixed (byte* pSrc = src)
        {
            Nv12Transform.TransformToTightNv12(pSrc, srcW, srcH, srcW, srcH, rotationCwDeg: 90, flipHorizontal: false, dst, dstW, dstH);
        }

        // Left & right pillarbox bars are studio black (Y=16, UV=128)
        Assert.Equal((byte)16, dst[0]);
        Assert.Equal((byte)16, dst[dstW - 1]);
        Assert.Equal((byte)128, dst[dstW * dstH]);
        // Center column contains the rotated upright image (Y=200, UV=140)
        Assert.Equal((byte)200, dst[dstW / 2]);
        Assert.Equal((byte)140, dst[dstW * dstH + dstW / 2]);
    }

    [Fact]
    public unsafe void VCamSharedRing_SetProducerStateZeroImmediatelyStopsDeliveringStaleFrame()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-vcam-stop-{Guid.NewGuid():N}.bin");
        try
        {
            using var ring = VCamSharedRing.TryOpen(path, initializeHeader: true);
            Assert.NotNull(ring);
            const int w = 64, h = 36;
            var frame = new byte[w * h * 3 / 2];
            Array.Fill(frame, (byte)180);
            ring!.WriteNv12(frame, w, h, 30, 1000L);

            var outBuf = new byte[frame.Length];
            fixed (byte* dst = outBuf)
            {
                Assert.True(ring.TryCopyLatestToBuffer(dst, w, h, w, out _));
                ring.SetProducerState(0);
                Assert.False(ring.TryCopyLatestToBuffer(dst, w, h, w, out _));
            }

            // Two-stage mapping: frame view is mapped after write/read and cleanly unmapped via ReleaseFrameView()
            Assert.True(ring.IsFrameViewMapped);
            ring.ReleaseFrameView();
            Assert.False(ring.IsFrameViewMapped);
            // Header remains accessible even after releasing the 9.3 MB frame view
            Assert.Equal(0, ring.ProducerState);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void RnNoiseDenoiser_LoadsNativeDllAndProcesses48kFrames()
    {
        using var denoiser = new RnNoiseDenoiser();
        Assert.True(denoiser.Available, "rnnoise.dll should load cleanly on win-x64");

        var frame = new short[960]; // 20 ms @ 48 kHz mono (two 480-sample RNNoise blocks)
        var rng = new Random(42);
        for (var i = 0; i < frame.Length; i++)
            frame[i] = (short)(rng.Next(-600, 600)); // low background hiss

        var vad = denoiser.ProcessMono48k(frame);
        Assert.InRange(vad, 0f, 1f);
    }

    [Fact]
    public async Task DirectTransport_UdpHelloAckAndMultiFragmentReassemblyWorks()
    {
        var hub = new PhoneMediaHub(Microsoft.Extensions.Logging.Abstractions.NullLogger<PhoneMediaHub>.Instance);
        // Set a deterministic active session token via reflection-free internal test setup? Use Start/Stop with reflection or test helper.
        using var transport = new PhoneMediaDirectTransport(hub, Microsoft.Extensions.Logging.Abstractions.NullLogger<PhoneMediaDirectTransport>.Instance);
        Assert.True(transport.UdpPort > 0);
        Assert.True(transport.RawTcpPort > 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(cts.Token);

        // Activate a session token via reflection (internal field) so we can verify auth + reassembly end-to-end.
        var tokField = typeof(PhoneMediaHub).GetField("_directSessionToken", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        const long token = 0x1122334455667788L;
        tokField.SetValue(hub, token);

        byte[]? receivedPayload = null;
        MediaPacketHeader receivedHdr = default;
        var gotPacket = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.VideoPacketReceived += (hdr, mem) =>
        {
            receivedHdr = hdr;
            receivedPayload = mem.ToArray();
            gotPacket.TrySetResult();
        };

        using var udp = new System.Net.Sockets.UdpClient();
        var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, transport.UdpPort);

        // 1. Verify HELLO -> ACK handshake
        var hello = new byte[14];
        hello[0] = (byte)'P';
        hello[1] = (byte)'U';
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(hello.AsSpan(2, 8), token);
        await udp.SendAsync(hello, ep, cts.Token);
        var ack = await udp.ReceiveAsync(cts.Token);
        Assert.Equal(10, ack.Buffer.Length);
        Assert.Equal((byte)'P', ack.Buffer[0]);
        Assert.Equal((byte)'A', ack.Buffer[1]);
        Assert.Equal(token, System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(ack.Buffer.AsSpan(2, 8)));

        // 2. Send a 3000-byte multi-fragment video frame (3 chunks of <= 1360 B)
        var logical = new byte[MediaPacketHeader.Size + 3000];
        var hdr = new MediaPacketHeader(MediaPacketKind.VideoH264, MediaPacketHeader.PackVideoFlags(true, false, false, true, 0), 1280, 720, 999_000L);
        hdr.WriteTo(logical);
        for (var i = 0; i < 3000; i++) logical[MediaPacketHeader.Size + i] = (byte)(i & 0xFF);

        const int maxChunk = 1360;
        var fragCount = (logical.Length + maxChunk - 1) / maxChunk;
        for (var fi = 0; fi < fragCount; fi++)
        {
            var off = fi * maxChunk;
            var chunk = Math.Min(maxChunk, logical.Length - off);
            var pkt = new byte[14 + chunk];
            pkt[0] = (byte)'P';
            pkt[1] = (byte)'U';
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(pkt.AsSpan(2, 8), token);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(10, 2), 42);
            pkt[12] = (byte)fi;
            pkt[13] = (byte)fragCount;
            Buffer.BlockCopy(logical, off, pkt, 14, chunk);
            await udp.SendAsync(pkt, ep, cts.Token);
        }

        await gotPacket.Task.WaitAsync(cts.Token);
        Assert.Equal(MediaPacketKind.VideoH264, receivedHdr.Kind);
        Assert.Equal(1280, receivedHdr.Param1);
        Assert.Equal(720, receivedHdr.Param2);
        Assert.Equal(999_000L, receivedHdr.TimestampUs);
        Assert.NotNull(receivedPayload);
        Assert.Equal(3000, receivedPayload!.Length);
        Assert.Equal((byte)0xAB, receivedPayload[0xAB]);
        Assert.Equal("udp", hub.DirectLane);

        await transport.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DirectTransport_RawTcpUsbAuthAndPacketIngestWorks()
    {
        var hub = new PhoneMediaHub(Microsoft.Extensions.Logging.Abstractions.NullLogger<PhoneMediaHub>.Instance);
        using var transport = new PhoneMediaDirectTransport(hub, Microsoft.Extensions.Logging.Abstractions.NullLogger<PhoneMediaDirectTransport>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await transport.StartAsync(cts.Token);

        var tokField = typeof(PhoneMediaHub).GetField("_directSessionToken", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        const long token = 0x7766554433221100L;
        tokField.SetValue(hub, token);

        var gotPacket = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.VideoPacketReceived += (_, mem) => gotPacket.TrySetResult(mem.ToArray());

        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(System.Net.IPAddress.Loopback, transport.RawTcpPort, cts.Token);
        using var stream = tcp.GetStream();

        var preamble = new byte[10];
        preamble[0] = (byte)'P';
        preamble[1] = (byte)'T';
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(preamble.AsSpan(2, 8), token);
        await stream.WriteAsync(preamble, cts.Token);

        var frameLen = MediaPacketHeader.Size + 512;
        var buf = new byte[4 + frameLen];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), frameLen);
        var hdr = new MediaPacketHeader(MediaPacketKind.VideoH264, MediaPacketHeader.PackVideoFlags(true, false, true, false, 90), 1920, 1080, 123_456L);
        hdr.WriteTo(buf.AsSpan(4, MediaPacketHeader.Size));
        for (var i = 0; i < 512; i++) buf[4 + MediaPacketHeader.Size + i] = (byte)(i ^ 0x5A);
        await stream.WriteAsync(buf, cts.Token);
        await stream.FlushAsync(cts.Token);

        var payload = await gotPacket.Task.WaitAsync(cts.Token);
        Assert.Equal(512, payload.Length);
        Assert.Equal((byte)(10 ^ 0x5A), payload[10]);
        Assert.Equal("raw-tcp", hub.DirectLane);

        await transport.StopAsync(CancellationToken.None);
    }
}
#endif
