using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Reconciles queued collection entries without overwriting a more recent task's claim.</summary>
internal sealed class QueueSubscriptions(IQueueHistory history)
{
    public async Task ReconcileAsync(
        IEnumerable<DownloadTask> tasks,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var restoredCorrelations = tasks
                .Where(task => task.CollectionSubscriptionId > 0
                               && !string.IsNullOrWhiteSpace(task.CollectionEntryKey)
                               && !string.IsNullOrWhiteSpace(task.Id))
                .GroupBy(task => new CollectionTaskCorrelation(
                    task.CollectionSubscriptionId,
                    task.CollectionEntryKey,
                    task.Id))
                .ToDictionary(group => group.Key, group => group.First().Status);
            var subscriptions = await history.GetCollectionSubscriptionsAsync()
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var subscription in subscriptions)
            {
                var reconciledItems = new List<CollectionSubscriptionItemStateUpdate>();
                foreach (var item in subscription.Items.Where(item =>
                             item.State == CollectionSubscriptionItemState.Queued))
                {
                    var correlation = new CollectionTaskCorrelation(
                        subscription.Id,
                        item.EntryKey,
                        item.TaskId);
                    var reconciledState = restoredCorrelations.TryGetValue(correlation, out var restoredStatus)
                        ? Outcome(restoredStatus)
                        : CollectionSubscriptionItemState.New;

                    if (reconciledState is null)
                        continue;
                    reconciledItems.Add(new CollectionSubscriptionItemStateUpdate
                    {
                        EntryKey = item.EntryKey,
                        State = reconciledState.Value,
                        TaskId = "",
                        ExpectedTaskId = item.TaskId
                    });
                }

                if (reconciledItems.Count == 0)
                    continue;

                await history.UpdateCollectionSubscriptionItemStatesAsync(
                        subscription.Id,
                        reconciledItems)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[DownloadQueue] Could not reconcile restored collection tasks: {ex.Message}");
        }
    }

    public async Task RecordOutcomeAsync(DownloadTask task)
    {
        if (task.CollectionSubscriptionId <= 0
            || string.IsNullOrWhiteSpace(task.CollectionEntryKey))
        {
            return;
        }

        var state = Outcome(task.Status);
        if (state is null)
            return;

        try
        {
            await history.UpdateCollectionSubscriptionItemStatesAsync(
                task.CollectionSubscriptionId,
                [new CollectionSubscriptionItemStateUpdate
                {
                    EntryKey = task.CollectionEntryKey,
                    State = state.Value,
                    TaskId = "",
                    ExpectedTaskId = task.Id
                }]);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[DownloadQueue] Could not update collection item state: {ex.Message}");
        }
    }

    public async Task<bool> TryQueueRetryAsync(DownloadTask task)
    {
        if (task.CollectionSubscriptionId <= 0
            || string.IsNullOrWhiteSpace(task.CollectionEntryKey))
        {
            return true;
        }

        var subscription = await history
            .GetCollectionSubscriptionAsync(task.CollectionSubscriptionId)
            .ConfigureAwait(false);
        var item = subscription?.Items.FirstOrDefault(candidate => string.Equals(
            candidate.EntryKey,
            task.CollectionEntryKey,
            StringComparison.Ordinal));
        if (item is null)
            return true;
        if (!string.IsNullOrEmpty(item.TaskId)
            && !string.Equals(item.TaskId, task.Id, StringComparison.Ordinal))
        {
            return false;
        }

        var affected = await history.UpdateCollectionSubscriptionItemStatesAsync(
                task.CollectionSubscriptionId,
                [new CollectionSubscriptionItemStateUpdate
                {
                    EntryKey = task.CollectionEntryKey,
                    State = CollectionSubscriptionItemState.Queued,
                    TaskId = task.Id,
                    ExpectedTaskId = item.TaskId
                }])
            .ConfigureAwait(false);
        return affected > 0;
    }

    private static CollectionSubscriptionItemState? Outcome(DownloadStatus status) => status switch
    {
        DownloadStatus.Completed => CollectionSubscriptionItemState.Downloaded,
        DownloadStatus.Failed => CollectionSubscriptionItemState.Failed,
        DownloadStatus.Cancelled => CollectionSubscriptionItemState.New,
        _ => null
    };

    private readonly record struct CollectionTaskCorrelation(
        long SubscriptionId,
        string EntryKey,
        string TaskId);
}
