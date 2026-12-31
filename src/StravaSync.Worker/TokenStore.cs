using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;

namespace StravaSync.Worker;

/// <summary>Tokens as persisted between Lambda containers.</summary>
public sealed record StoredTokens(string RefreshToken, string? AccessToken, DateTimeOffset AccessExpiresAt);

/// <summary>
/// Persistence for the Strava tokens. The access token is stored alongside
/// the refresh token so a cold start usually reuses it instead of
/// refreshing (and rotating the refresh token) on every container start.
/// </summary>
public interface ITokenStore
{
    Task<StoredTokens> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(StoredTokens tokens, CancellationToken cancellationToken);
}

/// <summary>
/// SSM Parameter Store implementation: /strava-sync/refresh-token,
/// /strava-sync/access-token and /strava-sync/access-token-expires-at
/// (SecureStrings). The access-token parameters are created on first
/// refresh, so a missing one simply means "no reusable access token yet".
/// </summary>
public sealed class SsmTokenStore : ITokenStore
{
    private readonly IAmazonSimpleSystemsManagement _ssm;

    public SsmTokenStore(IAmazonSimpleSystemsManagement ssm) => _ssm = ssm;

    public async Task<StoredTokens> LoadAsync(CancellationToken cancellationToken)
    {
        var response = await _ssm.GetParametersAsync(
            new GetParametersRequest
            {
                Names = new List<string>
                {
                    SecretsProvider.Prefix + "refresh-token",
                    SecretsProvider.Prefix + "access-token",
                    SecretsProvider.Prefix + "access-token-expires-at",
                },
                WithDecryption = true,
            },
            cancellationToken);

        var map = response.Parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        string? Get(string key) =>
            map.TryGetValue(SecretsProvider.Prefix + key, out var value) && value.Length > 0 ? value : null;

        var refresh = Get("refresh-token")
            ?? throw new InvalidOperationException(
                $"SSM parameter {SecretsProvider.Prefix}refresh-token is missing");
        var expires = long.TryParse(
            Get("access-token-expires-at"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
            ? DateTimeOffset.FromUnixTimeSeconds(epoch)
            : DateTimeOffset.MinValue;
        return new StoredTokens(refresh, Get("access-token"), expires);
    }

    public async Task SaveAsync(StoredTokens tokens, CancellationToken cancellationToken)
    {
        // Refresh token first: if the process dies between writes, the
        // stored refresh token is the one Strava will accept, and a stale
        // access token just triggers one extra refresh.
        await PutAsync("refresh-token", tokens.RefreshToken, cancellationToken);
        if (tokens.AccessToken is not null)
        {
            await PutAsync("access-token", tokens.AccessToken, cancellationToken);
            await PutAsync(
                "access-token-expires-at",
                tokens.AccessExpiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                cancellationToken);
        }
    }

    private Task PutAsync(string key, string value, CancellationToken cancellationToken) =>
        _ssm.PutParameterAsync(
            new PutParameterRequest
            {
                Name = SecretsProvider.Prefix + key,
                Value = value,
                Type = ParameterType.SecureString,
                Overwrite = true,
            },
            cancellationToken);
}

/// <summary>
/// Cross-container lock guarding a token refresh, so two containers can
/// never refresh with the same refresh token and invalidate each other.
/// </summary>
public interface IRefreshLock
{
    /// <summary>True if acquired. An expired lock may be stolen.</summary>
    Task<bool> TryAcquireAsync(string owner, TimeSpan ttl, CancellationToken cancellationToken);

    /// <summary>Best-effort release; only the owner can release.</summary>
    Task ReleaseAsync(string owner, CancellationToken cancellationToken);
}

/// <summary>
/// DynamoDB conditional-write lock in the activities table under
/// pk = "locks", sk = "strava-token-refresh". The activity list query only
/// reads pk = "activities", so reconcile/publish never see the lock item.
/// </summary>
public sealed class DynamoRefreshLock : IRefreshLock
{
    internal const string Partition = "locks";
    internal const string SortKey = "strava-token-refresh";

    private readonly IAmazonDynamoDB _db;
    private readonly string _table;

    public DynamoRefreshLock(IAmazonDynamoDB db, string tableName)
    {
        _db = db;
        _table = tableName;
    }

    public async Task<bool> TryAcquireAsync(string owner, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        try
        {
            await _db.PutItemAsync(
                new PutItemRequest
                {
                    TableName = _table,
                    Item = LockItem(owner, now + (long)ttl.TotalSeconds),
                    ConditionExpression = "attribute_not_exists(pk) OR expiresAt < :now",
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                    {
                        [":now"] = new() { N = now.ToString(CultureInfo.InvariantCulture) },
                    },
                },
                cancellationToken);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public async Task ReleaseAsync(string owner, CancellationToken cancellationToken)
    {
        try
        {
            await _db.DeleteItemAsync(
                new DeleteItemRequest
                {
                    TableName = _table,
                    Key = Key(),
                    ConditionExpression = "owner = :owner",
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                    {
                        [":owner"] = new() { S = owner },
                    },
                },
                cancellationToken);
        }
        catch (ConditionalCheckFailedException)
        {
            // Already stolen after expiry or released; nothing to do.
        }
    }

    internal static Dictionary<string, AttributeValue> LockItem(string owner, long expiresAtEpoch) =>
        new()
        {
            ["pk"] = new() { S = Partition },
            ["sk"] = new() { S = SortKey },
            ["owner"] = new() { S = owner },
            ["expiresAt"] = new() { N = expiresAtEpoch.ToString(CultureInfo.InvariantCulture) },
        };

    private static Dictionary<string, AttributeValue> Key() =>
        new()
        {
            ["pk"] = new() { S = Partition },
            ["sk"] = new() { S = SortKey },
        };
}
