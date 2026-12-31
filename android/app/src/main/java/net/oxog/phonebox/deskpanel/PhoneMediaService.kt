package net.oxog.phonebox.deskpanel

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.graphics.SurfaceTexture
import android.net.wifi.WifiManager
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import android.util.Log
import android.view.TextureView
import org.json.JSONObject

/**
 * Process-wide controller coordinating native Camera2 + AudioRecord/Opus streaming with [PhoneMediaService]
 * and [MainActivity]'s zero-bandwidth [TextureView] viewfinder.
 */
object PhoneMediaController {
    private const val TAG = "PhoneMediaController"

    data class Demand(
        val cam: Boolean = false,
        val mic: Boolean = false,
        val facing: String = "front",
        val width: Int = 1280,
        val height: Int = 720,
        val fps: Int = 30,
        val bitrate: Int = 3_200_000,
        val micSource: String = "mic-camcorder",
        val micBitrate: Int = 64_000,
        val viewfinder: Boolean = true,
        val mirror: Boolean = true,
        val quality: String = "auto",
        val requestKeyFrame: Boolean = false,
        val seq: Long = 0,
    )

    data class LiveStats(
        val decodeMs: Double = 0.0,
        val fps: Int = 0,
        val route: String = "none",
        val lane: String = "ws",
        val quality: String = "auto",
        val mirror: Boolean = true,
        val facing: String = "front",
    )

    private val gate = Any()
    @Volatile var lastDemand: Demand = Demand()
        private set
    @Volatile var lastStats: LiveStats = LiveStats()
        private set
    @Volatile private var service: PhoneMediaService? = null
    @Volatile private var appContext: Context? = null
    @Volatile private var sharedLink: AgentLink? = null
    @Volatile private var pendingViewfinder: TextureView? = null
    @Volatile var permissionRequester: ((Array<String>) -> Unit)? = null
    @Volatile var onStateChanged: ((cam: Boolean, mic: Boolean, viewfinder: Boolean, facing: String, route: String) -> Unit)? = null
    @Volatile var onStatsChanged: ((LiveStats) -> Unit)? = null
    @Volatile private var lastPermAskAt = 0L

    fun bindApp(context: Context, link: AgentLink) {
        appContext = context.applicationContext
        sharedLink = link
    }

    internal fun attachService(svc: PhoneMediaService) {
        synchronized(gate) {
            service = svc
            pendingViewfinder?.let { svc.attachViewfinder(it) }
            svc.applyDemand(lastDemand)
        }
    }

    internal fun detachService(svc: PhoneMediaService) {
        synchronized(gate) {
            if (service === svc) service = null
        }
    }

    fun attachViewfinder(tv: TextureView?) {
        synchronized(gate) {
            pendingViewfinder = tv
            service?.attachViewfinder(tv)
        }
    }

    fun onViewfinderReady(tv: TextureView, st: SurfaceTexture) {
        service?.onViewfinderReady(tv, st)
    }

    fun onViewfinderDestroyed(tv: TextureView) {
        service?.onViewfinderDestroyed(tv)
    }

    fun notifyUsbConnected() {
        service?.preferUsbReconnect()
    }

    fun setLocalMirror(enabled: Boolean) {
        val next: LiveStats
        synchronized(gate) {
            lastDemand = lastDemand.copy(mirror = enabled)
            next = lastStats.copy(mirror = enabled)
            lastStats = next
        }
        service?.setMirror(enabled)
        onStatsChanged?.invoke(next)
    }

    internal fun onRouteUpdated(route: String, lane: String) {
        val next = lastStats.copy(route = route, lane = lane)
        lastStats = next
        onStatsChanged?.invoke(next)
    }

    internal fun onStatsObject(obj: JSONObject) {
        val prev = lastStats
        val next = prev.copy(
            decodeMs = obj.optDouble("decodeMs", prev.decodeMs),
            fps = obj.optInt("fps", prev.fps),
            route = obj.optString("route", prev.route).ifEmpty { prev.route },
            lane = obj.optString("lane", prev.lane).ifEmpty { prev.lane },
            quality = obj.optString("quality", prev.quality).ifEmpty { prev.quality },
            mirror = obj.optBoolean("mirror", prev.mirror),
            facing = lastDemand.facing,
        )
        lastStats = next
        onStatsChanged?.invoke(next)
    }

