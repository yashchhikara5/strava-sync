using System.Text;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.SQS;
using StravaSync.Core;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace StravaSync.Webhook;

/// <summary>
/// Public webhook behind a Lambda Function URL.
/// GET  /webhooks/strava  - Strava subscription handshake.
/// POST /webhooks/strava  - activity events; pushed to SQS and answered fast.
/// </summary>
public class Function
{
    private const string Path = "/webhooks/strava";
    private readonly IEventQueue _queue;
    private readonly long _athleteId;
    private readonly string _verifyToken;

    public Function() : this(
        new SqsEventQueue(new AmazonSQSClient(), Require("QUEUE_URL")),
        long.Parse(Require("STRAVA_ATHLETE_ID")),
        Require("STRAVA_VERIFY_TOKEN"))
    {
    }

    public Function(IEventQueue queue, long athleteId, string verifyToken)
    {
        _queue = queue;
        _athleteId = athleteId;
        _verifyToken = verifyToken;
    }

    public async Task<APIGatewayHttpApiV2ProxyResponse> FunctionHandler(
        APIGatewayHttpApiV2ProxyRequest request, ILambdaContext context)
    {
        var path = request.RawPath ?? "";
        if (!path.TrimEnd('/').Equals(Path, StringComparison.OrdinalIgnoreCase) &&
            !(request.RequestContext?.Http?.Path ?? "").TrimEnd('/').Equals(Path, StringComparison.OrdinalIgnoreCase))
        {
            return Text(404, "not found");
        }

        var method = (request.RequestContext?.Http?.Method ?? "").ToUpperInvariant();

        if (method == "GET")
        {
            var query = ParseQuery(request.RawQueryString ?? "");
            query.TryGetValue("hub.mode", out var mode);
            query.TryGetValue("hub.verify_token", out var token);
            query.TryGetValue("hub.challenge", out var challenge);
            var result = WebhookService.Verify(mode, token, challenge, _verifyToken);
            context.Logger.LogLine($"Webhook handshake: {result.StatusCode}");
            return new APIGatewayHttpApiV2ProxyResponse
            {
                StatusCode = result.StatusCode,
                Headers = new Dictionary<string, string> { ["content-type"] = result.ContentType },
                Body = result.Body,
            };
        }

        if (method == "POST")
        {
            var body = request.Body ?? "";
            if (request.IsBase64Encoded)
            {
                body = Encoding.UTF8.GetString(Convert.FromBase64String(body));
            }

            var decision = WebhookService.Evaluate(StravaEvent.FromJson(body), _athleteId);
            if (!decision.Accepted || decision.Message is null)
            {
                context.Logger.LogLine($"Webhook ignored: {decision.Reason}");
                return Text(200, "ignored");
            }

            await _queue.SendAsync(decision.Message, CancellationToken.None);
            context.Logger.LogLine($"Queued {decision.Message.AspectType} for activity {decision.Message.ObjectId}");
            return Text(200, "queued");
        }

        return Text(405, "method not allowed");
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in raw.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(split[0].Replace('+', ' '));
            var value = split.Length > 1 ? Uri.UnescapeDataString(split[1].Replace('+', ' ')) : "";
            result[key] = value;
        }

        return result;
    }

    private static APIGatewayHttpApiV2ProxyResponse Text(int status, string text) => new()
    {
        StatusCode = status,
        Headers = new Dictionary<string, string> { ["content-type"] = "text/plain" },
        Body = text,
    };

    private static string Require(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Environment variable {name} is not set");
}

public sealed class SqsEventQueue : IEventQueue
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly IAmazonSQS _sqs;
    private readonly string _queueUrl;

    public SqsEventQueue(IAmazonSQS sqs, string queueUrl)
    {
        _sqs = sqs;
        _queueUrl = queueUrl;
    }

    public async Task SendAsync(QueueMessage message, CancellationToken cancellationToken)
    {
        await _sqs.SendMessageAsync(
            new Amazon.SQS.Model.SendMessageRequest
            {
                QueueUrl = _queueUrl,
                MessageBody = JsonSerializer.Serialize(message, Json),
            },
            cancellationToken);
    }
}
