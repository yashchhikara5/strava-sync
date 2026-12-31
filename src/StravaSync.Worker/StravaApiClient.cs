using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using StravaSync.Core;

namespace StravaSync.Worker;

/// <summary>
/// Minimal Strava API client: refreshes the short-lived access token from
/// the stored refresh token, persists the rotated refresh token, retries
/// once on 401, and retries 429/5xx a few times honouring Retry-After.
/// Other 4xx answers throw <see cref="StravaApiException"/> marked
/// non-retryable so the caller can drop the message instead of letting it
/// burn SQS receives into the DLQ.
///
/// The access token is persisted (SSM) next to the refresh token, so a
/// cold start normally reuses it while it still has validity left. When a
/// refresh is needed it runs under a DynamoDB conditional-write lock:
/// Strava rotates the refresh token on every refresh, and without the
/// lock two concurrent containers could refresh with the same token and
/// invalidate each other. (Reserved concurrency 1 would also serialise
/// this, but the account's Lambda concurrency limit is too low to
/// reserve any.)
/// </summary>
public sealed class StravaApiClient : IStravaClient
{
    private const string TokenUrl = "https://www.strava.com/oauth/token";
    private const int DefaultPageSize = 200;
    private const int DefaultMaxPages = 20;
    private const int MaxAttempts = 3;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly ITokenStore _tokens;
    private readonly IRefreshLock _refreshLock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _pageSize;
    private readonly int _maxPages;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _accessToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public StravaApiClient(
        HttpClient http,
        string clientId,
        string clientSecret,
        ITokenStore tokens,
        IRefreshLock refreshLock,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int pageSize = DefaultPageSize,
        int maxPages = DefaultMaxPages)
    {
        _http = http;
        _clientId = clientId;
        _clientSecret = clientSecret;
        _tokens = tokens;
        _refreshLock = refreshLock;
        _delay = delay ?? Task.Delay;
        _pageSize = pageSize;
        _maxPages = maxPages;
        if (_http.BaseAddress is null)
        {
            _http.BaseAddress = new Uri("https://www.strava.com/api/v3/");
        }

        // The worker Lambda times out at 60s; fail a hung Strava call well
        // before that so it lands in batch-item-failure, not a hard kill.
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<StravaActivity?> GetActivityAsync(long activityId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"activities/{activityId}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response, $"GET activities/{activityId}");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<StravaActivity>(stream, Json, cancellationToken);
    }

    public async Task<IReadOnlyList<StravaActivity>> GetAllActivitiesAsync(CancellationToken cancellationToken)
    {
        var all = new List<StravaActivity>();
        for (var page = 1; page <= _maxPages; page++)
        {
            using var response = await SendAsync($"athlete/activities?per_page={_pageSize}&page={page}", cancellationToken);
            EnsureSuccess(response, "GET athlete/activities");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var rows = await JsonSerializer.DeserializeAsync<List<StravaActivity>>(stream, Json, cancellationToken) ?? new();
            all.AddRange(rows);
            if (rows.Count < _pageSize)
            {
                return all;
            }
        }

        // Every page came back full: there may be more activities than the
        // cap. Fail loudly instead of silently truncating the store (and
        // reconcile would then delete the "missing" ones).
        throw new InvalidOperationException(
            $"Strava returned {_maxPages} full pages of {_pageSize} activities; " +
            "raise the pagination cap before reconciling.");
    }

    private static void EnsureSuccess(HttpResponseMessage response, string what)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new StravaApiException(
                (int)response.StatusCode,
                $"{what} failed: {(int)response.StatusCode} {response.ReasonPhrase}");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var token = await GetAccessTokenAsync(forceRefresh: false, cancellationToken);
            var response = await SendWithTokenAsync(relativeUrl, token, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // Token revoked or expired early: refresh once and retry.
                response.Dispose();
                token = await GetAccessTokenAsync(forceRefresh: true, cancellationToken);
                response = await SendWithTokenAsync(relativeUrl, token, cancellationToken);
            }

            var status = (int)response.StatusCode;
            var retryable = status == 429 || status >= 500;
            if (!retryable || attempt >= MaxAttempts)
            {
                return response;
            }

            var wait = RetryAfter(response) ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            response.Dispose();
            // Cap the wait: SQS redelivery is the slower backoff behind this.
            await _delay(TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, 10)), cancellationToken);
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }

    private Task<HttpResponseMessage> SendWithTokenAsync(string relativeUrl, string token, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return _http.SendAsync(request, cancellationToken);
    }

    // Reuse a stored access token while it has this much validity left.
    private static readonly TimeSpan ReuseMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LockTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(20);

    private bool AccessTokenUsable =>
        _accessToken is not null && DateTimeOffset.UtcNow < _expiresAt - ReuseMargin;

    private async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && AccessTokenUsable)
        {
            return _accessToken!;
        }

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && AccessTokenUsable)
            {
                return _accessToken!;
            }

            // Cold start: another container may already have refreshed and
            // persisted a still-valid access token. Reuse it instead of
            // rotating the refresh token again.
            var stored = await _tokens.LoadAsync(cancellationToken);
            if (StoredAccessUsable(stored, forceRefresh))
            {
                Adopt(stored);
                return _accessToken!;
            }

            var owner = Guid.NewGuid().ToString("N");
            var waited = TimeSpan.Zero;
            while (!await _refreshLock.TryAcquireAsync(owner, LockTtl, cancellationToken))
            {
                if (waited >= LockWait)
                {
                    // The holder did not finish in time. Fail retryable so
                    // SQS redelivers rather than refreshing unlocked.
                    throw new StravaApiException(
                        503, "Strava token refresh lock is held by another container");
                }

                await _delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                waited += TimeSpan.FromMilliseconds(500);

                // The holder may have finished and persisted a fresh
                // access token while we waited; use it, do not refresh.
                stored = await _tokens.LoadAsync(cancellationToken);
                if (StoredAccessUsable(stored, forceRefresh))
                {
                    Adopt(stored);
                    return _accessToken!;
                }
            }

            try
            {
                // Re-read under the lock: the previous holder may have
                // refreshed while we waited.
                stored = await _tokens.LoadAsync(cancellationToken);
                if (StoredAccessUsable(stored, forceRefresh))
                {
                    Adopt(stored);
                    return _accessToken!;
                }

                return await RefreshAsync(stored.RefreshToken, cancellationToken);
            }
            finally
            {
                await _refreshLock.ReleaseAsync(owner, cancellationToken);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private bool StoredAccessUsable(StoredTokens stored, bool forceRefresh) =>
        stored.AccessToken is not null &&
        DateTimeOffset.UtcNow < stored.AccessExpiresAt - ReuseMargin &&
        // After a 401 the stored token only helps if it is not the one
        // Strava just rejected.
        (!forceRefresh || stored.AccessToken != _accessToken);

    private void Adopt(StoredTokens stored)
    {
        _accessToken = stored.AccessToken;
        _expiresAt = stored.AccessExpiresAt;
    }

    private async Task<string> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["client_secret"] = _clientSecret,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        });
        using var response = await _http.PostAsync(TokenUrl, form, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Status only: the body can echo request details, and this
            // message ends up in logs.
            throw new StravaApiException(
                (int)response.StatusCode,
                $"Strava token refresh failed: {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        var token = JsonSerializer.Deserialize<TokenResponse>(body, Json)
            ?? throw new InvalidOperationException("Strava token refresh returned no body");

        _accessToken = token.AccessToken;
        _expiresAt = DateTimeOffset.FromUnixTimeSeconds(token.ExpiresAt);
        await _tokens.SaveAsync(
            new StoredTokens(
                string.IsNullOrEmpty(token.RefreshToken) ? refreshToken : token.RefreshToken,
                _accessToken,
                _expiresAt),
            cancellationToken);
        return _accessToken;
    }

    private sealed record TokenResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; init; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; init; } = "";
        [JsonPropertyName("expires_at")] public long ExpiresAt { get; init; }
    }
}
