using StravaSync.Core;

namespace StravaSync.Tests;

/// <summary>Tests for the 2026-12 review fixes: ordering, deletes, IST boundaries, batching.</summary>
[TestFixture]
public class HardeningTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 30, 0, DateTimeKind.Utc);

    private static QueueMessage Msg(string aspect, long id, long eventTime) =>
        new() { AspectType = aspect, ObjectId = id, OwnerId = 63952679, EventTime = eventTime };

    [Test]
    public async Task Update_for_a_private_or_deleted_activity_removes_it()
    {
        var strava = new EventProcessorTests.FakeStrava(); // returns null: 404
        var store = new EventProcessorTests.FakeStore();
        store.Items[1] = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        var processor = new EventProcessor(strava, store, new EventProcessorTests.FakePublisher());

        await processor.ProcessAsync(Msg("update", 1, 2000), Now);

        Assert.That(store.Items, Is.Empty);
        Assert.That(store.LastEventTime[1], Is.EqualTo(2000)); // tombstone left behind
    }

    [Test]
    public async Task Older_create_cannot_resurrect_a_deleted_activity()
    {
        var strava = new EventProcessorTests.FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        var store = new EventProcessorTests.FakeStore();
        var processor = new EventProcessor(strava, store, new EventProcessorTests.FakePublisher());

        await processor.ProcessAsync(Msg("create", 1, 1000), Now);
        await processor.ProcessAsync(Msg("delete", 1, 2000), Now);
        await processor.ProcessAsync(Msg("create", 1, 1000), Now); // redelivered late

        Assert.That(store.Items, Is.Empty);
    }

    [Test]
    public async Task Redelivery_of_the_same_event_still_applies()
    {
        var strava = new EventProcessorTests.FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        var store = new EventProcessorTests.FakeStore();
        var processor = new EventProcessor(strava, store, new EventProcessorTests.FakePublisher());

        await processor.ProcessAsync(Msg("create", 1, 1000), Now);
        store.Items.Clear(); // simulate a publish failure after the apply
        await processor.ProcessAsync(Msg("create", 1, 1000), Now);

        Assert.That(store.Items.ContainsKey(1), Is.True);
    }

    [Test]
    public async Task Reconcile_deletes_activities_strava_no_longer_returns()
    {
        var strava = new EventProcessorTests.FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        var store = new EventProcessorTests.FakeStore();
        store.Items[1] = strava.Activities[1];
        store.Items[2] = Sample.Activity(2, "Ride", 50, 7200, new DateTime(2026, 5, 1, 6, 0, 0)); // deleted on Strava
        var publisher = new EventProcessorTests.FakePublisher();
        var processor = new EventProcessor(strava, store, publisher);

        await processor.ReconcileAsync(Now);

        Assert.That(store.Items.Keys, Is.EqualTo(new long[] { 1 }));
        Assert.That(publisher.Forced, Is.EqualTo(new[] { true })); // heartbeat write
    }

    [Test]
    public async Task Batch_publishes_once_and_reports_only_failed_indexes()
    {
        var strava = new EventProcessorTests.FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        strava.Activities[3] = Sample.Activity(3, "Ride", 50, 7200, new DateTime(2026, 12, 2, 6, 0, 0));
        strava.Failures[2] = new StravaApiException(503, "Strava is down");
        var store = new EventProcessorTests.FakeStore();
        var publisher = new EventProcessorTests.FakePublisher();
        var processor = new EventProcessor(strava, store, publisher);

        var failed = await processor.ProcessBatchAsync(
            [Msg("create", 1, 1000), Msg("create", 2, 1000), Msg("create", 3, 1000)], Now);

        Assert.That(failed, Is.EqualTo(new[] { 1 }));
        Assert.That(publisher.Published, Has.Count.EqualTo(1));
        Assert.That(store.Items.Keys, Is.EquivalentTo(new long[] { 1, 3 }));
    }

    [Test]
    public async Task Permanent_strava_error_is_acknowledged_not_retried()
    {
        var strava = new EventProcessorTests.FakeStrava();
        strava.Failures[1] = new StravaApiException(403, "Forbidden");
        var processor = new EventProcessor(
            strava, new EventProcessorTests.FakeStore(), new EventProcessorTests.FakePublisher());

        var failed = await processor.ProcessBatchAsync([Msg("create", 1, 1000)], Now);

        Assert.That(failed, Is.Empty);
    }

    [Test]
    public async Task Publish_failure_asks_for_the_whole_batch_back()
    {
        var strava = new EventProcessorTests.FakeStrava();
        strava.Activities[1] = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0));
        var publisher = new EventProcessorTests.FakePublisher { FailNext = true };
        var processor = new EventProcessor(strava, new EventProcessorTests.FakeStore(), publisher);

        var failed = await processor.ProcessBatchAsync([Msg("create", 1, 1000)], Now);

        Assert.That(failed, Is.EqualTo(new[] { 0 }));
    }

    [Test]
    public void Year_and_week_flip_on_ist_not_utc()
    {
        // 2026-12-31 19:00 UTC is already 2027-01-01 00:30 in India.
        var newYearIst = new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc);
        var activities = new[]
        {
            Sample.Activity(1, "Run", 5, 1500, new DateTime(2027, 1, 1, 0, 15, 0)),
            Sample.Activity(2, "Run", 5, 1500, new DateTime(2026, 12, 20, 7, 0, 0)),
        };

        var stats = CardFormatter.Build(activities, newYearIst).Stats!;

        Assert.That(stats.Year, Is.EqualTo(2027));
        Assert.That(stats.RunKmThisYear, Is.EqualTo(5.0));
        // 1 Jan 2027 is a Friday; its week starts Monday 28 Dec 2026.
        Assert.That(stats.Weeks[^1].Start, Is.EqualTo("2026-12-28"));
        Assert.That(stats.Weeks[^1].Runs, Is.EqualTo(1));
    }

    [Test]
    public void Stats_carry_other_sessions_elevation_streak_and_latest()
    {
        var run = Sample.Activity(1, "Run", 10, 3000, new DateTime(2026, 12, 23, 7, 0, 0)) with
        {
            TotalElevationGainMeters = 120.4,
        };
        var ride = Sample.Activity(2, "Ride", 50, 7200, new DateTime(2026, 12, 22, 6, 0, 0)) with
        {
            TotalElevationGainMeters = 300.6,
        };
        var swim = Sample.Activity(3, "Swim", 1, 1800, new DateTime(2026, 12, 21, 6, 0, 0));
        var oldRun = Sample.Activity(4, "Run", 5, 1500, new DateTime(2025, 6, 1, 7, 0, 0)) with
        {
            TotalElevationGainMeters = 50,
        };

        var stats = CardFormatter.Build([run, ride, swim, oldRun], Now).Stats!;

        Assert.That(stats.OtherSessions, Is.EqualTo(1));
        Assert.That(stats.ElevationGainM, Is.EqualTo(471));
        Assert.That(stats.ElevationGainMThisYear, Is.EqualTo(421));
        Assert.That(stats.CurrentStreakDays, Is.EqualTo(3)); // 21, 22, 23 Dec
        Assert.That(stats.LatestActivity!.Kind, Is.EqualTo("run"));
        Assert.That(stats.LatestActivity.DistanceKm, Is.EqualTo(10.0));
        Assert.That(stats.LatestActivity.StartDateLocal, Is.EqualTo("2026-12-23T07:00:00"));
    }

    [Test]
    public void Streak_survives_a_rest_day_today_but_not_two()
    {
        var yesterday = Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 22, 7, 0, 0));
        var dayBefore = Sample.Activity(2, "Run", 5, 1500, new DateTime(2026, 12, 21, 7, 0, 0));
        Assert.That(CardFormatter.Build([yesterday, dayBefore], Now).Stats!.CurrentStreakDays, Is.EqualTo(2));

        var stale = Sample.Activity(3, "Run", 5, 1500, new DateTime(2026, 12, 20, 7, 0, 0));
        Assert.That(CardFormatter.Build([stale], Now).Stats!.CurrentStreakDays, Is.EqualTo(0));
    }

    [Test]
    public void Best_efforts_sentence_is_derived_from_the_list()
    {
        Assert.That(CardFormatter.BestEffortsSentence,
            Is.EqualTo("Best efforts: 5K in 24:15, 10K in 49:19 and a half marathon in 1:46:21."));
    }

    [Test]
    public void Same_payload_ignoring_updated_at_is_detected()
    {
        var payload = CardFormatter.Build(
            [Sample.Activity(1, "Run", 5, 1500, new DateTime(2026, 12, 1, 7, 0, 0))], Now);
        var published = CardPayloadJson.Serialize(payload);
        var later = payload with { UpdatedAt = "2027-01-01T00:00:00Z" };

        Assert.That(CardPayloadJson.IsSameExceptUpdatedAt(published, later), Is.True);
        Assert.That(CardPayloadJson.IsSameExceptUpdatedAt(published,
            CardFormatter.Build([], Now)), Is.False);
        Assert.That(CardPayloadJson.IsSameExceptUpdatedAt(null, payload), Is.False);
        Assert.That(CardPayloadJson.IsSameExceptUpdatedAt("not json", payload), Is.False);
    }
}
