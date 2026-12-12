namespace EasyGet.Services;

/// <summary>Tracks running attempts. A future scheduled download does not keep the queue busy.</summary>
internal sealed class QueueActivity
{
    private readonly object _idleLock = new();
    private int _activeTaskCount;
    private TaskCompletionSource? _idleSignal;

    public Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        lock (_idleLock)
            return _idleSignal?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public void Register()
    {
        lock (_idleLock)
            if (_activeTaskCount++ == 0)
                _idleSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public TaskCompletionSource? Complete()
    {
        lock (_idleLock)
            return _activeTaskCount > 0 && --_activeTaskCount == 0 ? _idleSignal : null;
    }
}
