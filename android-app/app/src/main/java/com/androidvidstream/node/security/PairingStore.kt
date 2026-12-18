package com.androidvidstream.node.security

import android.content.Context
import android.content.SharedPreferences
import androidx.security.crypto.EncryptedSharedPreferences
import androidx.security.crypto.MasterKey
import com.androidvidstream.node.protocol.ProtocolConstants
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.Certificate
import java.util.Locale
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

data class PairedHostCredential(
    val serverCertFingerprintHex: String,
    val authTokenHex: String,
    val hostName: String = "Desktop",
    val lastIp: String = "",
    val port: Int = ProtocolConstants.WIRELESS_PORT,
)

interface PairingCredentialStore {
    fun getCredential(hostKey: String): PairedHostCredential?
    fun getPrimaryTrustedDesktop(): PairedHostCredential?
    fun findByFingerprintPrefix(fpPrefix: String): PairedHostCredential?
    fun saveCredential(hostKey: String, credential: PairedHostCredential)
    fun clearCredential(hostKey: String)
    fun clearAll()
}

object PairingCrypto {
    private val secureRandom = SecureRandom()

    fun generateClientNonceHex(byteCount: Int = 16): String {
        val bytes = ByteArray(byteCount)
        secureRandom.nextBytes(bytes)
        return bytes.toLowerHex()
    }

    fun sha256FingerprintHex(certificate: Certificate): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(certificate.encoded)
        return digest.toLowerHex()
    }

    fun computePairingHmacHex(
        pin: String,
        clientNonce: String,
        serverCertFingerprintHex: String,
    ): String {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(pin.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        val msg = (clientNonce + serverCertFingerprintHex.lowercase(Locale.US)).toByteArray(Charsets.UTF_8)
        return mac.doFinal(msg).toLowerHex()
    }

    fun ByteArray.toLowerHex(): String {
        val chars = CharArray(size * 2)
        val hex = "0123456789abcdef"
        for (i in indices) {
            val v = this[i].toInt() and 0xFF
            chars[i * 2] = hex[v ushr 4]
            chars[i * 2 + 1] = hex[v and 0x0F]
        }
        return String(chars)
    }
}

class EncryptedPairingStore(context: Context) : PairingCredentialStore {

    private val prefs: SharedPreferences by lazy {
        val masterKey = MasterKey.Builder(context.applicationContext)
            .setKeyScheme(MasterKey.KeyScheme.AES256_GCM)
            .build()

        EncryptedSharedPreferences.create(
            context.applicationContext,
            "androidvidstream_pairing_store",
            masterKey,
            EncryptedSharedPreferences.PrefKeyEncryptionScheme.AES256_SIV,
            EncryptedSharedPreferences.PrefValueEncryptionScheme.AES256_GCM,
        )
    }

    override fun getCredential(hostKey: String): PairedHostCredential? {
        val normalizedKey = hostKey.lowercase(Locale.US)
        val fp = prefs.getString(fpKey(normalizedKey), null) ?: return null
        val token = prefs.getString(tokenKey(normalizedKey), null) ?: return null
        val hostName = prefs.getString(nameKey(normalizedKey), null) ?: hostKey
        val port = prefs.getInt(portKey(normalizedKey), ProtocolConstants.WIRELESS_PORT)
        return PairedHostCredential(
            serverCertFingerprintHex = fp,
            authTokenHex = token,
            hostName = hostName,
            lastIp = hostKey,
            port = port,
        )
    }

    override fun getPrimaryTrustedDesktop(): PairedHostCredential? {
        val fp = prefs.getString(KEY_PRIMARY_FP, null) ?: return null
        val token = prefs.getString(KEY_PRIMARY_TOKEN, null) ?: return null
        val hostName = prefs.getString(KEY_PRIMARY_NAME, null) ?: "Desktop"
        val lastIp = prefs.getString(KEY_PRIMARY_IP, null) ?: ""
        val port = prefs.getInt(KEY_PRIMARY_PORT, ProtocolConstants.WIRELESS_PORT)
        return PairedHostCredential(
            serverCertFingerprintHex = fp,
            authTokenHex = token,
            hostName = hostName,
            lastIp = lastIp,
            port = port,
        )
    }

