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
    [JsonPropertyName("event_time")] public long EventTime { get; init; }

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

/// <summary>
/// One activity from GET /athlete/activities or GET /activities/{id}.
/// Only the fields the portfolio uses are kept. The activity name is
/// deliberately not stored: names can contain locations and people, and
/// nothing on the site displays them.
/// </summary>
public sealed record StravaActivity
{
    [JsonPropertyName("id")] public long Id { get; init; }
    [JsonPropertyName("type")] public string Type { get; init; } = "";
    [JsonPropertyName("sport_type")] public string? SportType { get; init; }
    [JsonPropertyName("distance")] public double DistanceMeters { get; init; }
    [JsonPropertyName("moving_time")] public int MovingTimeSeconds { get; init; }
    [JsonPropertyName("total_elevation_gain")] public double TotalElevationGainMeters { get; init; }
    [JsonPropertyName("start_date_local")] public DateTime StartDateLocal { get; init; }
}

/// <summary>
/// What the portfolio site reads from /strava.json. The site renders
/// <see cref="Stats"/> and <see cref="UpdatedAt"/>; <see cref="Cards"/> stays
/// as a human-readable summary of the same numbers (useful as accessible
/// text or a fallback), so the file still makes sense on its own.
/// </summary>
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

    // Additive fields (2026-12 hardening). Older site code ignores them.
    /// <summary>Sessions this year that are not run/ride/strength (swim, yoga, workout...).</summary>
    [JsonPropertyName("other_sessions")] public int OtherSessions { get; init; }
    /// <summary>Run + ride elevation gain, all time, metres.</summary>
    [JsonPropertyName("elevation_gain_m")] public double ElevationGainM { get; init; }
    /// <summary>Run + ride elevation gain this year, metres.</summary>
    [JsonPropertyName("elevation_gain_m_this_year")] public double ElevationGainMThisYear { get; init; }
    /// <summary>Consecutive days with at least one activity, ending today or yesterday (athlete local time).</summary>
    [JsonPropertyName("current_streak_days")] public int CurrentStreakDays { get; init; }
    [JsonPropertyName("latest_activity")] public LatestActivity? LatestActivity { get; init; }
}

/// <summary>The most recent activity, without its name (privacy).</summary>
public sealed record LatestActivity
{
    /// <summary>run, ride, strength or other.</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("sport_type")] public string SportType { get; init; } = "";
    [JsonPropertyName("distance_km")] public double DistanceKm { get; init; }
    [JsonPropertyName("moving_seconds")] public int MovingSeconds { get; init; }
    /// <summary>Athlete-local start, yyyy-MM-ddTHH:mm:ss.</summary>
    [JsonPropertyName("start_date_local")] public string StartDateLocal { get; init; } = "";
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

    /// <summary>
    /// True when an already-published payload carries the same content as
    /// <paramref name="payload"/>, ignoring the updated_at timestamp. Lets
    /// the publisher skip no-op writes on duplicate events.
    /// </summary>
    public static bool IsSameExceptUpdatedAt(string? existingJson, CardPayload payload)
    {
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            return false;
        }

        try
        {
            var existing = JsonSerializer.Deserialize<CardPayload>(existingJson, Options);
            return existing is not null &&
                   Serialize(existing with { UpdatedAt = "" }) == Serialize(payload with { UpdatedAt = "" });
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>A Strava API failure, classified so callers can retry or drop the message.</summary>
public sealed class StravaApiException : Exception
{
    public StravaApiException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    /// <summary>429 and 5xx are worth an SQS redelivery; other 4xx will fail the same way every time.</summary>
    public bool IsRetryable => StatusCode == 429 || StatusCode >= 500;
}
