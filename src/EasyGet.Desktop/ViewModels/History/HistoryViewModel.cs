using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

/// <summary>
/// 历史记录页 ViewModel
/// </summary>
public partial class HistoryViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan SearchDebounceDelay = TimeSpan.FromMilliseconds(300);
    private const int DefaultHistoryCardColumnCount = 4;

    private readonly HistoryService _historyService;
    private readonly ConfigService _configService;
    private readonly Action<ProcessStartInfo> _startProcess;
    private readonly Action<Func<Task>> _scheduleHistoryUpdate;
    private readonly DownloadFileDeletionService _fileDeletionService;
    private readonly HistoryDirectoryDiscoveryService _directoryDiscoveryService;
    private readonly HistoryThumbnailLoader _thumbnails;
    private readonly SemaphoreSlim _historyLoadSemaphore = new(1, 1);
    private readonly object _initialHistoryLoadGate = new();
    private readonly object _historyAddedGate = new();

    private readonly Dictionary<long, DownloadHistory> _pendingHistoryAdded = [];
    private readonly HashSet<long> _recentlyCompletedHistoryIds = [];
    private CancellationTokenSource? _searchCts;

    private Task? _initialHistoryLoadTask;
    private bool _hasLoadedHistory;
    private bool _historyAddedDrainScheduled;
    private int _historyLoadRequestVersion;
    private bool _suppressSelectionRefresh;
    private bool _suppressLocationRefresh;
    private int _historyCardColumnCount = DefaultHistoryCardColumnCount;
    private bool _isDisposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchOrFilterActive))]
    private string _searchKeyword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchOrFilterActive))]
    private string _selectedMediaFilter = "全部";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchOrFilterActive))]
    [NotifyPropertyChangedFor(nameof(IsShowingAllFolders))]
    [NotifyPropertyChangedFor(nameof(IsShowingUnfiled))]
    [NotifyPropertyChangedFor(nameof(SelectedFolderTitle))]
    private long? _selectedFolderId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchOrFilterActive))]
    [NotifyPropertyChangedFor(nameof(IsAtHistoryRoot))]
    [NotifyPropertyChangedFor(nameof(HasActiveLocation))]
    [NotifyPropertyChangedFor(nameof(IsShowingAllFolders))]
    [NotifyPropertyChangedFor(nameof(SelectedFolderTitle))]
    private string? _selectedBatchKey;

    [ObservableProperty] private bool _isLoadingHistory;
    [ObservableProperty] private int _visibleHistoryCount;
    [ObservableProperty] private int _unfiledHistoryCount;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string _newFolderName = "";
    [ObservableProperty] private HistoryMoveTarget? _bulkTargetFolder;

    public bool IsSearchOrFilterActive
        => !string.IsNullOrEmpty(SearchKeyword)
           || SelectedMediaFilter != "全部"
           || SelectedFolderId is not null
           || !string.IsNullOrWhiteSpace(SelectedBatchKey);

    public bool IsShowingAllFolders => IsAtHistoryRoot;
    public bool IsShowingUnfiled => SelectedFolderId == 0;
    public bool IsAtHistoryRoot => SelectedFolderId is null && string.IsNullOrWhiteSpace(SelectedBatchKey);
    public bool HasActiveLocation => !IsAtHistoryRoot;
    public bool HasSelection => SelectedCount > 0;
    public bool HasVisibleHistory => VisibleHistoryCount > 0;
    public bool HasHistoryFolders => HistoryFolders.Count > 0;
    public bool HasBulkTargetFolders => BulkTargetFolders.Count > 0;
    public bool HasBatchFolders => BatchFolderCards.Count > 0;
    public bool HasWorkspaceFolders => HistoryFolders.Count > 0 || BatchFolderCards.Count > 0;
    public bool HasDisplayedHistoryCards => HistoryCardRows.Count > 0;
    public bool ShouldShowFolderOnlyHint => HasVisibleHistory && !HasDisplayedHistoryCards;
    public bool CanCreateFolder => !string.IsNullOrWhiteSpace(NewFolderName);
    public string SelectionSummaryText => $"已选择 {SelectedCount} 项";
    public bool AreAllVisibleItemsSelected
    {
        get
        {
            var items = GetCurrentLocationItems().ToList();
            return items.Count > 0 && items.All(item => item.IsSelected);
        }
    }
    public string SelectAllVisibleActionText
        => AreAllVisibleItemsSelected ? "取消全选" : "全选当前";
    public string SelectAllVisibleActionGlyph
        => AreAllVisibleItemsSelected ? "\uE711" : "\uE73A";
    public string SelectAllVisibleActionDescription
        => AreAllVisibleItemsSelected
            ? "取消选择当前目录中的全部历史记录"
            : "选择当前目录中的全部历史记录";
    public string BulkTargetFolderPlaceholderText
        => HasBulkTargetFolders ? "选择目标文件夹" : "暂无可用目标文件夹";
    public string SelectedFolderTitle
        => !string.IsNullOrWhiteSpace(SelectedBatchKey)
            ? BatchFolderCards.FirstOrDefault(group => group.Key == SelectedBatchKey)?.Name ?? "批量文件夹"
            : SelectedFolderId switch
            {
                null => "全部下载",
                0 => "未整理",
                _ => HistoryFolders.FirstOrDefault(folder => folder.Id == SelectedFolderId)?.Name ?? "整理文件夹"
            };
    public string WorkspaceSummaryText
        => $"{HistoryFolders.Count} 个自定义文件夹 · {BatchFolderCards.Count} 个批量文件夹";
    public string CurrentLocationPathText => ResolveCurrentLocationPath();
    public string CurrentLocationFileCountText => GetCurrentLocationSummaryItems().Count.ToString("N0");
    public string CurrentLocationSizeText
        => ByteSizeFormatter.FormatClampZero(HistoryGrouping.SumFileSizes(GetCurrentLocationSummaryItems()));

    [ObservableProperty] private int _totalHistoryCount;
    [ObservableProperty] private string _storageStatusText = "磁盘空间获取中";
    [ObservableProperty] private double _storageFreePercentage = 0;

    partial void OnNewFolderNameChanged(string value)
        => CreateFolderCommand.NotifyCanExecuteChanged();

    partial void OnBulkTargetFolderChanged(HistoryMoveTarget? value)
        => MoveSelectedToFolderCommand.NotifyCanExecuteChanged();

    partial void OnSelectedFolderIdChanged(long? value)
    {
        ClearSelectedBatchWithoutRefresh();
        foreach (var folder in HistoryFolders)
            folder.IsSelected = value == folder.Id;
        ClearSelection();
        RebuildHistoryGroups();
        NotifyLocationState();
    }

    partial void OnSelectedBatchKeyChanged(string? value)
    {
        if (_suppressLocationRefresh)
            return;

        foreach (var group in BatchFolderCards)
            group.IsSelected = string.Equals(value, group.Key, StringComparison.Ordinal);
        ClearSelection();
        RebuildHistoryGroups();
        NotifyLocationState();
    }

    partial void OnSearchKeywordChanged(string value)
    {
        CancelPendingSearch();
        _searchCts = new CancellationTokenSource();

        _ = DebouncedLoadHistoryAsync(_searchCts.Token);
    }

    private async Task DebouncedLoadHistoryAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(SearchDebounceDelay, token);

            if (token.IsCancellationRequested)
                return;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                await await dispatcher.InvokeAsync(LoadHistory);
                return;
            }

            await LoadHistory();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public string[] MediaFilterOptions { get; } = ["全部", "视频", "音频"];
    public ObservableCollection<DownloadHistory> HistoryItems { get; } = [];
    public ObservableCollection<DownloadHistoryGroup> HistoryGroups { get; } = [];
    public ObservableCollection<HistoryCardRow> HistoryCardRows { get; } = [];
    public ObservableCollection<DownloadHistoryGroup> BatchFolderCards { get; } = [];
    public ObservableCollection<HistoryFolder> HistoryFolders { get; } = [];
    public ObservableCollection<HistoryMoveTarget> BulkTargetFolders { get; } = [];

    public event Action<string, bool>? RequestShowNotification;

    public HistoryViewModel(HistoryService historyService)
        : this(historyService, new ConfigService(), StartProcess)
    {
    }

    public HistoryViewModel(
        HistoryService historyService,
        ConfigService configService,
        DownloadFileDeletionService? fileDeletionService = null,
        HistoryThumbnailService? thumbnailService = null,
        HistoryDirectoryDiscoveryService? directoryDiscoveryService = null)
        : this(
            historyService,
            configService,
            StartProcess,
            null,
            fileDeletionService,
            thumbnailService,
            directoryDiscoveryService)
    {
    }

    internal HistoryViewModel(HistoryService historyService, Action<ProcessStartInfo> startProcess)
        : this(historyService, new ConfigService(), startProcess)
    {
    }

    internal HistoryViewModel(
        HistoryService historyService,
        ConfigService configService,
        Action<ProcessStartInfo> startProcess,
        Action<Func<Task>>? scheduleHistoryUpdate = null,
        DownloadFileDeletionService? fileDeletionService = null,
        HistoryThumbnailService? thumbnailService = null,
        HistoryDirectoryDiscoveryService? directoryDiscoveryService = null)
    {
        _historyService = historyService;
        _configService = configService;
        _startProcess = startProcess;
        _scheduleHistoryUpdate = scheduleHistoryUpdate ?? ScheduleHistoryUpdate;
        _fileDeletionService = fileDeletionService ?? new DownloadFileDeletionService();
        _directoryDiscoveryService = directoryDiscoveryService
            ?? new HistoryDirectoryDiscoveryService();

        _thumbnails = new HistoryThumbnailLoader(
            thumbnailService ?? new HistoryThumbnailService(configService, new EnvironmentService()));

        _historyService.HistoryAdded += OnHistoryAdded;
    }

    public void RetryLocalThumbnails()
    {
        if (!Volatile.Read(ref _hasLoadedHistory))
            return;

        _thumbnails.Restart(HistoryItems);
    }

    private static void ScheduleHistoryUpdate(Func<Task> update)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null)
        {
            _ = dispatcher.InvokeAsync(() => RunHistoryUpdateSafelyAsync(update));
            return;
        }

        _ = Task.Run(() => RunHistoryUpdateSafelyAsync(update));
    }

    private static async Task RunHistoryUpdateSafelyAsync(Func<Task> update)
    {
        try
        {
            await update();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HistoryViewModel] Incremental history update failed: {ex.Message}");
        }
    }

    private void OnHistoryAdded(DownloadHistory history)
    {
        if (history.Id <= 0 || Volatile.Read(ref _isDisposed))
            return;

        lock (_historyAddedGate)
        {
            if (_isDisposed)
                return;

            _pendingHistoryAdded[history.Id] = history;
            _recentlyCompletedHistoryIds.Add(history.Id);
        }

        SchedulePendingHistoryAdded();
    }

    private void SchedulePendingHistoryAdded()
    {
        var shouldSchedule = false;
        lock (_historyAddedGate)
        {
            if (!_isDisposed
                && Volatile.Read(ref _hasLoadedHistory)
                && _pendingHistoryAdded.Count > 0
                && !_historyAddedDrainScheduled)
            {
                _historyAddedDrainScheduled = true;
                shouldSchedule = true;
            }
        }

        if (!shouldSchedule)
            return;

        try
        {
            _scheduleHistoryUpdate(DrainPendingHistoryAddedAsync);
        }
        catch
        {
            lock (_historyAddedGate)
                _historyAddedDrainScheduled = false;
            throw;
        }
    }

    private async Task DrainPendingHistoryAddedAsync()
    {
        try
        {
            while (await ApplyPendingHistoryAddedAsync())
            {
            }
        }
        finally
        {
            var shouldReschedule = false;
            lock (_historyAddedGate)
            {
                _historyAddedDrainScheduled = false;
                if (!_isDisposed
                    && Volatile.Read(ref _hasLoadedHistory)
                    && _pendingHistoryAdded.Count > 0)
                {
                    _historyAddedDrainScheduled = true;
                    shouldReschedule = true;
                }
            }

            if (shouldReschedule)
                _scheduleHistoryUpdate(DrainPendingHistoryAddedAsync);
        }
    }

    private async Task<bool> ApplyPendingHistoryAddedAsync()
    {
        await _historyLoadSemaphore.WaitAsync();
        try
        {
            if (Volatile.Read(ref _isDisposed))
                return false;

            List<DownloadHistory> pendingItems;
            lock (_historyAddedGate)
            {
                if (_pendingHistoryAdded.Count == 0)
                    return false;

                pendingItems = _pendingHistoryAdded.Values.ToList();
                _pendingHistoryAdded.Clear();
            }

            TotalHistoryCount = await _historyService.GetCountAsync();
            UnfiledHistoryCount = await _historyService.GetUnfiledCountAsync();
            var folders = await _historyService.GetFoldersAsync();
            if (Volatile.Read(ref _isDisposed))
                return false;
            var bulkTargetSnapshotTask = LoadBulkTargetFolderSnapshotAsync();

            var folderNames = folders.ToDictionary(folder => folder.Id, folder => folder.Name);
            var folderCounts = folders.ToDictionary(folder => folder.Id, folder => folder.ItemCount);

            foreach (var folder in HistoryFolders)
            {
                if (folderCounts.TryGetValue(folder.Id, out var itemCount))
                    folder.ItemCount = itemCount;
            }

            var existingItems = HistoryItems.ToDictionary(item => item.Id);
            var candidates = pendingItems
                .Where(item => item.Id > 0 && !existingItems.ContainsKey(item.Id))
                .ToList();
            var enrichmentTask = Task.Run(() => candidates
                .Select(HistoryItemEnrichmentService.Enrich)
                .ToList());
            await Task.WhenAll(bulkTargetSnapshotTask, enrichmentTask);
            var bulkTargetSnapshot = await bulkTargetSnapshotTask;
            var enrichedItems = await enrichmentTask;
            if (Volatile.Read(ref _isDisposed))
                return false;

            var shouldRebuild = false;
            var addedItems = new List<DownloadHistory>();
            foreach (var pendingItem in pendingItems)
            {
                if (!existingItems.TryGetValue(pendingItem.Id, out var existingItem)
                    || existingItem.IsRecentlyCompleted)
                    continue;

                existingItem.IsRecentlyCompleted = true;
                shouldRebuild = true;
            }

            foreach (var result in enrichedItems)
            {
                if (!MatchesCurrentHistoryQuery(result.Item)
                    || !existingItems.TryAdd(result.Item.Id, result.Item))
                {
                    continue;
                }

                ApplyHistoryItemEnrichment(result, folderNames);
                result.Item.IsRecentlyCompleted = true;
                result.Item.PropertyChanged += OnHistoryItemPropertyChanged;
                HistoryItems.Add(result.Item);
                addedItems.Add(result.Item);
                shouldRebuild = true;
            }

            if (shouldRebuild)
            {
                var orderedItems = HistoryItems
                    .OrderByDescending(item => item.DownloadTime)
                    .ThenByDescending(item => item.Id)
                    .ToList();
                HistoryItems.Clear();
                foreach (var item in orderedItems)
                    HistoryItems.Add(item);

                RebuildHistoryGroups();
            }
            else
            {
                NotifyLocationState();
            }

            RebuildBulkTargetFolders(
                bulkTargetSnapshot.Directories,
                bulkTargetSnapshot.ExistingCollectionFolders);
            _thumbnails.Append(addedItems);

            return true;
        }
        finally
        {
            _historyLoadSemaphore.Release();
        }
    }

    private bool MatchesCurrentHistoryQuery(DownloadHistory item)
        => MatchesSearchKeyword(item, SearchKeyword)
           && MatchesMediaFilter(item, SelectedMediaFilter);

    private static bool MatchesSearchKeyword(DownloadHistory item, string? searchKeyword)
    {
        if (string.IsNullOrWhiteSpace(searchKeyword))
            return true;

        return ContainsSearchKeyword(item.Title, searchKeyword)
               || ContainsSearchKeyword(item.Url, searchKeyword)
               || ContainsSearchKeyword(item.Platform, searchKeyword)
               || ContainsSearchKeyword(item.BatchName, searchKeyword);
    }

    private static bool ContainsSearchKeyword(string? value, string keyword)
        => value?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// 加载/刷新历史记录
    /// </summary>
    [RelayCommand]
    public async Task LoadHistory()
    {
        await LoadHistoryCore(
            string.IsNullOrWhiteSpace(SearchKeyword) ? null : SearchKeyword,
            SelectedMediaFilter);
    }

    public Task EnsureHistoryLoadedAsync()
    {
        lock (_initialHistoryLoadGate)
        {
            if (_hasLoadedHistory)
                return RefreshBulkTargetFoldersAsync();

            if (_initialHistoryLoadTask is null || _initialHistoryLoadTask.IsCompleted)
                _initialHistoryLoadTask = LoadHistory();

            return _initialHistoryLoadTask;
        }
    }

    public Task LoadAllHistoryForWorkspace()
    {
        CancelPendingSearch();
        return LoadHistoryCore(null, "全部");
    }

    private void CancelPendingSearch()
    {
        var previousSearchCts = _searchCts;
        _searchCts = null;
        previousSearchCts?.Cancel();
        previousSearchCts?.Dispose();
    }

    private async Task LoadHistoryCore(string? searchKeyword, string mediaFilter)
    {
        var requestVersion = Interlocked.Increment(ref _historyLoadRequestVersion);
        var loadedSuccessfully = false;
        await _historyLoadSemaphore.WaitAsync();
        IsLoadingHistory = true;
        try
        {
            if (requestVersion != Volatile.Read(ref _historyLoadRequestVersion))
                return;

            var totalCount = await _historyService.GetCountAsync();
            var unfiledCount = await _historyService.GetUnfiledCountAsync();
            var folders = await _historyService.GetFoldersAsync();
            var items = await _historyService.GetAllAsync(searchKeyword);
            // Primary keys are unique. Keep the date sort because legacy timestamps
            // may parse differently from SQLite's raw text ordering.
            var filteredItems = items
                .Where(item => MatchesMediaFilter(item, mediaFilter))
                .OrderByDescending(item => item.DownloadTime)
                .ThenByDescending(item => item.Id)
                .ToList();
            var folderNames = folders.ToDictionary(folder => folder.Id, folder => folder.Name);

            var bulkTargetSnapshotTask = LoadBulkTargetFolderSnapshotAsync(
                string.IsNullOrWhiteSpace(searchKeyword) ? items : null);
            var enrichmentTask = Task.Run(() => filteredItems
                .Select(HistoryItemEnrichmentService.Enrich)
                .ToList());
            await Task.WhenAll(bulkTargetSnapshotTask, enrichmentTask);
            var bulkTargetSnapshot = await bulkTargetSnapshotTask;
            var fileExistsResults = await enrichmentTask;

            if (requestVersion != Volatile.Read(ref _historyLoadRequestVersion))
                return;

            TotalHistoryCount = totalCount;
            UnfiledHistoryCount = unfiledCount;
            UnsubscribeHistoryItems();
            HistoryItems.Clear();
            foreach (var result in fileExistsResults)
            {
                ApplyHistoryItemEnrichment(result, folderNames);
                lock (_historyAddedGate)
                    result.Item.IsRecentlyCompleted = _recentlyCompletedHistoryIds.Contains(result.Item.Id);
                result.Item.PropertyChanged += OnHistoryItemPropertyChanged;
                HistoryItems.Add(result.Item);
            }

            HistoryFolders.Clear();
            foreach (var folder in folders)
            {
                folder.IsSelected = folder.Id == SelectedFolderId;
                HistoryFolders.Add(folder);
            }

            if (SelectedFolderId > 0 && HistoryFolders.All(folder => folder.Id != SelectedFolderId))
                SelectedFolderId = null;

            OnPropertyChanged(nameof(HasHistoryFolders));
            OnPropertyChanged(nameof(HasWorkspaceFolders));
            OnPropertyChanged(nameof(WorkspaceSummaryText));
            OnPropertyChanged(nameof(SelectedFolderTitle));
            ClearSelection();
            RebuildHistoryGroups();
            RebuildBulkTargetFolders(
                bulkTargetSnapshot.Directories,
                bulkTargetSnapshot.ExistingCollectionFolders);
            _thumbnails.Restart(HistoryItems);
            lock (_initialHistoryLoadGate)
                Volatile.Write(ref _hasLoadedHistory, true);
            loadedSuccessfully = true;
        }
        catch (Exception ex)
        {
            if (requestVersion == Volatile.Read(ref _historyLoadRequestVersion))
                RequestShowNotification?.Invoke($"加载下载历史失败：{ex.Message}", false);
        }
        finally
        {
            IsLoadingHistory = false;
            _historyLoadSemaphore.Release();
            if (loadedSuccessfully)
                SchedulePendingHistoryAdded();
        }
    }

    private void RebuildHistoryGroups()
    {
        HistoryGroups.Clear();
        BatchFolderCards.Clear();

        var visibleItems = HistoryItems
            .Where(MatchesSelectedFolder)
            .ToList();

        var grouping = HistoryGrouping.Build(visibleItems, SelectedBatchKey);
        foreach (var folder in grouping.BatchFolders)
            BatchFolderCards.Add(folder);
        foreach (var group in grouping.Groups)
            HistoryGroups.Add(group);
        if (grouping.SelectedBatch is null)
            ClearSelectedBatchWithoutRefresh();
        VisibleHistoryCount = grouping.VisibleCount;

        RebuildHistoryCardRows();

        OnPropertyChanged(nameof(HasVisibleHistory));
        OnPropertyChanged(nameof(HasBatchFolders));
        OnPropertyChanged(nameof(HasWorkspaceFolders));
        OnPropertyChanged(nameof(WorkspaceSummaryText));
        OnPropertyChanged(nameof(HasDisplayedHistoryCards));
        OnPropertyChanged(nameof(ShouldShowFolderOnlyHint));
        NotifyVisibleSelectionState();
        NotifyLocationState();
    }

    private async Task RefreshBulkTargetFoldersAsync()
    {
        await _historyLoadSemaphore.WaitAsync();
        try
        {
            if (Volatile.Read(ref _isDisposed))
                return;

            var snapshot = await LoadBulkTargetFolderSnapshotAsync();
            if (Volatile.Read(ref _isDisposed))
                return;

            RebuildBulkTargetFolders(
                snapshot.Directories,
                snapshot.ExistingCollectionFolders);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HistoryViewModel] Target-folder refresh failed: {ex.Message}");
        }
        finally
        {
            _historyLoadSemaphore.Release();
        }
    }

    private async Task<BulkTargetFolderSnapshot> LoadBulkTargetFolderSnapshotAsync(
        IReadOnlyList<DownloadHistory>? allHistoryItems = null)
    {
        var historyDirectories = allHistoryItems is null
            ? await _historyService.GetKnownDirectoriesAsync()
            : allHistoryItems
                .Select(item => string.IsNullOrWhiteSpace(item.BatchDirectory)
                    ? BatchDownloadOrganizer.ResolveOutputDirectory(item.FilePath)
                    : item.BatchDirectory)
                .ToList();
        var existingCollectionFolders = await _historyService.GetExistingCollectionFoldersAsync();
        var knownDirectories = existingCollectionFolders
            .Select(folder => folder.Directory)
            .Concat(historyDirectories)
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .ToArray();
        var discoveredDirectories = await _directoryDiscoveryService.DiscoverAsync(
            _configService.Config.DefaultDownloadPath,
            knownDirectories);
        return new BulkTargetFolderSnapshot(
            discoveredDirectories,
            existingCollectionFolders);
    }

    private void RebuildBulkTargetFolders(
        IReadOnlyList<string> discoveredDirectories,
        IReadOnlyList<ExistingCollectionFolder> existingCollectionFolders)
    {
        var previousTarget = BulkTargetFolder;
        var targets = new List<HistoryMoveTarget>();
        targets.AddRange(HistoryFolders.Select(folder => new HistoryMoveTarget
        {
            Kind = HistoryMoveTargetKind.Organizer,
            FolderId = folder.Id,
            Name = folder.Name
        }));

        foreach (var directory in discoveredDirectories)
        {
            var visibleBatch = BatchFolderCards.FirstOrDefault(group =>
                ExistingCollectionFolderStore.PathsEqual(group.Directory, directory));
            var persistedBatch = existingCollectionFolders.FirstOrDefault(folder =>
                ExistingCollectionFolderStore.PathsEqual(folder.Directory, directory));
            var displayName = HistoryDirectoryDiscoveryService.DescribeDirectory(
                directory,
                _configService.Config.DefaultDownloadPath);
            var batchName = !string.IsNullOrWhiteSpace(visibleBatch?.Name)
                ? visibleBatch.Name
                : !string.IsNullOrWhiteSpace(persistedBatch?.Name)
                    ? persistedBatch.Name
                    : displayName;
            var batchId = !string.IsNullOrWhiteSpace(visibleBatch?.BatchId)
                ? visibleBatch.BatchId
                : !string.IsNullOrWhiteSpace(persistedBatch?.BatchId)
                    ? persistedBatch.BatchId
                    : BatchDownloadOrganizer.CreateDirectoryGroupId(directory);
            targets.Add(new HistoryMoveTarget
            {
                Kind = HistoryMoveTargetKind.LocalDirectory,
                BatchId = batchId,
                BatchName = batchName,
                Name = displayName,
                Directory = directory
            });
        }

        BulkTargetFolders.Clear();
        foreach (var target in targets)
            BulkTargetFolders.Add(target);

        BulkTargetFolder = previousTarget?.Kind switch
        {
            HistoryMoveTargetKind.Organizer => BulkTargetFolders.FirstOrDefault(target =>
                target.IsOrganizer && target.FolderId == previousTarget.FolderId),
            HistoryMoveTargetKind.LocalDirectory => BulkTargetFolders.FirstOrDefault(target =>
                !target.IsOrganizer
                && ExistingCollectionFolderStore.PathsEqual(
                    target.Directory,
                    previousTarget.Directory)),
            _ => null
        };
        OnPropertyChanged(nameof(HasBulkTargetFolders));
        OnPropertyChanged(nameof(BulkTargetFolderPlaceholderText));
    }

    private bool MatchesSelectedFolder(DownloadHistory item)
        => SelectedFolderId switch
        {
            null => item.FolderId == 0 || !string.IsNullOrWhiteSpace(SearchKeyword),
            0 => item.FolderId == 0,
            var folderId => item.FolderId == folderId
        };

    private IEnumerable<DownloadHistory> GetCurrentLocationItems()
        => HistoryGroups.SelectMany(group => group.Items);

    private IReadOnlyList<DownloadHistory> GetCurrentLocationSummaryItems()
    {
        if (!string.IsNullOrWhiteSpace(SelectedBatchKey))
        {
            var selectedBatch = BatchFolderCards.FirstOrDefault(
                group => string.Equals(group.Key, SelectedBatchKey, StringComparison.Ordinal));
            if (selectedBatch is not null)
                return selectedBatch.Items;
        }

        if (SelectedFolderId is null)
            return HistoryItems.ToList();

        return HistoryItems
            .Where(item => item.FolderId == SelectedFolderId.Value)
            .ToList();
    }

    private string ResolveCurrentLocationPath()
    {
        var items = GetCurrentLocationSummaryItems();
        if (!string.IsNullOrWhiteSpace(SelectedBatchKey))
        {
            var selectedBatch = BatchFolderCards.FirstOrDefault(
                group => string.Equals(group.Key, SelectedBatchKey, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(selectedBatch?.Directory))
                return selectedBatch.Directory.Trim();

            var inferredDirectory = HistoryGrouping.ResolveCommonOutputDirectory(items);
            return !string.IsNullOrWhiteSpace(inferredDirectory)
                ? inferredDirectory
                : items.Count == 0 ? "暂无本地路径" : "多个本地位置";
        }

        if (SelectedFolderId > 0)
        {
            var commonDirectory = HistoryGrouping.ResolveCommonOutputDirectory(items);
            return !string.IsNullOrWhiteSpace(commonDirectory)
                ? commonDirectory
                : items.Count == 0 ? "暂无本地路径" : "多个本地位置";
        }

        return string.IsNullOrWhiteSpace(_configService.Config.DefaultDownloadPath)
            ? "未设置下载路径"
            : _configService.Config.DefaultDownloadPath;
    }

    public void SetHistoryCardColumnCount(int columnCount)
    {
        var normalized = Math.Clamp(columnCount, 1, 8);
        if (_historyCardColumnCount == normalized)
            return;

        _historyCardColumnCount = normalized;
        RebuildHistoryCardRows();
    }

    private void RebuildHistoryCardRows()
    {
        var displayedItems = GetCurrentLocationItems().ToList();
        HistoryCardRows.Clear();
        for (var index = 0; index < displayedItems.Count; index += _historyCardColumnCount)
        {
            HistoryCardRows.Add(new HistoryCardRow
            {
                Items = displayedItems
                    .Skip(index)
                    .Take(_historyCardColumnCount)
                    .ToArray()
            });
        }
    }

    private void NotifyLocationState()
    {
        OnPropertyChanged(nameof(IsAtHistoryRoot));
        OnPropertyChanged(nameof(HasActiveLocation));
        OnPropertyChanged(nameof(SelectedFolderTitle));
        OnPropertyChanged(nameof(CurrentLocationPathText));
        OnPropertyChanged(nameof(CurrentLocationFileCountText));
        OnPropertyChanged(nameof(CurrentLocationSizeText));
        OnPropertyChanged(nameof(IsSearchOrFilterActive));
    }

    private void ClearSelectedBatchWithoutRefresh()
    {
        if (string.IsNullOrWhiteSpace(SelectedBatchKey))
            return;

        _suppressLocationRefresh = true;
        try
        {
            SelectedBatchKey = null;
        }
        finally
        {
            _suppressLocationRefresh = false;
        }
    }

    public void Dispose()
    {
        lock (_historyAddedGate)
        {
            if (_isDisposed)
                return;
            Volatile.Write(ref _isDisposed, true);
            Volatile.Write(ref _hasLoadedHistory, false);
            _pendingHistoryAdded.Clear();
            _recentlyCompletedHistoryIds.Clear();
            _historyAddedDrainScheduled = false;
        }
        _historyService.HistoryAdded -= OnHistoryAdded;
        CancelPendingSearch();
        _thumbnails.Dispose();
        GC.SuppressFinalize(this);
    }

    private static bool MatchesMediaFilter(DownloadHistory item, string filter)
    {
        return filter switch
        {
            "音频" => IsAudioFormat(item.Format),
            "视频" => !IsAudioFormat(item.Format),
            _ => true
        };
    }

    private static bool IsAudioFormat(string? format)
    {
        return format?.Trim().ToLowerInvariant() switch
        {
            "mp3" or "m4a" or "wav" or "flac" or "aac" or "opus" or "ogg" => true,
            _ => false
        };
    }

    private static void ApplyHistoryItemEnrichment(
        HistoryItemEnrichmentService.HistoryItemEnrichment result,
        IReadOnlyDictionary<long, string> folderNames)
    {
        result.Item.AvailableFilePath = result.AvailableFilePath;
        result.Item.FileExists = !string.IsNullOrWhiteSpace(result.AvailableFilePath);
        result.Item.DouyinManifestSummary = result.DouyinManifestSummary.Summary;
        result.Item.DouyinManifestSummaryText = result.DouyinManifestSummary.SummaryText;
        result.Item.OrganizerFolderName = folderNames.GetValueOrDefault(result.Item.FolderId, "");
    }

    internal static bool IsSafeDouyinManifestParentDirectory(string manifestDirectory)
        => HistoryItemEnrichmentService.IsSafeDouyinManifestParentDirectory(manifestDirectory);

    private sealed record BulkTargetFolderSnapshot(
        IReadOnlyList<string> Directories,
        IReadOnlyList<ExistingCollectionFolder> ExistingCollectionFolders);
}
