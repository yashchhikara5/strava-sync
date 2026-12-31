using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;

namespace StravaSync.Worker;

public sealed record StravaSecrets(string ClientId, string ClientSecret);

/// <summary>
/// Reads the Strava app credentials from SSM Parameter Store
/// (SecureString). The tokens live in <see cref="SsmTokenStore"/>.
/// </summary>
public static class SecretsProvider
{
    public const string Prefix = "/strava-sync/";

    public static async Task<StravaSecrets> LoadAsync(IAmazonSimpleSystemsManagement ssm, CancellationToken cancellationToken = default)
    {
        var response = await ssm.GetParametersAsync(
            new GetParametersRequest
            {
                Names = new List<string>
                {
                    Prefix + "client-id",
                    Prefix + "client-secret",
                },
                WithDecryption = true,
            },
            cancellationToken);

        var map = response.Parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        string Get(string key) =>
            map.TryGetValue(Prefix + key, out var value) && value.Length > 0
                ? value
                : throw new InvalidOperationException($"SSM parameter {Prefix}{key} is missing");

        return new StravaSecrets(Get("client-id"), Get("client-secret"));
    }

}
