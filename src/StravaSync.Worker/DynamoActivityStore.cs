using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>Stores one item per Strava activity in DynamoDB (pk = "activities", sk = activity id).</summary>
public sealed class DynamoActivityStore : IActivityStore
{
    private const string Partition = "activities";
    private readonly IAmazonDynamoDB _db;
    private readonly string _table;

    public DynamoActivityStore(IAmazonDynamoDB db, string tableName)
    {
        _db = db;
        _table = tableName;
    }

    public async Task UpsertAsync(StravaActivity activity, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(
            new PutItemRequest
            {
                TableName = _table,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S(Partition),
                    ["sk"] = S(activity.Id.ToString(CultureInfo.InvariantCulture)),
                    ["activityId"] = N(activity.Id.ToString(CultureInfo.InvariantCulture)),
                    ["name"] = S(activity.Name),
                    ["type"] = S(activity.Type),
                    ["sportType"] = S(activity.SportType ?? ""),
                    ["distanceMeters"] = N(activity.DistanceMeters.ToString("R", CultureInfo.InvariantCulture)),
                    ["movingTimeSeconds"] = N(activity.MovingTimeSeconds.ToString(CultureInfo.InvariantCulture)),
                    ["startDateLocal"] = S(activity.StartDateLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
                    ["startDate"] = S(activity.StartDate.ToString("O", CultureInfo.InvariantCulture)),
                },
            },
            cancellationToken);
    }

    public async Task DeleteAsync(long activityId, CancellationToken cancellationToken)
    {
        await _db.DeleteItemAsync(
            new DeleteItemRequest
            {
                TableName = _table,
                Key = new Dictionary<string, AttributeValue>
                {
                    ["pk"] = S(Partition),
                    ["sk"] = S(activityId.ToString(CultureInfo.InvariantCulture)),
                },
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<StravaActivity>> ListAsync(CancellationToken cancellationToken)
    {
        var result = new List<StravaActivity>();
        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var response = await _db.QueryAsync(
                new QueryRequest
                {
                    TableName = _table,
                    KeyConditionExpression = "pk = :pk",
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":pk"] = S(Partition) },
                    ExclusiveStartKey = startKey,
                },
                cancellationToken);

            foreach (var item in response.Items)
            {
                result.Add(new StravaActivity
                {
                    Id = long.Parse(item["activityId"].N, CultureInfo.InvariantCulture),
                    Name = item["name"].S,
                    Type = item["type"].S,
                    SportType = item.TryGetValue("sportType", out var sport) ? sport.S : null,
                    DistanceMeters = double.Parse(item["distanceMeters"].N, CultureInfo.InvariantCulture),
                    MovingTimeSeconds = int.Parse(item["movingTimeSeconds"].N, CultureInfo.InvariantCulture),
                    StartDateLocal = DateTime.ParseExact(item["startDateLocal"].S, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None),
                    StartDate = DateTimeOffset.Parse(item["startDate"].S, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                });
            }

            startKey = response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null;
        }
        while (startKey is not null);

        return result;
    }

    private static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue N(string value) => new() { N = value };
}
