using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using StravaSync.Core;

namespace StravaSync.Webhook;

/// <summary>SQS implementation of <see cref="IEventQueue"/>.</summary>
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
            new SendMessageRequest
            {
                QueueUrl = _queueUrl,
                MessageBody = JsonSerializer.Serialize(message, Json),
            },
            cancellationToken);
    }
}