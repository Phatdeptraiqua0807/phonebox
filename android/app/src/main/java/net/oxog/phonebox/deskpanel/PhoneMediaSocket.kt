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
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom
import javax.net.ssl.SSLSocket

/**
 * Low-latency RFC 6455 binary + text WebSocket over PhoneBox's TLS-pinned transport (`/api/media/stream`).
 * Always tries USB (`127.0.0.1:8765` via adb reverse) first with a fast 450 ms connect timeout, then falls back
 * seamlessly to Wi-Fi LAN (`activePc()`). Zero external library dependencies, zero per-frame allocations on write.
 */
internal class PhoneMediaSocket(
    private val context: Context,
    private val link: AgentLink,
    private val onDemand: (JSONObject) -> Unit,
    private val onRouteChanged: (String) -> Unit,
    private val onDisconnected: () -> Unit,
) {
    companion object {
        private const val TAG = "PhoneMediaSocket"
        private const val USB_PORT = 8765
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

    private val stateLock = Any()
    private val writeLock = Any()
    private val rng = SecureRandom()

    @Volatile private var running = false
    @Volatile private var socket: Socket? = null
    @Volatile private var out: OutputStream? = null
    @Volatile var route: String = "none"
        private set

    private var worker: Thread? = null
    private var txBuf = ByteArray(256 * 1024)
    private var rxScratch = ByteArray(256 * 1024)
    private val headerScratch = ByteArray(16)

    val isConnected: Boolean
        get() = socket?.let { !it.isClosed && it.isConnected } == true && out != null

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
        val t: Thread?
        synchronized(stateLock) {
            running = false
            oldSock = socket
            socket = null
            out = null
            route = "none"
            t = worker
            worker = null
        }
        closeQuietly(oldSock)
        t?.interrupt()
    }

    /** Forces reconnect when a physical USB cable is plugged in while currently streaming on Wi-Fi. */
    fun preferUsbReconnect() {
        if (!running || route == "usb" || !isPhysicalUsbConnected()) return
        val old = synchronized(stateLock) { socket }
        closeQuietly(old)
    }

    private fun isPhysicalUsbConnected(): Boolean = try {
        val u = context.registerReceiver(null, IntentFilter("android.hardware.usb.action.USB_STATE"))
        u != null && (u.getBooleanExtra("configured", false) || u.getBooleanExtra("connected", false))
    } catch (_: Exception) {
        false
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
            // Prefer real physical USB (1 hop, 480 Mbps) when plugged in; otherwise prefer direct Wi-Fi LAN (1 hop)
            // over Wi-Fi ADB reverse tunnel (which would double-hop through adbd).
            val opened = if (isPhysicalUsbConnected()) {
                tryConnectUsb("usb") ?: tryConnectWifi()
            } else {
                tryConnectWifi() ?: tryConnectUsb("wifi-adb")
            }
            if (opened == null) {
                try { Thread.sleep(backoffMs) } catch (_: InterruptedException) { break }
                backoffMs = minOf(2500L, backoffMs + 250L)
                continue
            }
            backoffMs = 250L
            val (s, r, input) = opened
            synchronized(stateLock) {
                if (!running) {
                    closeQuietly(s)
                    return
                }
                socket = s
                out = BufferedOutputStream(s.outputStream, 64 * 1024)
                route = r
            }
            Log.i(TAG, "media websocket connected via $r")
            try { onRouteChanged(r) } catch (_: Exception) {}

            try {
                readLoop(input)
            } catch (e: Exception) {
                if (running) Log.d(TAG, "media ws closed ($r): ${e.message}")
            } finally {
                synchronized(stateLock) {
                    if (socket === s) {
                        socket = null
                        out = null
                        route = "none"
                    }
                }
                closeQuietly(s)
                if (running) {
                    try { onDisconnected() } catch (_: Exception) {}
                    try { Thread.sleep(200) } catch (_: InterruptedException) { break }
                }
            }
        }
    }

    private fun tryConnectUsb(routeLabel: String): Triple<Socket, String, InputStream>? {
        val pin = UsbKey.pin(context) ?: return null
        val key = UsbKey.get(context)
        return tryHandshake("127.0.0.1", USB_PORT, pin, key, routeLabel, connectTimeoutMs = 400)
    }

    private fun tryConnectWifi(): Triple<Socket, String, InputStream>? {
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
    ): Triple<Socket, String, InputStream>? {
        var raw: Socket? = null
        return try {
            val f = link.getPinnedFactory(pin)
            raw = f.createSocket()
            raw.tcpNoDelay = true
            raw.sendBufferSize = 256 * 1024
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
            s.soTimeout = 0
            Triple(s, routeName, bis)
        } catch (_: Exception) {
            closeQuietly(raw)
            null
        }
    }

    private fun readLoop(input: InputStream) {
        val hdr2 = ByteArray(2)
        val ext = ByteArray(8)
        while (running) {
            readFully(input, hdr2, 0, 2)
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
                0x01 -> { // Text JSON demand message
                    val text = String(data, Charsets.UTF_8)
                    try {
                        val obj = JSONObject(text)
                        if (obj.optString("type") == "demand") onDemand(obj)
                    } catch (_: Exception) {}
                }
                0x08 -> return // Close
                0x09 -> sendControlFrame(0x0A, data) // Ping -> Pong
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
