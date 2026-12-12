using System.Collections.ObjectModel;

namespace EasyGet.Services;

/// <summary>Coordinates download attempts, scheduled starts and recovery for a single queue.</summary>
public partial class DownloadQueue : IDisposable
{
    private readonly IDownloadExecution _executionService;
    private readonly DownloadHistoryRecorder _historyRecorder;
    private readonly QueueSubscriptions _subscriptions;
    private readonly Func<string> _defaultDownloadPath;
    private readonly IQueueDispatcher _dispatcher;
    private readonly QueueSession? _session;
    private readonly QueueActivity _activity = new();
    private readonly MetadataQueue _metadataQueue;
    private readonly DynamicConcurrencyGate _downloadGate;
    // Scheduled starts and retries must claim the same task atomically.
    private readonly object _attemptLock = new();
    private readonly Dictionary<DownloadTask, DownloadAttempt> _activeAttempts = [];
    private readonly Dictionary<DownloadTask, ScheduledDownload> _scheduledDownloads = [];
    private readonly HashSet<DownloadTask> _queuedTasks = [];
    private int _disposed;

    /// <summary>所有任务</summary>
    public SnapshotCollection<DownloadTask> Tasks { get; } = [];

    /// <summary>Remove terminal entries with one collection reset and one persistence request.</summary>
    public int ClearFinishedTasks()
    {
        var unfinished = Tasks.Where(task => task.Status is not
            (DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)).ToArray();
        var removed = Tasks.Count - unfinished.Length;
        if (removed > 0)
            Tasks.ReplaceWith(unfinished);
        return removed;
    }

    /// <summary>日志回调</summary>
    public event Action<string>? LogReceived;

    /// <summary>任务完成回调（包含完成、失败、取消）</summary>
    public event Action<DownloadTask>? TaskFinished;

    public DownloadQueue(
        IDownloadExecution execution,
        IQueueHistory history,
        int maxConcurrentDownloads,
        Func<string> defaultDownloadPath,
        IQueuePersistence? persistence = null,
        IQueueDispatcher? dispatcher = null)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(defaultDownloadPath);

        _executionService = execution;
        _historyRecorder = new DownloadHistoryRecorder(history);
        _subscriptions = new QueueSubscriptions(history);
        _defaultDownloadPath = defaultDownloadPath;
        _dispatcher = dispatcher ?? InlineQueueDispatcher.Instance;
        _downloadGate = new DynamicConcurrencyGate(NormalizeConcurrencyLimit(maxConcurrentDownloads));
        _metadataQueue = new MetadataQueue(ResolveMetadataAsync, FailMetadataAttempt);

