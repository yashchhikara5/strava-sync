namespace StravaSync.Core;

/// <summary>Worker logic: apply one queue message to the store, then publish fresh card text.</summary>
public sealed class EventProcessor
{
    private readonly IStravaClient _strava;
    private readonly IActivityStore _store;
    private readonly ICardPublisher _publisher;

    public EventProcessor(IStravaClient strava, IActivityStore store, ICardPublisher publisher)
    {
        _strava = strava;
        _store = store;
        _publisher = publisher;
    }

    public async Task ProcessAsync(QueueMessage message, DateTime utcNow, CancellationToken cancellationToken = default)
    {
        if (message.AspectType == "delete")
        {
            await _store.DeleteAsync(message.ObjectId, cancellationToken);
        }
        else
        {
            // create and update both need the latest copy from Strava.
            var activity = await _strava.GetActivityAsync(message.ObjectId, cancellationToken);
            if (activity is not null)
            {
                await _store.UpsertAsync(activity, cancellationToken);
            }
        }

        var activities = await _store.ListAsync(cancellationToken);
        await _publisher.PublishAsync(CardFormatter.Build(activities, utcNow.Year, utcNow), cancellationToken);
    }

    /// <summary>One-time sync: load every Strava activity into the store, then publish.</summary>
    public async Task ReconcileAsync(DateTime utcNow, CancellationToken cancellationToken = default)
    {
        var all = await _strava.GetAllActivitiesAsync(cancellationToken);
        foreach (var activity in all)
        {
            await _store.UpsertAsync(activity, cancellationToken);
        }

        var activities = await _store.ListAsync(cancellationToken);
        await _publisher.PublishAsync(CardFormatter.Build(activities, utcNow.Year, utcNow), cancellationToken);
    }
}
