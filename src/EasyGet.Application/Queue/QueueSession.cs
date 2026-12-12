using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace EasyGet.Services;

/// <summary>Observes recoverable task state and protects an unreadable session against accidental overwrite.</summary>
internal sealed class QueueSession : IDisposable
{
    private readonly SnapshotCollection<DownloadTask> _tasks;
    private readonly IQueuePersistence _storage;
    private readonly IQueueDispatcher _dispatcher;
    private readonly Action _unsubscribe;
    private int _pendingSave;
    private int _disposed;
    private int _restoring;
    private int _reliable = 1;

    public QueueSession(SnapshotCollection<DownloadTask> tasks, IQueuePersistence storage, IQueueDispatcher dispatcher)
    {
        _tasks = tasks;
        _storage = storage;
        _dispatcher = dispatcher;
        _unsubscribe = tasks.ObserveItems(OnPersistedTaskPropertyChanged, ScheduleSave);
    }

    public bool IsReliable => Volatile.Read(ref _reliable) != 0;

    public async Task<int> RestoreAsync(CancellationToken cancellationToken)
    {
        var restoreResult = await _storage
            .RestoreWithStatusAsync(cancellationToken)
            .ConfigureAwait(true);
        Volatile.Write(ref _reliable, restoreResult.IsReliable ? 1 : 0);
        var restoredTasks = restoreResult.Tasks;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var existingIds = _tasks.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        var added = restoredTasks.Where(task => existingIds.Add(task.Id)).ToArray();
        if (added.Length == 0)
            return 0;

        Interlocked.Increment(ref _restoring);
        try { _tasks.ReplaceWith(_tasks.Concat(added)); }
        finally { Interlocked.Decrement(ref _restoring); }
        return added.Length;
    }

    public Task FlushAsync(CancellationToken cancellationToken)
        => IsReliable ? _storage.FlushAsync(_tasks.ToArray(), cancellationToken) : Task.CompletedTask;

    private void OnPersistedTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadTask.Status)
            or nameof(DownloadTask.ScheduledStartTimeUtc))
        {
            ScheduleSave();
        }
    }

    private bool CanScheduleSave
        => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _restoring) == 0 && IsReliable;

    public void ScheduleSave()
    {
        if (!CanScheduleSave || Interlocked.Exchange(ref _pendingSave, 1) != 0)
            return;

        _dispatcher.Post(() =>
        {
            Volatile.Write(ref _pendingSave, 0);
            if (!CanScheduleSave)
                return;

            try
            {
                _storage.ScheduleSave(_tasks.ToArray());
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[DownloadQueue] Queue persistence scheduling skipped: {ex.Message}");
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DownloadQueue] Final queue persistence failed: {ex.Message}");
        }

        _unsubscribe();
    }
}
