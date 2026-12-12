using System.Diagnostics;
using System.Globalization;

namespace EasyGet.Services;

public sealed class CollectionRefreshOutcome
{
    private CollectionRefreshOutcome(long subscriptionId, CollectionSubscription? subscription,
        IReadOnlyList<CollectionSubscriptionItem> newItems, string error)
    {
        SubscriptionId = subscriptionId;
        Subscription = subscription;
        NewItems = newItems;
        ErrorMessage = error;
    }

    public long SubscriptionId { get; }
    public bool IsSuccess => ErrorMessage.Length == 0;
    public CollectionSubscription? Subscription { get; }
    public IReadOnlyList<CollectionSubscriptionItem> NewItems { get; }
    public string ErrorMessage { get; }

    public static CollectionRefreshOutcome Success(long subscriptionId, CollectionSubscription subscription,
        IReadOnlyList<CollectionSubscriptionItem> newItems)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(newItems);
        return new(subscriptionId, subscription, Array.AsReadOnly(newItems.ToArray()), "");
    }

    public static CollectionRefreshOutcome Failure(long subscriptionId, CollectionSubscription? subscription, string errorMessage)
        => new(subscriptionId, subscription, [], NormalizeFailure(errorMessage));

    internal static string NormalizeFailure(string? message)
        => string.IsNullOrWhiteSpace(message) ? "合集刷新失败。" : message.Trim();
}

/// <summary>
/// Fetches a complete remote collection snapshot and applies it atomically to a tracked collection.
/// </summary>
public sealed class CollectionRefreshService
{
    private const int DefaultMetadataConcurrency = 4;

    private readonly ICollectionPlaylistClient _playlistClient;
    private readonly ICollectionRefreshStore _store;
    private readonly int _maxMetadataConcurrency;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SharedRequests<CollectionRefreshOutcome> _inFlight = new(StringComparer.Ordinal);

    public CollectionRefreshService(
        ICollectionPlaylistClient playlistClient,
        ICollectionRefreshStore store,
        int maxMetadataConcurrency = DefaultMetadataConcurrency,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(playlistClient);
        ArgumentNullException.ThrowIfNull(store);
        if (maxMetadataConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxMetadataConcurrency));

        _playlistClient = playlistClient;
        _store = store;
        _maxMetadataConcurrency = maxMetadataConcurrency;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Concurrent callers for the same subscription share one remote refresh. Cancelling one waiter
    /// only cancels the shared operation when no other callers are still waiting for it.
    /// </summary>
    public Task<CollectionRefreshOutcome> RefreshAsync(
        long subscriptionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(subscriptionId);
        cancellationToken.ThrowIfCancellationRequested();
        return _inFlight.RunAsync(subscriptionId.ToString(CultureInfo.InvariantCulture),
            token => RefreshCoreAsync(subscriptionId, token), cancellationToken);
    }

