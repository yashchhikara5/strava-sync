using Amazon.S3;
using Amazon.S3.Model;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>
/// Writes the portfolio file (strava.json) to the site bucket. Skips the
/// write when the published file already carries the same content
/// (ignoring updated_at), so duplicate webhook events do not churn S3 or
/// the CDN. Reconcile forces the write, which keeps updated_at useful as
/// a heartbeat for the staleness alarm.
/// </summary>
public sealed class S3CardPublisher : ICardPublisher
{
    public const string Key = "strava.json";

    private readonly IAmazonS3 _s3;
    private readonly string _bucket;

    public S3CardPublisher(IAmazonS3 s3, string bucket)
    {
        _s3 = s3;
        _bucket = bucket;
    }

    public async Task<bool> PublishAsync(CardPayload payload, bool force, CancellationToken cancellationToken)
    {
        if (!force && CardPayloadJson.IsSameExceptUpdatedAt(await ReadCurrentAsync(cancellationToken), payload))
        {
            return false;
        }

        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _bucket,
                Key = Key,
                ContentBody = CardPayloadJson.Serialize(payload),
                ContentType = "application/json",
                // The file changes a few times a week. Five minutes of CDN
                // caching keeps it fresh enough without every visitor
                // bypassing the cache. The website fetch should drop its
                // cache-buster to match (website-side change).
                Headers = { CacheControl = "public, max-age=300" },
            },
            cancellationToken);
        return true;
    }

    private async Task<string?> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _s3.GetObjectAsync(_bucket, Key, cancellationToken);
            using var reader = new StreamReader(response.ResponseStream);
            return await reader.ReadToEndAsync(cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "NoSuchKey" or "404")
        {
            return null;
        }
    }
}