        Tasks.CollectionChanged += OnTasksCollectionChangedForScheduling;
        if (persistence is not null)
            _session = new QueueSession(Tasks, persistence, _dispatcher);
    }

    /// <summary>
    /// Restores the previous session. Interrupted work remains paused; due scheduled work starts promptly.
    /// </summary>
    public async Task<int> RestoreAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_session is null)
            return 0;

        var addedCount = await _session.RestoreAsync(cancellationToken).ConfigureAwait(true);
        if (_session.IsReliable)
            await _subscriptions.ReconcileAsync(Tasks, cancellationToken).ConfigureAwait(true);

        foreach (var task in Tasks.Where(task => task.Status == DownloadStatus.Scheduled).ToArray())
            RegisterRestoredScheduledDownload(task);

        _session.ScheduleSave();
        return addedCount;
    }

    /// <summary>Immediately writes the latest recoverable queue snapshot.</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default)
        => _session?.FlushAsync(cancellationToken) ?? Task.CompletedTask;

    public Task WaitForIdleAsync(CancellationToken cancellationToken)
        => _activity.WaitForIdleAsync(cancellationToken);

    /// <summary>
    /// 更新并发限制
    /// </summary>
    public void UpdateConcurrencyLimit(int maxConcurrent) => _downloadGate.UpdateLimit(NormalizeConcurrencyLimit(maxConcurrent));

    internal static int NormalizeConcurrencyLimit(int maxConcurrent) => DownloadConcurrencyPolicy.ClampDownloads(maxConcurrent);

    /// <summary>
    /// 添加并开始下载任务
    /// </summary>
    public async Task EnqueueAsync(DownloadTask task, VideoInfo? resolvedInfo = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.ScheduledStartTimeUtc is { } scheduledAt)
        {
            if (resolvedInfo is not null)
                ApplyVideoInfoMetadata(task, resolvedInfo);

            await ScheduleAsync(task, scheduledAt).ConfigureAwait(true);
            return;
        }

        task.ScheduledStartTimeUtc = null;
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        var attempt = await BeginAttemptAsync(task);

        ObjectDisposedException.ThrowIf(
            !StartEnqueuedAttempt(task, attempt, resolvedInfo),
            this);
    }

    /// <summary>取消任务</summary>
    public void Cancel(string taskId)
        => _ = CancelAsync(taskId);

    /// <summary>取消任务，并等待无活动下载尝试的任务完成合集状态持久化。</summary>
    public Task CancelAsync(string taskId) => CancelTaskAsync(FindTask(taskId));

    private DownloadTask? FindTask(string id) => Tasks.FirstOrDefault(task => task.Id == id);

    private async Task CancelTaskAsync(DownloadTask? task)
    {
        if (task is null)
            return;

        DownloadAttempt? attempt = null;
        ScheduledDownload? scheduledDownload = null;
        CancellationTokenSource? source;
        bool shouldMarkCancelled;
        var notifyFinishingCancellation = false;
        lock (_attemptLock)
        {
            _scheduledDownloads.Remove(task, out scheduledDownload);
            if (_activeAttempts.TryGetValue(task, out var activeAttempt))
            {
                if (activeAttempt.IsFinishing
                    && !activeAttempt.WasPauseRequested
                    && task.Status != DownloadStatus.Paused)
                {
                    return;
                }

                attempt = activeAttempt;
                notifyFinishingCancellation = attempt.IsFinishing;
                attempt.RequestCancel();
            }

            source = task.Cts;
            shouldMarkCancelled = notifyFinishingCancellation
                || task.Status is DownloadStatus.Waiting
                or DownloadStatus.Resolving
                or DownloadStatus.Paused
                or DownloadStatus.Scheduled;
        }

        try
        {
            scheduledDownload?.Cancel();
            if (scheduledDownload is not null)
                task.ScheduledStartTimeUtc = null;
            if (shouldMarkCancelled)
                task.Status = DownloadStatus.Cancelled;
        }
        finally
        {
            CancelAttemptSource(task, attempt, source);
        }

        if (shouldMarkCancelled && attempt is null)
        {
            await _subscriptions.RecordOutcomeAsync(task).ConfigureAwait(false);
            NotifyTaskFinished(task);
        }
        else if (shouldMarkCancelled && notifyFinishingCancellation)
        {
            await attempt!.Completion.ConfigureAwait(false);
            await _subscriptions.RecordOutcomeAsync(task).ConfigureAwait(false);
            NotifyTaskFinishedOnce(attempt);
        }
    }

    /// <summary>暂停任务</summary>
    public void Pause(string taskId) => PauseTask(FindTask(taskId));

    internal void PauseTask(DownloadTask? task)
    {
        if (task is null)
            return;

        DownloadAttempt? attempt = null;
        CancellationTokenSource? source;
        lock (_attemptLock)
        {
            if (task.Status != DownloadStatus.Downloading)
                return;

            if (_activeAttempts.TryGetValue(task, out var activeAttempt))
            {
                if (activeAttempt.IsFinishing)
                    return;

                attempt = activeAttempt;
                attempt.RequestPause();
            }
            source = task.Cts;
        }

        try
        {
            task.Status = DownloadStatus.Paused;
        }
        finally
        {
            CancelAttemptSource(task, attempt, source);
        }
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] 暂停: {task.Title}");
    }

    /// <summary>恢复暂停的任务，优先复用已解析的元数据和部分文件。</summary>
    public Task ResumeAsync(string taskId) => RestartAsync(FindTask(taskId), retry: false);

    /// <summary>重试失败或已取消的任务。</summary>
    public Task RetryAsync(string taskId) => RestartAsync(FindTask(taskId), retry: true);

    internal async Task RestartAsync(DownloadTask? task, bool retry)
    {
        if (task == null)
            return;

        var previous = task.Status;
        var attempt = await ClaimAttemptAsync(task, retry
            ? static status => status is DownloadStatus.Failed or DownloadStatus.Cancelled
            : static status => status == DownloadStatus.Paused);
        if (attempt == null)
            return;

        var removed = false;
        try
        {
            if (retry && !await _subscriptions.TryQueueRetryAsync(task))
            {
                FinishAttempt(attempt, current => current.Status = previous);
                await attempt.Completion;
                return;
            }

            if (retry)
            {
                task.Progress = 0;
                task.DownloadedSize = 0;
                ClearDouyinTaskAttemptState(task);
            }
            task.Speed = 0;
            task.Eta = 0;
            task.ErrorMessage = "";
            removed = Tasks.Remove(task);
            if (!StartEnqueuedAttempt(task, attempt, reuseMetadata: !retry && !string.IsNullOrWhiteSpace(task.Title)))
            {
                if (removed)
                    RestoreTaskIfMissing(task);
                await attempt.Completion;
            }
        }
        catch
        {
            FailAttempt(attempt, retry ? "重试下载任务失败，请重试" : "恢复下载任务失败，请重试");
            if (removed)
                RestoreTaskIfMissing(task);
            await attempt.Completion;
            throw;
        }
    }

    /// <summary>取消所有任务。</summary>
    public void CancelAll() => _ = CancelAllAsync();

    public Task CancelAllAsync() => Task.WhenAll(Tasks.ToArray().Select(CancelOneSafelyAsync));

    private async Task CancelOneSafelyAsync(DownloadTask task)
    {
        try { await CancelTaskAsync(task).ConfigureAwait(false); }
        catch (Exception) { /* One subscriber must not block cancellation of the remaining tasks. */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _session?.Dispose();

        ScheduledDownload[] scheduledToCancel;
        DownloadAttempt[] attemptsToCancel;
        lock (_attemptLock)
        {
            scheduledToCancel = [.. _scheduledDownloads.Values];
            _scheduledDownloads.Clear();
            attemptsToCancel = [.. _activeAttempts.Values
                .Where(attempt => !attempt.IsFinishing
                    || attempt.WasPauseRequested
                    || attempt.Task.Status == DownloadStatus.Paused)];
            foreach (var attempt in attemptsToCancel)
                attempt.RequestCancel();
        }

        foreach (var scheduledDownload in scheduledToCancel)
            scheduledDownload.Cancel();

        foreach (var attempt in attemptsToCancel)
        {
            if (attempt.IsFinishing)
            {
                try
                {
                    attempt.Task.Status = DownloadStatus.Cancelled;
                }
                catch (Exception)
                {
                    // Property subscribers must not interrupt disposal.
                }
            }

            CancelAttemptSource(attempt.Task, attempt, attempt.Source);
        }

        _metadataQueue.Dispose();
        Tasks.CollectionChanged -= OnTasksCollectionChangedForScheduling;
    }

    private void RestoreTaskIfMissing(DownloadTask task)
    {
        if (!Tasks.Contains(task))
            Tasks.Add(task);
    }

    private static void ClearDouyinTaskAttemptState(DownloadTask task)
    {
        task.DouyinSuccessCount = 0;
        task.DouyinFailedCount = 0;
        task.DouyinSkippedCount = 0;
        task.DouyinTaskEventLog = "";
    }
}
