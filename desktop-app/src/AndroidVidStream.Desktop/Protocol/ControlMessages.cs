using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AndroidVidStream.Desktop.Protocol;

public static class ControlMessageTypes
{
    public const string PairRequest = "PAIR_REQUEST";
    public const string PairOk = "PAIR_OK";
    public const string PairError = "PAIR_ERROR";
    public const string Hello = "HELLO";
    public const string HelloAck = "HELLO_ACK";
    public const string CmdStartStream = "CMD_START_STREAM";
    public const string CmdStopStream = "CMD_STOP_STREAM";
    public const string CmdSwitchCamera = "CMD_SWITCH_CAMERA";
    public const string CmdSetResolution = "CMD_SET_RESOLUTION";
    public const string Telemetry = "TELEMETRY";
}

public abstract record ControlMessage(string Type);

public sealed record PairRequestMessage(
    string ClientNonce,
    string Hmac,
    string DeviceName) : ControlMessage(ControlMessageTypes.PairRequest);

public sealed record PairOkMessage(
    string AuthToken) : ControlMessage(ControlMessageTypes.PairOk);

public sealed record PairErrorMessage(
    string Reason) : ControlMessage(ControlMessageTypes.PairError);

public sealed record HelloMessage(
    string Transport,
    string? AuthToken,
    string DeviceName) : ControlMessage(ControlMessageTypes.Hello);

public sealed record HelloAckMessage(
    string Status) : ControlMessage(ControlMessageTypes.HelloAck);

public sealed record CmdStartStreamMessage(
    string Lens,
    int Width,
    int Height,
    int Fps,
    int BitrateBps) : ControlMessage(ControlMessageTypes.CmdStartStream);

public sealed record CmdStopStreamMessage() : ControlMessage(ControlMessageTypes.CmdStopStream);

public sealed record CmdSwitchCameraMessage(
    string Lens) : ControlMessage(ControlMessageTypes.CmdSwitchCamera);

public sealed record CmdSetResolutionMessage(
    int Width,
    int Height,
    int Fps,
    int BitrateBps) : ControlMessage(ControlMessageTypes.CmdSetResolution);

public sealed record TelemetryMessage(
    double Fps,
    int BitrateBps,
    int BatteryPercent,
    double BatteryTempC) : ControlMessage(ControlMessageTypes.Telemetry);

public static class ControlMessageCodec
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Serialize(ControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), SerializerOptions);
    }

    public static ControlMessage Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.IsEmpty)
            throw new ProtocolException("Control JSON payload is empty.");

        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
            {
                throw new ProtocolException("Control JSON message is missing a string 'type' field.");
            }

            var messageType = typeProp.GetString();
            ControlMessage? parsed = messageType switch
            {
                ControlMessageTypes.PairRequest => doc.RootElement.Deserialize<PairRequestMessage>(SerializerOptions),
                ControlMessageTypes.PairOk => doc.RootElement.Deserialize<PairOkMessage>(SerializerOptions),
                ControlMessageTypes.PairError => doc.RootElement.Deserialize<PairErrorMessage>(SerializerOptions),
                ControlMessageTypes.Hello => doc.RootElement.Deserialize<HelloMessage>(SerializerOptions),
                ControlMessageTypes.HelloAck => doc.RootElement.Deserialize<HelloAckMessage>(SerializerOptions),
                ControlMessageTypes.CmdStartStream => doc.RootElement.Deserialize<CmdStartStreamMessage>(SerializerOptions),
                ControlMessageTypes.CmdStopStream => doc.RootElement.Deserialize<CmdStopStreamMessage>(SerializerOptions),
                ControlMessageTypes.CmdSwitchCamera => doc.RootElement.Deserialize<CmdSwitchCameraMessage>(SerializerOptions),
                ControlMessageTypes.CmdSetResolution => doc.RootElement.Deserialize<CmdSetResolutionMessage>(SerializerOptions),
                ControlMessageTypes.Telemetry => doc.RootElement.Deserialize<TelemetryMessage>(SerializerOptions),
                _ => throw new ProtocolException($"Unknown control message type '{messageType}'.")
            };

            return parsed ?? throw new ProtocolException($"Failed to deserialize control message of type '{messageType}'.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolException("Invalid control JSON payload.", ex);
        }
    }

    public static ValueTask WriteControlAsync(
        Stream stream,
        ControlMessage message,
        uint timestampMs = 0,
        CancellationToken ct = default)
    {
        var payload = Serialize(message);
        return PacketFramer.WritePacketAsync(stream, PacketType.ControlJson, payload, timestampMs, PacketFlags.None, ct);
    }
}
