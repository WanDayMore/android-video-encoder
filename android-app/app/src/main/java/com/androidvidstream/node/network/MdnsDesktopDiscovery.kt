package com.androidvidstream.node.network

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import com.androidvidstream.node.protocol.ProtocolConstants
import com.androidvidstream.node.ui.DiscoveredDesktopHost
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors

/**
 * Discovers Desktop hosts advertising `_androidvidstream._tcp.` on the local LAN via NsdManager
 * and parses TXT records (`host`, `ver`, `fp`).
 */
class MdnsDesktopDiscovery(
    context: Context,
    private val onHostsChanged: (List<DiscoveredDesktopHost>) -> Unit,
) {
    private val appContext = context.applicationContext
    private val nsdManager = appContext.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val wifiManager = appContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val hosts = ConcurrentHashMap<String, DiscoveredDesktopHost>()
    private val callbackExecutor = Executors.newSingleThreadExecutor()

    private var multicastLock: WifiManager.MulticastLock? = null
    private var discoveryListener: NsdManager.DiscoveryListener? = null
    private var isRunning = false

    fun start() {
        if (isRunning) return
        isRunning = true

        multicastLock = wifiManager.createMulticastLock("AndroidVidStreamMdns").apply {
            setReferenceCounted(false)
            runCatching { acquire() }
        }

        val listener = object : NsdManager.DiscoveryListener {
            override fun onStartDiscoveryFailed(serviceType: String?, errorCode: Int) {
                stop()
            }

            override fun onStopDiscoveryFailed(serviceType: String?, errorCode: Int) {
                isRunning = false
            }

            override fun onDiscoveryStarted(serviceType: String?) = Unit
            override fun onDiscoveryStopped(serviceType: String?) = Unit

            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                resolveService(serviceInfo)
            }

            override fun onServiceLost(serviceInfo: NsdServiceInfo) {
                if (hosts.remove(serviceInfo.serviceName) != null) {
                    emitHosts()
                }
            }
        }

        discoveryListener = listener
        runCatching {
            nsdManager.discoverServices(
                ProtocolConstants.MDNS_SERVICE_TYPE,
                NsdManager.PROTOCOL_DNS_SD,
                listener,
            )
        }
    }

    fun stop() {
        if (!isRunning) return
        isRunning = false

        discoveryListener?.let { listener ->
            runCatching { nsdManager.stopServiceDiscovery(listener) }
        }
        discoveryListener = null

        multicastLock?.let { lock ->
            if (lock.isHeld) runCatching { lock.release() }
        }
        multicastLock = null
        hosts.clear()
        emitHosts()
    }

    @Suppress("DEPRECATION")
    private fun resolveService(serviceInfo: NsdServiceInfo) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            nsdManager.registerServiceInfoCallback(
                serviceInfo,
                callbackExecutor,
                object : NsdManager.ServiceInfoCallback {
                    override fun onServiceInfoCallbackRegistrationFailed(errorCode: Int) = Unit
                    override fun onServiceUpdated(updated: NsdServiceInfo) {
                        recordResolvedHost(updated)
                        runCatching { nsdManager.unregisterServiceInfoCallback(this) }
                    }
                    override fun onServiceLost() = Unit
                    override fun onServiceInfoCallbackUnregistered() = Unit
                },
            )
        } else {
            nsdManager.resolveService(
                serviceInfo,
                object : NsdManager.ResolveListener {
                    override fun onResolveFailed(info: NsdServiceInfo?, errorCode: Int) = Unit
                    override fun onServiceResolved(resolved: NsdServiceInfo) {
                        recordResolvedHost(resolved)
                    }
                },
            )
        }
    }

    @Suppress("DEPRECATION")
    private fun recordResolvedHost(resolved: NsdServiceInfo) {
        val hostAddress = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            resolved.hostAddresses.firstOrNull { !it.isLoopbackAddress }?.hostAddress
        } else {
            resolved.host?.hostAddress
        } ?: return

        val attrs = resolved.attributes
        val hostName = attrs["host"]?.toString(Charsets.UTF_8) ?: resolved.serviceName
        val ver = attrs["ver"]?.toString(Charsets.UTF_8) ?: "1"
        val fp = attrs["fp"]?.toString(Charsets.UTF_8) ?: ""
        if (ver != ProtocolConstants.VERSION.toString()) return

        hosts[resolved.serviceName] = DiscoveredDesktopHost(
            hostName = hostName,
            ipAddress = hostAddress,
            port = resolved.port.takeIf { it > 0 } ?: ProtocolConstants.WIRELESS_PORT,
            fingerprintPrefix = fp,
        )
        emitHosts()
    }

    private fun emitHosts() {
        onHostsChanged(hosts.values.sortedBy { it.hostName })
    }
}