    private async Task<CollectionRefreshOutcome> RefreshCoreAsync(long subscriptionId, CancellationToken token)
    {
        var subscription = await _store.GetAsync(subscriptionId).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (subscription is null)
            return CollectionRefreshOutcome.Failure(subscriptionId, null, "未找到合集订阅。");

        var attempted = _utcNow().ToUniversalTime();
        async Task<CollectionRefreshOutcome> FailAsync(string error)
        {
            token.ThrowIfCancellationRequested();
            var message = CollectionRefreshOutcome.NormalizeFailure(error);
            var stored = await _store.RecordFailureAsync(subscription.Id, message, attempted).ConfigureAwait(false);
            return CollectionRefreshOutcome.Failure(subscription.Id, stored, message);
        }

        if (string.IsNullOrWhiteSpace(subscription.SourceUrl))
            return await FailAsync("合集链接为空。").ConfigureAwait(false);

        PlaylistFetchResult fetch;
        try
        {
            fetch = await _playlistClient.FetchPlaylistInfoAsync(subscription.SourceUrl, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return await FailAsync(ex.Message).ConfigureAwait(false);
        }
        if (!fetch.IsSuccess)
            return await FailAsync(fetch.ErrorMessage).ConfigureAwait(false);

        var snapshots = await PrepareSnapshotAsync(subscription, fetch.Info, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var result = await _store.ApplySnapshotAsync(subscription.Id, snapshots, fetch.Info.Title, attempted)
            .ConfigureAwait(false);
        return CollectionRefreshOutcome.Success(subscription.Id, result.Subscription, result.NewItems);
    }

    private async Task<List<CollectionSubscriptionItemSnapshot>> PrepareSnapshotAsync(
        CollectionSubscription subscription, PlaylistInfo playlist, CancellationToken token)
    {
        var stored = new Dictionary<string, CollectionSubscriptionItem>(subscription.Items.Count, StringComparer.Ordinal);
        foreach (var item in subscription.Items)
            if (!string.IsNullOrWhiteSpace(item.EntryKey))
                stored.TryAdd(item.EntryKey.Trim(), item);

        var size = playlist.Entries.Count > 0 ? playlist.Entries.Count : playlist.Urls.Count;
        var unique = new Dictionary<string, CollectionSubscriptionItemSnapshot>(size, StringComparer.Ordinal);
        var snapshots = new List<CollectionSubscriptionItemSnapshot>(size);
        for (var index = 0; index < size; index++)
        {
            token.ThrowIfCancellationRequested();
            var entry = playlist.Entries.Count > 0 ? playlist.Entries[index] : null;
            var url = (entry is null ? playlist.Urls[index] : entry.Url)?.Trim() ?? "";
            var key = (entry?.StableKey ?? PlaylistIdentity.CreateKey(null, null, url)).Trim();
            if (key.Length == 0)
                continue;

            var title = entry?.OriginalTitle.Trim() ?? "";
            if (title.Length == 0 && stored.TryGetValue(key, out var existing))
                title = existing.Title;
            var entryId = entry?.Id.Trim() ?? "";
            if (unique.TryGetValue(key, out var duplicate))
            {
                if (string.IsNullOrWhiteSpace(duplicate.Title))
                    duplicate.Title = title;
                if (duplicate.Url.Length == 0)
                    duplicate.Url = url;
                if (duplicate.EntryId.Length == 0)
                    duplicate.EntryId = entryId;
                continue;
            }

            var snapshot = new CollectionSubscriptionItemSnapshot
            {
                EntryKey = key,
                EntryId = entryId,
                Url = url,
                Title = title,
                Position = entry is { OriginalIndex: > 0 } ? entry.OriginalIndex : index + 1
            };
            unique.Add(key, snapshot);
            snapshots.Add(snapshot);
        }

        // Different stable IDs can point at one URL. Resolve it once after merging duplicate keys.
        // A missing item may just have reappeared, so only its prior state matters here.
        var unresolved = snapshots.Where(item => string.IsNullOrWhiteSpace(item.Title) && item.Url.Length > 0
            && (!stored.TryGetValue(item.EntryKey, out var prior)
                || prior.State is CollectionSubscriptionItemState.New or CollectionSubscriptionItemState.Failed))
            .GroupBy(item => item.Url, StringComparer.Ordinal).ToArray();
        if (unresolved.Length > 0)
            await Parallel.ForEachAsync(unresolved,
                new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = _maxMetadataConcurrency },
                ResolveTitleAsync).ConfigureAwait(false);
        return snapshots;
    }

    private async ValueTask ResolveTitleAsync(IGrouping<string, CollectionSubscriptionItemSnapshot> entries, CancellationToken token)
    {
        try
        {
            var info = await _playlistClient.GetVideoInfoAsync(entries.Key, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(info?.Title))
                foreach (var item in entries)
                    item.Title = info.Title.Trim();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Debug.WriteLine($"[CollectionRefreshService] Metadata lookup failed: {ex.GetType().Name}");
        }
    }
}
