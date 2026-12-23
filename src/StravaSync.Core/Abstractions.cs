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
    Task UpsertAsync(StravaActivity activity, CancellationToken cancellationToken);
    Task DeleteAsync(long activityId, CancellationToken cancellationToken);
    Task<IReadOnlyList<StravaActivity>> ListAsync(CancellationToken cancellationToken);
}

public interface ICardPublisher
{
    Task PublishAsync(CardPayload payload, CancellationToken cancellationToken);
}