    override fun findByFingerprintPrefix(fpPrefix: String): PairedHostCredential? {
        if (fpPrefix.isBlank()) return null
        val primary = getPrimaryTrustedDesktop() ?: return null
        return if (primary.serverCertFingerprintHex.startsWith(fpPrefix.lowercase(Locale.US))) {
            primary
        } else {
            null
        }
    }

    override fun saveCredential(hostKey: String, credential: PairedHostCredential) {
        val normalizedKey = hostKey.lowercase(Locale.US)
        val fp = credential.serverCertFingerprintHex.lowercase(Locale.US)
        val token = credential.authTokenHex.lowercase(Locale.US)
        val ip = credential.lastIp.ifBlank { hostKey }

        prefs.edit()
            .putString(fpKey(normalizedKey), fp)
            .putString(tokenKey(normalizedKey), token)
            .putString(nameKey(normalizedKey), credential.hostName)
            .putInt(portKey(normalizedKey), credential.port)
            .putString(KEY_PRIMARY_FP, fp)
            .putString(KEY_PRIMARY_TOKEN, token)
            .putString(KEY_PRIMARY_NAME, credential.hostName)
            .putString(KEY_PRIMARY_IP, ip)
            .putInt(KEY_PRIMARY_PORT, credential.port)
            .apply()
    }

    override fun clearCredential(hostKey: String) {
        val normalizedKey = hostKey.lowercase(Locale.US)
        val primary = getPrimaryTrustedDesktop()
        val editor = prefs.edit()
            .remove(fpKey(normalizedKey))
            .remove(tokenKey(normalizedKey))
            .remove(nameKey(normalizedKey))
            .remove(portKey(normalizedKey))

        if (primary != null && primary.lastIp.equals(hostKey, ignoreCase = true)) {
            editor.remove(KEY_PRIMARY_FP)
                .remove(KEY_PRIMARY_TOKEN)
                .remove(KEY_PRIMARY_NAME)
                .remove(KEY_PRIMARY_IP)
                .remove(KEY_PRIMARY_PORT)
        }
        editor.apply()
    }

    override fun clearAll() {
        prefs.edit().clear().apply()
    }

    private fun fpKey(hostKey: String) = "fp_$hostKey"
    private fun tokenKey(hostKey: String) = "token_$hostKey"
    private fun nameKey(hostKey: String) = "name_$hostKey"
    private fun portKey(hostKey: String) = "port_$hostKey"

    private companion object {
        const val KEY_PRIMARY_FP = "primary_trusted_fp"
        const val KEY_PRIMARY_TOKEN = "primary_trusted_token"
        const val KEY_PRIMARY_NAME = "primary_trusted_name"
        const val KEY_PRIMARY_IP = "primary_trusted_ip"
        const val KEY_PRIMARY_PORT = "primary_trusted_port"
    }
}

class InMemoryPairingStore : PairingCredentialStore {
    private val map = LinkedHashMap<String, PairedHostCredential>()
    private var primary: PairedHostCredential? = null

    override fun getCredential(hostKey: String): PairedHostCredential? =
        map[hostKey.lowercase(Locale.US)]

    override fun getPrimaryTrustedDesktop(): PairedHostCredential? = primary

    override fun findByFingerprintPrefix(fpPrefix: String): PairedHostCredential? {
        if (fpPrefix.isBlank()) return null
        val p = primary ?: return null
        return if (p.serverCertFingerprintHex.startsWith(fpPrefix.lowercase(Locale.US))) p else null
    }

    override fun saveCredential(hostKey: String, credential: PairedHostCredential) {
        val normalized = credential.copy(
            serverCertFingerprintHex = credential.serverCertFingerprintHex.lowercase(Locale.US),
            authTokenHex = credential.authTokenHex.lowercase(Locale.US),
            lastIp = credential.lastIp.ifBlank { hostKey },
        )
        map[hostKey.lowercase(Locale.US)] = normalized
        primary = normalized
    }

    override fun clearCredential(hostKey: String) {
        map.remove(hostKey.lowercase(Locale.US))
        if (primary?.lastIp.equals(hostKey, ignoreCase = true)) {
            primary = null
        }
    }

    override fun clearAll() {
        map.clear()
        primary = null
    }
}
