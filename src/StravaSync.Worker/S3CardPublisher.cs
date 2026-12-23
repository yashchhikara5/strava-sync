using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>Writes the portfolio file (strava.json) to the site bucket.</summary>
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

    public async Task PublishAsync(CardPayload payload, CancellationToken cancellationToken)
    {
        await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _bucket,
                Key = Key,
                ContentBody = CardPayloadJson.Serialize(payload),
                ContentType = "application/json",
                Headers = { CacheControl = "public, max-age=0, must-revalidate" },
            },
            cancellationToken);
    }
}
