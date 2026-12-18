package com.androidvidstream.node.protocol

import com.androidvidstream.node.network.UsbLoopbackServer
import com.androidvidstream.node.security.PairingCrypto
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.EOFException
import java.io.InputStream
import java.net.Socket
import java.util.concurrent.Executors

class ProtocolAndTransportTests {

    @Test
    fun packetHeader_matchesDesktopBigEndianWireLayoutByteForByte() {
        val flags = PacketFlags.combine(PacketFlags.KEYFRAME, SensorOrientation.DEG_90)
        val original = PacketHeader(
            type = PacketType.VIDEO_FRAME,
            flags = flags,
            payloadLength = 0x00010203L,
            timestampMs = 0x11223344L,
        )

        val wire = original.toBytes()
        assertEquals(ProtocolConstants.HEADER_SIZE, wire.size)
        // Exact same expected bytes as Desktop PacketFramingTests
        assertArrayEquals(
            byteArrayOf(
                0x41, 0x56,             // Magic 0x4156 BE
                0x01,                   // Version 1
                0x01,                   // VIDEO_FRAME
                0x05,                   // Keyframe (0x01) | Deg90 (0x04)
                0x00, 0x00, 0x00,       // Reserved
                0x00, 0x01, 0x02, 0x03, // PayloadLength BE
                0x11, 0x22, 0x33, 0x44, // TimestampMs BE
            ),
            wire,
        )

        val parsed = PacketHeader.fromBytes(wire)
        assertEquals(original, parsed)
        assertEquals(SensorOrientation.DEG_90, parsed.orientation)
        assertTrue(parsed.isKeyframe)
    }

    @Test
    fun packetFramer_handlesFragmentedSingleByteReadsAndCleanEof() {
        val out = ByteArrayOutputStream()
        val config = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E)
        val frame = byteArrayOf(0x00, 0x00, 0x00, 0x01, 0x65, 0x88.toByte(), 0x84.toByte())

        PacketFramer.writePacket(out, PacketType.VIDEO_CONFIG, config, timestampMs = 100L, flags = PacketFlags.CONFIG.toByte())
        PacketFramer.writePacket(out, PacketType.VIDEO_FRAME, frame, timestampMs = 133L, flags = PacketFlags.KEYFRAME.toByte())
        PacketFramer.writePacket(out, PacketType.HEARTBEAT_PING, ByteArray(0), timestampMs = 200L)

        val fragmented = SingleByteInputStream(ByteArrayInputStream(out.toByteArray()))

        val p1 = PacketFramer.readPacket(fragmented)
        assertNotNull(p1)
        assertEquals(PacketType.VIDEO_CONFIG, p1!!.header.type)
        assertArrayEquals(config, p1.payload)

        val p2 = PacketFramer.readPacket(fragmented)
        assertNotNull(p2)
        assertEquals(PacketType.VIDEO_FRAME, p2!!.header.type)
        assertTrue(p2.header.isKeyframe)
        assertArrayEquals(frame, p2.payload)

        val p3 = PacketFramer.readPacket(fragmented)
        assertNotNull(p3)
        assertEquals(PacketType.HEARTBEAT_PING, p3!!.header.type)
        assertEquals(0, p3.payload.size)
        assertEquals(200L, p3.header.timestampMs)

        assertNull(PacketFramer.readPacket(fragmented))
    }

    @Test(expected = EOFException::class)
    fun packetFramer_throwsEofOnTruncatedHeader() {
        PacketFramer.readPacket(ByteArrayInputStream(byteArrayOf(0x41, 0x56, 0x01)))
    }

    @Test
    fun controlMessageCodec_roundTripsAllProtocolMessages() {
        val messages: List<ControlMessage> = listOf(
            ControlMessage.PairRequest("nonce1", "deadbeef", "Pixel 8"),
            ControlMessage.PairOk("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"),
            ControlMessage.PairError("INVALID_PIN"),
            ControlMessage.Hello("USB", null, "DESKTOP-PC"),
            ControlMessage.HelloAck("READY"),
            ControlMessage.CmdStartStream("BACK", 1280, 720, 30, 3_000_000),
            ControlMessage.CmdStopStream,
            ControlMessage.CmdSwitchCamera("FRONT"),
            ControlMessage.CmdSetResolution(1920, 1080, 60, 5_000_000),
            ControlMessage.Telemetry(29.9, 2_980_000, 84, 34.5),
        )

        val out = ByteArrayOutputStream()
        messages.forEach { ControlMessageCodec.writeControl(out, it, timestampMs = 42L) }

        val input = ByteArrayInputStream(out.toByteArray())
        for (expected in messages) {
            val pkt = PacketFramer.readPacket(input)
            assertNotNull(pkt)
            assertEquals(PacketType.CONTROL_JSON, pkt!!.header.type)
            val actual = ControlMessageCodec.deserialize(pkt.payload)
            assertEquals(expected, actual)
        }
    }

    @Test
    fun pairingCrypto_hmacSha256IsDeterministicAndCaseInsensitiveOnFingerprint() {
        val fpLower = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
        val fpUpper = fpLower.uppercase()

        val mac1 = PairingCrypto.computePairingHmacHex("482917", "nonce-123", fpLower)
        val mac2 = PairingCrypto.computePairingHmacHex("482917", "nonce-123", fpUpper)

        assertEquals(64, mac1.length)
        assertEquals(mac1, mac2)
    }

    @Test
    fun usbLoopbackServer_acceptsDesktopHelloAndRepliesReady() {
        val executor = Executors.newSingleThreadExecutor()
        UsbLoopbackServer(port = 0).use { server ->
            server.start()
            val acceptFuture = executor.submit<com.androidvidstream.node.network.TransportSession> {
                server.acceptNextClient()
            }

            Socket("127.0.0.1", server.boundPort).use { desktopSocket ->
                ControlMessageCodec.writeControl(
                    desktopSocket.getOutputStream(),
                    ControlMessage.Hello(transport = "USB", authToken = null, deviceName = "STUDIO-PC"),
                )
                desktopSocket.getOutputStream().flush()

                val ackPkt = PacketFramer.readPacket(desktopSocket.getInputStream())
                assertNotNull(ackPkt)
                val ack = ControlMessageCodec.deserialize(ackPkt!!.payload)
                assertEquals(ControlMessage.HelloAck("READY"), ack)
            }

            acceptFuture.get().use { session ->
                assertEquals("USB", session.transportLabel)
            }
        }
        executor.shutdownNow()
    }

    private class SingleByteInputStream(private val inner: InputStream) : InputStream() {
        override fun read(): Int = inner.read()
        override fun read(b: ByteArray, off: Int, len: Int): Int = inner.read(b, off, minOf(len, 1))
    }
}
