using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>Builds the worker processor from AWS clients and settings.</summary>
public static class FunctionFactory
{
    /// <summary>Creates the event processor used by the Lambda handler.</summary>
    public static EventProcessor Create(
        IAmazonDynamoDB db,
        IAmazonS3 s3,
        IAmazonSimpleSystemsManagement ssm,
        string tableName,
        string siteBucket)
    {
        var secrets = SecretsProvider.LoadAsync(ssm).GetAwaiter().GetResult();
        var http = new HttpClient { BaseAddress = new Uri("https://www.strava.com/api/v3/") };
        var strava = new StravaApiClient(
            http,
            secrets.ClientId,
            secrets.ClientSecret,
            secrets.RefreshToken,
            (newToken, ct) => SecretsProvider.SaveRefreshTokenAsync(ssm, newToken, ct));

        var store = new DynamoActivityStore(db, tableName);
        var publisher = new S3CardPublisher(s3, siteBucket);
        return new EventProcessor(strava, store, publisher);
    }

    /// <summary>Creates the processor from Lambda environment settings.</summary>
    public static EventProcessor CreateFromEnvironment()
    {
        var ssm = new AmazonSimpleSystemsManagementClient();
        return Create(
            new AmazonDynamoDBClient(),
            new AmazonS3Client(),
            ssm,
            AppConfig.Required("TABLE_NAME"),
            AppConfig.Required("SITE_BUCKET"));
    }
}