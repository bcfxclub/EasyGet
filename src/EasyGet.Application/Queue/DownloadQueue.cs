using System.Collections.ObjectModel;
using EasyGet.Models;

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
    public ObservableCollection<DownloadTask> Tasks { get; } = [];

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
    public void UpdateConcurrencyLimit(int maxConcurrent)
    {
        _downloadGate.UpdateLimit(NormalizeConcurrencyLimit(maxConcurrent));
    }

    internal static int NormalizeConcurrencyLimit(int maxConcurrent)
    {
        return Math.Clamp(
            maxConcurrent,
            AppConfig.MinConcurrentDownloadLimit,
            AppConfig.MaxConcurrentDownloadLimit);
    }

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
    public async Task CancelAsync(string taskId)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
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
    public void Pause(string taskId)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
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

    /// <summary>恢复暂停的任务</summary>
    public async Task ResumeAsync(string taskId)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null)
            return;

        var attempt = await BeginConditionalAttemptAsync(
            task,
            static status => status == DownloadStatus.Paused);
        if (attempt is null)
            return;

        if (Volatile.Read(ref _disposed) != 0)
        {
            AbandonAttempt(attempt);
            return;
        }

        var removedFromQueue = false;
        try
        {
            task.Speed = 0;
            task.Eta = 0;
            task.ErrorMessage = "";

            removedFromQueue = Tasks.Remove(task);
            if (Volatile.Read(ref _disposed) != 0)
            {
                AbandonAttempt(attempt);
                RestoreTaskIfMissing(task);
                return;
            }

            // 恢复的 Resolving 任务标题可能为空，走与首次入队相同的元数据解析路径。
            if (string.IsNullOrWhiteSpace(task.Title))
            {
                if (!StartEnqueuedAttempt(task, attempt) && removedFromQueue)
                    RestoreTaskIfMissing(task);
                return;
            }

            // 重新入队，但跳过信息解析（已有元数据）
            Tasks.Add(task);

            _activity.Register();
            attempt.MarkRegistered();
            _ = ProcessDownloadAsync(attempt);
        }
        catch
        {
            FinishAttempt(attempt, currentTask =>
            {
                currentTask.Status = DownloadStatus.Failed;
                currentTask.ErrorMessage = "恢复下载任务失败，请重试";
            });
            if (removedFromQueue)
                RestoreTaskIfMissing(task);
            throw;
        }
    }

    /// <summary>重试失败/已取消的任务</summary>
    public async Task RetryAsync(string taskId)
    {
        var task = Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null)
            return;

        var previousStatus = task.Status;
        var attempt = await BeginConditionalAttemptAsync(
            task,
            static status => status is DownloadStatus.Failed or DownloadStatus.Cancelled);
        if (attempt is null)
            return;

        var removedFromQueue = false;
        try
        {
            if (!await _subscriptions.TryQueueRetryAsync(task).ConfigureAwait(true))
            {
                FinishAttempt(attempt, currentTask => currentTask.Status = previousStatus);
                await attempt.Completion.ConfigureAwait(true);
                return;
            }

            // 重置任务状态
            task.Progress = 0;
            task.Speed = 0;
            task.Eta = 0;
            task.DownloadedSize = 0;
            task.ErrorMessage = "";
            ClearDouyinTaskAttemptState(task);
            // 从队列中移除再重新入队
            removedFromQueue = Tasks.Remove(task);
            if (!StartEnqueuedAttempt(task, attempt))
            {
                if (removedFromQueue)
                    RestoreTaskIfMissing(task);
                await attempt.Completion.ConfigureAwait(true);
            }
        }
        catch
        {
            FinishAttempt(attempt, currentTask =>
            {
                currentTask.Status = DownloadStatus.Failed;
                currentTask.ErrorMessage = "重试下载任务失败，请重试";
            });
            if (removedFromQueue)
                RestoreTaskIfMissing(task);
            await attempt.Completion.ConfigureAwait(true);
            throw;
        }
    }

    /// <summary>取消所有任务</summary>
    public void CancelAll()
        => _ = CancelAllAsync();

    public async Task CancelAllAsync()
    {
        var cancellations = Tasks
            .ToArray()
            .Select(task => CancelOneSafelyAsync(task.Id))
            .ToArray();
        await Task.WhenAll(cancellations).ConfigureAwait(false);
    }

    private async Task CancelOneSafelyAsync(string taskId)
    {
        try
        {
            await CancelAsync(taskId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A task subscriber must not prevent cancellation of later tasks.
        }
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
            scheduledToCancel = _scheduledDownloads.Values.ToArray();
            _scheduledDownloads.Clear();
            attemptsToCancel = _activeAttempts.Values
                .Where(attempt => !attempt.IsFinishing
                    || attempt.WasPauseRequested
                    || attempt.Task.Status == DownloadStatus.Paused)
                .ToArray();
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
