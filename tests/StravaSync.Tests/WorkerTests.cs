using System.Net;
using System.Text;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using StravaSync.Core;
using StravaSync.Worker;

namespace StravaSync.Tests;

/// <summary>Strava API client tests against a fake HTTP handler: refresh, 401, 429, permanent errors, pagination.</summary>
[TestFixture]
public class StravaApiClientTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Token(string refresh = "refresh-2") =>
        Json($"{{\"access_token\":\"access-1\",\"refresh_token\":\"{refresh}\",\"expires_at\":4102444800}}");

    private const string ActivityJson =
        "{\"id\":42,\"name\":\"Morning Run\",\"type\":\"Run\",\"sport_type\":\"Run\"," +
        "\"distance\":10000,\"moving_time\":3000,\"total_elevation_gain\":85.5," +
        "\"start_date_local\":\"2026-12-23T07:00:00\",\"start_date\":\"2026-12-23T01:30:00Z\"}";

    private (StravaApiClient Client, FakeHandler Handler, List<string> Saved, List<TimeSpan> Delays) Build(
        int pageSize = 200, int maxPages = 20)
    {
        var handler = new FakeHandler();
        var saved = new List<string>();
        var delays = new List<TimeSpan>();
        var client = new StravaApiClient(
            new HttpClient(handler),
            "client-id",
            "client-secret",
            "refresh-1",
            (token, _) => { saved.Add(token); return Task.CompletedTask; },
            (wait, _) => { delays.Add(wait); return Task.CompletedTask; },
            pageSize,
            maxPages);
        return (client, handler, saved, delays);
    }

    [Test]
    public async Task Refreshes_token_and_persists_the_rotated_refresh_token()
    {
        var (client, handler, saved, _) = Build();
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ => Json(ActivityJson));

        var activity = await client.GetActivityAsync(42, CancellationToken.None);

        Assert.That(activity!.Id, Is.EqualTo(42));
        Assert.That(activity.TotalElevationGainMeters, Is.EqualTo(85.5));
        Assert.That(saved, Is.EqualTo(new[] { "refresh-2" }));
        Assert.That(handler.Requests[0], Does.Contain("oauth/token"));
    }

    [Test]
    public async Task Retries_once_with_a_fresh_token_on_401()
    {
        var (client, handler, _, _) = Build();
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ => Json("{}", HttpStatusCode.Unauthorized));
        handler.Responses.Enqueue(_ => Token("refresh-3"));
        handler.Responses.Enqueue(_ => Json(ActivityJson));

        var activity = await client.GetActivityAsync(42, CancellationToken.None);

        Assert.That(activity!.Id, Is.EqualTo(42));
        Assert.That(handler.Requests, Has.Count.EqualTo(4));
    }

    [Test]
    public async Task Honours_retry_after_on_429()
    {
        var (client, handler, _, delays) = Build();
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ =>
        {
            var response = Json("{}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        });
        handler.Responses.Enqueue(_ => Json(ActivityJson));

        var activity = await client.GetActivityAsync(42, CancellationToken.None);

        Assert.That(activity!.Id, Is.EqualTo(42));
        Assert.That(delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(7) }));
    }

    [Test]
    public void Permanent_4xx_throws_non_retryable()
    {
        var (client, handler, _, _) = Build();
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ => Json("{}", HttpStatusCode.Forbidden));

        var ex = Assert.ThrowsAsync<StravaApiException>(
            () => client.GetActivityAsync(42, CancellationToken.None));
        Assert.That(ex!.StatusCode, Is.EqualTo(403));
        Assert.That(ex.IsRetryable, Is.False);
    }

    [Test]
    public async Task Missing_activity_returns_null()
    {
        var (client, handler, _, _) = Build();
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ => Json("{}", HttpStatusCode.NotFound));

        Assert.That(await client.GetActivityAsync(42, CancellationToken.None), Is.Null);
    }

    [Test]
    public void Full_pages_up_to_the_cap_throw_instead_of_truncating()
    {
        var (client, handler, _, _) = Build(pageSize: 1, maxPages: 2);
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ => Json($"[{ActivityJson}]"));
        handler.Responses.Enqueue(_ => Json($"[{ActivityJson}]"));

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetAllActivitiesAsync(CancellationToken.None));
        Assert.That(ex!.Message, Does.Contain("pagination cap"));
    }

    [Test]
    public async Task Short_page_ends_pagination()
    {
        var (client, handler, _, _) = Build(pageSize: 2, maxPages: 5);
        handler.Responses.Enqueue(_ => Token());
        handler.Responses.Enqueue(_ => Json($"[{ActivityJson}]"));

        var all = await client.GetAllActivitiesAsync(CancellationToken.None);

        Assert.That(all, Has.Count.EqualTo(1));
    }
}

