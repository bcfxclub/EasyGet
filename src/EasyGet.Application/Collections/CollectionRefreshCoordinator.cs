using System.Diagnostics;

namespace EasyGet.Services;

public sealed class CollectionUpdatesFoundEventArgs(
    CollectionSubscription subscription, IReadOnlyList<CollectionSubscriptionItem> newItems) : EventArgs
{
    public CollectionSubscription Subscription { get; } = subscription ?? throw new ArgumentNullException(nameof(subscription));
    public IReadOnlyList<CollectionSubscriptionItem> NewItems { get; } = newItems ?? throw new ArgumentNullException(nameof(newItems));
}

/// <summary>
/// Refreshes due collection subscriptions while the EasyGet process remains alive.
/// Closing the main window to the tray does not stop this coordinator; disposing the app's
/// service provider does.
/// </summary>
public sealed class CollectionRefreshCoordinator : IDisposable
{
    internal static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(15);
    internal const int DefaultMaxConcurrency = 3;

    private readonly IAppSettings _configService;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CollectionSubscription>>>
        _getSubscriptionsAsync;
    private readonly Func<long, CancellationToken, Task<CollectionRefreshOutcome>> _refreshAsync;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly int _maxConcurrency;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _lifecycleLock = new();

    private Task? _runTask;
    private bool _disposed;

    public CollectionRefreshCoordinator(
        IAppSettings configService,
        ISubscriptionScheduleReader historyService,
        CollectionRefreshService refreshService)
        : this(configService,
            async token => await historyService.GetCollectionSubscriptionSchedulesAsync().WaitAsync(token).ConfigureAwait(false),
            refreshService.RefreshAsync, () => DateTimeOffset.UtcNow, Task.Delay)
    {
    }

    internal CollectionRefreshCoordinator(
        IAppSettings configService,
        Func<CancellationToken, Task<IReadOnlyList<CollectionSubscription>>>
            getSubscriptionsAsync,
        Func<long, CancellationToken, Task<CollectionRefreshOutcome>> refreshAsync,
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        int maxConcurrency = DefaultMaxConcurrency)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(getSubscriptionsAsync);
        ArgumentNullException.ThrowIfNull(refreshAsync);
        ArgumentNullException.ThrowIfNull(utcNow);
        ArgumentNullException.ThrowIfNull(delayAsync);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrency);

        _configService = configService;
        _getSubscriptionsAsync = getSubscriptionsAsync;
        _refreshAsync = refreshAsync;
        _utcNow = utcNow;
        _delayAsync = delayAsync;
        _maxConcurrency = maxConcurrency;
    }

    public event EventHandler<CollectionUpdatesFoundEventArgs>? UpdatesFound;

    /// <summary>Starts the immediate startup scan and the periodic process-lifetime loop.</summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _runTask ??= RunAsync(_lifetimeCancellation.Token);
        }
    }

    /// <summary>
    /// Checks all subscriptions currently due for an automatic refresh. A concurrent scan wins;
    /// subsequent callers return without starting a second round.
    /// </summary>
    public async Task CheckDueSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        await CheckDueSubscriptionsCoreAsync(linkedCancellation.Token).ConfigureAwait(false);
    }

    internal static bool IsDue(
        CollectionSubscription subscription,
        DateTimeOffset nowUtc,
        TimeSpan configuredInterval)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        if (!subscription.AutoCheckEnabled)
            return false;

        if (subscription.NextCheckUtc is { } next && subscription.CheckInterval == configuredInterval)
            return next <= nowUtc;

        var previous = subscription.LastAttemptUtc ?? subscription.LastSuccessUtc
            ?? (subscription.CreatedAtUtc == default ? (DateTimeOffset?)null : subscription.CreatedAtUtc);
        return previous is null || nowUtc - previous.Value >= configuredInterval;
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await CheckDueSubscriptionsCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                Debug.WriteLine($"[CollectionRefreshCoordinator] Scan failed: {ex.Message}");
            }

            try
            {
                await _delayAsync(ScanInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                Debug.WriteLine($"[CollectionRefreshCoordinator] Scan delay failed: {ex.Message}");
            }
        }
    }

    private async Task CheckDueSubscriptionsCoreAsync(CancellationToken cancellationToken)
    {
        if (!await _scanGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;

        try
        {
            var config = _configService.Config;
            if (!config.AutomaticCollectionRefreshEnabled)
                return;

            var intervalHours = Math.Clamp(
                config.CollectionRefreshIntervalHours,
                AppConfig.MinCollectionRefreshIntervalHours,
                AppConfig.MaxCollectionRefreshIntervalHours);
            var configuredInterval = TimeSpan.FromHours(intervalHours);
            var nowUtc = _utcNow().ToUniversalTime();
            var subscriptions = await _getSubscriptionsAsync(cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var due = new HashSet<long>();
            foreach (var subscription in subscriptions)
                if (IsDue(subscription, nowUtc, configuredInterval))
                    due.Add(subscription.Id);

            if (due.Count > 0)
                await Parallel.ForEachAsync(due,
                    new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = _maxConcurrency },
                    RefreshOneAsync).ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async ValueTask RefreshOneAsync(long subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await _refreshAsync(subscriptionId, cancellationToken).ConfigureAwait(false);
            if (outcome is { IsSuccess: true, Subscription: { } subscription, NewItems.Count: > 0 })
                RaiseUpdatesFound(new CollectionUpdatesFoundEventArgs(subscription, outcome.NewItems));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"[CollectionRefreshCoordinator] Subscription {subscriptionId} failed: {ex.Message}");
        }
    }

    private void RaiseUpdatesFound(CollectionUpdatesFoundEventArgs eventArgs)
    {
        var handlers = UpdatesFound;
        if (handlers is null)
            return;

        foreach (EventHandler<CollectionUpdatesFoundEventArgs> handler
                 in handlers.GetInvocationList())
        {
            try
            {
                handler(this, eventArgs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(
                    $"[CollectionRefreshCoordinator] UpdatesFound subscriber failed: {ex.Message}");
            }
        }
    }
}
