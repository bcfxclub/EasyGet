namespace EasyGet.Services;

/// <summary>Shares one operation per key. A caller can stop waiting independently of other callers.</summary>
internal sealed class SharedRequests<T>(StringComparer comparer, Func<T, bool>? retain = null)
{
    internal const int CacheLimit = 256;
    private readonly Dictionary<string, Entry> _active = new(comparer);
    private readonly Dictionary<string, LinkedListNode<(string Key, T Result)>> _cache = new(comparer);
    private readonly LinkedList<(string Key, T Result)> _rotation = new();

    internal int CachedCount
    {
        get { lock (_active) return _cache.Count; }
    }

    public async Task<T> RunAsync(string key, Func<CancellationToken, Task<T>> start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Entry entry;
        bool owner;
        lock (_active)
        {
            if (retain is not null)
            {
                Sweep();
                if (_cache.TryGetValue(key, out var cached))
                {
                    if (retain(cached.Value.Result))
                        return cached.Value.Result;
                    Evict(cached);
                }
            }

            owner = !_active.TryGetValue(key, out entry!) || entry.Result.Task.IsCompleted;
            if (owner)
                _active[key] = entry = new Entry();
            entry.Waiters++;
        }

        if (owner)
            _ = ProduceAsync(key, entry, start);
        try
        {
            var result = await entry.Result.Task.WaitAsync(token).ConfigureAwait(false);
            if (entry.Invalidated)
                throw new OperationCanceledException(entry.Token);
            return result;
        }
        finally
        {
            lock (_active)
            {
                if (--entry.Waiters == 0 && _active.GetValueOrDefault(key) == entry)
                {
                    _active.Remove(key);
                    if (!entry.Result.Task.IsCompleted)
                        entry.Invalidate();
                }
            }
        }
    }

    public void Clear(string key)
    {
        lock (_active)
        {
            if (_cache.TryGetValue(key, out var cached))
                Evict(cached);
            if (_active.Remove(key, out var entry))
                entry.Invalidate();
        }
    }

    private async Task ProduceAsync(string key, Entry entry, Func<CancellationToken, Task<T>> start)
    {
        try
        {
            entry.Token.ThrowIfCancellationRequested();
            var value = await start(entry.Token).ConfigureAwait(false);
            lock (_active)
            {
                // A provider may ignore cancellation and finish after a replacement has started.
                if (entry.Invalidated)
                    return;
                if (retain?.Invoke(value) == true)
                {
                    if (_cache.Count == CacheLimit)
                        Evict(_rotation.First!);
                    _cache.Add(key, _rotation.AddLast((key, value)));
                }
                entry.Result.TrySetResult(value);
            }
        }
        catch (OperationCanceledException ex)
        {
            entry.Result.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            entry.Result.TrySetException(ex);
        }
        finally
        {
            // The producer and all callbacks must finish before releasing the token's wait handle.
            Task callbacks;
            lock (_active)
                callbacks = entry.Callbacks;
            await callbacks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            entry.Source.Dispose();
        }
    }

    // Rotate a fixed number of cold keys per request. Idle caches are bounded even without traffic.
    private void Sweep()
    {
        for (var left = Math.Min(4, _cache.Count); left > 0; left--)
        {
            var node = _rotation.First!;
            if (!retain!(node.Value.Result))
                Evict(node);
            else
            {
                _rotation.RemoveFirst();
                _rotation.AddLast(node);
            }
        }
    }

    private void Evict(LinkedListNode<(string Key, T Result)> node)
    {
        _rotation.Remove(node);
        _cache.Remove(node.Value.Key);
    }

    private sealed class Entry
    {
        internal readonly CancellationTokenSource Source = new();
        internal readonly CancellationToken Token;
        internal readonly TaskCompletionSource<T> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Callbacks = Task.CompletedTask;
        internal volatile bool Invalidated;
        internal int Waiters;

        internal Entry() => Token = Source.Token;

        // Called under the map lock. CancelAsync schedules provider callbacks outside that lock.
        internal void Invalidate()
        {
            Invalidated = true;
            if (!Result.Task.IsCompleted)
            {
                Result.TrySetCanceled(Token);
                Callbacks = Source.CancelAsync();
            }
        }
    }
}
