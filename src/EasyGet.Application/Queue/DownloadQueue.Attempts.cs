using EasyGet.Models;

namespace EasyGet.Services;

public partial class DownloadQueue
{
    private async Task<DownloadAttempt> BeginAttemptAsync(DownloadTask task)
    {
        while (true)
        {
            Task? previousCompletion;
            lock (_attemptLock)
            {
                ObjectDisposedException.ThrowIf(
                    Volatile.Read(ref _disposed) != 0,
                    this);

                if (!_activeAttempts.TryGetValue(task, out var previousAttempt))
                    return CreateAttemptLocked(task);

                previousCompletion = previousAttempt.Completion;
            }

            await previousCompletion;
        }
    }

    private async Task<DownloadAttempt?> BeginConditionalAttemptAsync(
        DownloadTask task,
        Func<DownloadStatus, bool> canStart)
    {
        while (true)
        {
            Task? previousCompletion;
            DownloadAttempt? createdAttempt = null;
            lock (_attemptLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return null;

                if (!canStart(task.Status))
                    return null;

                if (!_activeAttempts.TryGetValue(task, out var previousAttempt))
                {
                    createdAttempt = CreateAttemptLocked(task);
                    previousCompletion = null;
                }
                else
                {
                    previousCompletion = previousAttempt.Completion;
                }
            }

            if (createdAttempt is not null)
            {
                try
                {
                    task.Status = DownloadStatus.Waiting;
                    if (createdAttempt.IsCancellationRequested)
                        ApplyCancellationStatus(createdAttempt, task);
                    return createdAttempt;
                }
                catch
                {
                    FinishAttempt(createdAttempt);
                    throw;
                }
            }

            await previousCompletion!;
        }
    }

    private DownloadAttempt CreateAttemptLocked(DownloadTask task)
    {
        var attempt = new DownloadAttempt(task);
        _activeAttempts.Add(task, attempt);
        task.Cts = attempt.Source;
        return attempt;
    }

    private bool IsCurrentAttempt(DownloadAttempt attempt)
    {
        lock (_attemptLock)
        {
            return _activeAttempts.TryGetValue(attempt.Task, out var activeAttempt)
                && ReferenceEquals(activeAttempt, attempt)
                && ReferenceEquals(attempt.Task.Cts, attempt.Source)
                && !attempt.IsFinishing
                && !attempt.IsCancellationRequested;
        }
    }

    private bool TryUpdateCurrentAttempt(
        DownloadAttempt attempt,
        Action<DownloadTask> update)
    {
        // Marshal the whole guarded update before taking UpdateSync. Otherwise a
        // worker can hold the lock while waiting for the UI thread to finish the
        // same attempt, and neither thread can continue.
        return _dispatcher.Invoke(() => ApplyCurrentUpdate(attempt, update));
    }

    private bool ApplyCurrentUpdate(DownloadAttempt attempt, Action<DownloadTask> update)
    {
        lock (attempt.UpdateSync)
        {
            lock (_attemptLock)
            {
                if (!_activeAttempts.TryGetValue(attempt.Task, out var activeAttempt)
                    || !ReferenceEquals(activeAttempt, attempt)
                    || !ReferenceEquals(attempt.Task.Cts, attempt.Source)
                    || attempt.IsFinishing
                    || attempt.IsCancellationRequested)
                {
                    return false;
                }
            }

            update(attempt.Task);
            if (attempt.IsCancellationRequested)
            {
                ApplyCancellationStatus(attempt, attempt.Task);
                return false;
            }

            lock (_attemptLock)
            {
                return _activeAttempts.TryGetValue(attempt.Task, out var activeAttempt)
                    && ReferenceEquals(activeAttempt, attempt)
                    && ReferenceEquals(attempt.Task.Cts, attempt.Source)
                    && !attempt.IsFinishing;
            }
        }
    }

    private bool FinishAttempt(
        DownloadAttempt attempt,
        Action<DownloadTask>? updateCurrentTask = null)
    {
        if (!attempt.TryFinish())
            return false;

        var isCurrent = false;
        try
        {
            lock (attempt.UpdateSync)
            {
                lock (_attemptLock)
                {
                    isCurrent = _activeAttempts.TryGetValue(attempt.Task, out var activeAttempt)
                        && ReferenceEquals(activeAttempt, attempt);
                    if (isCurrent && ReferenceEquals(attempt.Task.Cts, attempt.Source))
                        attempt.Task.Cts = null;
                }

                if (isCurrent && updateCurrentTask is not null)
                {
                    try
                    {
                        updateCurrentTask(attempt.Task);
                    }
                    catch (Exception)
                    {
                        // Property subscribers must not prevent attempt cleanup.
                    }
                }
            }
        }
        finally
        {
            if (attempt.IsCancellationRequested)
                CancelAttemptSource(attempt.Task, attempt, attempt.Source);

            var cancellationCompletion = attempt.SourceCancellationCompletion;
            if (cancellationCompletion is not null && !cancellationCompletion.IsCompleted)
            {
                _ = CompleteAttemptCleanupAfterCancellationAsync(
                    attempt,
                    isCurrent,
                    cancellationCompletion);
            }
            else
            {
                _ = CompleteAttemptCleanupAsync(attempt, isCurrent);
            }
        }

        return isCurrent;
    }