/// <summary>DynamoDB item mapping: round-trip, tombstones, legacy items.</summary>
[TestFixture]
public class DynamoActivityStoreMappingTests
{
    [Test]
    public void Item_round_trips_without_name_or_start_date()
    {
        var activity = Sample.Activity(7, "TrailRun", 12.5, 3600, new DateTime(2026, 12, 23, 7, 0, 0)) with
        {
            TotalElevationGainMeters = 210.5,
        };

        var item = DynamoActivityStore.ToItem(activity, eventTime: 1234);

        Assert.That(item.ContainsKey("name"), Is.False);
        Assert.That(item.ContainsKey("startDate"), Is.False);
        Assert.That(item["lastEventTime"].N, Is.EqualTo("1234"));
        var back = DynamoActivityStore.FromItem(item);
        Assert.That(back, Is.EqualTo(activity));
    }

    [Test]
    public void Tombstone_maps_to_null()
    {
        var item = DynamoActivityStore.TombstoneItem(7, eventTime: 1234);
        Assert.That(DynamoActivityStore.FromItem(item), Is.Null);
    }

    [Test]
    public void Legacy_item_without_elevation_still_maps()
    {
        var item = DynamoActivityStore.ToItem(
            Sample.Activity(7, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0)), eventTime: 0);
        item.Remove("totalElevationGainMeters");
        item.Remove("lastEventTime");
        item.Remove("deleted");
        item["name"] = new AttributeValue { S = "Old name" };

        var back = DynamoActivityStore.FromItem(item);

        Assert.That(back!.TotalElevationGainMeters, Is.EqualTo(0));
        Assert.That(back.Id, Is.EqualTo(7));
    }
}

/// <summary>Webhook Lambda path handling, with a fake queue.</summary>
[TestFixture]
public class WebhookFunctionTests
{
    private sealed class FakeQueue : IEventQueue
    {
        public List<QueueMessage> Sent { get; } = new();
        public Task SendAsync(QueueMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLogger : ILambdaLogger
    {
        public void Log(string message) { }
        public void LogLine(string message) { }
    }

    private sealed class FakeContext : ILambdaContext
    {
        public string AwsRequestId => "test";
        public IClientContext ClientContext => null!;
        public string FunctionName => "test";
        public string FunctionVersion => "1";
        public ICognitoIdentity Identity => null!;
        public string InvokedFunctionArn => "arn:test";
        public ILambdaLogger Logger { get; } = new FakeLogger();
        public string LogGroupName => "test";
        public string LogStreamName => "test";
        public int MemoryLimitInMB => 256;
        public TimeSpan RemainingTime => TimeSpan.FromSeconds(10);
    }

    private static APIGatewayHttpApiV2ProxyRequest Request(string method, string path, string? body = null, string? query = null) =>
        new()
        {
            RawPath = path,
            RawQueryString = query ?? "",
            Body = body ?? "",
            RequestContext = new APIGatewayHttpApiV2ProxyRequest.ProxyRequestContext
            {
                Http = new APIGatewayHttpApiV2ProxyRequest.HttpDescription { Method = method, Path = path },
            },
        };

    [Test]
    public async Task Handshake_get_returns_the_challenge()
    {
        var function = new StravaSync.Webhook.Function(new FakeQueue(), 63952679, "verify-me");
        var response = await function.FunctionHandler(
            Request("GET", "/webhooks/strava", query: "hub.mode=subscribe&hub.verify_token=verify-me&hub.challenge=abc"),
            new FakeContext());

        Assert.That(response.StatusCode, Is.EqualTo(200));
        Assert.That(response.Body, Does.Contain("abc"));
    }

    [Test]
    public async Task Event_post_queues_the_message()
    {
        var queue = new FakeQueue();
        var function = new StravaSync.Webhook.Function(queue, 63952679, "verify-me");
        var body = "{\"object_type\":\"activity\",\"object_id\":42,\"aspect_type\":\"create\"," +
                   "\"owner_id\":63952679,\"event_time\":1766000000}";

        var response = await function.FunctionHandler(
            Request("POST", "/webhooks/strava", body), new FakeContext());

        Assert.That(response.StatusCode, Is.EqualTo(200));
        Assert.That(queue.Sent, Has.Count.EqualTo(1));
        Assert.That(queue.Sent[0].EventTime, Is.EqualTo(1766000000));
    }

    [Test]
    public async Task Wrong_path_is_404_and_other_athlete_is_ignored()
    {
        var queue = new FakeQueue();
        var function = new StravaSync.Webhook.Function(queue, 63952679, "verify-me");

        var notFound = await function.FunctionHandler(
            Request("POST", "/somewhere/else", "{}"), new FakeContext());
        Assert.That(notFound.StatusCode, Is.EqualTo(404));

        var body = "{\"object_type\":\"activity\",\"object_id\":42,\"aspect_type\":\"create\",\"owner_id\":1}";
        var ignored = await function.FunctionHandler(
            Request("POST", "/webhooks/strava", body), new FakeContext());
        Assert.That(ignored.StatusCode, Is.EqualTo(200));
        Assert.That(queue.Sent, Is.Empty);
    }
}
