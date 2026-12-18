package com.androidvidstream.node.network

import com.androidvidstream.node.protocol.ControlMessage
import com.androidvidstream.node.protocol.ControlMessageCodec
import com.androidvidstream.node.protocol.PacketFramer
import com.androidvidstream.node.protocol.PacketType
import com.androidvidstream.node.protocol.ProtocolConstants
import com.androidvidstream.node.protocol.ProtocolException
import java.io.Closeable
import java.net.InetAddress
import java.net.ServerSocket

/**
 * Listens on 127.0.0.1:27184 so Desktop's `adb forward tcp:27184 tcp:27184` tunnel can connect
 * directly without TLS or PIN pairing, performing the USB HELLO -> HELLO_ACK("READY") handshake.
 */
class UsbLoopbackServer(
    private val port: Int = ProtocolConstants.USB_PORT,
) : Closeable {

    private var serverSocket: ServerSocket? = null

    val boundPort: Int
        get() = serverSocket?.localPort ?: port

    fun start() {
        if (serverSocket != null && !serverSocket!!.isClosed) return
        serverSocket = ServerSocket(port, 1, InetAddress.getByName("127.0.0.1")).apply {
            reuseAddress = true
        }
    }

    fun acceptNextClient(): TransportSession {
        val srv = serverSocket ?: throw IllegalStateException("UsbLoopbackServer must be started first.")
        val client = srv.accept()
        client.tcpNoDelay = true
        client.sendBufferSize = 64 * 1024
        client.receiveBufferSize = 64 * 1024
        try {
            val packet = PacketFramer.readPacket(client.getInputStream())
                ?: throw ProtocolException("Desktop disconnected before USB HELLO.")
            if (packet.header.type != PacketType.CONTROL_JSON) {
                throw ProtocolException("Expected HELLO control packet on USB tunnel.")
            }

            val msg = ControlMessageCodec.deserialize(packet.payload)
            if (msg !is ControlMessage.Hello || !msg.transport.equals("USB", ignoreCase = true)) {
                ControlMessageCodec.writeControl(client.getOutputStream(), ControlMessage.HelloAck("UNAUTHORIZED"))
                client.getOutputStream().flush()
                throw ProtocolException("Unexpected USB handshake message: $msg")
            }

            ControlMessageCodec.writeControl(client.getOutputStream(), ControlMessage.HelloAck("READY"))
            client.getOutputStream().flush()
            return TransportSession(client, "USB", wasNewlyPaired = false)
        } catch (ex: Exception) {
            runCatching { client.close() }
            throw ex
        }
    }

    override fun close() {
        runCatching { serverSocket?.close() }
        serverSocket = null
    }
}
