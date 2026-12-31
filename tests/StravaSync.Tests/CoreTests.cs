using NUnit.Framework;
using StravaSync.Core;

namespace StravaSync.Tests;

internal static class Sample
{
    public static StravaActivity Activity(long id, string sport, double km, int seconds, DateTime localStart, string? type = null) => new()
    {
        Id = id,
        Type = type ?? sport,
        SportType = sport,
        DistanceMeters = km * 1000,
        MovingTimeSeconds = seconds,
        StartDateLocal = localStart,
    };
}

[TestFixture]
public class ActivityClassifierTests
{
    [TestCase("Run", ActivityKind.Run)]
    [TestCase("TrailRun", ActivityKind.Run)]
    [TestCase("VirtualRun", ActivityKind.Run)]
    [TestCase("WeightTraining", ActivityKind.Strength)]
    [TestCase("Ride", ActivityKind.Ride)]
    [TestCase("VirtualRide", ActivityKind.Ride)]
    [TestCase("GravelRide", ActivityKind.Ride)]
    [TestCase("MountainBikeRide", ActivityKind.Ride)]
    [TestCase("EBikeRide", ActivityKind.Ride)]
    [TestCase("Crossfit", ActivityKind.Strength)]
    [TestCase("Workout", ActivityKind.Other)]
    [TestCase("Swim", ActivityKind.Other)]
    [TestCase("Yoga", ActivityKind.Other)]
    public void Classifies_sport_types(string sport, ActivityKind expected)
    {
        Assert.That(ActivityClassifier.Classify(sport, sport), Is.EqualTo(expected));
    }

    [Test]
    public void Falls_back_to_type_when_sport_type_is_missing()
    {
        Assert.That(ActivityClassifier.Classify("", "Run"), Is.EqualTo(ActivityKind.Run));
        Assert.That(ActivityClassifier.Classify(null, "WeightTraining"), Is.EqualTo(ActivityKind.Strength));
    }
}

[TestFixture]
public class CardFormatterTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 30, 0, DateTimeKind.Utc);

    private static List<StravaActivity> Activities() =>
    [
        Sample.Activity(1, "Run", 5.48, 1785, new DateTime(2026, 12, 15, 20, 40, 0)),
        Sample.Activity(2, "Run", 10.0, 3300, new DateTime(2026, 11, 2, 7, 10, 0)),
        Sample.Activity(3, "TrailRun", 7.52, 2700, new DateTime(2026, 3, 1, 8, 0, 0)),
        Sample.Activity(4, "Run", 3.0, 1000, new DateTime(2025, 12, 30, 8, 0, 0)),
        Sample.Activity(5, "WeightTraining", 0, 2743, new DateTime(2026, 12, 20, 18, 0, 0), "WeightTraining"),
        Sample.Activity(6, "WeightTraining", 0, 3600, new DateTime(2026, 12, 18, 18, 0, 0), "WeightTraining"),
        Sample.Activity(7, "WeightTraining", 0, 900, new DateTime(2025, 6, 1, 18, 0, 0), "WeightTraining"),
        Sample.Activity(8, "Ride", 50.3, 7200, new DateTime(2024, 8, 1, 6, 0, 0)),
        Sample.Activity(9, "GravelRide", 25.0, 3600, new DateTime(2026, 7, 1, 6, 0, 0)),
        Sample.Activity(10, "Workout", 0, 1800, new DateTime(2026, 1, 1, 7, 0, 0)),
    ];

    [Test]
    public void Builds_both_cards()
    {
        var payload = CardFormatter.Build(Activities(), Now);

        Assert.That(payload.Source, Is.EqualTo("strava"));
        Assert.That(payload.UpdatedAt, Is.EqualTo("2026-12-23T10:30:00Z"));
        Assert.That(payload.Cards["runner"],
            Is.EqualTo("4 runs and 26.0 km on Strava all time, 23.0 km of it in 2026. " + CardFormatter.BestEffortsSentence));
        Assert.That(payload.Cards["fitness"],
            Is.EqualTo("2 weight-training sessions in 2026, 1h 46m in total. On the bike: 2 rides and 75.3 km all time."));
    }

    [Test]
    public void Serializes_to_the_portfolio_file_shape()
    {
        var json = CardPayloadJson.Serialize(CardFormatter.Build(Activities(), Now));
        Assert.That(json, Does.Contain("\"updated_at\": \"2026-12-23T10:30:00Z\""));
        Assert.That(json, Does.Contain("\"source\": \"strava\""));
        Assert.That(json, Does.Contain("\"cards\": {"));
        Assert.That(json, Does.Contain("\"stats\": {"));
    }

    [Test]
    public void Builds_stats_for_the_counters_and_the_chart()
    {
        var stats = CardFormatter.Build(Activities(), Now).Stats!;

        Assert.That(stats.Year, Is.EqualTo(2026));
        Assert.That(stats.StrengthSessions, Is.EqualTo(2));
        Assert.That(stats.StrengthSeconds, Is.EqualTo(6343));
        Assert.That(stats.Runs, Is.EqualTo(4));
        Assert.That(stats.RunKm, Is.EqualTo(26.0));
        Assert.That(stats.RunKmThisYear, Is.EqualTo(23.0));
        Assert.That(stats.Rides, Is.EqualTo(2));
        Assert.That(stats.RideKm, Is.EqualTo(75.3));
        Assert.That(stats.BestEfforts.Select(e => e.Label), Is.EqualTo(new[] { "5K", "10K", "Half" }));
        Assert.That(stats.BestEfforts[0].Time, Is.EqualTo("24:15"));
    }

    [Test]
    public void Chart_has_twelve_weeks_oldest_first_starting_on_monday()
    {
        var weeks = CardFormatter.Build(Activities(), Now).Stats!.Weeks;

        Assert.That(weeks, Has.Count.EqualTo(12));
        Assert.That(weeks[0].Start, Is.EqualTo("2026-10-05"));
        Assert.That(weeks[11].Start, Is.EqualTo("2026-12-21"));
        Assert.That(weeks[10].Runs, Is.EqualTo(1)); // 15 Dec run
        Assert.That(weeks[10].Strength, Is.EqualTo(2)); // 18 and 20 Dec gym
        Assert.That(weeks[4].Runs, Is.EqualTo(1)); // 2 Nov run
        Assert.That(weeks[4].Rides, Is.EqualTo(0));
        Assert.That(weeks.Sum(w => w.Runs), Is.EqualTo(2));
        Assert.That(weeks.Sum(w => w.Rides), Is.EqualTo(0));
    }
}

