package com.androidvidstream.node.security

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

class TrustedDesktopPersistenceTest {

    @Test
    fun trustedDesktopStore_resolvesByFingerprintPrefixAcrossIpChangesAndClearsOnForget() {
        val store = InMemoryPairingStore()
        val fp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        val token = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210"

        store.saveCredential(
            "192.168.1.50",
            PairedHostCredential(
                serverCertFingerprintHex = fp,
                authTokenHex = token,
                hostName = "STUDIO-PC",
                lastIp = "192.168.1.50",
                port = 27183,
            ),
        )

        val primary = store.getPrimaryTrustedDesktop()
        assertNotNull(primary)
        assertEquals("STUDIO-PC", primary!!.hostName)
        assertEquals("192.168.1.50", primary.lastIp)

        // Lookup by 16-char mDNS fingerprint prefix succeeds even if Desktop gets a new DHCP IP
        val byPrefix = store.findByFingerprintPrefix("0123456789ABCDEF")
        assertNotNull(byPrefix)
        assertEquals(token, byPrefix!!.authTokenHex)

        // Forgetting clears primary & host entries cleanly
        store.clearAll()
        assertNull(store.getPrimaryTrustedDesktop())
        assertNull(store.findByFingerprintPrefix("0123456789abcdef"))
    }
}
