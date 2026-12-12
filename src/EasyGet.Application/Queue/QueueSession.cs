using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Observes recoverable task state and protects an unreadable session against accidental overwrite.</summary>
internal sealed class QueueSession : IDisposable
{
    private readonly ObservableCollection<DownloadTask> _tasks;
    private readonly IQueuePersistence _storage;
    private readonly IQueueDispatcher _dispatcher;
    private readonly HashSet<DownloadTask> _trackedTasks = [];
    private int _disposed;
    private int _restoring;
    private int _reliable = 1;

    public QueueSession(ObservableCollection<DownloadTask> tasks, IQueuePersistence storage, IQueueDispatcher dispatcher)
    {
        _tasks = tasks;
        _storage = storage;
        _dispatcher = dispatcher;
        _tasks.CollectionChanged += OnTasksChanged;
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

        var addedCount = 0;
        Interlocked.Increment(ref _restoring);
        try
        {
            var existingIds = _tasks.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var task in restoredTasks)
            {
                if (!existingIds.Add(task.Id))
                    continue;

                _tasks.Add(task);
                addedCount++;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _restoring);
        }

        return addedCount;
    }

    public Task FlushAsync(CancellationToken cancellationToken)
        => IsReliable ? _storage.FlushAsync(_tasks.ToArray(), cancellationToken) : Task.CompletedTask;

    private void OnTasksChanged(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (DownloadTask task in e.OldItems)
            {
                task.PropertyChanged -= OnPersistedTaskPropertyChanged;
                _trackedTasks.Remove(task);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (DownloadTask task in e.NewItems)
            {
                if (_trackedTasks.Add(task))
                    task.PropertyChanged += OnPersistedTaskPropertyChanged;
            }
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var task in _trackedTasks)
                task.PropertyChanged -= OnPersistedTaskPropertyChanged;
            _trackedTasks.Clear();
            foreach (var task in _tasks)
            {
                _trackedTasks.Add(task);
                task.PropertyChanged += OnPersistedTaskPropertyChanged;
            }
        }

        ScheduleSave();
    }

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
        if (!CanScheduleSave)
            return;

        _dispatcher.Post(() =>
        {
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

        _tasks.CollectionChanged -= OnTasksChanged;
        foreach (var task in _trackedTasks)
            task.PropertyChanged -= OnPersistedTaskPropertyChanged;
        _trackedTasks.Clear();
    }
}
