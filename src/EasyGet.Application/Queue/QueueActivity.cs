namespace EasyGet.Services;

/// <summary>Tracks running attempts. A future scheduled download does not keep the queue busy.</summary>
internal sealed class QueueActivity
{
    private readonly object _idleLock = new();
    private int _activeTaskCount;
    private TaskCompletionSource _idleSignal = CreateCompletedSignal();

    public Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        Task idleTask;
        lock (_idleLock)
            idleTask = _idleSignal.Task;

        return cancellationToken.CanBeCanceled
            ? idleTask.WaitAsync(cancellationToken)
            : idleTask;
    }

    public void Register()
    {
        lock (_idleLock)
        {
            if (_activeTaskCount++ == 0)
            {
                _idleSignal = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    public TaskCompletionSource? Complete()
    {
        TaskCompletionSource? signal = null;
        lock (_idleLock)
        {
            if (_activeTaskCount <= 0)
                return null;
            if (--_activeTaskCount == 0)
                signal = _idleSignal;
        }

        return signal;
    }

    private static TaskCompletionSource CreateCompletedSignal()
    {
        var signal = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }
}
