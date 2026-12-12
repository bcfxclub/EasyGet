using EasyGet.Models;

namespace EasyGet.Services;

internal sealed class HistoryCollectionRefreshStore(HistoryService historyService)
    : ICollectionRefreshStore
{
    private readonly HistoryService _historyService =
        historyService ?? throw new ArgumentNullException(nameof(historyService));

    public Task<CollectionSubscription?> GetAsync(long subscriptionId)
        => _historyService.GetCollectionSubscriptionAsync(subscriptionId);

    public Task<CollectionSubscriptionRefreshResult> ApplySnapshotAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> snapshot,
        string? title,
        DateTimeOffset attemptedAtUtc)
        => _historyService.ApplyCollectionSubscriptionSnapshotAsync(
            subscriptionId,
            snapshot,
            title,
            attemptedAtUtc);

    public Task<CollectionSubscription> RecordFailureAsync(
        long subscriptionId,
        string errorMessage,
        DateTimeOffset attemptedAtUtc)
        => _historyService.RecordCollectionSubscriptionRefreshFailureAsync(
            subscriptionId,
            errorMessage,
            attemptedAtUtc);
}
