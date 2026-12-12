using System.Text.Json;
using System.Text.Json.Serialization;

namespace Logira;

// Serialises Dictionary<string, object?> values using their actual runtime type
// so nested objects, lists, and value types are not erased to {} by STJ.
// HandleNull = true routes null values through Write so they are serialised as
// JSON null rather than being written directly by STJ before the converter runs.
internal sealed class RuntimeTypeConverter : JsonConverter<object>
{
    public override bool HandleNull => true;

    // The SDK only serialises metadata — it never deserialises JSON back into object?.
    // This path exists solely to satisfy the abstract contract; returning a JsonElement
    // preserves round-trip fidelity if the converter is ever reused in a read context.
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JsonSerializer.Deserialize<JsonElement>(ref reader, options);

    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
    {
        if (value is null) { writer.WriteNullValue(); return; }
        var type = value.GetType();
        if (type == typeof(object))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        }
        else
        {
            JsonSerializer.Serialize(writer, value, type, options);
        }
    }
}
