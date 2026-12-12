using System.Collections.Specialized;
using EasyGet.Models;

namespace EasyGet.Services;

public partial class DownloadQueue
{
    private void OnTasksCollectionChangedForScheduling(
        object? sender,
        NotifyCollectionChangedEventArgs e)
    {
        DownloadTask[] removedTasks = e.OldItems?
            .Cast<DownloadTask>()
            .ToArray() ?? [];
        DownloadTask[] removedScheduledTasks = [];
        lock (_attemptLock)
        {
            foreach (var task in removedTasks)
                _queuedTasks.Remove(task);
            if (e.NewItems is not null)
            {
                foreach (DownloadTask task in e.NewItems)
                    _queuedTasks.Add(task);
            }

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                _queuedTasks.Clear();
                foreach (var task in Tasks)
                    _queuedTasks.Add(task);
                removedScheduledTasks = _scheduledDownloads.Keys
                    .Where(task => !_queuedTasks.Contains(task))
                    .ToArray();
            }
        }

        foreach (var task in removedTasks)
            CancelScheduledDownload(task);
        foreach (var task in removedScheduledTasks)
            CancelScheduledDownload(task);
    }

    /// <summary>
    /// Schedules a task using an absolute time with an explicit UTC offset.
    /// Past times are enqueued immediately.
    /// </summary>
    public Task ScheduleAsync(DownloadTask task, DateTimeOffset scheduledStartTime)
    {
        ArgumentNullException.ThrowIfNull(task);
        var scheduledUtc = scheduledStartTime.ToUniversalTime();
        RegisterScheduledDownload(task, scheduledUtc, requireNewTask: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Schedules a task using a local or UTC <see cref="DateTime"/>. An unspecified kind is local time.
    /// </summary>
    public Task ScheduleAsync(DownloadTask task, DateTime scheduledStartTime)
        => ScheduleAsync(task, NormalizeScheduledStartTime(scheduledStartTime));

    internal static DateTimeOffset NormalizeScheduledStartTime(DateTime scheduledStartTime)
    {
        var utc = scheduledStartTime.Kind switch
        {
            DateTimeKind.Utc => scheduledStartTime,
            DateTimeKind.Local => scheduledStartTime.ToUniversalTime(),
            _ => TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(scheduledStartTime, DateTimeKind.Unspecified),
                TimeZoneInfo.Local)
        };
        return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
    }

    private void RegisterRestoredScheduledDownload(DownloadTask task)
    {
        if (task.ScheduledStartTimeUtc is not { } scheduledAt)
        {
            task.Status = DownloadStatus.Paused;
            return;
        }

        RegisterScheduledDownload(task, scheduledAt.ToUniversalTime(), requireNewTask: false);
    }

    private void RegisterScheduledDownload(
        DownloadTask task,
        DateTimeOffset scheduledUtc,
        bool requireNewTask)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(task.Url))
            throw new ArgumentException("A scheduled download requires a URL.", nameof(task));

        ScheduledDownload? replaced = null;
        ScheduledDownload registration;
        lock (_attemptLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_activeAttempts.ContainsKey(task))
                throw new InvalidOperationException("An active download cannot be scheduled.");
            if (requireNewTask
                && _queuedTasks.Contains(task)
                && task.Status != DownloadStatus.Scheduled)
            {
                throw new InvalidOperationException(
                    "Only a new or already scheduled download can be scheduled.");
            }

            if (_scheduledDownloads.Remove(task, out var existing))
                replaced = existing;

            if (string.IsNullOrWhiteSpace(task.OutputDirectory))
                task.OutputDirectory = _defaultDownloadPath();

            task.ScheduledStartTimeUtc = scheduledUtc;
            task.Status = DownloadStatus.Scheduled;
            if (!_queuedTasks.Contains(task))
                Tasks.Add(task);

            registration = new ScheduledDownload(task, scheduledUtc);
            _scheduledDownloads.Add(task, registration);
        }

        replaced?.Cancel();
        _ = RunScheduledDownloadAsync(registration);
        WriteScheduleLogSafely(
            $"[{DateTime.Now:HH:mm:ss}] 已计划: {task.Url}（{scheduledUtc.ToLocalTime():yyyy-MM-dd HH:mm}）");
    }

    private async Task RunScheduledDownloadAsync(ScheduledDownload registration)
    {
        try
        {
            await registration.WaitUntilDueAsync().ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() => ActivateScheduledDownloadAsync(registration))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (registration.Source.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await FailScheduledDownloadAsync(registration, ex).ConfigureAwait(false);
        }
        finally
        {
            registration.Dispose();
        }
    }

    private async Task ActivateScheduledDownloadAsync(ScheduledDownload registration)
    {
        DownloadAttempt? attempt = null;
        try
        {
            lock (_attemptLock)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || registration.Source.IsCancellationRequested
                    || !_scheduledDownloads.TryGetValue(registration.Task, out var current)
                    || !ReferenceEquals(current, registration)
                    || registration.Task.Status != DownloadStatus.Scheduled
                    || !_queuedTasks.Contains(registration.Task))
                {
                    return;
                }

                _scheduledDownloads.Remove(registration.Task);
                attempt = CreateAttemptLocked(registration.Task);
                registration.Task.ScheduledStartTimeUtc = null;
                _activity.Register();
                attempt.MarkRegistered();
            }

            var metadataResolved = PrepareAttemptForPipeline(registration.Task);
            WriteScheduleLogSafely(metadataResolved
                ? $"[{DateTime.Now:HH:mm:ss}] 计划任务到点，等待下载: {registration.Task.Url}"
                : $"[{DateTime.Now:HH:mm:ss}] 计划任务到点，正在解析: {registration.Task.Url}");

            try
            {
                await FlushAsync(attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt.Token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[DownloadQueue] Scheduled activation persistence failed: {ex.Message}");
            }

            if (!IsCurrentAttempt(attempt))
            {
                FinishAttempt(attempt, currentTask => ApplyCancellationStatus(attempt, currentTask));
                return;
            }

            if (metadataResolved)
                _ = ProcessDownloadAsync(attempt);
            else
                await _metadataQueue.SubmitAsync(attempt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (attempt is null)
                throw;

            var cancelled = attempt.IsCancellationRequested;
            FinishAttempt(attempt, currentTask =>
            {
                if (cancelled)
                {
                    ApplyCancellationStatus(attempt, currentTask);
                }
                else
                {
                    currentTask.Status = DownloadStatus.Failed;
                    currentTask.ErrorMessage = "启动计划下载失败，请重新设置计划";
                }
            });
            System.Diagnostics.Debug.WriteLine(
                $"[DownloadQueue] Scheduled activation failed: {ex.Message}");
        }
    }

    private async Task FailScheduledDownloadAsync(
        ScheduledDownload registration,
        Exception exception)
    {
        var isCurrent = false;
        lock (_attemptLock)
        {
            if (_scheduledDownloads.TryGetValue(registration.Task, out var current)
                && ReferenceEquals(current, registration))
            {
                _scheduledDownloads.Remove(registration.Task);
                isCurrent = true;
            }
        }

        if (!isCurrent)
            return;

        registration.Task.ScheduledStartTimeUtc = null;
        registration.Task.Status = DownloadStatus.Failed;
        registration.Task.ErrorMessage = "启动计划下载失败，请重新设置计划";
        System.Diagnostics.Debug.WriteLine(
            $"[DownloadQueue] Scheduled download failed: {exception.Message}");
        await _subscriptions.RecordOutcomeAsync(registration.Task)
            .ConfigureAwait(false);
        NotifyTaskFinished(registration.Task);
    }

    private void WriteScheduleLogSafely(string message)
    {
        try
        {
            LogReceived?.Invoke(message);
        }
        catch (Exception)
        {
            // UI log subscribers must not alter scheduler state.
        }
    }

    private void CancelScheduledDownload(DownloadTask task)
    {
        ScheduledDownload? registration;
        lock (_attemptLock)
            _scheduledDownloads.Remove(task, out registration);

        registration?.Cancel();
        if (registration is not null)
            task.ScheduledStartTimeUtc = null;
    }
}
