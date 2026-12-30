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
}
#endif
