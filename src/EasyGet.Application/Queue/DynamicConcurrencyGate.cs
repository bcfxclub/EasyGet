namespace EasyGet.Services;

/// <summary>FIFO permits with a live limit. Lowering the limit never cancels an active transfer.</summary>
internal sealed class DynamicConcurrencyGate
{
    private readonly LinkedList<Waiter> _waiters = [];
    private int _limit;
    private int _active;

    public DynamicConcurrencyGate(int initialLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(initialLimit, 1);
        _limit = initialLimit;
    }

    public Task WaitAsync(CancellationToken cancellationToken = default)
    {
        lock (_waiters)
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled(cancellationToken);
            if (_active < _limit && _waiters.Count == 0)
            {
                _active++;
                return Task.CompletedTask;
            }

            var waiter = new Waiter(this);
            waiter.Node = _waiters.AddLast(waiter);
            waiter.Registration = cancellationToken.UnsafeRegister(
                static (state, token) => ((Waiter)state!).Cancel(token), waiter);
            return waiter.Task;
        }
    }

    public void UpdateLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_waiters)
        {
            _limit = limit;
            GrantAvailable();
        }
    }

    public void Release()
    {
        lock (_waiters)
        {
            if (_active == 0)
                throw new InvalidOperationException("No active concurrency slot to release.");
            _active--;
            GrantAvailable();
        }
    }

    private void GrantAvailable()
    {
        // Unregister never waits for an in-flight callback. Continuations always run outside the lock.
        while (_active < _limit && _waiters.First is { } node)
        {
            _waiters.RemoveFirst();
            _active++;
            node.Value.Registration.Unregister();
            node.Value.TrySetResult();
        }
    }

    private sealed class Waiter(DynamicConcurrencyGate owner)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public LinkedListNode<Waiter> Node { get; set; } = null!;
        public CancellationTokenRegistration Registration { get; set; }

        public void Cancel(CancellationToken token)
        {
            lock (owner._waiters)
            {
                if (Node.List == null)
                    return;
                owner._waiters.Remove(Node);
                TrySetCanceled(token);
            }
        }
    }
}
