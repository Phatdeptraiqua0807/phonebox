package net.oxog.phonebox.deskpanel

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaFormat
import android.media.MediaRecorder
import android.os.Build
import android.os.Process
import android.util.Log
import java.util.concurrent.atomic.AtomicLong

/**
 * Low-latency native Android microphone streamer (~100–150 ms startup):
 * Captures 48 kHz mono PCM via [AudioRecord] and encodes 20 ms frames to Opus (64–96 kbps) using Android's
 * built-in [MediaCodec] (`audio/opus`, API 29+), cutting Wi-Fi bandwidth 16–24x vs raw stereo PCM.
 * Automatically falls back to 48 kHz mono PCM16 if Opus encoding is unsupported on the device.
 */
internal class NativeMicStreamer(
    private val socket: PhoneMediaSocket,
) {
    companion object {
        private const val TAG = "NativeMicStreamer"
        private const val SAMPLE_RATE = 48_000
        private const val FRAME_SAMPLES = 960 // 20 ms at 48 kHz
        private const val FRAME_BYTES = FRAME_SAMPLES * 2 // 1920 bytes mono PCM16
    }

    private val gate = Any()
    private val sessionGen = AtomicLong(0L)
    @Volatile private var running = false
    @Volatile private var activeSource = "mic-camcorder"
    @Volatile private var activeBitrate = 64_000
    @Volatile private var activeRecorder: AudioRecord? = null
    private var thread: Thread? = null

    val isRunning: Boolean get() = running

    private fun isSessionActive(gen: Long): Boolean = running && sessionGen.get() == gen

    fun start(source: String, bitrate: Int) {
        synchronized(gate) {
            val wantSrc = source.ifBlank { "mic-camcorder" }
            val wantBr = bitrate.coerceIn(24_000, 128_000)
            if (running && activeSource == wantSrc && kotlin.math.abs(activeBitrate - wantBr) < 16_000) return
            val oldThread = stopLocked()
            if (oldThread != null && oldThread !== Thread.currentThread()) {
                try { oldThread.join(500) } catch (_: InterruptedException) {}
            }
            val gen = sessionGen.incrementAndGet()
            activeSource = wantSrc
            activeBitrate = wantBr
            running = true
            thread = Thread({ runLoop(gen, wantSrc, wantBr) }, "phone-native-mic-$gen").apply {
                isDaemon = true
                start()
            }
        }
    }

    fun stop() {
        synchronized(gate) { stopLocked() }
    }

    private fun stopLocked(): Thread? {
        running = false
        sessionGen.incrementAndGet()
        val rec = activeRecorder
        activeRecorder = null
        try { rec?.stop() } catch (_: Exception) {}
        val t = thread
        thread = null
        t?.interrupt()
        return t
    }

    private fun mapAudioSource(src: String): Int = when (src) {
        "mic-voice-communication" -> MediaRecorder.AudioSource.VOICE_COMMUNICATION
        "mic-voice-recognition" -> MediaRecorder.AudioSource.VOICE_RECOGNITION
        "mic-unprocessed" -> if (Build.VERSION.SDK_INT >= 24) MediaRecorder.AudioSource.UNPROCESSED else MediaRecorder.AudioSource.MIC
        "voice-performance" -> if (Build.VERSION.SDK_INT >= 29) MediaRecorder.AudioSource.VOICE_PERFORMANCE else MediaRecorder.AudioSource.MIC
        "mic" -> MediaRecorder.AudioSource.MIC
        else -> MediaRecorder.AudioSource.CAMCORDER
    }

    @SuppressLint("MissingPermission")
    private fun runLoop(gen: Long, sourceName: String, bitrate: Int) {
        try { Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO) } catch (_: Exception) {}
        var recorder: AudioRecord? = null
        var opus: MediaCodec? = null
        try {
            if (!isSessionActive(gen)) return
            val minBuf = AudioRecord.getMinBufferSize(
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
            )
            if (minBuf <= 0) {
                Log.w(TAG, "AudioRecord invalid minBuf=$minBuf")
                return
            }
            val bufBytes = maxOf(minBuf, FRAME_BYTES * 2)
            recorder = AudioRecord(
                mapAudioSource(sourceName),
                SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_MONO,
                AudioFormat.ENCODING_PCM_16BIT,
                bufBytes,
            )
            if (recorder.state != AudioRecord.STATE_INITIALIZED) {
                Log.w(TAG, "AudioRecord failed to initialize for $sourceName, trying MIC")
                recorder.release()
                recorder = AudioRecord(
                    MediaRecorder.AudioSource.MIC,
                    SAMPLE_RATE,
                    AudioFormat.CHANNEL_IN_MONO,
                    AudioFormat.ENCODING_PCM_16BIT,
                    bufBytes,
                )
            }
            if (recorder.state != AudioRecord.STATE_INITIALIZED) {
                Log.e(TAG, "AudioRecord could not initialize")
                return
            }
            if (!isSessionActive(gen)) return
            activeRecorder = recorder

            opus = tryCreateOpusEncoder(bitrate)
            Log.i(TAG, "Mic started: gen=$gen source=$sourceName codec=${if (opus != null) "opus@${bitrate / 1000}k" else "pcm16-mono"}")
            recorder.startRecording()

            val pcm = ByteArray(FRAME_BYTES)
            var opusOutBuf = ByteArray(1024)
            val info = MediaCodec.BufferInfo()
            var ptsUs = 0L

            while (isSessionActive(gen)) {
                var filled = 0
                while (filled < FRAME_BYTES && isSessionActive(gen)) {
                    val n = recorder.read(pcm, filled, FRAME_BYTES - filled)
                    if (n <= 0) {
                        if (n < 0 && isSessionActive(gen)) Log.w(TAG, "AudioRecord read error=$n")
                        break
                    }
                    filled += n
                }
                if (!isSessionActive(gen) || filled < FRAME_BYTES) break

                val nowUs = System.nanoTime() / 1000L
                val enc = opus
                if (enc != null) {
                    try {
                        val inIdx = enc.dequeueInputBuffer(10_000)
                        if (inIdx >= 0) {
                            val inBuf = enc.getInputBuffer(inIdx)
                            inBuf?.clear()
                            inBuf?.put(pcm, 0, FRAME_BYTES)
                            enc.queueInputBuffer(inIdx, 0, FRAME_BYTES, ptsUs, 0)
                            ptsUs += 20_000L
                        }
                        var outIdx = enc.dequeueOutputBuffer(info, 5_000)
                        while (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                            outIdx = enc.dequeueOutputBuffer(info, 5_000)
                        }
                        while (outIdx >= 0) {
                            val outBuf = enc.getOutputBuffer(outIdx)
                            val isConfig = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                            if (!isConfig && outBuf != null && info.size > 0) {
                                outBuf.position(info.offset)
                                outBuf.limit(info.offset + info.size)
                                if (opusOutBuf.size < info.size) opusOutBuf = ByteArray(info.size)
                                outBuf.get(opusOutBuf, 0, info.size)
                                if (!isOpusHeaderBlob(opusOutBuf, info.size) && isSessionActive(gen)) {
                                    socket.sendMediaPacket(
                                        PhoneMediaSocket.KIND_AUDIO_OPUS,
                                        0,
                                        SAMPLE_RATE / 100,
                                        FRAME_SAMPLES,
                                        nowUs,
                                        opusOutBuf,
                                        0,
                                        info.size,
                                    )
                                }
                            }
                            enc.releaseOutputBuffer(outIdx, false)
                            outIdx = enc.dequeueOutputBuffer(info, 0)
                        }
                    } catch (e: Exception) {
                        Log.w(TAG, "Opus encode failed (${e.message}), falling back to PCM16 mono")
                        try { enc.stop() } catch (_: Exception) {}
                        try { enc.release() } catch (_: Exception) {}
                        opus = null
                        if (isSessionActive(gen)) {
                            socket.sendMediaPacket(PhoneMediaSocket.KIND_AUDIO_PCM, 0, SAMPLE_RATE / 100, FRAME_SAMPLES, nowUs, pcm, 0, FRAME_BYTES)
                        }
                    }
                } else if (isSessionActive(gen)) {
                    socket.sendMediaPacket(PhoneMediaSocket.KIND_AUDIO_PCM, 0, SAMPLE_RATE / 100, FRAME_SAMPLES, nowUs, pcm, 0, FRAME_BYTES)
                }
            }
        } catch (e: Exception) {
            if (isSessionActive(gen)) Log.w(TAG, "Mic loop ended: ${e.message}")
        } finally {
            if (activeRecorder === recorder) activeRecorder = null
            try { recorder?.stop() } catch (_: Exception) {}
            try { recorder?.release() } catch (_: Exception) {}
            try { opus?.stop() } catch (_: Exception) {}
            try { opus?.release() } catch (_: Exception) {}
            Log.i(TAG, "Mic stopped (gen=$gen, hardware released)")
        }
    }

    private fun tryCreateOpusEncoder(bitrate: Int): MediaCodec? {
        if (Build.VERSION.SDK_INT < 29) return null
        return try {
            val codec = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_AUDIO_OPUS)
            val fmt = MediaFormat.createAudioFormat(MediaFormat.MIMETYPE_AUDIO_OPUS, SAMPLE_RATE, 1).apply {
                setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
                setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, FRAME_BYTES * 2)
                if (Build.VERSION.SDK_INT >= 28) {
                    setInteger(MediaFormat.KEY_COMPLEXITY, 5)
                }
            }
            codec.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            codec.start()
            codec
        } catch (e: Exception) {
            Log.w(TAG, "Android MediaCodec Opus encoder unavailable (${e.message}); using PCM16 mono")
            null
        }
    }

    private fun isOpusHeaderBlob(pkt: ByteArray, len: Int): Boolean {
        if (len >= 8 && pkt[0] == 'O'.code.toByte() && pkt[1] == 'p'.code.toByte() &&
            pkt[2] == 'u'.code.toByte() && pkt[3] == 's'.code.toByte()) return true
        // Android MediaCodec sometimes wraps CSD as "AOPUSHDR" (8-byte magic)
        if (len >= 8 && pkt[0] == 'A'.code.toByte() && pkt[1] == 'O'.code.toByte() &&
            pkt[2] == 'P'.code.toByte() && pkt[3] == 'U'.code.toByte()) return true
        return false
    }
}
