using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;

namespace StravaSync.Worker;

public sealed record StravaSecrets(string ClientId, string ClientSecret, string RefreshToken);

/// <summary>Reads the Strava connection secrets from SSM Parameter Store (SecureString).</summary>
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
                    Prefix + "refresh-token",
                },
                WithDecryption = true,
            },
            cancellationToken);

        var map = response.Parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        string Get(string key) =>
            map.TryGetValue(Prefix + key, out var value) && value.Length > 0
                ? value
                : throw new InvalidOperationException($"SSM parameter {Prefix}{key} is missing");

        return new StravaSecrets(Get("client-id"), Get("client-secret"), Get("refresh-token"));
    }

    public static async Task SaveRefreshTokenAsync(
        IAmazonSimpleSystemsManagement ssm, string refreshToken, CancellationToken cancellationToken = default)
    {
        // Strava rotates the refresh token on every token refresh; store the new one.
        await ssm.PutParameterAsync(
            new PutParameterRequest
            {
                Name = Prefix + "refresh-token",
                Value = refreshToken,
                Type = ParameterType.SecureString,
                Overwrite = true,
            },
            cancellationToken);
    }
}
