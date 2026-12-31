using System.Buffers.Binary;

namespace PhoneBox.Agent;

public enum MediaPacketKind : byte
{
    VideoH264 = 0x01,
    AudioOpus = 0x02,
    AudioPcm = 0x03,
    Telemetry = 0x10,
}

[Flags]
public enum VideoPacketFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    CodecConfig = 1 << 1,
    BackFacing = 1 << 2,
    Mirrored = 1 << 3,
    // Bits 4..5 encode clockwise quarter-turns (0=0°, 1=90°, 2=180°, 3=270°) to make frame upright.
    RotationShift = 4,
    RotationMask = 0x30,
}

[Flags]
public enum AudioPacketFlags : byte
{
    None = 0,
    Stereo = 1 << 0,
}

/// <summary>
/// 16-byte fixed little-endian binary header for PhoneBox native WebSocket media packets (<c>/api/media/stream</c>).
/// </summary>
public readonly record struct MediaPacketHeader(
    MediaPacketKind Kind,
    byte Flags,
    ushort Param1,
    ushort Param2,
    long TimestampUs)
{
    public const byte Magic = 0x50; // 'P'
    public const int Size = 16;

    public bool IsKeyFrame => (Flags & (byte)VideoPacketFlags.KeyFrame) != 0;
    public bool IsCodecConfig => (Flags & (byte)VideoPacketFlags.CodecConfig) != 0;
    public bool IsBackFacing => (Flags & (byte)VideoPacketFlags.BackFacing) != 0;
    public bool IsMirrored => (Flags & (byte)VideoPacketFlags.Mirrored) != 0;
    public int RotationCwDegrees => (((Flags & (byte)VideoPacketFlags.RotationMask) >> 4) & 0x03) * 90;

    public bool IsStereoAudio => (Flags & (byte)AudioPacketFlags.Stereo) != 0;
    public int AudioSampleRate => Param1 > 0 ? Param1 * 100 : 48_000;
    public int AudioFrameSamples => Param2 > 0 ? Param2 : 960;

    public static byte PackVideoFlags(bool keyFrame, bool codecConfig, bool backFacing, bool mirrored, int rotationCwDeg)
    {
        var q = (((rotationCwDeg % 360) + 360) % 360) / 90 & 0x03;
        byte f = (byte)(q << 4);
        if (keyFrame) f |= (byte)VideoPacketFlags.KeyFrame;
        if (codecConfig) f |= (byte)VideoPacketFlags.CodecConfig;
        if (backFacing) f |= (byte)VideoPacketFlags.BackFacing;
        if (mirrored) f |= (byte)VideoPacketFlags.Mirrored;
        return f;
    }

    public static bool TryParse(ReadOnlySpan<byte> buf, out MediaPacketHeader header)
    {
        if (buf.Length < Size || buf[0] != Magic)
        {
            header = default;
            return false;
        }
        var kind = (MediaPacketKind)buf[1];
        var flags = buf[2];
        var p1 = BinaryPrimitives.ReadUInt16LittleEndian(buf[4..6]);
        var p2 = BinaryPrimitives.ReadUInt16LittleEndian(buf[6..8]);
        var ts = BinaryPrimitives.ReadInt64LittleEndian(buf[8..16]);
        header = new MediaPacketHeader(kind, flags, p1, p2, ts);
        return true;
    }

    public void WriteTo(Span<byte> dst)
    {
        if (dst.Length < Size) throw new ArgumentException("buffer too small", nameof(dst));
        dst[0] = Magic;
        dst[1] = (byte)Kind;
        dst[2] = Flags;
        dst[3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[4..6], Param1);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[6..8], Param2);
        BinaryPrimitives.WriteInt64LittleEndian(dst[8..16], TimestampUs);
    }
}

public readonly record struct VideoProfile(int Width, int Height, int Fps, int BitrateBps, string Label);

public static class MediaQualityProfile
{
    /// <summary>
    /// Resolves target camera resolution and bitrate from configured quality mode ("auto", "720p", "1080p") and
    /// active transport route ("usb" vs "wifi"). Galaxy A12 hardware caps at 30 fps.
    /// </summary>
    public static VideoProfile Resolve(string? mode, bool isUsb, int requestedWidth = 0, int requestedHeight = 0)
    {
        var m = (mode ?? "auto").Trim().ToLowerInvariant();
        if (m == "fast")
            return new VideoProfile(1280, 720, 30, isUsb ? 3_500_000 : 2_200_000, "fast");
        if (m is "stable" or "720p")
            return new VideoProfile(1280, 720, 30, isUsb ? 4_500_000 : 3_000_000, m == "stable" ? "stable" : "720p30");
        if (m is "quality" or "1080p")
            return new VideoProfile(1920, 1080, 30, isUsb ? 7_000_000 : 4_500_000, m == "quality" ? "quality" : "1080p30");

        // Auto: 1080p30 on USB cable, 720p30 on Wi-Fi for minimal latency and rock-solid smoothness.
        if (isUsb)
        {
            if (requestedWidth > 0 && requestedWidth <= 1280 && requestedHeight > 0 && requestedHeight <= 720)
                return new VideoProfile(1280, 720, 30, 5_000_000, "720p30-usb");
            return new VideoProfile(1920, 1080, 30, 7_000_000, "1080p30-usb");
        }
        return new VideoProfile(1280, 720, 30, 3_200_000, "720p30-wifi");
    }
}

/// <summary>Server -> phone demand command sent via SSE (<c>media-demand</c>) and over the active media WebSocket.</summary>
public sealed record MediaDemandPayload(
    bool Cam,
    bool Mic,
    string Facing,
    int Width,
    int Height,
    int Fps,
    int Bitrate,
    string MicSource,
    string MicCodec,
    int MicBitrate,
    bool Viewfinder,
    bool RequestKeyFrame,
    long Seq,
    bool Mirror = true,
    string Quality = "auto");
