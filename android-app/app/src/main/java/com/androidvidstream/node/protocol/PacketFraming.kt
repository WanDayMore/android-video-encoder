package com.androidvidstream.node.protocol

import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

object ProtocolConstants {
    const val MAGIC: Int = 0x4156
    const val VERSION: Byte = 1
    const val HEADER_SIZE: Int = 16

    const val WIRELESS_PORT: Int = 27183
    const val USB_PORT: Int = 27184
    const val MDNS_SERVICE_TYPE: String = "_androidvidstream._tcp."

    const val MAX_VIDEO_PAYLOAD_BYTES: Long = 4L * 1024L * 1024L
    const val MAX_CONTROL_PAYLOAD_BYTES: Long = 64L * 1024L
    const val HEARTBEAT_INTERVAL_MS: Long = 2000L
    const val HEARTBEAT_TIMEOUT_MS: Long = 6000L
}

enum class PacketType(val code: Byte) {
    VIDEO_FRAME(0x01),
    VIDEO_CONFIG(0x02),
    CONTROL_JSON(0x10),
    HEARTBEAT_PING(0x20),
    HEARTBEAT_PONG(0x21);

    fun maxPayloadBytes(): Long = when (this) {
        VIDEO_FRAME, VIDEO_CONFIG -> ProtocolConstants.MAX_VIDEO_PAYLOAD_BYTES
        CONTROL_JSON -> ProtocolConstants.MAX_CONTROL_PAYLOAD_BYTES
        HEARTBEAT_PING, HEARTBEAT_PONG -> 0L
    }

    companion object {
        fun fromCode(code: Byte): PacketType =
            entries.firstOrNull { it.code == code }
                ?: throw ProtocolException("Unknown packet type: 0x${"%02X".format(code)}")
    }
}

object PacketFlags {
    const val NONE: Int = 0x00
    const val KEYFRAME: Int = 0x01
    const val CONFIG: Int = 0x02
    const val ORIENTATION_MASK: Int = 0x0C

    fun combine(flags: Int, orientation: SensorOrientation): Byte {
        val cleared = flags and ORIENTATION_MASK.inv()
        val oriented = (orientation.code and 0x03) shl 2
        return (cleared or oriented).toByte()
    }
}

enum class SensorOrientation(val code: Int, val degrees: Int) {
    DEG_0(0, 0),
    DEG_90(1, 90),
    DEG_180(2, 180),
    DEG_270(3, 270);

    companion object {
        fun fromDegrees(degrees: Int): SensorOrientation {
            val normalized = ((degrees % 360) + 360) % 360
            return entries.firstOrNull { it.degrees == normalized } ?: DEG_0
        }

        fun fromFlags(flags: Byte): SensorOrientation {
            val code = (flags.toInt() and PacketFlags.ORIENTATION_MASK) ushr 2
            return entries.firstOrNull { it.code == code } ?: DEG_0
        }
    }
}

class ProtocolException(message: String, cause: Throwable? = null) : Exception(message, cause)

data class PacketHeader(
    val type: PacketType,
    val flags: Byte,
    val payloadLength: Long,
    val timestampMs: Long,
    val magic: Int = ProtocolConstants.MAGIC,
    val version: Byte = ProtocolConstants.VERSION,
) {
    val orientation: SensorOrientation get() = SensorOrientation.fromFlags(flags)
    val isKeyframe: Boolean get() = (flags.toInt() and PacketFlags.KEYFRAME) != 0

    fun validate() {
        if (magic != ProtocolConstants.MAGIC) {
            throw ProtocolException("Invalid magic 0x${"%04X".format(magic)}; expected 0x${"%04X".format(ProtocolConstants.MAGIC)}.")
        }
        if (version != ProtocolConstants.VERSION) {
            throw ProtocolException("Unsupported protocol version $version; expected ${ProtocolConstants.VERSION}.")
        }
        val max = type.maxPayloadBytes()
        if (payloadLength < 0 || payloadLength > max) {
            throw ProtocolException("Payload length $payloadLength exceeds maximum $max for $type.")
        }
    }

    fun toBytes(): ByteArray {
        validate()
        val buf = ByteBuffer.allocate(ProtocolConstants.HEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
        buf.putShort(magic.toShort())
        buf.put(version)
        buf.put(type.code)
        buf.put(flags)
        buf.put(0)
        buf.put(0)
        buf.put(0)
        buf.putInt(payloadLength.toInt())
        buf.putInt(timestampMs.toInt())
        return buf.array()
    }

    companion object {
        fun fromBytes(bytes: ByteArray, offset: Int = 0): PacketHeader {
            if (bytes.size - offset < ProtocolConstants.HEADER_SIZE) {
                throw IllegalArgumentException("Header requires at least ${ProtocolConstants.HEADER_SIZE} bytes.")
            }
            val buf = ByteBuffer.wrap(bytes, offset, ProtocolConstants.HEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
            val magic = buf.short.toInt() and 0xFFFF
            val version = buf.get()
            val rawType = buf.get()
            val flags = buf.get()
            buf.get(); buf.get(); buf.get() // reserved
            val payloadLength = buf.int.toLong() and 0xFFFFFFFFL
            val timestampMs = buf.int.toLong() and 0xFFFFFFFFL

            val type = PacketType.fromCode(rawType)
            return PacketHeader(
                type = type,
                flags = flags,
                payloadLength = payloadLength,
                timestampMs = timestampMs,
                magic = magic,
                version = version,
            ).also { it.validate() }
        }
    }
}

data class FramedPacket(
    val header: PacketHeader,
    val payload: ByteArray,
)

object PacketFramer {

    fun writePacket(
        output: OutputStream,
        type: PacketType,
        payload: ByteArray = ByteArray(0),
        timestampMs: Long = 0L,
        flags: Byte = 0,
        offset: Int = 0,
        length: Int = payload.size,
    ) {
        val header = PacketHeader(
            type = type,
            flags = flags,
            payloadLength = length.toLong(),
            timestampMs = timestampMs and 0xFFFFFFFFL,
        )
        output.write(header.toBytes())
        if (length > 0) {
            output.write(payload, offset, length)
        }
    }

    /**
     * Reads one framed packet from [input].
     * Returns null on a clean EOF at packet boundary; throws [EOFException] on truncated packet.
     */
    fun readPacket(input: InputStream): FramedPacket? {
        val headerBuf = ByteArray(ProtocolConstants.HEADER_SIZE)
        var totalRead = 0
        while (totalRead < ProtocolConstants.HEADER_SIZE) {
            val read = input.read(headerBuf, totalRead, ProtocolConstants.HEADER_SIZE - totalRead)
            if (read == -1) {
                if (totalRead == 0) return null
                throw EOFException("Stream ended after $totalRead of ${ProtocolConstants.HEADER_SIZE} header bytes.")
            }
            totalRead += read
        }

        val header = PacketHeader.fromBytes(headerBuf)
        val payloadLen = header.payloadLength.toInt()
        if (payloadLen == 0) {
            return FramedPacket(header, ByteArray(0))
        }

        val payload = ByteArray(payloadLen)
        var payloadRead = 0
        while (payloadRead < payloadLen) {
            val read = input.read(payload, payloadRead, payloadLen - payloadRead)
            if (read == -1) {
                throw EOFException("Stream ended after $payloadRead of $payloadLen payload bytes.")
            }
            payloadRead += read
        }

        return FramedPacket(header, payload)
    }
}
