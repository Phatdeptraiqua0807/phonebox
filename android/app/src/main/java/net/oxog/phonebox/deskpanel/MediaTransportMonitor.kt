package net.oxog.phonebox.deskpanel

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.util.Log

/**
 * Single source of truth for physical USB cable attachment and Wi-Fi network availability
 * used by [PhoneMediaService] and [PhoneMediaSocket] for deterministic Wire <-> Wireless handoff.
 */
internal class MediaTransportMonitor(
    private val context: Context,
    private val onUsbChanged: (attached: Boolean) -> Unit,
    private val onNetworkAvailable: () -> Unit,
) {
    companion object {
        private const val TAG = "MediaTransportMonitor"
        private const val ACTION_USB_STATE = "android.hardware.usb.action.USB_STATE"
    }

    private val lock = Any()
    private var started = false
    private var usbReceiver: BroadcastReceiver? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null

    @Volatile var isUsbAttached: Boolean = false
        private set

    fun start() {
        synchronized(lock) {
            if (started) return
            started = true
            isUsbAttached = readStickyUsbState()

            val receiver = object : BroadcastReceiver() {
                override fun onReceive(ctx: Context?, intent: Intent?) {
                    if (intent?.action != ACTION_USB_STATE) return
                    val now = intent.getBooleanExtra("configured", false) ||
                        intent.getBooleanExtra("connected", false)
                    val prev = isUsbAttached
                    if (now == prev) return
                    isUsbAttached = now
                    Log.i(TAG, "physical USB state changed: $prev -> $now")
                    try { onUsbChanged(now) } catch (_: Exception) {}
                }
            }
            usbReceiver = receiver
            try {
                val filter = IntentFilter(ACTION_USB_STATE)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
                } else {
                    context.registerReceiver(receiver, filter)
                }
            } catch (e: Exception) {
                Log.w(TAG, "failed to register USB_STATE receiver: ${e.message}")
            }

            try {
                val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
                if (cm != null) {
                    val req = NetworkRequest.Builder()
                        .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                        .build()
                    val cb = object : ConnectivityManager.NetworkCallback() {
                        override fun onAvailable(network: Network) {
                            try { onNetworkAvailable() } catch (_: Exception) {}
                        }
                    }
                    networkCallback = cb
                    cm.registerNetworkCallback(req, cb)
                }
            } catch (e: Exception) {
                Log.d(TAG, "network callback unavailable: ${e.message}")
            }
        }
    }

    fun stop() {
        synchronized(lock) {
            if (!started) return
            started = false
            usbReceiver?.let {
                try { context.unregisterReceiver(it) } catch (_: Exception) {}
            }
            usbReceiver = null
            networkCallback?.let { cb ->
                try {
                    val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
                    cm?.unregisterNetworkCallback(cb)
                } catch (_: Exception) {}
            }
            networkCallback = null
        }
    }

    fun refreshUsbState(): Boolean {
        val current = readStickyUsbState()
        isUsbAttached = current
        return current
    }

    private fun readStickyUsbState(): Boolean = try {
        val u = context.registerReceiver(null, IntentFilter(ACTION_USB_STATE))
        u != null && (u.getBooleanExtra("configured", false) || u.getBooleanExtra("connected", false))
    } catch (_: Exception) {
        false
    }
}
