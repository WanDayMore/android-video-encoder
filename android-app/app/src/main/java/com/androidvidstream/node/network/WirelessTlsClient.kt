package com.androidvidstream.node.network

import com.androidvidstream.node.protocol.ControlMessage
import com.androidvidstream.node.protocol.ControlMessageCodec
import com.androidvidstream.node.protocol.PacketFramer
import com.androidvidstream.node.protocol.PacketType
import com.androidvidstream.node.protocol.ProtocolConstants
import com.androidvidstream.node.protocol.ProtocolException
import com.androidvidstream.node.security.PairedHostCredential
import com.androidvidstream.node.security.PairingCredentialStore
import com.androidvidstream.node.security.PairingCrypto
import java.io.Closeable
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.SecureRandom
import java.security.cert.X509Certificate
import java.util.Locale
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

class TransportSession(
    private val socket: Socket,
    val transportLabel: String,
    val wasNewlyPaired: Boolean,
) : Closeable {
    val input: InputStream = socket.getInputStream()
    val output: OutputStream = socket.getOutputStream()

    override fun close() {
        runCatching { socket.close() }
    }
}

/**
 * Connects to Desktop's Wireless TLS server (TCP 27183), preferring TLS 1.3 with TLS 1.2 fallback,
 * performing one-time TOFU SHA-256 certificate fingerprint pinning + 6-digit PIN HMAC pairing
 * and persistent zero-PIN `HELLO` auto-authentication across app lifecycles.
 */
