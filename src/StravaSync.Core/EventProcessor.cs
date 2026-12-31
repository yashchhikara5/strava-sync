namespace StravaSync.Core;

/// <summary>
/// Worker logic: apply queue messages to the store, then publish fresh
/// card text once. SQS is at-least-once and unordered, so every write is
/// stamped with the webhook event time and older events are ignored;
/// deletes leave tombstones so a redelivered create cannot resurrect an
/// activity. Concurrent containers are safe: applies are idempotent and
/// event-time ordered, and a publish is derived from the whole store, so
/// last-writer-wins still lands on the same payload.
/// </summary>
public sealed class EventProcessor
{
    private readonly IStravaClient _strava;
    private readonly IActivityStore _store;
    private readonly ICardPublisher _publisher;
    private readonly Action<string> _log;

    public EventProcessor(
        IStravaClient strava,
        IActivityStore store,
        ICardPublisher publisher,
        Action<string>? log = null)
    {
        _strava = strava;
        _store = store;
        _publisher = publisher;
        _log = log ?? (_ => { });
    }

    /// <summary>Applies one message and publishes. Kept for single-message callers and tests.</summary>
    public async Task ProcessAsync(QueueMessage message, DateTime utcNow, CancellationToken cancellationToken = default)
    {
        await ApplyAsync(message, cancellationToken);
        await PublishAsync(utcNow, force: false, cancellationToken);
    }

    /// <summary>
    /// Applies a whole SQS batch, then publishes once. Returns the indexes
    /// of messages that should be retried (partial batch failures).
    /// Permanent Strava errors (non-retryable 4xx) are logged and
    /// acknowledged instead of burning receives into the DLQ. If the
    /// publish itself fails, every applied message is reported failed so
    /// the batch is redelivered and the publish retried; re-applying is
    /// idempotent.
    /// </summary>
    public async Task<IReadOnlyList<int>> ProcessBatchAsync(
        IReadOnlyList<QueueMessage> messages, DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var failed = new List<int>();
        var appliedAny = false;

        for (var i = 0; i < messages.Count; i++)
        {
            try
            {
                await ApplyAsync(messages[i], cancellationToken);
                appliedAny = true;
            }
            catch (StravaApiException ex) when (!ex.IsRetryable)
            {
                _log($"Dropping {messages[i].AspectType} for activity {messages[i].ObjectId}: " +
                     $"Strava answered {ex.StatusCode}, retrying will not help.");
                appliedAny = true; // state may be stale; a publish is still worthwhile
            }
            catch (Exception ex)
            {
                _log($"Message for activity {messages[i].ObjectId} failed: {ex.Message}");
                failed.Add(i);
            }
        }

        if (appliedAny)
        {
            try
            {
                await PublishAsync(utcNow, force: false, cancellationToken);
            }
            catch (Exception ex)
            {
                _log($"Publish failed, asking SQS to redeliver the batch: {ex.Message}");
                return Enumerable.Range(0, messages.Count).ToList();
            }
        }

        return failed;
    }

    /// <summary>Applies one webhook event to the store without publishing.</summary>
    public async Task ApplyAsync(QueueMessage message, CancellationToken cancellationToken = default)
    {
        if (await IsStaleAsync(message, cancellationToken))
        {
            _log($"Ignoring stale {message.AspectType} for activity {message.ObjectId} " +
                 $"(event_time {message.EventTime} is older than the last write).");
            return;
        }

        if (message.AspectType == "delete")
        {
            await _store.DeleteAsync(message.ObjectId, message.EventTime, cancellationToken);
            return;
        }

        // create and update both need the latest copy from Strava.
        var activity = await _strava.GetActivityAsync(message.ObjectId, cancellationToken);
        if (activity is null)
        {
            // 404: deleted or made private since the event fired. Either
            // way it must not stay on the public site.
            _log($"Activity {message.ObjectId} is gone from Strava (404); removing it from the store.");
            await _store.DeleteAsync(message.ObjectId, message.EventTime, cancellationToken);
            return;
        }

        await _store.UpsertAsync(activity, message.EventTime, cancellationToken);
    }

    private async Task<bool> IsStaleAsync(QueueMessage message, CancellationToken cancellationToken)
    {
        if (message.EventTime <= 0)
        {
            return false; // no timestamp to compare; apply as before
        }

        var last = await _store.GetLastEventTimeAsync(message.ObjectId, cancellationToken);
        // Strictly older only: an equal timestamp is a redelivery of the
        // same event, and re-applying it is idempotent.
        return last is not null && message.EventTime < last.Value;
    }

    /// <summary>Recomputes the payload from the store and publishes it.</summary>
    public async Task<bool> PublishAsync(DateTime utcNow, bool force, CancellationToken cancellationToken = default)
    {
        var activities = await _store.ListAsync(cancellationToken);
        return await _publisher.PublishAsync(CardFormatter.Build(activities, utcNow), force, cancellationToken);
    }

    /// <summary>
    /// Full sync from Strava: upsert everything Strava returns, delete
    /// (tombstone) anything in the store Strava no longer returns, then
    /// publish. Runs on a schedule (every 6 days) as self-healing for missed
    /// webhooks, and on demand for backfill. Writes are stamped with the
    /// reconcile time, so webhook events older than the reconcile that
    /// arrive late are ignored; anything they described is already in the
    /// fetched list.
    /// </summary>
    public async Task ReconcileAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var stamp = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var all = await _strava.GetAllActivitiesAsync(cancellationToken);
        foreach (var activity in all)
        {
            await _store.UpsertAsync(activity, stamp, cancellationToken);
        }

        var liveIds = all.Select(a => a.Id).ToHashSet();
        var stored = await _store.ListAsync(cancellationToken);
        foreach (var stale in stored.Where(a => !liveIds.Contains(a.Id)))
        {
            _log($"Reconcile: activity {stale.Id} is no longer on Strava; removing it.");
            await _store.DeleteAsync(stale.Id, stamp, cancellationToken);
        }

        // Force the write so updated_at also serves as a heartbeat: the
        // staleness alarm watches for publishes stopping altogether.
        await PublishAsync(utcNow, force: true, cancellationToken);
    }
}
