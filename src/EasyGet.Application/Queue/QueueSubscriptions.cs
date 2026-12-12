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
            var restoredCorrelations = new Dictionary<CollectionTaskCorrelation, DownloadStatus>();
            foreach (var task in tasks)
                if (IsTracked(task) && !string.IsNullOrWhiteSpace(task.Id))
                    restoredCorrelations.TryAdd(new(task.CollectionSubscriptionId, task.CollectionEntryKey, task.Id), task.Status);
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
                    reconciledItems.Add(CollectionSubscriptionItemStateUpdate.Transition(
                        item.EntryKey, reconciledState.Value, item.TaskId));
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
        if (!IsTracked(task))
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
                [CollectionSubscriptionItemStateUpdate.Transition(task.CollectionEntryKey, state.Value, task.Id)]);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[DownloadQueue] Could not update collection item state: {ex.Message}");
        }
    }

    public async Task<bool> TryQueueRetryAsync(DownloadTask task)
    {
        if (!IsTracked(task))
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

        return await history.UpdateCollectionSubscriptionItemStatesAsync(task.CollectionSubscriptionId,
            [CollectionSubscriptionItemStateUpdate.Transition(task.CollectionEntryKey,
                CollectionSubscriptionItemState.Queued, item.TaskId, task.Id)]).ConfigureAwait(false) > 0;
    }

    private static bool IsTracked(DownloadTask task)
        => task.CollectionSubscriptionId > 0 && !string.IsNullOrWhiteSpace(task.CollectionEntryKey);

    internal static CollectionSubscriptionItemState? Outcome(DownloadStatus status) => status switch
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