class WirelessTlsClient(
    private val credentialStore: PairingCredentialStore,
    private val deviceName: String,
) {
    fun connect(
        hostIp: String,
        port: Int = ProtocolConstants.WIRELESS_PORT,
        pairingPin: String? = null,
        expectedFingerprintPrefix: String? = null,
        hostName: String = hostIp,
        connectTimeoutMs: Int = 5000,
    ): TransportSession {
        val hostKey = hostIp.lowercase(Locale.US)

        // TrustManager captures the server certificate; actual trust is enforced immediately
        // below via SHA-256 fingerprint pinning + HMAC-SHA256 PIN proof or stored auth_token.
        var serverCert: X509Certificate? = null
        val trustAllToPin = arrayOf<TrustManager>(
            object : X509TrustManager {
                override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit
                override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                    serverCert = chain?.firstOrNull()
                        ?: throw ProtocolException("Desktop server did not present a TLS certificate.")
                }
                override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            },
        )

        val sslContext = SSLContext.getInstance("TLS")
        sslContext.init(null, trustAllToPin, SecureRandom())

        val sslSocket = sslContext.socketFactory.createSocket() as SSLSocket
        try {
            sslSocket.tcpNoDelay = true
            sslSocket.sendBufferSize = 64 * 1024
            sslSocket.receiveBufferSize = 64 * 1024
            runCatching { sslSocket.trafficClass = 0xB8 } // DSCP EF low-latency Wi-Fi WMM priority
            val preferred = listOf("TLSv1.3", "TLSv1.2").filter { it in sslSocket.supportedProtocols }
            if (preferred.isNotEmpty()) {
                sslSocket.enabledProtocols = preferred.toTypedArray()
            }

            sslSocket.connect(InetSocketAddress(hostIp, port), connectTimeoutMs)
            sslSocket.startHandshake()

            val leaf = serverCert
                ?: (sslSocket.session.peerCertificates.firstOrNull() as? X509Certificate)
                ?: throw ProtocolException("Unable to inspect Desktop TLS certificate.")

            val observedFp = PairingCrypto.sha256FingerprintHex(leaf)

            if (!expectedFingerprintPrefix.isNullOrBlank() &&
                !observedFp.startsWith(expectedFingerprintPrefix.lowercase(Locale.US))
            ) {
                throw ProtocolException("Desktop certificate fingerprint does not match mDNS advertisement.")
            }

            // Locate trusted credential matching this exact server certificate fingerprint (survives DHCP IP changes)
            val stored = resolveTrustedCredential(hostKey, expectedFingerprintPrefix, observedFp)

            // 1) Lifecycle-persistent zero-PIN auto-auth path for trusted Desktop
            if (stored != null && pairingPin.isNullOrBlank()) {
                if (!stored.serverCertFingerprintHex.equals(observedFp, ignoreCase = true)) {
                    throw ProtocolException("Desktop TLS certificate changed; enter 6-digit PIN to re-pair.")
                }

                ControlMessageCodec.writeControl(
                    sslSocket.outputStream,
                    ControlMessage.Hello(
                        transport = "WIRELESS",
                        authToken = stored.authTokenHex,
                        deviceName = deviceName,
                    ),
                )
                sslSocket.outputStream.flush()

                val ackPkt = PacketFramer.readPacket(sslSocket.inputStream)
                    ?: throw ProtocolException("Desktop closed connection during HELLO.")
                if (ackPkt.header.type != PacketType.CONTROL_JSON) {
                    throw ProtocolException("Expected HELLO_ACK control packet.")
                }

                val ack = ControlMessageCodec.deserialize(ackPkt.payload)
                if (ack is ControlMessage.HelloAck && ack.status.equals("READY", ignoreCase = true)) {
                    // Refresh latest IP/port for future zero-PIN reconnects
                    credentialStore.saveCredential(
                        hostKey,
                        stored.copy(
                            hostName = if (hostName != hostIp) hostName else stored.hostName,
                            lastIp = hostIp,
                            port = port,
                        ),
                    )
                    return TransportSession(sslSocket, sslSocket.session.protocol, wasNewlyPaired = false)
                }

                credentialStore.clearCredential(hostKey)
                throw ProtocolException("Desktop revoked trust ($ack); enter 6-digit PIN to re-pair.")
            }

            // 2) One-time TOFU + 6-digit PIN HMAC pairing
            if (pairingPin.isNullOrBlank() || pairingPin.length != 6) {
                throw ProtocolException("Enter the 6-digit Desktop PIN once to establish trust.")
            }

            val nonce = PairingCrypto.generateClientNonceHex()
            val hmac = PairingCrypto.computePairingHmacHex(pairingPin, nonce, observedFp)
            ControlMessageCodec.writeControl(
                sslSocket.outputStream,
                ControlMessage.PairRequest(
                    clientNonce = nonce,
                    hmac = hmac,
                    deviceName = deviceName,
                ),
            )
            sslSocket.outputStream.flush()

            val replyPkt = PacketFramer.readPacket(sslSocket.inputStream)
                ?: throw ProtocolException("Desktop closed connection during pairing.")
            if (replyPkt.header.type != PacketType.CONTROL_JSON) {
                throw ProtocolException("Expected PAIR_OK or PAIR_ERROR packet.")
            }

            return when (val msg = ControlMessageCodec.deserialize(replyPkt.payload)) {
                is ControlMessage.PairOk -> {
                    credentialStore.saveCredential(
                        hostKey,
                        PairedHostCredential(
                            serverCertFingerprintHex = observedFp,
                            authTokenHex = msg.authToken,
                            hostName = hostName,
                            lastIp = hostIp,
                            port = port,
                        ),
                    )
                    TransportSession(sslSocket, sslSocket.session.protocol, wasNewlyPaired = true)
                }
                is ControlMessage.PairError -> {
                    throw ProtocolException("Pairing rejected by Desktop: ${msg.reason}")
                }
                else -> {
                    throw ProtocolException("Unexpected pairing response: $msg")
                }
            }
        } catch (ex: Exception) {
            runCatching { sslSocket.close() }
            throw ex
        }
    }

    private fun resolveTrustedCredential(
        hostKey: String,
        expectedFingerprintPrefix: String?,
        observedFp: String,
    ): PairedHostCredential? {
        if (!expectedFingerprintPrefix.isNullOrBlank()) {
            credentialStore.findByFingerprintPrefix(expectedFingerprintPrefix)?.let { return it }
        }

        credentialStore.getCredential(hostKey)?.let { return it }

        val primary = credentialStore.getPrimaryTrustedDesktop()
        if (primary != null && primary.serverCertFingerprintHex.equals(observedFp, ignoreCase = true)) {
            return primary
        }

        return null
    }
}
