using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>
/// Stores one item per Strava activity in DynamoDB (pk = "activities",
/// sk = activity id). Deletes leave a tombstone item (deleted = true)
/// stamped with the webhook event time, so an older redelivered
/// create/update cannot resurrect the activity. Only the fields the
/// formatter uses are stored; in particular the activity name is not.
/// </summary>
public sealed class DynamoActivityStore : IActivityStore
{
    private const string Partition = "activities";

    // "type" is a DynamoDB reserved word, hence the #type alias.
    private const string Projection =
        "activityId, #type, sportType, distanceMeters, movingTimeSeconds, " +
        "totalElevationGainMeters, startDateLocal, lastEventTime, deleted";

    private readonly IAmazonDynamoDB _db;
    private readonly string _table;

    public DynamoActivityStore(IAmazonDynamoDB db, string tableName)
    {
        _db = db;
        _table = tableName;
    }

    public async Task UpsertAsync(StravaActivity activity, long eventTime, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(
            new PutItemRequest { TableName = _table, Item = ToItem(activity, eventTime) },
            cancellationToken);
    }

    public async Task DeleteAsync(long activityId, long eventTime, CancellationToken cancellationToken)
    {
        await _db.PutItemAsync(
            new PutItemRequest { TableName = _table, Item = TombstoneItem(activityId, eventTime) },
            cancellationToken);
    }

    public async Task<long?> GetLastEventTimeAsync(long activityId, CancellationToken cancellationToken)
    {
        var response = await _db.GetItemAsync(
            new GetItemRequest
            {
                TableName = _table,
                Key = Key(activityId),
                ProjectionExpression = "lastEventTime",
            },
            cancellationToken);

        return response.Item is { Count: > 0 } &&
               response.Item.TryGetValue("lastEventTime", out var value) &&
               long.TryParse(value.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var last)
            ? last
            : null;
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
                    ExpressionAttributeNames = new Dictionary<string, string> { ["#type"] = "type" },
                    ProjectionExpression = Projection,
                    ExclusiveStartKey = startKey,
                },
                cancellationToken);

            foreach (var item in response.Items)
            {
                if (FromItem(item) is { } activity)
                {
                    result.Add(activity);
                }
            }

            startKey = response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null;
        }
        while (startKey is not null);

        return result;
    }

    // Mapping is static and internal so tests can cover it without AWS.

    internal static Dictionary<string, AttributeValue> ToItem(StravaActivity activity, long eventTime) =>
        new()
        {
            ["pk"] = S(Partition),
            ["sk"] = S(activity.Id.ToString(CultureInfo.InvariantCulture)),
            ["activityId"] = N(activity.Id.ToString(CultureInfo.InvariantCulture)),
            ["type"] = S(activity.Type),
            ["sportType"] = S(activity.SportType ?? ""),
            ["distanceMeters"] = N(activity.DistanceMeters.ToString("R", CultureInfo.InvariantCulture)),
            ["movingTimeSeconds"] = N(activity.MovingTimeSeconds.ToString(CultureInfo.InvariantCulture)),
            ["totalElevationGainMeters"] = N(activity.TotalElevationGainMeters.ToString("R", CultureInfo.InvariantCulture)),
            ["startDateLocal"] = S(activity.StartDateLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
            ["lastEventTime"] = N(eventTime.ToString(CultureInfo.InvariantCulture)),
            ["deleted"] = new AttributeValue { BOOL = false },
        };

    internal static Dictionary<string, AttributeValue> TombstoneItem(long activityId, long eventTime) =>
        new()
        {
            ["pk"] = S(Partition),
            ["sk"] = S(activityId.ToString(CultureInfo.InvariantCulture)),
            ["activityId"] = N(activityId.ToString(CultureInfo.InvariantCulture)),
            ["lastEventTime"] = N(eventTime.ToString(CultureInfo.InvariantCulture)),
            ["deleted"] = new AttributeValue { BOOL = true },
        };

    /// <summary>Returns null for tombstones. Tolerates legacy items written before elevation/event-time existed.</summary>
    internal static StravaActivity? FromItem(Dictionary<string, AttributeValue> item)
    {
        if (item.TryGetValue("deleted", out var deleted) && deleted.BOOL == true)
        {
            return null;
        }

        return new StravaActivity
        {
            Id = long.Parse(item["activityId"].N, CultureInfo.InvariantCulture),
            Type = item["type"].S,
            SportType = item.TryGetValue("sportType", out var sport) && sport.S.Length > 0 ? sport.S : null,
            DistanceMeters = double.Parse(item["distanceMeters"].N, CultureInfo.InvariantCulture),
            MovingTimeSeconds = int.Parse(item["movingTimeSeconds"].N, CultureInfo.InvariantCulture),
            TotalElevationGainMeters = item.TryGetValue("totalElevationGainMeters", out var elevation)
                ? double.Parse(elevation.N, CultureInfo.InvariantCulture)
                : 0,
            StartDateLocal = DateTime.ParseExact(
                item["startDateLocal"].S, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None),
        };
    }

    private static Dictionary<string, AttributeValue> Key(long activityId) =>
        new()
        {
            ["pk"] = S(Partition),
            ["sk"] = S(activityId.ToString(CultureInfo.InvariantCulture)),
        };

    private static AttributeValue S(string value) => new() { S = value };
    private static AttributeValue N(string value) => new() { N = value };
}
