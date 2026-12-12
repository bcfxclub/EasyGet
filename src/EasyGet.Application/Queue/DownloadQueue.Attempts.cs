namespace EasyGet.Services;

public partial class DownloadQueue
{
    private async Task<DownloadAttempt> BeginAttemptAsync(DownloadTask task)
        => await ClaimAttemptAsync(task, null) ?? throw new ObjectDisposedException(nameof(DownloadQueue));

    // Only one attempt may own the task. Recheck the status after every asynchronous cleanup.
    private async Task<DownloadAttempt?> ClaimAttemptAsync(DownloadTask task, Func<DownloadStatus, bool>? canStart)
    {
        DownloadAttempt attempt;
        while (true)
        {
            Task previous;
            lock (_attemptLock)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || canStart != null && (!_queuedTasks.Contains(task) || !canStart(task.Status)))
                    return null;
                if (!_activeAttempts.TryGetValue(task, out var active))
                {
                    attempt = CreateAttemptLocked(task);
                    break;
                }
                previous = active.Completion;
            }
            await previous;
        }

        if (canStart == null)
            return attempt;
        try
        {
            task.Status = DownloadStatus.Waiting;
            if (attempt.IsCancellationRequested)
                ApplyCancellationStatus(attempt, task);
            return attempt;
        }
        catch
        {
            FinishAttempt(attempt);
            throw;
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
            return _activeAttempts.GetValueOrDefault(attempt.Task) == attempt
                && attempt.Task.Cts == attempt.Source && !attempt.IsFinishing && !attempt.IsCancellationRequested;
    }

    // Marshal before locking. A worker waiting on the dispatcher must never hold UpdateSync.
    private bool TryUpdateCurrentAttempt(DownloadAttempt attempt, Action<DownloadTask> update)
        => _dispatcher.Invoke(() =>
        {
            lock (attempt.UpdateSync)
            {
                if (!IsCurrentAttempt(attempt))
                    return false;
                update(attempt.Task);
                if (attempt.IsCancellationRequested)
                    ApplyCancellationStatus(attempt, attempt.Task);
                return IsCurrentAttempt(attempt);
            }
        });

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

            _ = CompleteAttemptCleanupAsync(attempt, isCurrent);
        }
        return isCurrent;
    }

    private async Task CompleteAttemptCleanupAsync(DownloadAttempt attempt, bool isCurrent)
    {
        try
        {
            // Do not dispose the token or admit a retry while callbacks still use it.
            if (attempt.SourceCancellationCompletion is { } completion)
                await completion.ConfigureAwait(false);
            try { attempt.Source.Dispose(); }
            catch (ObjectDisposedException) { /* The source is exposed on DownloadTask. */ }

            if (isCurrent && Volatile.Read(ref _disposed) == 0)
            {
                await _subscriptions.RecordOutcomeAsync(attempt.Task).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) == 0)
                    NotifyTaskFinishedOnce(attempt);
            }
        }
        finally
        {
            lock (_attemptLock)
                if (_activeAttempts.GetValueOrDefault(attempt.Task) == attempt)
                    _activeAttempts.Remove(attempt.Task);
            var idle = attempt.WasRegistered ? _activity.Complete() : null;
            attempt.SignalCompletion();
            idle?.TrySetResult();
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

    private void CancelAttemptSource(DownloadTask task, DownloadAttempt? attempt, CancellationTokenSource? source)
    {
        if (source == null)
            return;
        if (attempt == null)
            _ = CancelSourceAsync(task, source, null);
        else if (attempt.TryBeginSourceCancellation(out var completion))
            _ = CancelSourceAsync(task, source, completion);
    }

    private async Task CancelSourceAsync(DownloadTask task, CancellationTokenSource source, TaskCompletionSource? completion)
    {
        try
        {
            if (completion == null)
                source.Cancel();
            else
                await source.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            lock (_attemptLock)
                if (task.Cts == source)
                    task.Cts = null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DownloadQueue] Cancellation callback failed: {ex.GetType().Name}");
        }
        finally { completion?.TrySetResult(); }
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
        DownloadTask task) => task.Status = attempt.WasPauseRequested
            ? DownloadStatus.Paused
            : DownloadStatus.Cancelled;
}