    private async Task CompleteAttemptCleanupAfterCancellationAsync(
        DownloadAttempt attempt,
        bool isCurrent,
        Task cancellationCompletion)
    {
        try
        {
            await cancellationCompletion.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[DownloadQueue] Attempt cancellation cleanup failed: {ex.Message}");
        }

        await CompleteAttemptCleanupAsync(attempt, isCurrent).ConfigureAwait(false);
    }

    private async Task CompleteAttemptCleanupAsync(DownloadAttempt attempt, bool isCurrent)
    {
        try
        {
            attempt.Source.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // An external owner may have disposed the exposed source.
        }
        finally
        {
            try
            {
                if (isCurrent)
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        await _subscriptions.RecordOutcomeAsync(attempt.Task)
                            .ConfigureAwait(false);
                    }
                    attempt.MarkCleanupComplete();
                    if (Volatile.Read(ref _disposed) == 0)
                        NotifyTaskFinishedOnce(attempt);
                }
            }
            finally
            {
                attempt.MarkCleanupComplete();
                lock (_attemptLock)
                {
                    if (_activeAttempts.TryGetValue(attempt.Task, out var activeAttempt)
                        && ReferenceEquals(activeAttempt, attempt))
                    {
                        _activeAttempts.Remove(attempt.Task);
                    }
                }

                var idleSignal = attempt.WasRegistered
                    ? _activity.Complete()
                    : null;
                attempt.SignalCompletion();
                idleSignal?.TrySetResult();
            }
        }
    }

    private static bool IsFinishedStatus(DownloadStatus status)
        => status is DownloadStatus.Completed
            or DownloadStatus.Failed
            or DownloadStatus.Cancelled;

    private void NotifyTaskFinished(DownloadTask task)
    {
        try
        {
            TaskFinished?.Invoke(task);
        }
        catch (Exception)
        {
            // UI subscribers must not terminate metadata/download workers.
        }
    }

    private void NotifyTaskFinishedOnce(DownloadAttempt attempt)
    {
        if (!attempt.WasRegistered
            || !IsFinishedStatus(attempt.Task.Status)
            || !attempt.TryClaimFinishedNotification())
        {
            return;
        }

        NotifyTaskFinished(attempt.Task);
    }

    private void CancelAttemptSource(
        DownloadTask task,
        DownloadAttempt? attempt,
        CancellationTokenSource? source)
    {
        if (source is null)
            return;

        if (attempt is not null)
        {
            if (!attempt.TryBeginSourceCancellation(out var completion))
                return;

            try
            {
                var cancellationTask = source.CancelAsync();
                _ = cancellationTask.ContinueWith(
                    static (completedTask, state) =>
                    {
                        _ = completedTask.Exception;
                        ((TaskCompletionSource)state!).TrySetResult();
                    },
                    completion,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (ObjectDisposedException)
            {
                ClearTaskSourceIfCurrent(task, source);
                completion.TrySetResult();
            }

            return;
        }

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            ClearTaskSourceIfCurrent(task, source);
        }
        catch (AggregateException)
        {
            // Cancellation callbacks have all run; task cleanup must continue.
        }
    }

    private void ClearTaskSourceIfCurrent(
        DownloadTask task,
        CancellationTokenSource source)
    {
        lock (_attemptLock)
        {
            if (ReferenceEquals(task.Cts, source))
            {
                task.Cts = null;
            }
        }
    }

    private void AbandonAttempt(DownloadAttempt attempt)
    {
        attempt.RequestCancel();
        CancelAttemptSource(attempt.Task, attempt, attempt.Source);
        FinishAttempt(
            attempt,
            currentTask => ApplyCancellationStatus(attempt, currentTask));
    }

    private static void ApplyCancellationStatus(
        DownloadAttempt attempt,
        DownloadTask task)
    {
        task.Status = attempt.WasPauseRequested
            ? DownloadStatus.Paused
            : DownloadStatus.Cancelled;
    }
}