    fun onDemandJson(jsonText: String) {
        try {
            onDemandObject(JSONObject(jsonText))
        } catch (e: Exception) {
            Log.d(TAG, "bad media-demand json: ${e.message}")
        }
    }

    fun onDemandObject(obj: JSONObject) {
        val d = Demand(
            cam = obj.optBoolean("cam", false),
            mic = obj.optBoolean("mic", false),
            facing = if (obj.optString("facing") == "back") "back" else "front",
            width = obj.optInt("width", 1280).coerceIn(320, 1920),
            height = obj.optInt("height", 720).coerceIn(240, 1080),
            fps = obj.optInt("fps", 30).coerceIn(15, 30),
            bitrate = obj.optInt("bitrate", 3_200_000).coerceIn(500_000, 12_000_000),
            micSource = obj.optString("micSource", "mic-camcorder"),
            micBitrate = obj.optInt("micBitrate", 64_000).coerceIn(24_000, 128_000),
            viewfinder = obj.optBoolean("viewfinder", true),
            mirror = obj.optBoolean("mirror", true),
            quality = obj.optString("quality", lastDemand.quality).ifEmpty { "auto" },
            requestKeyFrame = obj.optBoolean("requestKeyFrame", false),
            seq = obj.optLong("seq", 0L),
        )
        val nextStats = lastStats.copy(
            facing = d.facing,
            mirror = d.mirror,
            quality = d.quality,
        )
        lastStats = nextStats
        onStatsChanged?.invoke(nextStats)
        applyDemand(d)
    }

    fun applyDemand(d: Demand) {
        val ctx = appContext ?: return
        synchronized(gate) {
            // Ignore out-of-order stale SSE demands that arrive after a newer WebSocket demand.
            val prevSeq = lastDemand.seq
            if (d.seq > 0 && prevSeq > 0 && d.seq < prevSeq && (prevSeq - d.seq) < 1000L) return
            lastDemand = d
        }
        val active = d.cam || d.mic
        if (!active) {
            service?.applyDemand(d)
            onStateChanged?.invoke(false, false, false, d.facing, "none")
            return
        }

        // Check runtime permissions before starting ForegroundService (Android 12+ requires granted permissions for camera/mic FGS).
        val missing = mutableListOf<String>()
        if (d.cam && !hasPermission(ctx, Manifest.permission.CAMERA)) missing.add(Manifest.permission.CAMERA)
        if (d.mic && !hasPermission(ctx, Manifest.permission.RECORD_AUDIO)) missing.add(Manifest.permission.RECORD_AUDIO)
        if (missing.isNotEmpty()) {
            val now = System.currentTimeMillis()
            if (now - lastPermAskAt > 4000L) {
                lastPermAskAt = now
                permissionRequester?.invoke(missing.toTypedArray())
            }
            // Still proceed with whichever modality ALREADY has permission!
            val usable = d.copy(
                cam = d.cam && hasPermission(ctx, Manifest.permission.CAMERA),
                mic = d.mic && hasPermission(ctx, Manifest.permission.RECORD_AUDIO),
            )
            if (!usable.cam && !usable.mic) return
            dispatchToService(ctx, usable)
            return
        }

        dispatchToService(ctx, d)
    }

    fun onPermissionsGranted() {
        applyDemand(lastDemand)
    }

    internal fun linkForService(ctx: Context): AgentLink = sharedLink ?: AgentLink(ctx.applicationContext).also { sharedLink = it }

    private fun dispatchToService(ctx: Context, d: Demand) {
        val svc = service
        if (svc != null) {
            svc.applyDemand(d)
            return
        }
        try {
            val intent = Intent(ctx, PhoneMediaService::class.java)
            if (Build.VERSION.SDK_INT >= 26) ctx.startForegroundService(intent) else ctx.startService(intent)
        } catch (e: Exception) {
            Log.w(TAG, "could not start PhoneMediaService: ${e.message}")
        }
    }

