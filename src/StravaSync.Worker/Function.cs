using System.Text.Json;
using Amazon.Lambda.Core;
using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.Serialization.SystemTextJson;
using StravaSync.Core;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace StravaSync.Worker;

/// <summary>
/// SQS-triggered worker. Each message is one Strava webhook event; the
/// batch is applied first and strava.json is published once at the end.
/// An invoke with no SQS records (manual, or the scheduled EventBridge
/// schedule) reconciles everything from Strava.
/// </summary>
public class Function
{
    /// <summary>
    /// Logged after every successful publish/reconcile. A CloudWatch metric
    /// filter turns this into the heartbeat the staleness alarm watches.
    /// </summary>
    public const string HeartbeatMarker = "STRAVA_SYNC_HEARTBEAT";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly Lazy<Task<EventProcessor>> _processor;

    public Function()
        : this(() => FunctionFactory.CreateFromEnvironmentAsync(Console.WriteLine))
    {
    }

    public Function(Func<Task<EventProcessor>> processorFactory)
    {
        // Secrets load on first invoke, not in the constructor: no
        // sync-over-async on the cold-start path. Reserved concurrency 1
        // means this Lazy is only ever raced by one invocation at a time.
        _processor = new Lazy<Task<EventProcessor>>(processorFactory);
    }

    public Function(EventProcessor processor)
        : this(() => Task.FromResult(processor))
    {
    }

    public async Task<SQSBatchResponse> FunctionHandler(SQSEvent evt, ILambdaContext context)
    {
        var processor = await _processor.Value;
        var records = evt?.Records ?? new List<SQSEvent.SQSMessage>();

        if (records.Count == 0)
        {
            context.Logger.LogLine("Reconcile: loading all activities from Strava");
            await processor.ReconcileAsync(DateTime.UtcNow);
            context.Logger.LogLine($"Reconcile done {HeartbeatMarker}");
            return new SQSBatchResponse { BatchItemFailures = new List<SQSBatchResponse.BatchItemFailure>() };
        }

        var messages = new List<QueueMessage>(records.Count);
        var failures = new List<SQSBatchResponse.BatchItemFailure>();
        var parseableIndexes = new List<int>();

        for (var i = 0; i < records.Count; i++)
        {
            try
            {
                var message = JsonSerializer.Deserialize<QueueMessage>(records[i].Body, Json)
                    ?? throw new InvalidOperationException("Empty SQS message");
                messages.Add(message);
                parseableIndexes.Add(i);
            }
            catch (Exception ex)
            {
                // Unparseable bodies will never parse on redelivery either,
                // but returning them as failures lets the DLQ keep a copy
                // for inspection instead of silently dropping them.
                context.Logger.LogError($"Message {records[i].MessageId} is not a queue message: {ex.Message}");
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = records[i].MessageId });
            }
        }

        if (messages.Count > 0)
        {
            var failed = await processor.ProcessBatchAsync(messages, DateTime.UtcNow);
            foreach (var index in failed)
            {
                var record = records[parseableIndexes[index]];
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }

            if (failed.Count < messages.Count)
            {
                context.Logger.LogLine(
                    $"Processed {messages.Count - failed.Count}/{messages.Count} messages {HeartbeatMarker}");
            }
        }

        return new SQSBatchResponse { BatchItemFailures = failures };
    }
}
