using System.Text.Json;
using System.Text.Json.Serialization;

namespace Galley.Core.Events;

/// <summary>JSON format of events, shared by storage and anything that exports events.</summary>
public static class EventJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string Serialize(RunEvent @event) => JsonSerializer.Serialize(@event, Options);

    public static RunEvent Deserialize(string json) =>
        JsonSerializer.Deserialize<RunEvent>(json, Options)
        ?? throw new JsonException("Event JSON deserialized to null.");

    /// <summary>The "type" discriminator of a serialized event, e.g. "run_started".</summary>
    public static string TypeOf(string eventJson)
    {
        using var doc = JsonDocument.Parse(eventJson);
        return doc.RootElement.GetProperty("type").GetString()
            ?? throw new JsonException("Event has no type discriminator.");
    }
}
