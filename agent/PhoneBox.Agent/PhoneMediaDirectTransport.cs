using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace PhoneBox.Agent;

/// <summary>
/// High-throughput, zero-TLS / zero-WebSocket-masking direct media transport lanes paired with <see cref="PhoneMediaHub"/>:
/// <list type="bullet">
///   <item><b>Wireless (Wi-Fi LAN / USB CDC-NCM):</b> Raw UDP listener (ephemeral port, <c>SO_RCVBUF = 4 MB</c>,
///   Windows <c>SIO_UDP_CONNRESET</c> disabled) with MTU-safe (&le; 1374 B) fragment reassembly in a pre-allocated
///   8-slot ring buffer and automatic PLI keyframe requests on packet loss (zero TCP Head-of-Line blocking).</item>
///   <item><b>Wired (USB via <c>adb reverse tcp:8767</c>):</b> Plain loopback TCP listener (<c>TCP_NODELAY</c>)
///   authenticated once with the per-session 64-bit token negotiated over WSS, eliminating TLS + RFC 6455 XOR-mask
///   CPU overhead on both Android and Windows.</item>
/// </list>
/// </summary>
public sealed class PhoneMediaDirectTransport : BackgroundService
{
    public const int UsbReverseRawTcpPort = 8767;
    private const int UdpPrefixSize = 14;
    private const int UdpMaxChunk = 1360;
    private const int MaxReassemblySlots = 8;
    private const int MaxPacketBytes = 512 * 1024;
    private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12

    private readonly PhoneMediaHub _hub;
    private readonly ILogger<PhoneMediaDirectTransport> _log;

    private Socket? _udpSocket;
    private TcpListener? _rawTcpListener;

    public int UdpPort { get; private set; }
    public int RawTcpPort { get; private set; }

    public PhoneMediaDirectTransport(PhoneMediaHub hub, ILogger<PhoneMediaDirectTransport> log)
    {
        _hub = hub;
        _log = log;
        StartListeners();
    }

    private void StartListeners()
    {
        // 1. Direct Raw UDP listener on Any:0 (LAN Wi-Fi + USB CDC-NCM/RNDIS)
        try
        {
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.ReceiveBufferSize = 4 * 1024 * 1024;
            if (OperatingSystem.IsWindows())
            {
                try { udp.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); } catch { }
            }
            udp.Bind(new IPEndPoint(IPAddress.Any, 0));
            _udpSocket = udp;
            UdpPort = ((IPEndPoint)udp.LocalEndPoint!).Port;
            _hub.DirectUdpPort = UdpPort;
        }
        catch (Exception ex)
        {
            _log.LogWarning("phone media direct UDP listener failed to bind: {Msg}", ex.Message);
        }

