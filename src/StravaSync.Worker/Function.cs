using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using StravaSync.Core;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace StravaSync.Worker;

/// <summary>
/// SQS-triggered worker. Each message is one Strava webhook event.
/// A manual invoke with an empty payload loads every activity from Strava (backfill).
/// </summary>
public class Function
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly EventProcessor _processor;

    public Function()
    {
        var region = Environment.GetEnvironmentVariable("AWS_REGION");
        var ssm = new AmazonSimpleSystemsManagementClient();
        var secrets = SecretsProvider.LoadAsync(ssm).GetAwaiter().GetResult();

        var http = new HttpClient { BaseAddress = new Uri("https://www.strava.com/api/v3/") };
        var strava = new StravaApiClient(
            http,
            secrets.ClientId,
            secrets.ClientSecret,
            secrets.RefreshToken,
            (newToken, ct) => SecretsProvider.SaveRefreshTokenAsync(ssm, newToken, ct));

        var store = new DynamoActivityStore(
            new AmazonDynamoDBClient(),
            Environment.GetEnvironmentVariable("TABLE_NAME") ?? throw new InvalidOperationException("TABLE_NAME is not set"));

        var publisher = new S3CardPublisher(
            new AmazonS3Client(),
            Environment.GetEnvironmentVariable("SITE_BUCKET") ?? throw new InvalidOperationException("SITE_BUCKET is not set"));

        _processor = new EventProcessor(strava, store, publisher);
    }

    public Function(EventProcessor processor)
    {
        _processor = processor;
    }

    public async Task<SQSBatchResponse> FunctionHandler(SQSEvent evt, ILambdaContext context)
    {
        var failures = new List<SQSBatchResponse.BatchItemFailure>();
        var records = evt?.Records ?? new List<SQSEvent.SQSMessage>();

        if (records.Count == 0)
        {
            context.Logger.LogLine("Reconcile: loading all activities from Strava");
            await _processor.ReconcileAsync(DateTime.UtcNow);
            context.Logger.LogLine("Reconcile done");
            return new SQSBatchResponse { BatchItemFailures = failures };
        }

        foreach (var record in records)
        {
            try
            {
                var message = JsonSerializer.Deserialize<QueueMessage>(record.Body, Json)
                    ?? throw new InvalidOperationException("Empty SQS message");
                await _processor.ProcessAsync(message, DateTime.UtcNow);
                context.Logger.LogLine($"Processed {message.AspectType} for activity {message.ObjectId}");
            }
            catch (Exception ex)
            {
                // Return only failed items so SQS retries them and the DLQ catches repeats.
                context.Logger.LogError($"Message {record.MessageId} failed: {ex.Message}");
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }
        }

        return new SQSBatchResponse { BatchItemFailures = failures };
    }
}
