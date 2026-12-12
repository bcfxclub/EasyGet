using System.Collections.ObjectModel;

namespace EasyGet.Services;

/// <summary>
/// Shared, normalized list of collection directories discovered from download history.
/// </summary>
public sealed partial class ExistingCollectionFolderStore : ObservableObject, IDisposable
{
    private const int RefreshDebounceMilliseconds = 150;

    private readonly HistoryService? _historyService;
    private readonly ConfigService? _configService;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private static readonly StringComparer DirectoryComparer = StringComparer.OrdinalIgnoreCase;
    private readonly SnapshotCollection<ExistingCollectionFolder> _folders = [];
    private Dictionary<string, ExistingCollectionFolder> _byPath = new(DirectoryComparer);
    private int _refreshRequestVersion;
    private int _refreshAfterLoad;
    private int _loadInProgress;
    private int _disposed;
    private volatile bool _isLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Placeholder))]
    private bool _isLoading;

    public ExistingCollectionFolderStore(
        HistoryService? historyService = null,
        ConfigService? configService = null)
    {
        _historyService = historyService;
        _configService = configService;
        Folders = new ReadOnlyObservableCollection<ExistingCollectionFolder>(_folders);
        if (_historyService is not null)
        {
            _historyService.HistoryAdded += OnHistoryAdded;
            _historyService.HistoryInvalidated += OnHistoryInvalidated;
        }

        if (_configService is not null)
            _configService.CollectionDirectoriesChanged += OnHistoryInvalidated;
    }

    public ReadOnlyObservableCollection<ExistingCollectionFolder> Folders { get; }
    public bool HasFolders => _folders.Count > 0;
    public string Placeholder => IsLoading
        ? "正在读取合集..."
        : HasFolders
            ? "不加入已有合集"
            : "暂无可用的已有合集";

    public event EventHandler? FoldersRefreshing;
    public event EventHandler? FoldersRefreshed;

    public Task EnsureLoadedAsync()
        => LoadAsync(forceRefresh: false);

    public Task RefreshAsync()
    {
        Interlocked.Increment(ref _refreshRequestVersion);
        return LoadAsync(forceRefresh: true);
    }

    public async Task<ExistingCollectionFolder> RegisterCollectionAsync(
        string directory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var fullPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(directory.Trim()));
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException($"Collection directory was not found: {fullPath}");

        if (_configService is not null)
        {
            await _configService.RegisterCollectionDirectoryAsync(
                fullPath,
                cancellationToken);
        }

        await RefreshAsync();
        return FindByDirectory(fullPath)
               ?? throw new InvalidOperationException(
                   "The selected collection directory could not be loaded.");
    }

    public ExistingCollectionFolder? FindByDirectory(string? directory)
    {
        var path = DownloadDirectories.NormalizeOptional(directory);
        if (path.Length == 0)
            return null;
        lock (_lifecycleGate)
            if (_byPath.TryGetValue(path, out var folder))
                return folder;

        return Directory.Exists(path) ? ConfiguredFolder(path) : null;
    }

    internal static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
        var path = DownloadDirectories.NormalizeOptional(left);
        return path.Length != 0 && DirectoryComparer.Equals(path, DownloadDirectories.NormalizeOptional(right));
    }

    private async Task LoadAsync(bool forceRefresh)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _loadGate.WaitAsync();
        var refreshAfterLoad = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!forceRefresh && _isLoaded)
                return;

            Volatile.Write(ref _loadInProgress, 1);
            IsLoading = true;
            var configured = _configService?.Config.CollectionDirectories.ToArray() ?? [];
            // Snapshot UI state first. Both SQLite grouping and filesystem checks can block.
            var available = await Task.Run(async () =>
            {
                var history = _historyService is null
                    ? [] : await _historyService.GetExistingCollectionFoldersAsync();
                return Normalize(history, configured);
            });
            lock (_lifecycleGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                var hadFolders = HasFolders;
                FoldersRefreshing?.Invoke(this, EventArgs.Empty);
                _byPath = available.ToDictionary(folder => folder.Directory, DirectoryComparer);
                _folders.ReplaceWith(available);

                NotifyFolderAvailabilityChanged(hadFolders);

                _isLoaded = true;
                FoldersRefreshed?.Invoke(this, EventArgs.Empty);
            }
            Volatile.Write(ref _loadInProgress, 0);
            refreshAfterLoad = Interlocked.Exchange(ref _refreshAfterLoad, 0) != 0;
        }
        finally
        {
            Volatile.Write(ref _loadInProgress, 0);
            IsLoading = false;
            _loadGate.Release();
        }

        if (refreshAfterLoad)
            OnHistoryInvalidated();
    }

    private void OnHistoryAdded(DownloadHistory history)
    {
        if (!CanProcessHistoryChange() || string.IsNullOrWhiteSpace(history.BatchId))
            return;
        var version = Volatile.Read(ref _refreshRequestVersion);
        var directory = DownloadDirectories.NormalizeOptional(history.BatchDirectory);
        if (directory.Length == 0)
            return;

        lock (_lifecycleGate)
            if (_byPath.ContainsKey(directory))
                return;

        var folder = MakeFolder(history.BatchId, history.BatchName, directory, 1, history.DownloadTime);
        _ = ApplyHistoryChangeAsync(version, folder);
    }

    private void OnHistoryInvalidated()
    {
        if (CanProcessHistoryChange())
            _ = ApplyHistoryChangeAsync(Interlocked.Increment(ref _refreshRequestVersion), null);
    }

    private bool IsCurrent(int version)
        => _isLoaded && Volatile.Read(ref _disposed) == 0 && version == Volatile.Read(ref _refreshRequestVersion);

    private async Task ApplyHistoryChangeAsync(int version, ExistingCollectionFolder? folder)
    {
        try
        {
            if (folder is null)
                await Task.Delay(RefreshDebounceMilliseconds);
            else if (!await Task.Run(() => Directory.Exists(folder.Directory)))
                return;

            if (!IsCurrent(version))
                return;

            await UiDispatcher.InvokeAsync(() =>
            {
                if (folder is null)
                    return IsCurrent(version) ? RefreshAsync() : Task.CompletedTask;

                lock (_lifecycleGate)
                {
                    if (IsCurrent(version) && _byPath.TryAdd(folder.Directory, folder))
                    {
                        var hadFolders = HasFolders;
                        _folders.Insert(0, folder);
                        NotifyFolderAvailabilityChanged(hadFolders);
                    }
                }
                return Task.CompletedTask;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ExistingCollectionFolderStore] History update failed: {ex.Message}");
        }
    }

    private bool CanProcessHistoryChange()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        if (Volatile.Read(ref _loadInProgress) == 0)
            return _isLoaded;

        Interlocked.Exchange(ref _refreshAfterLoad, 1);
        return false;
    }

    private void NotifyFolderAvailabilityChanged(bool previousValue)
    {
        if (previousValue == HasFolders)
            return;

        OnPropertyChanged(nameof(HasFolders));
        OnPropertyChanged(nameof(Placeholder));
    }

    private static List<ExistingCollectionFolder> Normalize(
        IEnumerable<ExistingCollectionFolder> history, IEnumerable<string> configured)
    {
        // Group before probing the filesystem so repeated batches in one directory cost one stat.
        var groups = new Dictionary<string, (ExistingCollectionFolder Latest, long Count)>(DirectoryComparer);
        foreach (var item in history)
        {
            if (string.IsNullOrWhiteSpace(item.BatchId))
                continue;
            var path = DownloadDirectories.NormalizeOptional(item.Directory);
            if (path.Length == 0)
                continue;
            groups.TryGetValue(path, out var group);
            if (group.Latest is null || item.LastDownloadTime > group.Latest.LastDownloadTime)
                group.Latest = item;
            group.Count += Math.Max(0, item.ExistingItemCount);
            groups[path] = group;
        }

        foreach (var directory in configured)
        {
            var path = DownloadDirectories.NormalizeOptional(directory);
            if (path.Length > 0 && !groups.ContainsKey(path))
                groups[path] = (ConfiguredFolder(path), 0);
        }

        return [.. groups.Where(pair => Directory.Exists(pair.Key)).Select(pair =>
        {
            var (latest, count) = pair.Value;
            return MakeFolder(latest.BatchId, latest.Name, DownloadDirectories.NormalizeOptional(latest.Directory),
                (int)Math.Min(int.MaxValue, count), latest.LastDownloadTime);
        }).OrderByDescending(folder => folder.LastDownloadTime)
          .ThenBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static ExistingCollectionFolder ConfiguredFolder(string path)
        => MakeFolder(BatchDownloadOrganizer.CreateDirectoryGroupId(path),
            Path.GetFileName(path) is { Length: > 0 } name ? name : "合集", path, 0, DateTime.MinValue);

    private static ExistingCollectionFolder MakeFolder(string batchId, string? name, string directory, int count, DateTime latest)
    {
        var title = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(directory) : name.Trim();
        return new ExistingCollectionFolder
        {
            BatchId = batchId.Trim(),
            Directory = directory,
            Name = string.IsNullOrWhiteSpace(title) ? "已有合集" : title,
            ExistingItemCount = count,
            LastDownloadTime = latest
        };
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            Volatile.Write(ref _disposed, 1);
            _isLoaded = false;
            FoldersRefreshing = null;
            FoldersRefreshed = null;
        }

        Interlocked.Increment(ref _refreshRequestVersion);
        if (_historyService is not null)
        {
            _historyService.HistoryAdded -= OnHistoryAdded;
            _historyService.HistoryInvalidated -= OnHistoryInvalidated;
        }
        if (_configService is not null)
            _configService.CollectionDirectoriesChanged -= OnHistoryInvalidated;

        // In-flight refreshes still release the managed gate after observing _disposed.
        GC.SuppressFinalize(this);
    }
}
