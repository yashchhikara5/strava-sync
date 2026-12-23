using System.Text.Json;
using System.Text.Json.Serialization;

namespace StravaSync.Core;

/// <summary>Webhook event posted by Strava. It carries ids only, never the activity.</summary>
public sealed record StravaEvent
{
    [JsonPropertyName("object_type")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("object_id")] public long ObjectId { get; init; }
    [JsonPropertyName("aspect_type")] public string AspectType { get; init; } = "";
    [JsonPropertyName("owner_id")] public long OwnerId { get; init; }
    [JsonPropertyName("subscription_id")] public long SubscriptionId { get; init; }
    [JsonPropertyName("event_time")] public long EventTime { get; init; }
    [JsonPropertyName("updates")] public Dictionary<string, JsonElement>? Updates { get; init; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static StravaEvent? FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<StravaEvent>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One Activity from GET /athlete/activities or GET /activities/{id}.</summary>
public sealed record StravaActivity
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("sport_type")] public string? SportType { get; init; }
    [JsonPropertyName("distance")] public double DistanceMeters { get; init; }
    [JsonPropertyName("moving_time")] public int MovingTimeSeconds { get; init; }
    [JsonPropertyName("start_date_local")] public DateTime StartDateLocal { get; init; }
    [JsonPropertyName("start_date")] public DateTimeOffset StartDate { get; init; }
}

/// <summary>What the portfolio site reads from /strava.json.</summary>
public sealed record CardPayload
{
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; init; } = "";
    [JsonPropertyName("source")] public string Source { get; init; } = "strava";
    [JsonPropertyName("cards")] public Dictionary<string, string> Cards { get; init; } = new();
}

public static class CardPayloadJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(CardPayload payload) => JsonSerializer.Serialize(payload, Options) + "\n";
}
