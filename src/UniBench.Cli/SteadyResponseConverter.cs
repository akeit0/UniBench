using System.Text.Json;
using System.Text.Json.Serialization;
using UniBench;

namespace UniBench.Cli;

// Unity writes the concrete response. Catalogs carry only the header, and each measurement
// carries exactly one kind of payload. Concrete contracts reject fields from other kinds.
internal sealed class SteadyResponseConverter : JsonConverter<SteadyResponse>
{
    public override SteadyResponse Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return Read(doc.RootElement, options);
    }

    internal static SteadyResponse Read(JsonElement root, JsonSerializerOptions options)
    {
        if (root.TryGetProperty("measured", out _)) return root.Deserialize<BatchResponse>(options)!;
        if (root.TryGetProperty("frames", out _)) return root.Deserialize<FrameResponse>(options)!;
        if (root.TryGetProperty("operations", out _)) return root.Deserialize<OperationResponse>(options)!;
        return root.Deserialize<CatalogResponse>(options)!;
    }

    public override void Write(Utf8JsonWriter writer, SteadyResponse value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, value.GetType(), options);
}
