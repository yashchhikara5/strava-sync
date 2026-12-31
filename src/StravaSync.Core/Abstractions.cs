namespace StravaSync.Core;

public interface IEventQueue
{
    Task SendAsync(QueueMessage message, CancellationToken cancellationToken);
}

public interface IStravaClient
{
    /// <summary>Returns null when Strava answers 404 (activity deleted or private).</summary>
    Task<StravaActivity?> GetActivityAsync(long activityId, CancellationToken cancellationToken);

    Task<IReadOnlyList<StravaActivity>> GetAllActivitiesAsync(CancellationToken cancellationToken);
}

public interface IActivityStore
{
    /// <summary>
    /// Stores the activity, stamped with the webhook event time that caused
    /// the write (unix seconds; 0 when unknown, e.g. legacy items).
    /// </summary>
    Task UpsertAsync(StravaActivity activity, long eventTime, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the activity and leaves a tombstone stamped with
    /// <paramref name="eventTime"/>, so an older redelivered create/update
    /// cannot resurrect it.
    /// </summary>
    Task DeleteAsync(long activityId, long eventTime, CancellationToken cancellationToken);

    /// <summary>Event time of the last write (upsert or tombstone) for this activity, or null if never seen.</summary>
    Task<long?> GetLastEventTimeAsync(long activityId, CancellationToken cancellationToken);

    /// <summary>All live activities. Tombstones are excluded.</summary>
    Task<IReadOnlyList<StravaActivity>> ListAsync(CancellationToken cancellationToken);
}

public interface ICardPublisher
{
    /// <summary>
    /// Publishes the payload. When <paramref name="force"/> is false the
    /// write is skipped if the published file already carries the same
    /// content (ignoring updated_at). Returns true when a write happened.
    /// </summary>
    Task<bool> PublishAsync(CardPayload payload, bool force, CancellationToken cancellationToken);
}
