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

    /// <summary>Reads an event; one that cannot be read (a type from a newer version, damaged JSON) comes back as <see cref="UnknownEvent"/>.</summary>
    public static RunEvent Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<RunEvent>(json, Options) ?? Unknown(json);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return Unknown(json);
        }
    }

    private static UnknownEvent Unknown(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new UnknownEvent
            {
                RunId = Text("run_id") ?? "",
                Type = Text("type") ?? "unreadable",
                EventId = Guid.TryParse(Text("event_id"), out var id) ? id : Guid.NewGuid(),
                OccurredAt = DateTimeOffset.TryParse(Text("occurred_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : DateTimeOffset.MinValue,
            };
        }
        catch (JsonException)
        {
            return new UnknownEvent { RunId = "", Type = "unreadable", OccurredAt = DateTimeOffset.MinValue };
        }
    }

    /// <summary>The "type" discriminator of a serialized event, e.g. "run_started".</summary>
    public static string TypeOf(string eventJson)
    {
        using var doc = JsonDocument.Parse(eventJson);
        return doc.RootElement.GetProperty("type").GetString()
            ?? throw new JsonException("Event has no type discriminator.");
    }
}