        // 2. Direct Raw TCP listener on Loopback:0 (USB adb reverse tcp:8767 -> tcp:<RawTcpPort>)
        try
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Server.NoDelay = true;
            tcp.Server.ReceiveBufferSize = 512 * 1024;
            tcp.Start(4);
            _rawTcpListener = tcp;
            RawTcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
            _hub.DirectRawTcpPort = RawTcpPort;
        }
        catch (Exception ex)
        {
            _log.LogWarning("phone media direct Raw TCP listener failed to bind: {Msg}", ex.Message);
        }

        if (UdpPort > 0 || RawTcpPort > 0)
        {
            _log.LogInformation("phone media direct lanes ready (UDP={UdpPort}, USB-RawTCP={RawTcpPort})", UdpPort, RawTcpPort);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tasks = new List<Task>(2);
        if (_udpSocket is not null) tasks.Add(RunUdpLoopAsync(_udpSocket, stoppingToken));
        if (_rawTcpListener is not null) tasks.Add(RunRawTcpAcceptLoopAsync(_rawTcpListener, stoppingToken));
        if (tasks.Count > 0)
        {
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) { }
        }
    }

    public override void Dispose()
    {
        try { _udpSocket?.Dispose(); } catch { }
        try { _rawTcpListener?.Stop(); } catch { }
        base.Dispose();
    }

    private sealed class UdpReassemblySlot
    {
        public int FrameId = -1;
        public int FragCount;
        public int ReceivedCount;
        public int TotalBytes;
        public long StartedAtMs;
        public byte[] Buffer = new byte[128 * 1024];
        public readonly bool[] Seen = new bool[256];

        public void Reset(int frameId, int fragCount, long nowMs)
        {
            FrameId = frameId;
            FragCount = fragCount;
            ReceivedCount = 0;
            TotalBytes = 0;
            StartedAtMs = nowMs;
            Array.Clear(Seen, 0, Math.Min(fragCount, Seen.Length));
        }

        public void EnsureCapacity(int need)
        {
            if (Buffer.Length < need) Buffer = new byte[Math.Max(need, Buffer.Length * 2)];
        }
    }

    private async Task RunUdpLoopAsync(Socket udp, CancellationToken ct)
    {
        var recvBuf = new byte[2048];
        var ackBuf = new byte[10];
        ackBuf[0] = (byte)'P';
        ackBuf[1] = (byte)'A';
        var slots = new UdpReassemblySlot[MaxReassemblySlots];
        for (var i = 0; i < slots.Length; i++) slots[i] = new UdpReassemblySlot();

        EndPoint anyEp = new IPEndPoint(IPAddress.Any, 0);
        var lastCompletedFrameId = -1;

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult res;
            try
            {
                res = await udp.ReceiveFromAsync(recvBuf.AsMemory(), SocketFlags.None, anyEp, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                continue;
            }

            var len = res.ReceivedBytes;
            if (len < UdpPrefixSize) continue;
            if (recvBuf[0] != (byte)'P' || recvBuf[1] != (byte)'U') continue;

            var activeToken = _hub.DirectSessionToken;
            if (activeToken == 0) continue;
            var pktToken = BinaryPrimitives.ReadInt64LittleEndian(recvBuf.AsSpan(2, 8));
            if (pktToken != activeToken) continue;

            var frameId = BinaryPrimitives.ReadUInt16LittleEndian(recvBuf.AsSpan(10, 2));
            var fragIdx = recvBuf[12];
            var fragCount = recvBuf[13];

            // HELLO probe (fragCount == 0): reply immediately with 10-byte ACK so Android activates UDP fast-path.
            if (fragCount == 0)
            {
                BinaryPrimitives.WriteInt64LittleEndian(ackBuf.AsSpan(2, 8), activeToken);
                try { await udp.SendToAsync(ackBuf.AsMemory(), SocketFlags.None, res.RemoteEndPoint, ct); }
                catch { }
                continue;
            }

            var payloadLen = len - UdpPrefixSize;
            if (fragIdx >= fragCount || payloadLen <= 0) continue;

            // Single-fragment fast path (audio Opus packets & small video P-frames): zero reassembly copy!
            if (fragCount == 1)
            {
                var span = recvBuf.AsSpan(UdpPrefixSize, payloadLen);
                if (payloadLen >= MediaPacketHeader.Size && MediaPacketHeader.TryParse(span, out var hdr))
                {
                    if (lastCompletedFrameId >= 0 && IsFrameGap(lastCompletedFrameId, frameId) && hdr.Kind == MediaPacketKind.VideoH264)
                        _hub.NotifyDirectPacketLoss();
                    lastCompletedFrameId = frameId;
                    _hub.IngestDirectPacket(hdr, recvBuf.AsMemory(UdpPrefixSize + MediaPacketHeader.Size, payloadLen - MediaPacketHeader.Size), "udp");
                }
                continue;
            }

            var slot = slots[frameId & (MaxReassemblySlots - 1)];
            var nowMs = Environment.TickCount64;
            if (slot.FrameId != frameId)
            {
                // Evicting an incomplete slot means at least one UDP fragment was lost -> trigger PLI keyframe.
                if (slot.FrameId >= 0 && slot.ReceivedCount > 0 && slot.ReceivedCount < slot.FragCount)
                    _hub.NotifyDirectPacketLoss();
                slot.Reset(frameId, fragCount, nowMs);
            }

            if (slot.Seen[fragIdx]) continue;

            var offset = fragIdx * UdpMaxChunk;
            var end = offset + payloadLen;
            if (end > MaxPacketBytes)
            {
                slot.FrameId = -1;
                continue;
            }
            slot.EnsureCapacity(end);
            Buffer.BlockCopy(recvBuf, UdpPrefixSize, slot.Buffer, offset, payloadLen);
            slot.Seen[fragIdx] = true;
            slot.ReceivedCount++;
            if (end > slot.TotalBytes) slot.TotalBytes = end;

            if (slot.ReceivedCount == slot.FragCount)
            {
                var total = slot.TotalBytes;
                slot.FrameId = -1;
                if (total >= MediaPacketHeader.Size && MediaPacketHeader.TryParse(slot.Buffer.AsSpan(0, total), out var hdr))
                {
                    if (lastCompletedFrameId >= 0 && IsFrameGap(lastCompletedFrameId, frameId) && hdr.Kind == MediaPacketKind.VideoH264)
                        _hub.NotifyDirectPacketLoss();
                    lastCompletedFrameId = frameId;
                    _hub.IngestDirectPacket(hdr, slot.Buffer.AsMemory(MediaPacketHeader.Size, total - MediaPacketHeader.Size), "udp");
                }
            }
        }
    }

    private static bool IsFrameGap(int prev, int curr)
    {
        var diff = (curr - prev) & 0xFFFF;
        // Normal consecutive frameId is diff == 1; wrap from 0xFFFE -> 1 is diff == 3.
        return diff > 3 && diff < 0x8000;
    }

    private async Task RunRawTcpAcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            _ = Task.Run(() => HandleRawTcpClientAsync(client, ct), ct);
        }
    }

    private async Task HandleRawTcpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveBufferSize = 512 * 1024;
                using var stream = client.GetStream();

                // Authenticate once via 10-byte preamble: ['P','T', token(8)]
                var preamble = new byte[10];
                await ReadExactAsync(stream, preamble, 0, 10, ct);
                if (preamble[0] != (byte)'P' || preamble[1] != (byte)'T') return;
                var activeToken = _hub.DirectSessionToken;
                var pktToken = BinaryPrimitives.ReadInt64LittleEndian(preamble.AsSpan(2, 8));
                if (activeToken == 0 || pktToken != activeToken) return;

                _log.LogInformation("phone media direct USB Raw TCP client authenticated");
                var lenBuf = new byte[4];
                var pktBuf = new byte[128 * 1024];

                while (!ct.IsCancellationRequested && _hub.DirectSessionToken == activeToken)
                {
                    await ReadExactAsync(stream, lenBuf, 0, 4, ct);
                    var frameLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                    if (frameLen < MediaPacketHeader.Size || frameLen > 4 * 1024 * 1024) break;
                    if (pktBuf.Length < frameLen) pktBuf = new byte[Math.Max(frameLen, pktBuf.Length * 2)];
                    await ReadExactAsync(stream, pktBuf, 0, frameLen, ct);
                    if (MediaPacketHeader.TryParse(pktBuf.AsSpan(0, frameLen), out var hdr))
                    {
                        _hub.IngestDirectPacket(hdr, pktBuf.AsMemory(MediaPacketHeader.Size, frameLen - MediaPacketHeader.Size), "raw-tcp");
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (SocketException) { }
        }
    }

    private static async ValueTask ReadExactAsync(NetworkStream stream, byte[] buf, int offset, int count, CancellationToken ct)
    {
        var read = 0;
        while (read < count)
        {
            var n = await stream.ReadAsync(buf.AsMemory(offset + read, count - read), ct);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
    }
}
