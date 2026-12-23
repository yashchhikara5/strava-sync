using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StravaSync.Core;

public sealed record WebhookResponse(int StatusCode, string ContentType, string Body);

public sealed record QueueMessage
{
    public string AspectType { get; init; } = "";
    public long ObjectId { get; init; }
    public long OwnerId { get; init; }
    public long EventTime { get; init; }
}

public sealed record WebhookDecision(bool Accepted, string Reason, QueueMessage? Message = null);

/// <summary>Logic behind the public Strava webhook endpoint.</summary>
public sealed class WebhookService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>GET handshake: Strava checks the callback URL before it creates a subscription.</summary>
    public static WebhookResponse Verify(string? mode, string? token, string? challenge, string expectedToken)
    {
        if (!FixedTimeEquals(mode ?? "", "subscribe") ||
            expectedToken.Length == 0 ||
            !FixedTimeEquals(token ?? "", expectedToken) ||
            string.IsNullOrEmpty(challenge))
        {
            return new WebhookResponse(403, "application/json", "{\"error\":\"forbidden\"}");
        }

        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["hub.challenge"] = challenge }, Json);
        return new WebhookResponse(200, "application/json", body);
    }

    /// <summary>POST event: accept only our athlete's activity create, update and delete events.</summary>
    public static WebhookDecision Evaluate(StravaEvent? evt, long allowedAthleteId)
    {
        if (evt is null)
        {
            return new WebhookDecision(false, "bad-json");
        }

        if (!string.Equals(evt.ObjectType, "activity", StringComparison.OrdinalIgnoreCase))
        {
            return new WebhookDecision(false, "not-an-activity");
        }

        if (evt.OwnerId != allowedAthleteId)
        {
            return new WebhookDecision(false, "other-athlete");
        }

        if (evt.AspectType is not ("create" or "update" or "delete"))
        {
            return new WebhookDecision(false, "unknown-aspect");
        }

        return new WebhookDecision(true, "accepted", new QueueMessage
        {
            AspectType = evt.AspectType,
            ObjectId = evt.ObjectId,
            OwnerId = evt.OwnerId,
            EventTime = evt.EventTime,
        });
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var left = Encoding.UTF8.GetBytes(a);
        var right = Encoding.UTF8.GetBytes(b);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}