[TestFixture]
public class WebhookServiceTests
{
    [Test]
    public void Answers_the_strava_handshake()
    {
        var res = WebhookService.Verify("subscribe", "verify-me", "abc123", "verify-me");
        Assert.That(res.StatusCode, Is.EqualTo(200));
        Assert.That(res.Body, Is.EqualTo("{\"hub.challenge\":\"abc123\"}"));
    }

    [Test]
    public void Rejects_a_wrong_verify_token()
    {
        var res = WebhookService.Verify("subscribe", "wrong", "abc123", "verify-me");
        Assert.That(res.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public void Accepts_my_activity_event_and_builds_a_message()
    {
        var evt = StravaEvent.FromJson(
            "{\"object_type\":\"activity\",\"object_id\":21362233736,\"aspect_type\":\"create\",\"owner_id\":63952679,\"event_time\":1766000000,\"updates\":{}}");
        var decision = WebhookService.Evaluate(evt, 63952679);

        Assert.That(decision.Accepted, Is.True);
        Assert.That(decision.Message, Is.Not.Null);
        Assert.That(decision.Message!.ObjectId, Is.EqualTo(21362233736));
        Assert.That(decision.Message.AspectType, Is.EqualTo("create"));
    }

    [Test]
    public void Ignores_other_athletes_and_athlete_events()
    {
        var otherAthlete = StravaEvent.FromJson("{\"object_type\":\"activity\",\"object_id\":1,\"aspect_type\":\"create\",\"owner_id\":42}");
        Assert.That(WebhookService.Evaluate(otherAthlete, 63952679).Accepted, Is.False);

        var athleteEvent = StravaEvent.FromJson("{\"object_type\":\"athlete\",\"object_id\":63952679,\"aspect_type\":\"update\",\"owner_id\":63952679}");
        Assert.That(WebhookService.Evaluate(athleteEvent, 63952679).Accepted, Is.False);

        Assert.That(WebhookService.Evaluate(StravaEvent.FromJson("not json"), 63952679).Accepted, Is.False);
    }
}

[TestFixture]
public class EventProcessorTests
{
    internal sealed class FakeStrava : IStravaClient
    {
        public Dictionary<long, StravaActivity> Activities { get; } = new();
        public Dictionary<long, Exception> Failures { get; } = new();
        public Task<StravaActivity?> GetActivityAsync(long activityId, CancellationToken cancellationToken) =>
            Failures.TryGetValue(activityId, out var ex)
                ? Task.FromException<StravaActivity?>(ex)
                : Task.FromResult(Activities.TryGetValue(activityId, out var a) ? a : null);
        public Task<IReadOnlyList<StravaActivity>> GetAllActivitiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StravaActivity>>(Activities.Values.ToList());
    }

    internal sealed class FakeStore : IActivityStore
    {
        public Dictionary<long, StravaActivity> Items { get; } = new();
        public Dictionary<long, long> LastEventTime { get; } = new();
        public Task UpsertAsync(StravaActivity activity, long eventTime, CancellationToken cancellationToken)
        {
            Items[activity.Id] = activity;
            LastEventTime[activity.Id] = eventTime;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(long activityId, long eventTime, CancellationToken cancellationToken)
        {
            Items.Remove(activityId);
            LastEventTime[activityId] = eventTime; // tombstone
            return Task.CompletedTask;
        }
        public Task<long?> GetLastEventTimeAsync(long activityId, CancellationToken cancellationToken) =>
            Task.FromResult(LastEventTime.TryGetValue(activityId, out var t) ? t : (long?)null);
        public Task<IReadOnlyList<StravaActivity>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StravaActivity>>(Items.Values.ToList());
    }

    internal sealed class FakePublisher : ICardPublisher
    {
        public List<CardPayload> Published { get; } = new();
        public List<bool> Forced { get; } = new();
        public bool FailNext { get; set; }
        public Task<bool> PublishAsync(CardPayload payload, bool force, CancellationToken cancellationToken)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("S3 is down");
            }
            Published.Add(payload);
            Forced.Add(force);
            return Task.FromResult(true);
        }
    }

    [Test]
    public async Task Create_message_fetches_stores_and_publishes()
    {
        var strava = new FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5.48, 1785, new DateTime(2026, 12, 15, 20, 40, 0));
        var store = new FakeStore();
        var publisher = new FakePublisher();
        var processor = new EventProcessor(strava, store, publisher);

        await processor.ProcessAsync(
            new QueueMessage { AspectType = "create", ObjectId = 1, OwnerId = 63952679 },
            new DateTime(2026, 12, 23, 10, 30, 0, DateTimeKind.Utc));

        Assert.That(store.Items.ContainsKey(1), Is.True);
        Assert.That(publisher.Published, Has.Count.EqualTo(1));
        Assert.That(publisher.Published[0].Cards["runner"], Does.StartWith("1 runs and 5.5 km on Strava all time, 5.5 km of it in 2026."));
    }

