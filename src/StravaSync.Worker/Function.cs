using System.Text.Json;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.Serialization.SystemTextJson;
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
        : this(FunctionFactory.CreateFromEnvironment())
    {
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
