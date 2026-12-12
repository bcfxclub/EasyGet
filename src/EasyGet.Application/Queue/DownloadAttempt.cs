using EasyGet.Models;

namespace EasyGet.Services;

internal sealed class DownloadAttempt
{
    private readonly TaskCompletionSource _completion = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _sourceCancellationCompletion;
    private int _cancellationKind;
    private int _cleanupComplete;
    private int _finished;
    private int _finishedNotificationClaimed;
    private int _registered;

    public DownloadAttempt(DownloadTask task)
    {
        Task = task;
        Source = new CancellationTokenSource();
        Token = Source.Token;
    }

    public DownloadTask Task { get; }
    public CancellationTokenSource Source { get; }
    public CancellationToken Token { get; }
    public System.Threading.Tasks.Task Completion => _completion.Task;
    public System.Threading.Tasks.Task? SourceCancellationCompletion
        => Volatile.Read(ref _sourceCancellationCompletion)?.Task;
    public object UpdateSync { get; } = new();
    public bool IsCancellationRequested => Volatile.Read(ref _cancellationKind) != 0;
    public bool IsCleanupComplete => Volatile.Read(ref _cleanupComplete) != 0;
    public bool WasPauseRequested => Volatile.Read(ref _cancellationKind) == 1;
    public bool IsFinishing => Volatile.Read(ref _finished) != 0;
    public bool WasRegistered => Volatile.Read(ref _registered) != 0;

    public void RequestPause()
        => Interlocked.CompareExchange(ref _cancellationKind, 1, 0);

    public void RequestCancel()
        => Interlocked.Exchange(ref _cancellationKind, 2);

    public bool TryFinish() => Interlocked.Exchange(ref _finished, 1) == 0;

    public bool TryClaimFinishedNotification()
        => Interlocked.Exchange(ref _finishedNotificationClaimed, 1) == 0;

    public bool TryBeginSourceCancellation(out TaskCompletionSource completion)
    {
        var existing = Volatile.Read(ref _sourceCancellationCompletion);
        if (existing is not null)
        {
            completion = existing;
            return false;
        }

        var created = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        existing = Interlocked.CompareExchange(
            ref _sourceCancellationCompletion,
            created,
            null);
        completion = existing ?? created;
        return existing is null;
    }

    public void MarkCleanupComplete() => Volatile.Write(ref _cleanupComplete, 1);

    public void MarkRegistered() => Volatile.Write(ref _registered, 1);

    public void SignalCompletion() => _completion.TrySetResult();
}