    [Test]
    public async Task Delete_message_removes_the_activity_and_republishes()
    {
        var strava = new FakeStrava();
        var store = new FakeStore();
        store.Items[1] = Sample.Activity(1, "Ride", 50, 7200, new DateTime(2026, 5, 1, 6, 0, 0));
        var publisher = new FakePublisher();
        var processor = new EventProcessor(strava, store, publisher);

        await processor.ProcessAsync(
            new QueueMessage { AspectType = "delete", ObjectId = 1, OwnerId = 63952679 },
            new DateTime(2026, 12, 23, 10, 30, 0, DateTimeKind.Utc));

        Assert.That(store.Items, Is.Empty);
        Assert.That(publisher.Published[0].Cards["fitness"], Does.Contain("On the bike: 0 rides and 0.0 km all time."));
    }

    [Test]
    public async Task Reconcile_loads_all_activities_and_publishes_once()
    {
        var strava = new FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5.0, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        strava.Activities[2] = Sample.Activity(2, "WeightTraining", 0, 3600, new DateTime(2026, 12, 2, 18, 0, 0), "WeightTraining");
        var store = new FakeStore();
        var publisher = new FakePublisher();
        var processor = new EventProcessor(strava, store, publisher);

        await processor.ReconcileAsync(new DateTime(2026, 12, 23, 10, 30, 0, DateTimeKind.Utc));

        Assert.That(store.Items, Has.Count.EqualTo(2));
        Assert.That(publisher.Published, Has.Count.EqualTo(1));
        Assert.That(publisher.Published[0].Cards["fitness"], Does.StartWith("1 weight-training sessions in 2026, 1h 0m in total."));
    }
}

