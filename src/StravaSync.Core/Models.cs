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
    [JsonPropertyName("stats")] public StravaStats? Stats { get; init; }
}

/// <summary>Numbers the portfolio uses for the big counters and the 12-week chart.</summary>
public sealed record StravaStats
{
    [JsonPropertyName("year")] public int Year { get; init; }
    [JsonPropertyName("strength_sessions")] public int StrengthSessions { get; init; }
    [JsonPropertyName("strength_seconds")] public int StrengthSeconds { get; init; }
    [JsonPropertyName("runs")] public int Runs { get; init; }
    [JsonPropertyName("run_km")] public double RunKm { get; init; }
    [JsonPropertyName("run_km_this_year")] public double RunKmThisYear { get; init; }
    [JsonPropertyName("rides")] public int Rides { get; init; }
    [JsonPropertyName("ride_km")] public double RideKm { get; init; }
    [JsonPropertyName("best_efforts")] public IReadOnlyList<BestEffort> BestEfforts { get; init; } = [];
    [JsonPropertyName("weeks")] public IReadOnlyList<WeekStat> Weeks { get; init; } = [];
}

public sealed record BestEffort
{
    [JsonPropertyName("label")] public string Label { get; init; } = "";
    [JsonPropertyName("time")] public string Time { get; init; } = "";
}

/// <summary>One week of training. Start is the Monday of the week.</summary>
public sealed record WeekStat
{
    [JsonPropertyName("start")] public string Start { get; init; } = "";
    [JsonPropertyName("runs")] public int Runs { get; init; }
    [JsonPropertyName("rides")] public int Rides { get; init; }
    [JsonPropertyName("strength")] public int Strength { get; init; }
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
