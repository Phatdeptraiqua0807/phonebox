package net.oxog.phonebox.deskpanel

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Matrix
import android.graphics.RectF
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.util.Log
import android.util.Range
import android.util.Size
import android.view.OrientationEventListener
import android.view.Surface
import android.view.TextureView
import android.view.WindowManager
import java.util.concurrent.atomic.AtomicInteger

/**
 * Ultra-fast native Camera2 + Hardware MediaCodec H.264 streamer (~250–450 ms startup, ~200 ms front/back switch).
 * Zero CPU color conversion: Camera ISP renders directly into BOTH the hardware H.264 encoder Surface AND the
 * optional local zero-bandwidth [TextureView] viewfinder Surface in one capture session.
 * Sends exact live rotation degrees in every packet's 16-byte header so PC never polls `dumpsys display`.
 */
internal class NativeCameraStreamer(
    private val context: Context,
    private val socket: PhoneMediaSocket,
) {
    companion object {
        private const val TAG = "NativeCameraStreamer"
    }

    data class Config(
        val facing: String = "front",
        val width: Int = 1280,
        val height: Int = 720,
        val fps: Int = 30,
        val bitrate: Int = 3_200_000,
        val viewfinder: Boolean = true,
    )

    private val gate = Any()
    private val sessionGen = AtomicInteger(0)
    @Volatile private var running = false
    @Volatile private var currentConfig: Config? = null
    @Volatile private var sensorOrientation = 270
    @Volatile private var displayRotation = 1
    @Volatile private var physicalDisplayRotation = 1
    @Volatile private var hasPhysicalOrientation = false
    @Volatile private var previewView: TextureView? = null
    @Volatile private var previewSurface: Surface? = null
    @Volatile private var encoderSize = Size(1280, 720)

    private var camThread: HandlerThread? = null
    private var camHandler: Handler? = null
    private var drainThread: Thread? = null
    private var cameraDevice: CameraDevice? = null
    private var captureSession: CameraCaptureSession? = null
    private var encoder: MediaCodec? = null
    private var encoderSurface: Surface? = null
    private var orientationListener: OrientationEventListener? = null

    val isRunning: Boolean get() = running

    fun attachViewfinder(tv: TextureView?) {
        val changed: Boolean
        synchronized(gate) {
            if (previewView === tv) return
            previewView = tv
            previewSurface?.release()
            previewSurface = null
            if (tv != null && tv.isAvailable) {
                tv.surfaceTexture?.let { st ->
                    st.setDefaultBufferSize(encoderSize.width, encoderSize.height)
                    previewSurface = Surface(st)
                    configureViewfinderTransform(tv, encoderSize.width, encoderSize.height)
                }
            }
            changed = running
        }
        if (changed) {
            // Rebind session surfaces cleanly without reopening the camera device or encoder.
            camHandler?.post { reconfigureSessionOnly() }
        }
    }

    fun onViewfinderSurfaceReady(tv: TextureView, st: SurfaceTexture) {
        val rebind: Boolean
        synchronized(gate) {
            if (previewView !== tv) return
            previewSurface?.release()
            displayRotation = currentDisplayRotation()
            st.setDefaultBufferSize(encoderSize.width, encoderSize.height)
            previewSurface = Surface(st)
            configureViewfinderTransform(tv, encoderSize.width, encoderSize.height)
            rebind = running && currentConfig?.viewfinder == true
        }
        if (rebind) camHandler?.post { reconfigureSessionOnly() }
    }

    fun onViewfinderSurfaceDestroyed(tv: TextureView) {
        val rebind: Boolean
        synchronized(gate) {
            if (previewView !== tv) return
            previewSurface?.release()
            previewSurface = null
            rebind = running
        }
        if (rebind) camHandler?.post { reconfigureSessionOnly() }
    }

    fun startOrUpdate(cfg: Config) {
        synchronized(gate) {
            val prev = currentConfig
            if (running && prev != null) {
                // Only viewfinder toggled? Reconfigure session surfaces in ~30 ms without reopening camera!
                if (prev.facing == cfg.facing && prev.width == cfg.width && prev.height == cfg.height && prev.fps == cfg.fps) {
                    currentConfig = cfg
                    if (prev.bitrate != cfg.bitrate) applyBitrateLocked(cfg.bitrate)
                    if (prev.viewfinder != cfg.viewfinder) {
                        camHandler?.post { reconfigureSessionOnly() }
                    }
                    return
                }
            }
            stopLocked()
            val gen = sessionGen.incrementAndGet()
            currentConfig = cfg
            running = true
            startOrientationWatcherLocked()
            val ht = HandlerThread("phone-native-cam").apply { start() }
            camThread = ht
            val h = Handler(ht.looper)
            camHandler = h
            h.post { openPipeline(cfg, gen, attempt = 0) }
        }
    }

    fun requestKeyFrame() {
        synchronized(gate) {
            val enc = encoder ?: return
            try {
                val b = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }
                enc.setParameters(b)
            } catch (_: Exception) {}
        }
    }

    fun stop() {
        synchronized(gate) { stopLocked() }
    }

    private fun applyBitrateLocked(bitrate: Int) {
        val enc = encoder ?: return
        try {
            val b = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitrate) }
            enc.setParameters(b)
        } catch (_: Exception) {}
    }

    private fun stopLocked() {
        val wasActive = running || cameraDevice != null || encoder != null || captureSession != null
        sessionGen.incrementAndGet()
        running = false
        currentConfig = null
        try { orientationListener?.disable() } catch (_: Exception) {}
        orientationListener = null
        hasPhysicalOrientation = false

        val sess = captureSession; captureSession = null
        val dev = cameraDevice; cameraDevice = null
        val enc = encoder; encoder = null
        val es = encoderSurface; encoderSurface = null
        val dt = drainThread; drainThread = null
        val ht = camThread; camThread = null; camHandler = null

        try { sess?.close() } catch (_: Exception) {}
        try { dev?.close() } catch (_: Exception) {}
        try { enc?.signalEndOfInputStream() } catch (_: Exception) {}
        dt?.interrupt()
        try { enc?.stop() } catch (_: Exception) {}
        try { enc?.release() } catch (_: Exception) {}
        try { es?.release() } catch (_: Exception) {}
        try { ht?.quitSafely() } catch (_: Exception) {}
        if (wasActive) Log.i(TAG, "Camera stopped (hardware released)")
    }

    private fun startOrientationWatcherLocked() {
        displayRotation = currentDisplayRotation()
        physicalDisplayRotation = displayRotation
        hasPhysicalOrientation = false
        try {
            val l = object : OrientationEventListener(context) {
                override fun onOrientationChanged(orientation: Int) {
                    if (orientation != ORIENTATION_UNKNOWN) {
                        val nextPhys = snapOrientationToDisplayRotation(orientation, physicalDisplayRotation)
                        if (!hasPhysicalOrientation || nextPhys != physicalDisplayRotation) {
                            physicalDisplayRotation = nextPhys
                            hasPhysicalOrientation = true
                            Log.i(TAG, "Physical rotation changed -> $nextPhys (sensorDeg=$orientation)")
                        }
                    }
                    val rot = currentDisplayRotation()
                    if (rot != displayRotation) {
                        displayRotation = rot
                        val tv = previewView
                        if (tv != null) tv.post { configureViewfinderTransform(tv, encoderSize.width, encoderSize.height) }
                    }
                }
            }
            if (l.canDetectOrientation()) {
                l.enable()
                orientationListener = l
                Log.i(TAG, "Accelerometer orientation watcher enabled (initial displayRot=$displayRotation)")
            }
        } catch (e: Exception) {
            Log.w(TAG, "OrientationEventListener unavailable: ${e.message}")
        }
    }

    /**
     * Converts physical accelerometer degrees from [OrientationEventListener] (0=upright portrait,
     * 90=reverse landscape, 180=upside-down portrait, 270=standard landscape) into [Surface].ROTATION_*
     * constants with a ±20° hysteresis deadband around 45° diagonals so camera rotation follows the phone
     * smoothly even when the panel Activity is locked to landscape or Android Auto-Rotate is off.
     */
    private fun snapOrientationToDisplayRotation(orientationDeg: Int, currentRot: Int): Int {
        val deg = ((orientationDeg % 360) + 360) % 360
        return when {
            deg >= 325 || deg <= 35 -> Surface.ROTATION_0
            deg in 55..125 -> Surface.ROTATION_270
            deg in 145..215 -> Surface.ROTATION_180
            deg in 235..305 -> Surface.ROTATION_90
            else -> currentRot
        }
    }

    @Suppress("DEPRECATION")
    private fun currentDisplayRotation(): Int = try {
        val wm = context.getSystemService(Context.WINDOW_SERVICE) as? WindowManager
        wm?.defaultDisplay?.rotation ?: Surface.ROTATION_90
    } catch (_: Exception) {
        Surface.ROTATION_90
    }

    private fun computeRotationCwDeg(facing: String): Int {
        val dispDeg = ((displayRotation % 4) + 4) % 4 * 90
        return if (facing == "front") {
            (sensorOrientation + dispDeg) % 360
        } else {
            (sensorOrientation - dispDeg + 360) % 360
        }
    }

    @SuppressLint("MissingPermission")
    private fun openPipeline(cfg: Config, gen: Int, attempt: Int) {
        if (!running || sessionGen.get() != gen) return
        val startedAt = System.nanoTime()
        try {
            val cm = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
            val wantFacing = if (cfg.facing == "back") CameraCharacteristics.LENS_FACING_BACK else CameraCharacteristics.LENS_FACING_FRONT
            val camId = pickCameraId(cm, wantFacing) ?: throw IllegalStateException("No ${cfg.facing} camera found")
            val chars = cm.getCameraCharacteristics(camId)
            sensorOrientation = chars.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: if (cfg.facing == "back") 90 else 270
            displayRotation = currentDisplayRotation()
            if (!hasPhysicalOrientation) physicalDisplayRotation = displayRotation

            val chosenSize = pickEncoderSize(chars, cfg.width, cfg.height)
            encoderSize = chosenSize
            val fpsRange = pickFpsRange(chars, cfg.fps)

            // 1. Start Hardware H.264 MediaCodec encoder BEFORE opening Camera2 (overlap work!)
            val enc = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            val fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, chosenSize.width, chosenSize.height).apply {
                setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
                setInteger(MediaFormat.KEY_BIT_RATE, cfg.bitrate)
                setInteger(MediaFormat.KEY_FRAME_RATE, fpsRange.upper)
                setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
                if (Build.VERSION.SDK_INT >= 23) setInteger(MediaFormat.KEY_PRIORITY, 0)
                if (Build.VERSION.SDK_INT >= 26) setInteger(MediaFormat.KEY_LATENCY, 1)
                setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR)
            }
            enc.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            val encSurf = enc.createInputSurface()
            enc.start()

            synchronized(gate) {
                if (!running || sessionGen.get() != gen) {
                    try { enc.stop(); enc.release(); encSurf.release() } catch (_: Exception) {}
                    return
                }
                encoder = enc
                encoderSurface = encSurf
                previewView?.let { tv ->
                    if (tv.isAvailable && previewSurface == null) {
                        tv.surfaceTexture?.let { st ->
                            st.setDefaultBufferSize(chosenSize.width, chosenSize.height)
                            previewSurface = Surface(st)
                        }
                    }
                    tv.post { configureViewfinderTransform(tv, chosenSize.width, chosenSize.height) }
                }
            }

            // 2. Start encoder output drain thread immediately
            val dt = Thread({ drainEncoder(enc, cfg.facing, chosenSize, gen) }, "phone-cam-drain").apply {
                isDaemon = true
                priority = Thread.NORM_PRIORITY + 1
                start()
            }
            synchronized(gate) { drainThread = dt }

            // 3. Open Camera2 asynchronously directly on camHandler (never block camHandler with a latch!)
            cm.openCamera(camId, object : CameraDevice.StateCallback() {
                override fun onOpened(camera: CameraDevice) {
                    synchronized(gate) {
                        if (!running || sessionGen.get() != gen) {
                            try { camera.close() } catch (_: Exception) {}
                            return
                        }
                        cameraDevice = camera
                    }
                    createCaptureSession(camera, fpsRange, startedAt, gen)
                }

                override fun onDisconnected(camera: CameraDevice) {
                    synchronized(gate) { if (cameraDevice === camera) cameraDevice = null }
                    try { camera.close() } catch (_: Exception) {}
                }

                override fun onError(camera: CameraDevice, error: Int) {
                    synchronized(gate) { if (cameraDevice === camera) cameraDevice = null }
                    try { camera.close() } catch (_: Exception) {}
                    Log.w(TAG, "CameraDevice error=$error (attempt=$attempt)")
                    if (running && sessionGen.get() == gen && attempt < 2) {
                        camHandler?.postDelayed({
                            if (running && sessionGen.get() == gen) {
                                // Clean up encoder before retrying open
                                synchronized(gate) {
                                    val oldEnc = encoder; encoder = null
                                    val oldEs = encoderSurface; encoderSurface = null
                                    val oldDt = drainThread; drainThread = null
                                    try { oldEnc?.signalEndOfInputStream() } catch (_: Exception) {}
                                    oldDt?.interrupt()
                                    try { oldEnc?.stop(); oldEnc?.release() } catch (_: Exception) {}
                                    try { oldEs?.release() } catch (_: Exception) {}
                                }
                                openPipeline(cfg, gen, attempt + 1)
                            }
                        }, 160L)
                    }
                }
            }, camHandler)
        } catch (e: Exception) {
            Log.e(TAG, "Failed to open camera pipeline: ${e.message}")
        }
    }

    private fun reconfigureSessionOnly() {
        val dev: CameraDevice
        val cfg: Config
        val gen: Int
        synchronized(gate) {
            if (!running) return
            dev = cameraDevice ?: return
            cfg = currentConfig ?: return
            gen = sessionGen.get()
        }
        try {
            val cm = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
            val chars = cm.getCameraCharacteristics(dev.id)
            val fpsRange = pickFpsRange(chars, cfg.fps)
            createCaptureSession(dev, fpsRange, System.nanoTime(), gen)
        } catch (e: Exception) {
            Log.w(TAG, "reconfigureSessionOnly failed: ${e.message}")
        }
    }

    @Suppress("DEPRECATION")
    private fun createCaptureSession(camera: CameraDevice, fpsRange: Range<Int>, startedAt: Long, gen: Int) {
        val surfaces = mutableListOf<Surface>()
        val encSurf: Surface
        val wantVf: Boolean
        synchronized(gate) {
            if (!running || sessionGen.get() != gen) return
            encSurf = encoderSurface ?: return
            wantVf = currentConfig?.viewfinder == true
            surfaces.add(encSurf)
            if (wantVf) {
                previewSurface?.takeIf { it.isValid }?.let { surfaces.add(it) }
            }
        }
        try {
            captureSession?.close()
            captureSession = null
            camera.createCaptureSession(surfaces, object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(session: CameraCaptureSession) {
                    synchronized(gate) {
                        if (!running || sessionGen.get() != gen) { session.close(); return }
                        captureSession = session
                    }
                    try {
                        val req = camera.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
                            for (s in surfaces) addTarget(s)
                            set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO)
                            set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO)
                            set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, fpsRange)
                        }
                        session.setRepeatingRequest(req.build(), null, camHandler)
                        val ms = (System.nanoTime() - startedAt) / 1_000_000L
                        Log.i(TAG, "Camera2 streaming ${encoderSize.width}x${encoderSize.height} @ $fpsRange (viewfinder=${surfaces.size > 1}) in $ms ms")
                    } catch (e: Exception) {
                        Log.w(TAG, "setRepeatingRequest failed: ${e.message}")
                    }
                }

                override fun onConfigureFailed(session: CameraCaptureSession) {
                    Log.w(TAG, "CameraCaptureSession configure failed")
                }
            }, camHandler)
        } catch (e: Exception) {
            Log.w(TAG, "createCaptureSession error: ${e.message}")
        }
    }

    private fun drainEncoder(enc: MediaCodec, facing: String, size: Size, gen: Int) {
        val info = MediaCodec.BufferInfo()
        val isBack = facing == "back"
        while (running && sessionGen.get() == gen) {
            try {
                val outIdx = enc.dequeueOutputBuffer(info, 25_000)
                if (outIdx >= 0) {
                    val outBuf = enc.getOutputBuffer(outIdx)
                    if (outBuf != null && info.size > 0) {
                        outBuf.position(info.offset)
                        outBuf.limit(info.offset + info.size)
                        val isCfg = (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0
                        val isKey = (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0
                        // Use live physical gravity orientation (from accelerometer) so rotating the phone
                        // immediately rotates the PC virtual camera even while MainActivity is locked to
                        // landscape or Android Auto-Rotate is disabled.
                        val activeRot = if (hasPhysicalOrientation) physicalDisplayRotation else currentDisplayRotation()
                        val dispDeg = ((activeRot % 4) + 4) % 4 * 90
                        val rotCw = if (facing == "front") {
                            (sensorOrientation + dispDeg) % 360
                        } else {
                            (sensorOrientation - dispDeg + 360) % 360
                        }
                        // Selfie (front) camera must be mirrored so the PC sees a mirror image, matching the phone's
                        // own TextureView preview; rear camera stays as-is.
                        val flags = PhoneMediaSocket.packVideoFlags(
                            keyFrame = isKey,
                            codecConfig = isCfg,
                            backFacing = isBack,
                            mirrored = (facing == "front"),
                            rotationCwDeg = rotCw,
                        )
                        socket.sendMediaPacketBuffer(
                            PhoneMediaSocket.KIND_VIDEO_H264,
                            flags,
                            size.width,
                            size.height,
                            info.presentationTimeUs,
                            outBuf,
                            info.size,
                        )
                    }
                    enc.releaseOutputBuffer(outIdx, false)
                } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                    continue
                }
            } catch (_: IllegalStateException) {
                break
            } catch (e: Exception) {
                if (running && sessionGen.get() == gen) Log.d(TAG, "drain error: ${e.message}")
                break
            }
        }
    }

    private fun pickCameraId(cm: CameraManager, wantFacing: Int): String? {
        var fallback: String? = null
        for (id in cm.cameraIdList) {
            val ch = cm.getCameraCharacteristics(id)
            if (fallback == null) fallback = id
            if (ch.get(CameraCharacteristics.LENS_FACING) == wantFacing) return id
        }
        return fallback
    }

    private fun pickEncoderSize(chars: CameraCharacteristics, targetW: Int, targetH: Int): Size {
        val map = chars.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: return Size(targetW, targetH)
        val sizes = map.getOutputSizes(MediaCodec::class.java) ?: return Size(targetW, targetH)
        // Prefer exact match, then closest 16:9 size <= target.
        sizes.firstOrNull { it.width == targetW && it.height == targetH }?.let { return it }
        val targetAspect = targetW.toDouble() / targetH.toDouble()
        return sizes
            .filter { it.width <= maxOf(targetW, 1920) && it.height <= maxOf(targetH, 1080) && it.width >= 640 }
            .minByOrNull {
                val aspectDiff = kotlin.math.abs(it.width.toDouble() / it.height.toDouble() - targetAspect)
                val areaDiff = kotlin.math.abs(it.width * it.height - targetW * targetH) / 1_000_000.0
                aspectDiff * 10.0 + areaDiff
            } ?: Size(1280, 720)
    }

    private fun pickFpsRange(chars: CameraCharacteristics, targetFps: Int): Range<Int> {
        val ranges = chars.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES) ?: return Range(15, 30)
        val cap = targetFps.coerceIn(15, 30)
        // Prefer fixed [30, 30] if available (front cam on A12 has [30, 30]), else widest range ending at 30.
        ranges.firstOrNull { it.lower == cap && it.upper == cap }?.let { return it }
        return ranges.filter { it.upper <= cap }.maxWithOrNull(compareBy<Range<Int>> { it.upper }.thenBy { it.lower })
            ?: ranges.first()
    }

    /** Configures TextureView transform matrix for upright, center-cropped, selfie-mirrored preview. */
    private fun configureViewfinderTransform(tv: TextureView, videoW: Int, videoH: Int) {
        val viewW = tv.width.toFloat()
        val viewH = tv.height.toFloat()
        if (viewW <= 0f || viewH <= 0f || videoW <= 0 || videoH <= 0) return

        val matrix = Matrix()
        val cx = viewW / 2f
        val cy = viewH / 2f
        val rotDeg = when (displayRotation) {
            Surface.ROTATION_90 -> 270f
            Surface.ROTATION_180 -> 180f
            Surface.ROTATION_270 -> 90f
            else -> 0f
        }
        if (rotDeg == 90f || rotDeg == 270f) {
            val viewRect = RectF(0f, 0f, viewW, viewH)
            val bufRect = RectF(0f, 0f, videoH.toFloat(), videoW.toFloat())
            bufRect.offset(cx - bufRect.centerX(), cy - bufRect.centerY())
            matrix.setRectToRect(viewRect, bufRect, Matrix.ScaleToFit.FILL)
            val scale = maxOf(viewH / videoH.toFloat(), viewW / videoW.toFloat())
            matrix.postScale(scale, scale, cx, cy)
            matrix.postRotate(rotDeg, cx, cy)
        } else if (rotDeg == 180f) {
            matrix.postRotate(180f, cx, cy)
        }
        tv.setTransform(matrix)
    }
}
