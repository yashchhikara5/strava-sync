using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>
/// Minimal Strava API client: refreshes the short-lived access token from the
/// stored refresh token, persists the rotated refresh token, and retries once on 401.
/// </summary>
public sealed class StravaApiClient : IStravaClient
{
    private const string TokenUrl = "https://www.strava.com/oauth/token";
    private const int PageSize = 200;
    private const int MaxPages = 20;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly Func<string, CancellationToken, Task> _saveRefreshToken;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string _refreshToken;
    private string? _accessToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public StravaApiClient(
        HttpClient http,
        string clientId,
        string clientSecret,
        string refreshToken,
        Func<string, CancellationToken, Task> saveRefreshToken)
    {
        _http = http;
        _clientId = clientId;
        _clientSecret = clientSecret;
        _refreshToken = refreshToken;
        _saveRefreshToken = saveRefreshToken;
        if (_http.BaseAddress is null)
        {
            _http.BaseAddress = new Uri("https://www.strava.com/api/v3/");
        }
    }

    public async Task<StravaActivity?> GetActivityAsync(long activityId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"activities/{activityId}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<StravaActivity>(stream, Json, cancellationToken);
    }

    public async Task<IReadOnlyList<StravaActivity>> GetAllActivitiesAsync(CancellationToken cancellationToken)
    {
        var all = new List<StravaActivity>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var response = await SendAsync($"athlete/activities?per_page={PageSize}&page={page}", cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var rows = await JsonSerializer.DeserializeAsync<List<StravaActivity>>(stream, Json, cancellationToken) ?? new();
            all.AddRange(rows);
            if (rows.Count < PageSize)
            {
                break;
            }
        }

        return all;
    }

    private async Task<HttpResponseMessage> SendAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(forceRefresh: false, cancellationToken);
        var response = await SendWithTokenAsync(relativeUrl, token, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // Token revoked or expired early: refresh once and retry.
        response.Dispose();
        token = await GetAccessTokenAsync(forceRefresh: true, cancellationToken);
        return await SendWithTokenAsync(relativeUrl, token, cancellationToken);
    }

    private Task<HttpResponseMessage> SendWithTokenAsync(string relativeUrl, string token, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _http.SendAsync(request, cancellationToken);
    }

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _expiresAt)
        {
            return _accessToken;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _expiresAt)
            {
                return _accessToken;
            }

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _clientId,
                ["client_secret"] = _clientSecret,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = _refreshToken,
            });
            using var response = await _http.PostAsync(TokenUrl, form, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Strava token refresh failed: {(int)response.StatusCode} {body}");
            }

            var token = JsonSerializer.Deserialize<TokenResponse>(body, Json)
                ?? throw new InvalidOperationException("Strava token refresh returned no body");

            if (!string.IsNullOrEmpty(token.RefreshToken) && token.RefreshToken != _refreshToken)
            {
                _refreshToken = token.RefreshToken;
                await _saveRefreshToken(_refreshToken, cancellationToken);
            }

            _accessToken = token.AccessToken;
            _expiresAt = DateTimeOffset.FromUnixTimeSeconds(token.ExpiresAt).AddSeconds(-60);
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private sealed record TokenResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; init; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; init; } = "";
        [JsonPropertyName("expires_at")] public long ExpiresAt { get; init; }
    }
}
