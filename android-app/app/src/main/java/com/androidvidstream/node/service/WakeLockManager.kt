package com.androidvidstream.node.service

import android.content.Context
import android.net.wifi.WifiManager
import android.os.PowerManager

/**
 * Manages PARTIAL_WAKE_LOCK and low-latency WifiLock for uninterrupted screen-off streaming,
 * with idempotent acquire and deterministic release.
 */
class WakeLockManager(context: Context) {
    private val powerManager = context.applicationContext.getSystemService(Context.POWER_SERVICE) as PowerManager
    private val wifiManager = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val lock = Any()

    private var cpuWakeLock: PowerManager.WakeLock? = null
    private var wifiLock: WifiManager.WifiLock? = null

    fun acquire(includeWifiLock: Boolean) {
        synchronized(lock) {
            if (cpuWakeLock == null) {
                cpuWakeLock = powerManager.newWakeLock(
                    PowerManager.PARTIAL_WAKE_LOCK,
                    "AndroidVidStream:CameraWakeLock",
                ).apply {
                    setReferenceCounted(false)
                }
            }
            if (cpuWakeLock?.isHeld == false) {
                runCatching { cpuWakeLock?.acquire() }
            }

            if (includeWifiLock) {
                if (wifiLock == null) {
                    wifiLock = wifiManager.createWifiLock(
                        WifiManager.WIFI_MODE_FULL_LOW_LATENCY,
                        "AndroidVidStream:WifiLock",
                    ).apply {
                        setReferenceCounted(false)
                    }
                }
                if (wifiLock?.isHeld == false) {
                    runCatching { wifiLock?.acquire() }
                }
            }
        }
    }

    fun release() {
        synchronized(lock) {
            runCatching {
                if (cpuWakeLock?.isHeld == true) {
                    cpuWakeLock?.release()
                }
            }
            cpuWakeLock = null

            runCatching {
                if (wifiLock?.isHeld == true) {
                    wifiLock?.release()
                }
            }
            wifiLock = null
        }
    }
}
