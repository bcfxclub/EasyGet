using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>History operations used when a queued item changes state.</summary>
public interface IQueueHistory
{
    Task AddAsync(DownloadHistory history);
    Task<List<CollectionSubscription>> GetCollectionSubscriptionsAsync();
    Task<CollectionSubscription?> GetCollectionSubscriptionAsync(long subscriptionId);
    Task<int> UpdateCollectionSubscriptionItemStatesAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> updates,
        DateTimeOffset? changedAtUtc = null);
}

/// <summary>An unreliable restore must not overwrite a previous session or reset its subscriptions.</summary>
public readonly record struct TaskQueueRestoreResult(IReadOnlyList<DownloadTask> Tasks, bool IsReliable);

public interface IQueuePersistence
{
    Task<TaskQueueRestoreResult> RestoreWithStatusAsync(CancellationToken cancellationToken = default);
    void ScheduleSave(IEnumerable<DownloadTask> tasks);
    Task FlushAsync(IEnumerable<DownloadTask> tasks, CancellationToken cancellationToken = default);
}

/// <summary>Dispatches work to the thread owning the observable queue.</summary>
public interface IQueueDispatcher
{
    bool Invoke(Func<bool> update);
    Task InvokeAsync(Func<Task> start);
    void Post(Action action);
}

internal sealed class InlineQueueDispatcher : IQueueDispatcher
{
    public static InlineQueueDispatcher Instance { get; } = new();

    public bool Invoke(Func<bool> update) => update();
    public Task InvokeAsync(Func<Task> start) => start();
    public void Post(Action action) => action();
}
