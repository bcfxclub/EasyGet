using EasyGet.Models;

namespace EasyGet.Services;

public interface ISubscriptionScheduleReader
{
    Task<List<CollectionSubscription>> GetCollectionSubscriptionSchedulesAsync();
}

public interface ICollectionPlaylistClient
{
    Task<PlaylistFetchResult> FetchPlaylistInfoAsync(
        string url,
        CancellationToken cancellationToken = default);

    Task<VideoInfo?> GetVideoInfoAsync(
        string url,
        CancellationToken cancellationToken = default);
}

public interface ICollectionRefreshStore
{
    Task<CollectionSubscription?> GetAsync(long subscriptionId);

    Task<CollectionSubscriptionRefreshResult> ApplySnapshotAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> snapshot,
        string? title,
        DateTimeOffset attemptedAtUtc);

    Task<CollectionSubscription> RecordFailureAsync(
        long subscriptionId,
        string errorMessage,
        DateTimeOffset attemptedAtUtc);
}