[TestFixture]
public class AppConfigTests
{
    [Test]
    public void Required_throws_when_the_variable_is_missing()
    {
        Environment.SetEnvironmentVariable("STRAVA_SYNC_TEST_VAR", null);

        var ex = Assert.Throws<InvalidOperationException>(() => AppConfig.Required("STRAVA_SYNC_TEST_VAR"));

        Assert.That(ex!.Message, Does.Contain("STRAVA_SYNC_TEST_VAR"));
        Assert.That(ex.Message, Does.Contain("missing or empty"));
    }

    [Test]
    public void Required_throws_when_the_variable_is_empty()
    {
        Environment.SetEnvironmentVariable("STRAVA_SYNC_TEST_VAR", "   ");

        var ex = Assert.Throws<InvalidOperationException>(() => AppConfig.Required("STRAVA_SYNC_TEST_VAR"));

        Assert.That(ex!.Message, Does.Contain("STRAVA_SYNC_TEST_VAR"));
    }

    [Test]
    public void Required_returns_the_value_when_it_is_set()
    {
        Environment.SetEnvironmentVariable("STRAVA_SYNC_TEST_VAR", "value");

        Assert.That(AppConfig.Required("STRAVA_SYNC_TEST_VAR"), Is.EqualTo("value"));
    }

    [Test]
    public void RequiredLong_throws_when_the_value_is_not_a_number()
    {
        Environment.SetEnvironmentVariable("STRAVA_SYNC_TEST_VAR", "not-a-number");

        var ex = Assert.Throws<InvalidOperationException>(() => AppConfig.RequiredLong("STRAVA_SYNC_TEST_VAR"));

        Assert.That(ex!.Message, Does.Contain("STRAVA_SYNC_TEST_VAR"));
        Assert.That(ex.Message, Does.Contain("must be a number"));
    }

    [Test]
    public void RequiredLong_throws_when_the_variable_is_missing()
    {
        Environment.SetEnvironmentVariable("STRAVA_SYNC_TEST_VAR", null);

        var ex = Assert.Throws<InvalidOperationException>(() => AppConfig.RequiredLong("STRAVA_SYNC_TEST_VAR"));

        Assert.That(ex!.Message, Does.Contain("STRAVA_SYNC_TEST_VAR"));
    }

    [Test]
    public void RequiredLong_returns_a_parsed_long()
    {
        Environment.SetEnvironmentVariable("STRAVA_SYNC_TEST_VAR", "63952679");

        Assert.That(AppConfig.RequiredLong("STRAVA_SYNC_TEST_VAR"), Is.EqualTo(63952679L));
    }
}


[TestFixture]
public class WebhookHandshakeTests
{
    [Test]
    public void Returns_the_challenge_for_a_valid_handshake()
    {
        var result = WebhookService.Verify(
            "subscribe",
            "verify-me",
            "challenge-123",
            "verify-me");

        Assert.That(result.StatusCode, Is.EqualTo(200));
        Assert.That(result.ContentType, Is.EqualTo("application/json"));
        Assert.That(result.Body, Does.Contain("challenge-123"));
    }

    [Test]
    public void Rejects_a_handshake_with_a_missing_challenge()
    {
        var result = WebhookService.Verify(
            "subscribe",
            "verify-me",
            null,
            "verify-me");

        Assert.That(result.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public void Rejects_a_handshake_with_a_wrong_token()
    {
        var result = WebhookService.Verify(
            "subscribe",
            "wrong-token",
            "challenge-123",
            "verify-me");

        Assert.That(result.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public void Rejects_a_handshake_with_an_empty_expected_token()
    {
        var result = WebhookService.Verify(
            "subscribe",
            "verify-me",
            "challenge-123",
            "");

        Assert.That(result.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public void Rejects_a_handshake_with_the_wrong_mode()
    {
        var result = WebhookService.Verify(
            "unsubscribe",
            "verify-me",
            "challenge-123",
            "verify-me");

        Assert.That(result.StatusCode, Is.EqualTo(403));
    }
}
