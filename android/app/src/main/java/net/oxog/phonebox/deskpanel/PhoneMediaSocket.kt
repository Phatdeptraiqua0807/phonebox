package net.oxog.phonebox.deskpanel

import android.content.Context
import android.content.IntentFilter
import android.util.Log
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLSocket

/**
 * Low-latency RFC 6455 binary + text WebSocket over PhoneBox's TLS-pinned transport (`/api/media/stream`).
 * Supports Make-Before-Break upgrades from Wi-Fi to physical USB, instant USB-detach failover, and
 * WebSocket ping/pong keepalive so half-open sockets never hang.
 */
internal class PhoneMediaSocket(
    private val context: Context,
    private val link: AgentLink,
    private val onDemand: (JSONObject) -> Unit,
    private val onRouteChanged: (String) -> Unit,
    private val onDisconnected: () -> Unit,
    private val onStats: ((JSONObject) -> Unit)? = null,
    private val isPhysicalUsb: () -> Boolean = {
        try {
            val u = context.registerReceiver(null, IntentFilter("android.hardware.usb.action.USB_STATE"))
            u != null && (u.getBooleanExtra("configured", false) || u.getBooleanExtra("connected", false))
        } catch (_: Exception) {
            false
        }
    },
) {
    companion object {
        private const val TAG = "PhoneMediaSocket"
        private const val USB_PORT = 8765
        private const val USB_RAW_TCP_PORT = 8767
        private const val UDP_PREFIX_SIZE = 14
        private const val UDP_MAX_CHUNK = 1360 // 14 + 1360 = 1374 B <= 1392 B IPv4 MTU (zero IP fragmentation)
        const val MAGIC: Byte = 0x50 // 'P'
        const val KIND_VIDEO_H264: Byte = 0x01
        const val KIND_AUDIO_OPUS: Byte = 0x02
        const val KIND_AUDIO_PCM: Byte = 0x03
        const val KIND_TELEMETRY: Byte = 0x10

        const val VFLAG_KEYFRAME = 1 shl 0
        const val VFLAG_CONFIG = 1 shl 1
        const val VFLAG_BACK = 1 shl 2
        const val VFLAG_MIRRORED = 1 shl 3
        const val AFLAG_STEREO = 1 shl 0

        fun packVideoFlags(keyFrame: Boolean, codecConfig: Boolean, backFacing: Boolean, mirrored: Boolean, rotationCwDeg: Int): Byte {
            val q = ((((rotationCwDeg % 360) + 360) % 360) / 90) and 0x03
            var f = q shl 4
            if (keyFrame) f = f or VFLAG_KEYFRAME
            if (codecConfig) f = f or VFLAG_CONFIG
            if (backFacing) f = f or VFLAG_BACK
            if (mirrored) f = f or VFLAG_MIRRORED
            return f.toByte()
        }
    }

    private data class OpenedConn(
        val socket: Socket,
        val route: String,
        val input: InputStream,
        val out: OutputStream,
        val host: String,
    )

    private val stateLock = Any()
    private val writeLock = Any()
    private val upgradeSignal = Object()
    private val upgradeRunning = AtomicBoolean(false)
    private val rng = SecureRandom()

    @Volatile private var running = false
    @Volatile private var socket: Socket? = null
    @Volatile private var out: OutputStream? = null
    @Volatile private var pendingUpgrade: OpenedConn? = null
    @Volatile private var connectedHost: String = ""
    @Volatile var route: String = "none"
        private set

    // Direct zero-TLS / zero-WS-mask fast paths negotiated via the WSS demand channel:
    // - USB: plain TCP over adb reverse (tcp:8767)
    // - Wi-Fi / USB-NCM: Raw UDP with MTU <= 1374 B fragmentation + ACK probe
    @Volatile private var directToken: Long = 0L
    @Volatile private var directUdpPort: Int = 0
    @Volatile private var directRawTcpAvailable: Boolean = false
    @Volatile private var udpSocket: DatagramSocket? = null
    @Volatile private var udpTargetAddr: InetAddress? = null
    @Volatile private var udpReady: Boolean = false
    @Volatile private var rawTcpSocket: Socket? = null
    @Volatile private var rawTcpOut: OutputStream? = null
    @Volatile private var rawTcpReady: Boolean = false
    private var udpFrameSeq: Int = 1

    private var worker: Thread? = null
    private var txBuf = ByteArray(256 * 1024)
    private var rxScratch = ByteArray(256 * 1024)
    private val headerScratch = ByteArray(16)
    private val udpPacketBuf = ByteArray(UDP_PREFIX_SIZE + UDP_MAX_CHUNK)
    private val rawLenScratch = ByteArray(4)

    val isConnected: Boolean
        get() = socket?.let { !it.isClosed && it.isConnected } == true && out != null

    val activeLane: String
        get() = when {
            rawTcpReady -> "raw-tcp"
            udpReady -> "udp"
            else -> "ws"
        }

    fun start() {
        synchronized(stateLock) {
            if (running) return
            running = true
            worker = Thread({ loop() }, "phone-media-ws").apply {
                isDaemon = true
                priority = Thread.NORM_PRIORITY + 1
            }
            worker?.start()
        }
    }

    fun stop() {
        val oldSock: Socket?
        val pendingSock: Socket?
        val t: Thread?
        synchronized(stateLock) {
            running = false
            oldSock = socket
            pendingSock = pendingUpgrade?.socket
            pendingUpgrade = null
            socket = null
            out = null
            route = "none"
            t = worker
            worker = null
        }
        synchronized(upgradeSignal) { upgradeSignal.notifyAll() }
        closeQuietly(oldSock)
        closeQuietly(pendingSock)
        closeDirectLanes()
        t?.interrupt()
    }

    private fun closeDirectLanes() {
        synchronized(writeLock) {
            closeDirectLanesLocked()
        }
    }

    private fun closeDirectLanesLocked() {
        udpReady = false
        rawTcpReady = false
        directToken = 0L
        directUdpPort = 0
        directRawTcpAvailable = false
        val us = udpSocket; udpSocket = null; udpTargetAddr = null
        val rs = rawTcpSocket; rawTcpSocket = null; rawTcpOut = null
        if (us != null) try { us.close() } catch (_: Exception) {}
        closeQuietly(rs)
    }

    private fun maybeSetupDirectLanes(demandObj: JSONObject) {
        val token = demandObj.optLong("directToken", 0L)
        val udpPort = demandObj.optInt("udpPort", 0)
        val rawTcpPort = demandObj.optInt("rawTcpPort", 0)
        if (token == 0L) return

        val tokenChanged = token != directToken
        if (tokenChanged) {
            closeDirectLanes()
            directToken = token
        }
        directUdpPort = udpPort
        directRawTcpAvailable = rawTcpPort > 0

        if (route == "usb" && directRawTcpAvailable && !rawTcpReady) {
            Thread({ tryOpenRawTcpUsb(token) }, "phone-media-rawtcp").apply { isDaemon = true; start() }
        } else if (route != "usb" && udpPort > 0 && connectedHost.isNotEmpty() && !udpReady) {
            val host = connectedHost
            Thread({ tryOpenDirectUdp(host, udpPort, token) }, "phone-media-udp-probe").apply { isDaemon = true; start() }
        }
    }

    private fun tryOpenRawTcpUsb(token: Long) {
        if (!running || directToken != token || route != "usb") return
        var s: Socket? = null
        try {
            s = Socket()
            s.tcpNoDelay = true
            s.sendBufferSize = 128 * 1024
            s.connect(InetSocketAddress("127.0.0.1", USB_RAW_TCP_PORT), 400)
            val os = BufferedOutputStream(s.outputStream, 64 * 1024)
            val preamble = ByteArray(10)
            preamble[0] = 0x50 // 'P'
            preamble[1] = 0x54 // 'T'
            var t = token
            for (i in 2..9) { preamble[i] = (t and 0xFFL).toByte(); t = t ushr 8 }
            os.write(preamble)
            os.flush()
            synchronized(writeLock) {
                if (!running || directToken != token || route != "usb") {
                    closeQuietly(s)
                    return
                }
                closeQuietly(rawTcpSocket)
                rawTcpSocket = s
                rawTcpOut = os
                rawTcpReady = true
            }
            Log.i(TAG, "Direct USB Raw TCP lane active (127.0.0.1:$USB_RAW_TCP_PORT, zero TLS/WS overhead)")
        } catch (e: Exception) {
            closeQuietly(s)
            Log.d(TAG, "USB Raw TCP lane unavailable (staying on WSS): ${e.message}")
        }
    }

    private fun tryOpenDirectUdp(host: String, port: Int, token: Long) {
        if (!running || directToken != token || route == "usb") return
        var ds: DatagramSocket? = null
        try {
            val addr = InetAddress.getByName(host)
            ds = DatagramSocket()
            ds.sendBufferSize = 128 * 1024
            ds.soTimeout = 250

            val hello = ByteArray(UDP_PREFIX_SIZE)
            hello[0] = 0x50 // 'P'
            hello[1] = 0x55 // 'U'
            var t = token
            for (i in 2..9) { hello[i] = (t and 0xFFL).toByte(); t = t ushr 8 }
            // frameId=0, fragIdx=0, fragCount=0 => HELLO probe
            val probePkt = DatagramPacket(hello, hello.size, addr, port)
            val ackBuf = ByteArray(16)
            val ackPkt = DatagramPacket(ackBuf, ackBuf.size)

            var acked = false
            for (attempt in 0 until 3) {
                if (!running || directToken != token) break
                ds.send(probePkt)
                try {
                    ds.receive(ackPkt)
                    if (ackPkt.length >= 10 && ackBuf[0] == 0x50.toByte() && ackBuf[1] == 0x41.toByte()) {
                        var rxToken = 0L
                        for (i in 9 downTo 2) rxToken = (rxToken shl 8) or (ackBuf[i].toLong() and 0xFFL)
                        if (rxToken == token) {
                            acked = true
                            break
                        }
                    }
                } catch (_: Exception) {}
            }

            if (!acked) {
                ds.close()
                Log.d(TAG, "Direct UDP probe to $host:$port got no ACK (staying on WSS)")
                return
            }

            ds.soTimeout = 0
            synchronized(writeLock) {
                if (!running || directToken != token || route == "usb") {
                    ds.close()
                    return
                }
                try { udpSocket?.close() } catch (_: Exception) {}
                udpSocket = ds
                udpTargetAddr = addr
                udpReady = true
            }
            Log.i(TAG, "Direct Wi-Fi Raw UDP lane active ($host:$port, MTU<=1374B, zero HoL blocking)")
        } catch (e: Exception) {
            try { ds?.close() } catch (_: Exception) {}
            Log.d(TAG, "Direct UDP lane unavailable (staying on WSS): ${e.message}")
        }
    }

    /**
     * Make-Before-Break upgrade to physical USB while keeping the current Wi-Fi stream alive until
     * the new USB WebSocket handshake completes.
     */
    fun requestUsbUpgrade(immediate: Boolean = false) {
        if (!running || route == "usb") return
        if (!immediate && !isPhysicalUsb()) return
        synchronized(upgradeSignal) { upgradeSignal.notifyAll() }
        if (!upgradeRunning.compareAndSet(false, true)) return
        Thread({
            try {
                val delays = if (immediate) longArrayOf(0L, 400L, 1200L) else longArrayOf(450L, 900L, 1400L, 2000L)
                for (delayMs in delays) {
                    if (!running || route == "usb") break
                    if (delayMs > 0L) {
                        synchronized(upgradeSignal) {
                            try { upgradeSignal.wait(delayMs) } catch (_: InterruptedException) { return@Thread }
                        }
                    }
                    if (!running || route == "usb") break
                    if (!immediate && !isPhysicalUsb()) break
                    val opened = tryConnectUsb("usb") ?: continue
                    if (installMakeBeforeBreak(opened)) {
                        Log.i(TAG, "Make-before-break upgraded active transport -> usb")
                        break
                    }
                }
            } finally {
                upgradeRunning.set(false)
            }
        }, "phone-media-usb-upgrade").apply { isDaemon = true; start() }
    }

    /** Immediately tears down the USB transport when the physical cable is unplugged so Wi-Fi failover starts in <300 ms. */
    fun onUsbDetached() {
        synchronized(upgradeSignal) { upgradeSignal.notifyAll() }
        if (!running || route != "usb") return
        Log.i(TAG, "Physical USB detached while on usb route -> switching to Wi-Fi")
        val oldSock = synchronized(stateLock) {
            if (route != "usb") null else socket
        }
        closeDirectLanes()
        closeQuietly(oldSock)
    }

    /** Wakes the connect loop immediately when Wi-Fi becomes available while offline. */
    fun onNetworkAvailable() {
        if (!running || isConnected) return
        worker?.interrupt()
    }

    /** Backward-compatible entry point triggered when AgentLink observes a USB route. */
    fun preferUsbReconnect() = requestUsbUpgrade(immediate = false)

    private fun installMakeBeforeBreak(opened: OpenedConn): Boolean {
        val oldSock: Socket?
        // Lock order: always writeLock -> stateLock (matches sendMediaPacketLocked).
        synchronized(writeLock) {
            synchronized(stateLock) {
                if (!running || route == "usb") {
                    closeQuietly(opened.socket)
                    return false
                }
                oldSock = socket
                closeDirectLanesLocked()
                socket = opened.socket
                out = opened.out
                connectedHost = opened.host
                route = opened.route
                pendingUpgrade = opened
            }
        }
        closeQuietly(oldSock)
        return true
    }

    fun sendMediaPacket(
        kind: Byte,
        flags: Byte,
        param1: Int,
        param2: Int,
        timestampUs: Long,
        payload: ByteArray,
        offset: Int,
        length: Int,
    ): Boolean {
        if (length < 0 || !isConnected) return false
        synchronized(writeLock) {
            return sendMediaPacketLocked(kind, flags, param1, param2, timestampUs, payload, offset, length)
        }
    }

    fun sendMediaPacketBuffer(
        kind: Byte,
        flags: Byte,
        param1: Int,
        param2: Int,
        timestampUs: Long,
        buf: ByteBuffer,
        size: Int,
    ): Boolean {
        if (size <= 0 || !isConnected) return false
        synchronized(writeLock) {
            if (rxScratch.size < size) rxScratch = ByteArray(maxOf(size, rxScratch.size * 2))
            buf.get(rxScratch, 0, size)
            return sendMediaPacketLocked(kind, flags, param1, param2, timestampUs, rxScratch, 0, size)
        }
    }

    private fun sendMediaPacketLocked(
        kind: Byte,
        flags: Byte,
        param1: Int,
        param2: Int,
        timestampUs: Long,
        payload: ByteArray,
        offset: Int,
        length: Int,
    ): Boolean {
        val o = out ?: return false
        val totalPayload = 16 + length
        try {
            headerScratch[0] = MAGIC
            headerScratch[1] = kind
            headerScratch[2] = flags
            headerScratch[3] = 0
            headerScratch[4] = (param1 and 0xFF).toByte()
            headerScratch[5] = ((param1 ushr 8) and 0xFF).toByte()
            headerScratch[6] = (param2 and 0xFF).toByte()
            headerScratch[7] = ((param2 ushr 8) and 0xFF).toByte()
            var ts = timestampUs
            for (i in 8..15) {
                headerScratch[i] = (ts and 0xFFL).toByte()
                ts = ts ushr 8
            }

            // Fast path 1 (Wired USB): Plain Raw TCP over adb reverse (zero TLS, zero WS XOR mask)
            if (rawTcpReady && rawTcpOut != null && kind != KIND_TELEMETRY) {
                if (sendOverRawTcpLocked(totalPayload, payload, offset, length)) return true
            }

            // Fast path 2 (Wireless Wi-Fi / USB-NCM): Raw UDP with MTU <= 1374 B fragmentation
            if (udpReady && udpSocket != null && udpTargetAddr != null && kind != KIND_TELEMETRY) {
                if (sendOverUdpLocked(totalPayload, payload, offset, length)) return true
            }

            val wsHdrLen = when {
                totalPayload <= 125 -> 2
                totalPayload <= 65535 -> 4
                else -> 10
            }
            val frameLen = wsHdrLen + 4 + totalPayload
            if (txBuf.size < frameLen) txBuf = ByteArray(maxOf(frameLen, txBuf.size * 2))

            var p = 0
            txBuf[p++] = 0x82.toByte()
            when {
                totalPayload <= 125 -> txBuf[p++] = (0x80 or totalPayload).toByte()
                totalPayload <= 65535 -> {
                    txBuf[p++] = (0x80 or 126).toByte()
                    txBuf[p++] = ((totalPayload ushr 8) and 0xFF).toByte()
                    txBuf[p++] = (totalPayload and 0xFF).toByte()
                }
                else -> {
                    txBuf[p++] = (0x80 or 127).toByte()
                    val l = totalPayload.toLong()
                    for (shift in 56 downTo 0 step 8) txBuf[p++] = ((l ushr shift) and 0xFFL).toByte()
                }
            }
            val m0 = (rng.nextInt() and 0xFF).toByte()
            val m1 = (rng.nextInt() and 0xFF).toByte()
            val m2 = (rng.nextInt() and 0xFF).toByte()
            val m3 = (rng.nextInt() and 0xFF).toByte()
            txBuf[p++] = m0; txBuf[p++] = m1; txBuf[p++] = m2; txBuf[p++] = m3
            val mask = byteArrayOf(m0, m1, m2, m3)

            for (i in 0 until 16) {
                txBuf[p++] = (headerScratch[i].toInt() xor mask[i and 3].toInt()).toByte()
            }
            for (i in 0 until length) {
                val idx = 16 + i
                txBuf[p++] = (payload[offset + i].toInt() xor mask[idx and 3].toInt()).toByte()
            }

            o.write(txBuf, 0, p)
            o.flush()
            return true
        } catch (e: Exception) {
            Log.d(TAG, "write failed: ${e.message}")
            val s = synchronized(stateLock) {
                val cur = socket
                socket = null
                out = null
                cur
            }
            closeQuietly(s)
            return false
        }
    }

    private fun sendOverRawTcpLocked(totalPayload: Int, payload: ByteArray, offset: Int, length: Int): Boolean {
        val os = rawTcpOut ?: return false
        return try {
            rawLenScratch[0] = (totalPayload and 0xFF).toByte()
            rawLenScratch[1] = ((totalPayload ushr 8) and 0xFF).toByte()
            rawLenScratch[2] = ((totalPayload ushr 16) and 0xFF).toByte()
            rawLenScratch[3] = ((totalPayload ushr 24) and 0xFF).toByte()
            os.write(rawLenScratch, 0, 4)
            os.write(headerScratch, 0, 16)
            if (length > 0) os.write(payload, offset, length)
            os.flush()
            true
        } catch (e: Exception) {
            Log.d(TAG, "USB Raw TCP write failed (falling back to WSS): ${e.message}")
            rawTcpReady = false
            val old = rawTcpSocket; rawTcpSocket = null; rawTcpOut = null
            closeQuietly(old)
            false
        }
    }

    private fun sendOverUdpLocked(totalPayload: Int, payload: ByteArray, offset: Int, length: Int): Boolean {
        val ds = udpSocket ?: return false
        val addr = udpTargetAddr ?: return false
        val port = directUdpPort
        if (port <= 0) return false

        val fragCount = (totalPayload + UDP_MAX_CHUNK - 1) / UDP_MAX_CHUNK
        if (fragCount <= 0 || fragCount > 250) {
            // Unusually huge keyframe (>340 KB): fall back to WSS for this frame rather than exceeding fragCount byte.
            return false
        }

        val fid = udpFrameSeq and 0xFFFF
        udpFrameSeq = if (fid >= 0xFFFE) 1 else (fid + 1)
        val token = directToken

        return try {
            udpPacketBuf[0] = 0x50 // 'P'
            udpPacketBuf[1] = 0x55 // 'U'
            var t = token
            for (i in 2..9) { udpPacketBuf[i] = (t and 0xFFL).toByte(); t = t ushr 8 }
            udpPacketBuf[10] = (fid and 0xFF).toByte()
            udpPacketBuf[11] = ((fid ushr 8) and 0xFF).toByte()
            udpPacketBuf[13] = fragCount.toByte()

            var logicalOff = 0
            for (fi in 0 until fragCount) {
                val chunk = minOf(UDP_MAX_CHUNK, totalPayload - logicalOff)
                udpPacketBuf[12] = fi.toByte()
                var dstPos = UDP_PREFIX_SIZE
                var rem = chunk
                var curOff = logicalOff
                if (curOff < 16) {
                    val hdrCopy = minOf(16 - curOff, rem)
                    System.arraycopy(headerScratch, curOff, udpPacketBuf, dstPos, hdrCopy)
                    dstPos += hdrCopy
                    curOff += hdrCopy
                    rem -= hdrCopy
                }
                if (rem > 0) {
                    val payOff = curOff - 16
                    System.arraycopy(payload, offset + payOff, udpPacketBuf, dstPos, rem)
                }
                ds.send(DatagramPacket(udpPacketBuf, UDP_PREFIX_SIZE + chunk, addr, port))
                logicalOff += chunk
            }
            true
        } catch (e: Exception) {
            Log.d(TAG, "Direct UDP write failed: ${e.message}")
            false
        }
    }

    private fun sendControlFrame(opcode: Int, payload: ByteArray = ByteArray(0)) {
        synchronized(writeLock) {
            val o = out ?: return
            try {
                val len = minOf(payload.size, 125)
                val frame = ByteArray(6 + len)
                frame[0] = (0x80 or (opcode and 0x0F)).toByte()
                frame[1] = (0x80 or len).toByte()
                val mask = ByteArray(4).also { rng.nextBytes(it) }
                System.arraycopy(mask, 0, frame, 2, 4)
                for (i in 0 until len) frame[6 + i] = (payload[i].toInt() xor mask[i and 3].toInt()).toByte()
                o.write(frame)
                o.flush()
            } catch (_: Exception) {}
        }
    }

    private fun loop() {
        var backoffMs = 250L
        while (running) {
            val handedOff = synchronized(stateLock) {
                pendingUpgrade.also { pendingUpgrade = null }
            }
            val conn: OpenedConn
            if (handedOff != null) {
                conn = handedOff
                backoffMs = 250L
            } else {
                // Prefer real physical USB (1 hop, 480 Mbps) when plugged in; otherwise prefer direct Wi-Fi LAN (1 hop)
                // over Wi-Fi ADB reverse tunnel (which would double-hop through adbd).
                val opened = if (isPhysicalUsb()) {
                    tryConnectUsb("usb") ?: tryConnectWifi()
                } else {
                    tryConnectWifi() ?: tryConnectUsb("wifi-adb")
                }
                if (opened == null) {
                    try { Thread.sleep(backoffMs) } catch (_: InterruptedException) { /* wake immediately on network/USB */ }
                    backoffMs = minOf(2500L, backoffMs + 250L)
                    continue
                }
                backoffMs = 250L
                conn = opened
                synchronized(writeLock) {
                    synchronized(stateLock) {
                        if (!running) {
                            closeQuietly(conn.socket)
                            return
                        }
                        socket = conn.socket
                        out = conn.out
                        connectedHost = conn.host
                        route = conn.route
                    }
                }
            }

            val s = conn.socket
            val r = conn.route
            val input = conn.input
            Log.i(TAG, "media websocket active via $r")
            try { onRouteChanged(r) } catch (_: Exception) {}

            try {
                readLoop(s, input)
            } catch (e: Exception) {
                if (running) Log.d(TAG, "media ws closed ($r): ${e.message}")
            } finally {
                val stillCurrent = synchronized(stateLock) {
                    if (socket === s) {
                        socket = null
                        out = null
                        route = "none"
                        true
                    } else {
                        false
                    }
                }
                closeQuietly(s)
                if (running && stillCurrent) {
                    closeDirectLanes()
                    try { onDisconnected() } catch (_: Exception) {}
                    try { Thread.sleep(150) } catch (_: InterruptedException) { /* wake immediately */ }
                }
            }
        }
    }

    private fun tryConnectUsb(routeLabel: String): OpenedConn? {
        val pin = UsbKey.pin(context) ?: return null
        val key = UsbKey.get(context)
        return tryHandshake("127.0.0.1", USB_PORT, pin, key, routeLabel, connectTimeoutMs = 400)
    }

    private fun tryConnectWifi(): OpenedConn? {
        val pc = link.activePc() ?: return null
        val hosts = link.addresses(pc)
        for (host in hosts) {
            if (!running) return null
            val res = tryHandshake(host, pc.port, pc.id, pc.token, "wifi", connectTimeoutMs = 1500)
            if (res != null) return res
        }
        return null
    }

    private fun tryHandshake(
        host: String,
        port: Int,
        pin: String,
        token: String,
        routeName: String,
        connectTimeoutMs: Int,
    ): OpenedConn? {
        var raw: Socket? = null
        return try {
            val f = link.getPinnedFactory(pin)
            raw = f.createSocket()
            raw.tcpNoDelay = true
            raw.sendBufferSize = if (routeName == "usb") 256 * 1024 else 64 * 1024
            raw.connect(InetSocketAddress(host, port), connectTimeoutMs)
            val s = raw as SSLSocket
            s.soTimeout = 3000
            s.startHandshake()

            val nonce = ByteArray(16).also { rng.nextBytes(it) }
            val secKey = b64(nonce)
            val expectedAccept = b64(MessageDigest.getInstance("SHA-1")
                .digest((secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII)))

            val req = buildString {
                append("GET /api/media/stream HTTP/1.1\r\n")
                append("Host: $host:$port\r\n")
                append("Upgrade: websocket\r\n")
                append("Connection: Upgrade\r\n")
                append("Sec-WebSocket-Key: $secKey\r\n")
                append("Sec-WebSocket-Version: 13\r\n")
                append("X-PhoneBox-Device: ${link.deviceId}\r\n")
                append("X-PhoneBox-Media-Route: $routeName\r\n")
                append("Authorization: Bearer $token\r\n\r\n")
            }
            s.outputStream.write(req.toByteArray(Charsets.US_ASCII))
            s.outputStream.flush()

            val bis = BufferedInputStream(s.inputStream, 8192)
            val status = readAsciiLine(bis) ?: throw IOException("EOF on upgrade")
            if (!status.contains(" 101 ")) throw IOException("Upgrade failed: $status")
            var acceptOk = false
            while (true) {
                val line = readAsciiLine(bis) ?: break
                if (line.isEmpty()) break
                if (line.startsWith("Sec-WebSocket-Accept:", ignoreCase = true) &&
                    line.substringAfter(':').trim() == expectedAccept) {
                    acceptOk = true
                }
            }
            if (!acceptOk) throw IOException("Sec-WebSocket-Accept mismatch")
            // 4.5s read timeout enables WebSocket Ping/Pong keepalive so half-open sockets never hang silently.
            s.soTimeout = 4500
            val bos = BufferedOutputStream(s.outputStream, 64 * 1024)
            OpenedConn(s, routeName, bis, bos, host)
        } catch (_: Exception) {
            closeQuietly(raw)
            null
        }
    }

    private fun readLoop(connSocket: Socket, input: InputStream) {
        val hdr2 = ByteArray(2)
        val ext = ByteArray(8)
        var awaitingPong = false
        while (running && socket === connSocket) {
            try {
                readFully(input, hdr2, 0, 2)
            } catch (_: SocketTimeoutException) {
                if (!running || socket !== connSocket) return
                if (awaitingPong) throw IOException("WebSocket keepalive timeout")
                awaitingPong = true
                sendControlFrame(0x09)
                continue
            }
            awaitingPong = false
            val b0 = hdr2[0].toInt() and 0xFF
            val b1 = hdr2[1].toInt() and 0xFF
            val opcode = b0 and 0x0F
            val masked = (b1 and 0x80) != 0
            var len = (b1 and 0x7F).toLong()
            if (len == 126L) {
                readFully(input, ext, 0, 2)
                len = (((ext[0].toInt() and 0xFF) shl 8) or (ext[1].toInt() and 0xFF)).toLong()
            } else if (len == 127L) {
                readFully(input, ext, 0, 8)
                len = ByteBuffer.wrap(ext).order(ByteOrder.BIG_ENDIAN).long
            }
            val mask = if (masked) ByteArray(4).also { readFully(input, it, 0, 4) } else null
            if (len > 1_048_576L) throw IOException("Control frame too large: $len")
            val data = ByteArray(len.toInt())
            if (data.isNotEmpty()) {
                readFully(input, data, 0, data.size)
                if (mask != null) {
                    for (i in data.indices) data[i] = (data[i].toInt() xor mask[i and 3].toInt()).toByte()
                }
            }

            when (opcode) {
                0x01 -> { // Text JSON demand, route-hint, or live stats message
                    val text = String(data, Charsets.UTF_8)
                    try {
                        val obj = JSONObject(text)
                        when (obj.optString("type")) {
                            "demand" -> {
                                val serverRoute = obj.optString("route", "")
                                if (serverRoute.isNotEmpty() && serverRoute != route && socket === connSocket) {
                                    route = serverRoute
                                    try { onRouteChanged(serverRoute) } catch (_: Exception) {}
                                }
                                maybeSetupDirectLanes(obj)
                                onDemand(obj)
                            }
                            "route-hint" -> {
                                if (obj.optBoolean("usbReady", false) && route != "usb") {
                                    requestUsbUpgrade(immediate = true)
                                }
                            }
                            "stats" -> onStats?.invoke(obj)
                        }
                    } catch (_: Exception) {}
                }
                0x08 -> return // Close
                0x09 -> sendControlFrame(0x0A, data) // Ping -> Pong
                0x0A -> { /* Pong received; awaitingPong already reset */ }
            }
        }
    }

    private fun readFully(input: InputStream, buf: ByteArray, off: Int, len: Int) {
        var read = 0
        while (read < len) {
            val n = input.read(buf, off + read, len - read)
            if (n < 0) throw EOFException("stream ended")
            read += n
        }
    }

    private fun readAsciiLine(input: InputStream): String? {
        val sb = StringBuilder(96)
        while (true) {
            val c = input.read()
            if (c < 0) return if (sb.isEmpty()) null else sb.toString()
            if (c == '\n'.code) break
            if (c != '\r'.code) sb.append(c.toChar())
        }
        return sb.toString()
    }

    private fun closeQuietly(s: Socket?) {
        if (s != null) Thread({ try { s.close() } catch (_: Exception) {} }, "media-ws-close").start()
    }

    private fun b64(b: ByteArray): String {
        val t = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
        val sb = StringBuilder((b.size + 2) / 3 * 4)
        var i = 0
        while (i < b.size) {
            val b0 = b[i++].toInt() and 0xFF
            if (i < b.size) {
                val b1 = b[i++].toInt() and 0xFF
                if (i < b.size) {
                    val b2 = b[i++].toInt() and 0xFF
                    sb.append(t[b0 ushr 2])
                    sb.append(t[((b0 and 3) shl 4) or (b1 ushr 4)])
                    sb.append(t[((b1 and 0xF) shl 2) or (b2 ushr 6)])
                    sb.append(t[b2 and 0x3F])
                } else {
                    sb.append(t[b0 ushr 2])
                    sb.append(t[((b0 and 3) shl 4) or (b1 ushr 4)])
                    sb.append(t[(b1 and 0xF) shl 2])
                    sb.append('=')
                }
            } else {
                sb.append(t[b0 ushr 2])
                sb.append(t[(b0 and 3) shl 4])
                sb.append("==")
            }
        }
        return sb.toString()
    }
}
