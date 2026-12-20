using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;

namespace Tracker.Diagnostics.Mcap;

internal static class RecordingMcapResultJson
{
    internal static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters =
        {
            new DetectionConverter<SSL_DetectionBall>(SSL_DetectionBall.Parser),
            new DetectionConverter<SSL_DetectionRobot>(SSL_DetectionRobot.Parser),
        },
    };

    // Protobuf preserves the distinction between absent observations and explicit zero values.
    private sealed class DetectionConverter<T>(MessageParser<T> parser) : JsonConverter<T>
        where T : class, IMessage<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            parser.ParseFrom(reader.GetBytesFromBase64());

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteBase64StringValue(value.ToByteArray());
    }
}
