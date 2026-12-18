package com.androidvidstream.node.protocol

import org.json.JSONException
import org.json.JSONObject
import java.io.OutputStream

object ControlMessageTypes {
    const val PAIR_REQUEST = "PAIR_REQUEST"
    const val PAIR_OK = "PAIR_OK"
    const val PAIR_ERROR = "PAIR_ERROR"
    const val HELLO = "HELLO"
    const val HELLO_ACK = "HELLO_ACK"
    const val CMD_START_STREAM = "CMD_START_STREAM"
    const val CMD_STOP_STREAM = "CMD_STOP_STREAM"
    const val CMD_SWITCH_CAMERA = "CMD_SWITCH_CAMERA"
    const val CMD_SET_RESOLUTION = "CMD_SET_RESOLUTION"
    const val TELEMETRY = "TELEMETRY"
}

sealed interface ControlMessage {
    val type: String

    data class PairRequest(
        val clientNonce: String,
        val hmac: String,
        val deviceName: String,
    ) : ControlMessage {
        override val type: String = ControlMessageTypes.PAIR_REQUEST
    }

    data class PairOk(val authToken: String) : ControlMessage {
        override val type: String = ControlMessageTypes.PAIR_OK
    }

    data class PairError(val reason: String) : ControlMessage {
        override val type: String = ControlMessageTypes.PAIR_ERROR
    }

    data class Hello(
        val transport: String,
        val authToken: String?,
        val deviceName: String,
    ) : ControlMessage {
        override val type: String = ControlMessageTypes.HELLO
    }

    data class HelloAck(val status: String) : ControlMessage {
        override val type: String = ControlMessageTypes.HELLO_ACK
    }

    data class CmdStartStream(
        val lens: String,
        val width: Int,
        val height: Int,
        val fps: Int,
        val bitrateBps: Int,
    ) : ControlMessage {
        override val type: String = ControlMessageTypes.CMD_START_STREAM
    }

    data object CmdStopStream : ControlMessage {
        override val type: String = ControlMessageTypes.CMD_STOP_STREAM
    }

    data class CmdSwitchCamera(val lens: String) : ControlMessage {
        override val type: String = ControlMessageTypes.CMD_SWITCH_CAMERA
    }

    data class CmdSetResolution(
        val width: Int,
        val height: Int,
        val fps: Int,
        val bitrateBps: Int,
    ) : ControlMessage {
        override val type: String = ControlMessageTypes.CMD_SET_RESOLUTION
    }

    data class Telemetry(
        val fps: Double,
        val bitrateBps: Int,
        val batteryPercent: Int,
        val batteryTempC: Double,
    ) : ControlMessage {
        override val type: String = ControlMessageTypes.TELEMETRY
    }
}

object ControlMessageCodec {

    fun serialize(message: ControlMessage): ByteArray {
        val json = JSONObject().put("type", message.type)
        when (message) {
            is ControlMessage.PairRequest -> {
                json.put("clientNonce", message.clientNonce)
                json.put("hmac", message.hmac)
                json.put("deviceName", message.deviceName)
            }
            is ControlMessage.PairOk -> json.put("authToken", message.authToken)
            is ControlMessage.PairError -> json.put("reason", message.reason)
            is ControlMessage.Hello -> {
                json.put("transport", message.transport)
                if (message.authToken != null) {
                    json.put("authToken", message.authToken)
                }
                json.put("deviceName", message.deviceName)
            }
            is ControlMessage.HelloAck -> json.put("status", message.status)
            is ControlMessage.CmdStartStream -> {
                json.put("lens", message.lens)
                json.put("width", message.width)
                json.put("height", message.height)
                json.put("fps", message.fps)
                json.put("bitrateBps", message.bitrateBps)
            }
            ControlMessage.CmdStopStream -> Unit
            is ControlMessage.CmdSwitchCamera -> json.put("lens", message.lens)
            is ControlMessage.CmdSetResolution -> {
                json.put("width", message.width)
                json.put("height", message.height)
                json.put("fps", message.fps)
                json.put("bitrateBps", message.bitrateBps)
            }
            is ControlMessage.Telemetry -> {
                json.put("fps", message.fps)
                json.put("bitrateBps", message.bitrateBps)
                json.put("batteryPercent", message.batteryPercent)
                json.put("batteryTempC", message.batteryTempC)
            }
        }
        return json.toString().toByteArray(Charsets.UTF_8)
    }

    fun deserialize(utf8Json: ByteArray): ControlMessage {
        if (utf8Json.isEmpty()) {
            throw ProtocolException("Control JSON payload is empty.")
        }
        return try {
            val json = JSONObject(String(utf8Json, Charsets.UTF_8))
            val type = json.optString("type", "")
            if (type.isBlank()) {
                throw ProtocolException("Control JSON message missing 'type' field.")
            }
            when (type) {
                ControlMessageTypes.PAIR_REQUEST -> ControlMessage.PairRequest(
                    clientNonce = json.getString("clientNonce"),
                    hmac = json.getString("hmac"),
                    deviceName = json.getString("deviceName"),
                )
                ControlMessageTypes.PAIR_OK -> ControlMessage.PairOk(
                    authToken = json.getString("authToken"),
                )
                ControlMessageTypes.PAIR_ERROR -> ControlMessage.PairError(
                    reason = json.getString("reason"),
                )
                ControlMessageTypes.HELLO -> ControlMessage.Hello(
                    transport = json.getString("transport"),
                    authToken = if (json.isNull("authToken")) null else json.optString("authToken").ifEmpty { null },
                    deviceName = json.getString("deviceName"),
                )
                ControlMessageTypes.HELLO_ACK -> ControlMessage.HelloAck(
                    status = json.getString("status"),
                )
                ControlMessageTypes.CMD_START_STREAM -> ControlMessage.CmdStartStream(
                    lens = json.getString("lens"),
                    width = json.getInt("width"),
                    height = json.getInt("height"),
                    fps = json.getInt("fps"),
                    bitrateBps = json.getInt("bitrateBps"),
                )
                ControlMessageTypes.CMD_STOP_STREAM -> ControlMessage.CmdStopStream
                ControlMessageTypes.CMD_SWITCH_CAMERA -> ControlMessage.CmdSwitchCamera(
                    lens = json.getString("lens"),
                )
                ControlMessageTypes.CMD_SET_RESOLUTION -> ControlMessage.CmdSetResolution(
                    width = json.getInt("width"),
                    height = json.getInt("height"),
                    fps = json.getInt("fps"),
                    bitrateBps = json.getInt("bitrateBps"),
                )
                ControlMessageTypes.TELEMETRY -> ControlMessage.Telemetry(
                    fps = json.getDouble("fps"),
                    bitrateBps = json.getInt("bitrateBps"),
                    batteryPercent = json.getInt("batteryPercent"),
                    batteryTempC = json.getDouble("batteryTempC"),
                )
                else -> throw ProtocolException("Unknown control message type '$type'.")
            }
        } catch (ex: JSONException) {
            throw ProtocolException("Malformed control JSON payload.", ex)
        }
    }

    fun writeControl(output: OutputStream, message: ControlMessage, timestampMs: Long = 0L) {
        PacketFramer.writePacket(
            output = output,
            type = PacketType.CONTROL_JSON,
            payload = serialize(message),
            timestampMs = timestampMs,
            flags = 0,
        )
    }
}
