using EasyGet.Models;
using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public sealed class DownloadManagerQueueTests
{
    [Fact]
    public async Task DueWork_FlushesBeforeExecutionAndRecordsCompletionWithoutDesktopServices()
    {
        using var root = new TestDirectory();
        var storage = new MemoryQueue();
        var history = new MemoryHistory();
        var dispatcher = new RecordingDispatcher();
        var execution = new RecordingExecution(storage);
        var destination = root.Path("first");
        using var queue = new DownloadQueue(execution, history, 1, () => destination, storage, dispatcher);
        var task = new DownloadTask { Url = "https://example.test/watch/123" };
        destination = root.Path("second");

        await queue.ScheduleAsync(task, DateTimeOffset.UtcNow.AddMinutes(-1));
        await queue.WaitForIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, dispatcher.Activations);
        Assert.True(dispatcher.Updates > 0);
        Assert.True(dispatcher.Posts > 0);
        Assert.Equal(DownloadStatus.Resolving, execution.StatusSavedBeforeStart);
        Assert.Equal(destination, task.OutputDirectory);
        Assert.Equal(DownloadStatus.Completed, task.Status);
        Assert.Null(task.ScheduledStartTimeUtc);
        Assert.Equal("Resolved title", Assert.Single(history.Entries).Title);
        Assert.Same(task, Assert.Single(queue.Tasks));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restore_DeduplicatesAndOnlyReconcilesOrPersistsReliableSnapshots(bool reliable)
    {
        var restored = new DownloadTask { Id = "one", Status = DownloadStatus.Paused };
        var storage = new MemoryQueue
        {
            Snapshot = new TaskQueueRestoreResult([restored, new DownloadTask { Id = restored.Id }], reliable)
        };
        var history = new MemoryHistory();
        using (var queue = new DownloadQueue(new RecordingExecution(storage), history, 1, () => "", storage))
        {
            Assert.Equal(1, await queue.RestoreAsync());
            Assert.Same(restored, Assert.Single(queue.Tasks));
            Assert.Equal(DownloadStatus.Paused, restored.Status);
            Assert.Equal(reliable ? 1 : 0, history.Queries);
            Assert.Equal(reliable ? 1 : 0, storage.Posts);
            await queue.CancelAsync(restored.Id);
            await queue.FlushAsync();
            Assert.Equal(reliable ? 2 : 0, storage.Posts);
            Assert.Equal(reliable ? 1 : 0, storage.Flushes);
        }

        Assert.Equal(reliable ? 2 : 0, storage.Flushes);
        restored.Status = DownloadStatus.Paused;
        Assert.Equal(reliable ? 2 : 0, storage.Posts);
    }

    [Fact]
    public async Task LateProgressDoesNotUndoCompletionWhileHistoryIsSaving()
    {
        using var root = new TestDirectory();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new MemoryHistory { Save = saved.Task };
        var dispatcher = new RecordingDispatcher { Defer = true };
        using var queue = new DownloadQueue(new RecordingExecution(new MemoryQueue()), history, 1,
            () => root.DirectoryPath, dispatcher: dispatcher);
        var task = new DownloadTask { Url = "https://example.test/sample" };
        await queue.EnqueueAsync(task, new VideoInfo { Title = "test" });
        try
        {
            Assert.Single(history.Entries);
            Assert.Equal(1, dispatcher.Posts);
            Assert.Single(dispatcher.Pending).Invoke();
            Assert.Equal(DownloadStatus.Completed, task.Status);
            Assert.Equal(100, task.Progress);
            Assert.Equal(0, task.Speed);
            Assert.Equal(0, task.Eta);
        }
        finally { saved.SetResult(); }
        await queue.WaitForIdleAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RetrySnapshotCannotReinsertAnAlreadyRemovedTask()
    {
        using var queue = new DownloadQueue(new RecordingExecution(new MemoryQueue()), new MemoryHistory(), 1, () => "");
        var task = new DownloadTask { Url = "https://example.test/test", Status = DownloadStatus.Failed };
        queue.Tasks.Add(task);
        Assert.Equal(1, queue.ClearFinishedTasks());
        await queue.RestartAsync(task, retry: true);
        Assert.Empty(queue.Tasks);
        Assert.Equal(DownloadStatus.Failed, task.Status);
    }

    private sealed class RecordingExecution(MemoryQueue storage) : IDownloadExecution
    {
        public DownloadStatus? StatusSavedBeforeStart { get; private set; }

        public Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken)
        {
            StatusSavedBeforeStart = storage.LastFlushedStatus;
            return Task.FromResult<VideoInfo?>(new VideoInfo { Title = "Resolved title" });
        }

        public Task DownloadAsync(DownloadTask task, IProgress<DownloadProgress> progress,
            Action<string> log, CancellationToken token)
        {
            task.Status = DownloadStatus.Downloading;
            for (var i = 0; i < 1000; i++)
                progress.Report(new DownloadProgress { Percent = i / 10d, Speed = 1500, Eta = 2 });
            task.Progress = 100;
            task.Status = DownloadStatus.Completed;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryQueue : IQueuePersistence
    {
        public TaskQueueRestoreResult Snapshot { get; init; } = new([], true);
        public DownloadStatus? LastFlushedStatus { get; private set; }
        public int Posts { get; private set; }
        public int Flushes { get; private set; }

        public Task<TaskQueueRestoreResult> RestoreWithStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(Snapshot);

        public void ScheduleSave(IEnumerable<DownloadTask> tasks) => Posts++;

        public Task FlushAsync(IEnumerable<DownloadTask> tasks, CancellationToken cancellationToken)
        {
            Flushes++;
            LastFlushedStatus = tasks.Single().Status;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryHistory : IQueueHistory
    {
        public Task Save { get; init; } = Task.CompletedTask;
        public List<DownloadHistory> Entries { get; } = [];
        public int Queries { get; private set; }

        public Task AddAsync(DownloadHistory history)
        {
            Entries.Add(history);
            return Save;
        }

        public Task<List<CollectionSubscription>> GetCollectionSubscriptionsAsync()
        {
            Queries++;
            return Task.FromResult<List<CollectionSubscription>>([]);
        }

        public Task<CollectionSubscription?> GetCollectionSubscriptionAsync(long subscriptionId)
            => throw new NotSupportedException();

        public Task<int> UpdateCollectionSubscriptionItemStatesAsync(long subscriptionId,
            IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> updates, DateTimeOffset? changedAtUtc)
            => throw new NotSupportedException();
    }

    private sealed class RecordingDispatcher : IQueueDispatcher
    {
        public bool Defer { get; init; }
        public List<Action> Pending { get; } = [];
        public int Activations { get; private set; }
        public int Updates { get; private set; }
        public int Posts { get; private set; }

        public bool Invoke(Func<bool> update)
        {
            Updates++;
            return update();
        }

        public Task InvokeAsync(Func<Task> start)
        {
            Activations++;
            return start();
        }

        public void Post(Action action)
        {
            Posts++;
            if (Defer) Pending.Add(action);
            else action();
        }
    }
}