    private fun hasPermission(ctx: Context, perm: String): Boolean =
        Build.VERSION.SDK_INT < 23 || ctx.checkSelfPermission(perm) == PackageManager.PERMISSION_GRANTED
}

/**
 * Foreground Service keeping native Camera2 + AudioRecord/Opus alive even when the phone screen turns off or the
 * user switches apps. Automatically stops itself and releases all hardware + locks when PC stops demanding media.
 */
class PhoneMediaService : Service() {
    companion object {
        private const val TAG = "PhoneMediaService"
        private const val CHANNEL_ID = "phonebox_media_live"
        private const val NOTIF_ID = 4207
    }

    private lateinit var transportMonitor: MediaTransportMonitor
    private lateinit var socket: PhoneMediaSocket
    private lateinit var camStreamer: NativeCameraStreamer
    private lateinit var micStreamer: NativeMicStreamer
    private var wifiLock: WifiManager.WifiLock? = null
    private var wakeLock: PowerManager.WakeLock? = null
    private var inForeground = false

    override fun onCreate() {
        super.onCreate()
        val link = PhoneMediaController.linkForService(this)
        transportMonitor = MediaTransportMonitor(
            context = applicationContext,
            onUsbChanged = { attached ->
                if (attached) socket.requestUsbUpgrade(immediate = false)
                else socket.onUsbDetached()
            },
            onNetworkAvailable = {
                socket.onNetworkAvailable()
            },
        )
        transportMonitor.start()
        socket = PhoneMediaSocket(
            context = applicationContext,
            link = link,
            onDemand = { obj -> PhoneMediaController.onDemandObject(obj) },
            onRouteChanged = { route ->
                val d = PhoneMediaController.lastDemand
                PhoneMediaController.onRouteUpdated(route, socket.activeLane)
                PhoneMediaController.onStateChanged?.invoke(d.cam, d.mic, d.viewfinder, d.facing, route)
                if (d.cam && camStreamer.isRunning) camStreamer.requestKeyFrame()
            },
            onDisconnected = {
                val d = PhoneMediaController.lastDemand
                PhoneMediaController.onRouteUpdated("none", "ws")
                PhoneMediaController.onStateChanged?.invoke(d.cam, d.mic, d.viewfinder, d.facing, "none")
            },
            onStats = { obj -> PhoneMediaController.onStatsObject(obj) },
            isPhysicalUsb = { transportMonitor.isUsbAttached },
        )
        camStreamer = NativeCameraStreamer(applicationContext, socket)
        micStreamer = NativeMicStreamer(socket)
        PhoneMediaController.attachService(this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        applyDemand(PhoneMediaController.lastDemand)
        return START_NOT_STICKY
    }

    override fun onBind(intent: Intent?): IBinder? = null

    internal fun attachViewfinder(tv: TextureView?) = camStreamer.attachViewfinder(tv)
    internal fun onViewfinderReady(tv: TextureView, st: SurfaceTexture) = camStreamer.onViewfinderSurfaceReady(tv, st)
    internal fun onViewfinderDestroyed(tv: TextureView) = camStreamer.onViewfinderSurfaceDestroyed(tv)
    internal fun setMirror(enabled: Boolean) = camStreamer.setMirror(enabled)
    internal fun preferUsbReconnect() = socket.preferUsbReconnect()

    internal fun applyDemand(d: PhoneMediaController.Demand) {
        val wantCam = d.cam && hasPerm(Manifest.permission.CAMERA)
        val wantMic = d.mic && hasPerm(Manifest.permission.RECORD_AUDIO)

        if (!wantCam && !wantMic) {
            camStreamer.stop()
            micStreamer.stop()
            socket.stop()
            releaseLocks()
            if (inForeground) {
                if (Build.VERSION.SDK_INT >= 24) stopForeground(STOP_FOREGROUND_REMOVE) else @Suppress("DEPRECATION") stopForeground(true)
                inForeground = false
            }
            PhoneMediaController.onStateChanged?.invoke(false, false, false, d.facing, "none")
            stopSelf()
            return
        }

        promoteForeground(wantCam, wantMic)
        acquireLocks()
        socket.start()

        if (wantCam) {
            camStreamer.startOrUpdate(
                NativeCameraStreamer.Config(
                    facing = d.facing,
                    width = d.width,
                    height = d.height,
                    fps = d.fps,
                    bitrate = d.bitrate,
                    viewfinder = d.viewfinder,
                    mirror = d.mirror,
                ),
            )
            if (d.requestKeyFrame) camStreamer.requestKeyFrame()
        } else {
            camStreamer.stop()
        }

        if (wantMic) {
            micStreamer.start(d.micSource, d.micBitrate)
        } else {
            micStreamer.stop()
        }

        PhoneMediaController.onStateChanged?.invoke(wantCam, wantMic, d.viewfinder, d.facing, socket.route)
    }

    private fun promoteForeground(cam: Boolean, mic: Boolean) {
        val nm = getSystemService(NOTIFICATION_SERVICE) as? NotificationManager
        if (Build.VERSION.SDK_INT >= 26 && nm != null) {
            val ch = NotificationChannel(CHANNEL_ID, "PhoneBox Camera & Mic", NotificationManager.IMPORTANCE_LOW).apply {
                setSound(null, null)
                enableVibration(false)
            }
            nm.createNotificationChannel(ch)
        }
        val title = when {
            cam && mic -> "PhoneBox Camera & Mic đang truyền"
            cam -> "PhoneBox Camera đang truyền"
            else -> "PhoneBox Mic đang truyền"
        }
        val builder = if (Build.VERSION.SDK_INT >= 26) Notification.Builder(this, CHANNEL_ID) else @Suppress("DEPRECATION") Notification.Builder(this)
        val notif = builder
            .setContentTitle(title)
            .setContentText("Tự tắt ngay khi máy tính ngừng sử dụng")
            .setSmallIcon(R.drawable.ic_tile)
            .setOngoing(true)
            .build()

        if (Build.VERSION.SDK_INT >= 30) {
            var fgsType = 0
            if (cam) fgsType = fgsType or ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
            if (mic) fgsType = fgsType or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
            startForeground(NOTIF_ID, notif, fgsType)
        } else {
            startForeground(NOTIF_ID, notif)
        }
        inForeground = true
    }

    private fun acquireLocks() {
        try {
            if (wifiLock == null) {
                val wm = applicationContext.getSystemService(WIFI_SERVICE) as? WifiManager
                @Suppress("DEPRECATION")
                val mode = if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
                wifiLock = wm?.createWifiLock(mode, "PhoneBox:media")?.apply { setReferenceCounted(false) }
            }
            wifiLock?.takeIf { !it.isHeld }?.acquire()
        } catch (_: Exception) {}
        try {
            if (wakeLock == null) {
                val pm = applicationContext.getSystemService(POWER_SERVICE) as? PowerManager
                wakeLock = pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PhoneBox:media")?.apply { setReferenceCounted(false) }
            }
            wakeLock?.takeIf { !it.isHeld }?.acquire(4 * 60 * 60 * 1000L)
        } catch (_: Exception) {}
    }

    private fun releaseLocks() {
        try { wifiLock?.takeIf { it.isHeld }?.release() } catch (_: Exception) {}
        try { wakeLock?.takeIf { it.isHeld }?.release() } catch (_: Exception) {}
    }

    private fun hasPerm(p: String): Boolean =
        Build.VERSION.SDK_INT < 23 || checkSelfPermission(p) == PackageManager.PERMISSION_GRANTED

    override fun onDestroy() {
        PhoneMediaController.detachService(this)
        transportMonitor.stop()
        camStreamer.stop()
        micStreamer.stop()
        socket.stop()
        releaseLocks()
        Log.i(TAG, "PhoneMediaService destroyed")
        super.onDestroy()
    }
}
