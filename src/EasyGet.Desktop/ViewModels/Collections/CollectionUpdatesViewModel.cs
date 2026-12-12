using System.Collections.Concurrent;
using System.ComponentModel;

namespace EasyGet.ViewModels;

public partial class CollectionUpdateItemViewModel(CollectionSubscriptionItem item, bool isSelected = true) : ObservableObject
{
    public CollectionSubscriptionItem Item { get; } = item;

    [ObservableProperty] private bool _isSelected = isSelected;

    public string Title => string.IsNullOrWhiteSpace(Item.Title) ? Item.Url : Item.Title;
    public string Url => Item.Url;
    public string PositionText => Item.Position > 0 ? $"{Item.Position:00}" : "--";
    public string StateText => Item.State == CollectionSubscriptionItemState.Failed ? "上次失败" : "新增";
}

public partial class CollectionUpdatesViewModel : ObservableObject, IDisposable
{
    private const int ClaimBatchSize = 128;
    private readonly CollectionRefreshService _refreshService;
    private readonly DownloadQueue _downloadManager;
    private readonly DownloadPreflightService _preflightService;
    private readonly Func<string, string?> _selectDirectory;
    private readonly Func<Task<List<CollectionSubscription>>> _loadSubscriptions;
    private readonly Func<long, IReadOnlyCollection<CollectionSubscriptionItemStateUpdate>, Task<int>>
        _updateItemStates;
    private readonly Func<CollectionSubscription, Task<CollectionSubscription>> _updateSubscription;
    private readonly Func<long, Task<bool>> _deleteSubscription;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _initializeLock = new();
    private readonly HashSet<(long SubscriptionId, string EntryKey)> _unchecked = [];
    private readonly ConcurrentQueue<FinishedEntry> _finished = new();
    private readonly CoalescedUiRefresh _applyFinished;
    private Dictionary<(long SubscriptionId, string EntryKey), CollectionSubscriptionItem> _tracked = [];
    private bool _selectingAll;
    private volatile bool _disposed;
    private TaskCompletionSource? _initializeCompletion;
    private bool _reloadRequested;
    private long _selectionRequestVersion;

    [ObservableProperty] private CollectionSubscription? _selectedSubscription;
    private bool _isLoading;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isOperating;

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
                OnPropertyChanged(nameof(IsBusy));
        }
    }

    public CollectionUpdatesViewModel(
        HistoryService historyService,
        CollectionRefreshService refreshService,
        DownloadQueue downloadManager,
        DownloadPreflightService preflightService)
        : this(
            historyService,
            refreshService,
            downloadManager,
            preflightService,
            SelectDirectory)
    {
    }

    internal CollectionUpdatesViewModel(
        HistoryService historyService,
        CollectionRefreshService refreshService,
        DownloadQueue downloadManager,
        DownloadPreflightService preflightService,
        Func<string, string?> selectDirectory,
        Func<Task<List<CollectionSubscription>>>? loadSubscriptions = null,
        Func<long, IReadOnlyCollection<CollectionSubscriptionItemStateUpdate>, Task<int>>?
            updateItemStates = null,
        Func<CollectionSubscription, Task<CollectionSubscription>>? updateSubscription = null,
        Func<long, Task<bool>>? deleteSubscription = null)
    {
        _refreshService = refreshService;
        _downloadManager = downloadManager;
        _preflightService = preflightService;
        _selectDirectory = selectDirectory;
        _loadSubscriptions = loadSubscriptions ?? historyService.GetCollectionSubscriptionsAsync;
        _updateItemStates = updateItemStates
                            ?? ((subscriptionId, updates) =>
                                historyService.UpdateCollectionSubscriptionItemStatesAsync(
                                    subscriptionId,
                                    updates));
        _updateSubscription = updateSubscription ?? historyService.UpdateCollectionSubscriptionAsync;
        _deleteSubscription = deleteSubscription ?? historyService.DeleteCollectionSubscriptionAsync;
        _applyFinished = new CoalescedUiRefresh(ApplyFinishedItems);
        PendingItems.CollectionChanged += (_, _) =>
        {
            SelectedCount = PendingItems.Count(item => item.IsSelected);
            RefreshSelectionState();
        };
        _downloadManager.TaskFinished += OnDownloadTaskFinished;
    }

    public SnapshotCollection<CollectionSubscription> Subscriptions { get; } = [];
    public SnapshotCollection<CollectionUpdateItemViewModel> PendingItems { get; } = [];

    public int PendingCount { get; private set; }
    public int SelectedCount { get; private set; }
    public bool HasSubscriptions => Subscriptions.Count > 0;
    public bool HasPendingItems => PendingItems.Count > 0;
    public bool HasSelectedItems => SelectedCount > 0;
    public bool IsBusy => IsLoading || IsOperating;
    public string PendingSummary => SelectedSubscription is null
        ? "选择一个已跟踪合集"
        : PendingItems.Count == 0
            ? "当前没有待下载的新视频"
            : $"发现 {PendingItems.Count} 个更新，已选择 {SelectedCount} 个";
    public string SavedDirectory => SelectedSubscription?.OutputDirectory ?? "";
    public bool IsSavedDirectoryAvailable => !string.IsNullOrWhiteSpace(SavedDirectory)
                                             && Directory.Exists(SavedDirectory);

    public event Action<string, bool>? RequestShowNotification;
    public event Action<int>? PendingCountChanged;
    public Func<string, string, bool>? ConfirmFunc { get; set; } = ConfirmationDialogService.Show;

    public Task InitializeAsync()
    {
        TaskCompletionSource completion;
        lock (_initializeLock)
        {
            _reloadRequested = true;
            if (_initializeCompletion is not null)
                return _initializeCompletion.Task;

            completion = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _initializeCompletion = completion;
        }

        _ = RunInitializeLoopAsync(completion);
        return completion.Task;
    }

    private async Task RunInitializeLoopAsync(TaskCompletionSource completion)
    {
        IsLoading = true;
        while (true)
        {
            lock (_initializeLock)
                _reloadRequested = false;

            try
            {
                await LoadSubscriptionsOnceAsync();
            }
            catch (Exception ex)
            {
                RequestShowNotification?.Invoke($"读取合集更新失败：{ex.Message}", false);
            }

            lock (_initializeLock)
            {
                if (_reloadRequested)
                    continue;

                // Update the backing field before exposing the loop as idle. If a new request
                // starts immediately after the lock is released, observers still read true.
                _isLoading = false;
                _initializeCompletion = null;
            }

            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(IsBusy));
            completion.TrySetResult();
            return;
        }
    }

    private async Task LoadSubscriptionsOnceAsync()
    {
        var selectedId = SelectedSubscription?.Id;
        var subscriptions = await _loadSubscriptions();
        if (_disposed)
            return;

        var tracked = new Dictionary<(long, string), CollectionSubscriptionItem>();
        var pending = 0;
        foreach (var subscription in subscriptions)
        {
            foreach (var item in subscription.Items)
            {
                if (item.IsPending)
                    pending++;
                if (item.IsPending || !string.IsNullOrEmpty(item.TaskId))
                    tracked.TryAdd((subscription.Id, item.EntryKey), item);
            }
        }

        _tracked = tracked;
        _unchecked.RemoveWhere(key => !tracked.TryGetValue(key, out var item) || !item.IsPending);
        PendingCount = pending;
        Subscriptions.ReplaceWith(subscriptions.OrderByDescending(item => item.PendingNewCount)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase));
        var selected = Subscriptions.FirstOrDefault(item => item.Id == selectedId) ?? Subscriptions.FirstOrDefault();
        if (ReferenceEquals(selected, SelectedSubscription))
            RebuildPendingItems(selected);
        else
            SelectedSubscription = selected;
    }

    public async Task SelectSubscriptionAsync(long subscriptionId)
    {
        var requestVersion = Interlocked.Increment(ref _selectionRequestVersion);
        await InitializeAsync();
        if (requestVersion != Volatile.Read(ref _selectionRequestVersion))
            return;

        SelectedSubscription = Subscriptions.FirstOrDefault(item => item.Id == subscriptionId)
                               ?? SelectedSubscription;
    }

    partial void OnSelectedSubscriptionChanged(CollectionSubscription? value)
        => RebuildPendingItems(value);

    private void RebuildPendingItems(CollectionSubscription? value)
    {
        foreach (var item in PendingItems)
            item.PropertyChanged -= OnPendingItemPropertyChanged;
        PendingItems.ReplaceWith(value is null ? [] : value.Items.Where(item => item.IsPending)
            .OrderBy(item => item.Position).ThenBy(item => item.LocalSequence)
            .Select(item =>
            {
                var selected = !_unchecked.Contains((value.Id, item.EntryKey));
                var row = new CollectionUpdateItemViewModel(item, selected);
                row.PropertyChanged += OnPendingItemPropertyChanged;
                return row;
            }));

        NotifySubscriptionStateChanged();
    }

    private readonly record struct FinishedEntry(long SubscriptionId, string EntryKey, string TaskId,
        CollectionSubscriptionItemState State);

    private void OnDownloadTaskFinished(DownloadTask task)
    {
        if (_disposed || task.CollectionSubscriptionId <= 0 || string.IsNullOrWhiteSpace(task.CollectionEntryKey)
            || QueueSubscriptions.Outcome(task.Status) is not { } outcome)
            return;

        // Capture identity before dispatch. A retry may mutate the task before the UI callback runs.
        _finished.Enqueue(new(task.CollectionSubscriptionId, task.CollectionEntryKey, task.Id, outcome));
        _applyFinished.Request();
    }

    private void ApplyFinishedItems()
    {
        var rebuild = false;
        var changed = false;
        while (!_disposed && _finished.TryDequeue(out var result))
        {
            if (!_tracked.TryGetValue((result.SubscriptionId, result.EntryKey), out var item)
                || !string.Equals(item.TaskId, result.TaskId, StringComparison.Ordinal))
                continue;

            var wasPending = item.IsPending;
            item.State = result.State;
            item.TaskId = "";
            if (wasPending != item.IsPending)
                PendingCount += item.IsPending ? 1 : -1;
            changed |= wasPending || item.IsPending;
            rebuild |= SelectedSubscription?.Id == result.SubscriptionId && (wasPending || item.IsPending);
        }

        if (rebuild)
            RebuildPendingItems(SelectedSubscription);
        else if (changed)
            NotifySubscriptionStateChanged();
    }

    private void OnPendingItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CollectionUpdateItemViewModel.IsSelected)
            || sender is not CollectionUpdateItemViewModel item)
        {
            return;
        }

        var key = (item.Item.SubscriptionId, item.Item.EntryKey);
        if (item.IsSelected)
            _unchecked.Remove(key);
        else
            _unchecked.Add(key);
        SelectedCount += item.IsSelected ? 1 : -1;
        if (!_selectingAll)
            RefreshSelectionState();
    }

    [RelayCommand]
    private Task RefreshSelected() => RunSelectedAsync("合集刷新失败", async subscription =>
    {
        IsRefreshing = true;
        try
        {
            var outcome = await _refreshService.RefreshAsync(subscription.Id);
            await SelectSubscriptionAsync(outcome.SubscriptionId);
            var message = !outcome.IsSuccess ? $"合集刷新失败：{outcome.ErrorMessage}"
                : outcome.NewItems.Count == 0 ? "合集已是最新" : $"发现 {outcome.NewItems.Count} 个新视频";
            RequestShowNotification?.Invoke(message, outcome.IsSuccess);
        }
        finally
        {
            IsRefreshing = false;
        }
    });

    [RelayCommand]
    private void SelectAll() => SetSelection(true);

    [RelayCommand]
    private void ClearSelection() => SetSelection(false);

    private void SetSelection(bool selected)
    {
        _selectingAll = true;
        try
        {
            foreach (var item in PendingItems)
                item.IsSelected = selected;
        }
        finally
        {
            _selectingAll = false;
            RefreshSelectionState();
        }
    }

    [RelayCommand]
    private Task DownloadAll() => DownloadAsync(onlySelected: false);

    [RelayCommand]
    private Task DownloadSelected() => DownloadAsync(onlySelected: true);

    private Task DownloadAsync(bool onlySelected)
        => RunOperationAsync("下载合集更新失败", () =>
            EnqueueAsync(PendingItems.Where(item => !onlySelected || item.IsSelected).ToArray()));

    private Task RunSelectedAsync(string failure, Func<CollectionSubscription, Task> operation)
        => SelectedSubscription is { } subscription
            ? RunOperationAsync(failure, () => operation(subscription))
            : Task.CompletedTask;

    [RelayCommand]
    private Task IgnoreSelected() => RunSelectedAsync("忽略合集更新失败", async subscription =>
    {
        var updates = PendingItems.Where(row => row.IsSelected).Select(row =>
            CollectionSubscriptionItemStateUpdate.Transition(
                row.Item.EntryKey, CollectionSubscriptionItemState.Ignored, row.Item.TaskId)).ToArray();
        if (updates.Length == 0)
            return;

        var count = await _updateItemStates(subscription.Id, updates);
        await InitializeAsync();
        var skipped = updates.Length == count ? "" : $"，{updates.Length - count} 个条目状态已变化";
        RequestShowNotification?.Invoke($"已忽略 {count} 个更新{skipped}", count > 0);
    });

    [RelayCommand]
    private Task RelinkDirectory() => RunSelectedAsync("更新合集下载目录失败", async subscription =>
    {
        var selected = _selectDirectory(subscription.OutputDirectory);
        if (string.IsNullOrWhiteSpace(selected))
            return;

        var preflight = _preflightService.Check(selected);
        if (!preflight.CanProceed)
        {
            RequestShowNotification?.Invoke(preflight.BlockingMessage, false);
            return;
        }

        var originalDirectory = subscription.OutputDirectory;
        subscription.OutputDirectory = preflight.OutputDirectory;
        NotifySubscriptionStateChanged();
        try
        {
            SelectedSubscription = await _updateSubscription(subscription);
            await InitializeAsync();
            RequestShowNotification?.Invoke("已更新合集下载目录", true);
        }
        catch
        {
            subscription.OutputDirectory = originalDirectory;
            if (SelectedSubscription?.Id == subscription.Id)
                SelectedSubscription.OutputDirectory = originalDirectory;
            NotifySubscriptionStateChanged();
            throw;
        }
    });

    [RelayCommand]
    private Task DeleteSubscription() => RunSelectedAsync("停止跟踪合集失败", async subscription =>
    {
        if (ConfirmFunc?.Invoke($"确定停止跟踪“{subscription.Title}”吗？已下载文件和历史记录会保留。", "停止跟踪合集") != true)
            return;

        await _deleteSubscription(subscription.Id);
        await InitializeAsync();
        RequestShowNotification?.Invoke("已停止跟踪该合集", true);
    });

    private async Task EnqueueAsync(IReadOnlyCollection<CollectionUpdateItemViewModel> items)
    {
        if (SelectedSubscription is null || items.Count == 0)
        {
            RequestShowNotification?.Invoke("请先选择要下载的新视频", false);
            return;
        }

        var subscription = SelectedSubscription;
        if (!Path.IsPathFullyQualified(subscription.OutputDirectory)
            || !Directory.Exists(subscription.OutputDirectory))
        {
            RequestShowNotification?.Invoke(
                "原下载目录已不存在，请先重新选择目录。",
                false);
            return;
        }

        var preflight = _preflightService.Check(subscription.OutputDirectory);
        if (!preflight.CanProceed)
        {
            RequestShowNotification?.Invoke(
                $"原下载目录不可用，请先重新选择目录。{preflight.BlockingMessage}",
                false);
            return;
        }

        var itemCount = subscription.Items.Count(item => item.IsPresent);
        var byKey = _downloadManager.Tasks.Where(task => task.CollectionSubscriptionId == subscription.Id)
            .ToLookup(task => task.CollectionEntryKey, StringComparer.Ordinal);
        var activeUrls = _downloadManager.Tasks.Where(IsActiveDownloadTask)
            .Select(task => task.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queued = 0;
        var alreadyActive = 0;
        var duplicateUrlSkipped = 0;
        var stateConflicts = 0;
        var pending = new List<QueueRequest>();
        foreach (var row in items)
        {
            var item = row.Item;
            if (string.IsNullOrWhiteSpace(item.Url))
                continue;

            var matches = byKey[item.EntryKey];
            var active = FindPreferredMatchingTask(matches, item.TaskId, IsActiveDownloadTask);
            if (active is null && !activeUrls.Add(item.Url))
            {
                // An unrelated active task cannot be linked atomically. Keep this entry pending.
                duplicateUrlSkipped++;
                continue;
            }

            var retry = active is null ? FindPreferredMatchingTask(matches, item.TaskId,
                task => task.Status is DownloadStatus.Failed or DownloadStatus.Cancelled) : null;
            // Existing tasks have their own active identity. Reserve those individually.
            if (active is not null || retry is not null)
                await SubmitAsync();
            pending.Add(new QueueRequest(item, active ?? retry ?? new DownloadTask(), active is not null, retry is not null));
            if (active is not null || retry is not null || pending.Count == ClaimBatchSize)
                await SubmitAsync();
        }
        await SubmitAsync();

        async Task SubmitAsync()
        {
            if (pending.Count == 0)
                return;
            var requests = pending.ToArray();
            pending.Clear();
            var accepted = await ClaimAsync(subscription.Id, requests);
            stateConflicts += requests.Length - accepted.Length;
            for (var index = 0; index < accepted.Length; index++)
            {
                var request = accepted[index];
                var task = request.Task;
                request.Item.TaskId = task.Id;
                if (request.AlreadyActive)
                {
                    // The running task may have finished while the claim was waiting for the store.
                    if (QueueSubscriptions.Outcome(task.Status) is { } outcome)
                    {
                        await _updateItemStates(subscription.Id, [CollectionSubscriptionItemStateUpdate.Transition(
                            request.Item.EntryKey, outcome, task.Id)]);
                    }
                    alreadyActive++;
                    continue;
                }
                try
                {
                    var info = ApplyCurrentTaskSettings(task, subscription, request.Item, preflight.OutputDirectory, itemCount);
                    if (request.Retry)
                        await _downloadManager.RestartAsync(task, retry: true);
                    else
                        await _downloadManager.EnqueueAsync(task, info);
                    queued++;
                }
                catch
                {
                    // The queue owns earlier requests. Release only this request and those not yet started.
                    var rollback = accepted.Skip(index).Select((remaining, offset) =>
                        remaining.Rollback(failed: offset == 0)).ToArray();
                    await _updateItemStates(subscription.Id, rollback);
                    request.Item.TaskId = rollback[0].TaskId!;
                    throw;
                }
            }
        }

        await InitializeAsync();
        var skippedParts = new List<string>();
        if (duplicateUrlSkipped > 0)
            skippedParts.Add($"已跳过 {duplicateUrlSkipped} 个正在下载的同链接任务");
        if (stateConflicts > 0)
            skippedParts.Add($"{stateConflicts} 个条目状态已变化");
        var skippedSuffix = skippedParts.Count > 0
            ? $"，{string.Join("，", skippedParts)}"
            : "";
        RequestShowNotification?.Invoke(
            queued > 0
                ? $"已加入 {queued} 个合集更新任务{skippedSuffix}"
                : alreadyActive > 0
                    ? $"所选视频已在下载队列中{skippedSuffix}"
                    : skippedParts.Count > 0
                        ? string.Join("，", skippedParts)
                        : "没有可加入的更新任务",
            queued > 0 || alreadyActive > 0);
    }

    private sealed record QueueRequest(CollectionSubscriptionItem Item, DownloadTask Task, bool AlreadyActive, bool Retry)
    {
        private readonly string _previousTask = Item.TaskId;
        private readonly CollectionSubscriptionItemState _previousState = Item.State;

        public CollectionSubscriptionItemStateUpdate Claim() => CollectionSubscriptionItemStateUpdate.Transition(
            Item.EntryKey, CollectionSubscriptionItemState.Queued, _previousTask, Task.Id);

        public CollectionSubscriptionItemStateUpdate Rollback(bool failed) => CollectionSubscriptionItemStateUpdate.Transition(
            Item.EntryKey, failed ? CollectionSubscriptionItemState.Failed : _previousState, Task.Id,
            failed ? (Retry ? Task.Id : "") : _previousTask);
    }

    private async Task<QueueRequest[]> ClaimAsync(long subscriptionId, QueueRequest[] requests)
    {
        var affected = await _updateItemStates(subscriptionId, requests.Select(item => item.Claim()).ToArray());
        if (affected == requests.Length)
            return requests;
        if (affected == 0)
            return [];

        // A partial compare-and-swap only reports a count. All requests in a multi-item
        // batch have fresh task IDs, so a readback identifies exactly the successful claims.
        try
        {
            var subscription = (await _loadSubscriptions()).FirstOrDefault(s => s.Id == subscriptionId);
            var claimed = subscription?.Items.Where(item => item.State == CollectionSubscriptionItemState.Queued)
                .Select(item => (item.EntryKey, item.TaskId)).ToHashSet();
            return [.. requests.Where(request => claimed?.Contains((request.Item.EntryKey, request.Task.Id)) == true)];
        }
        catch
        {
            await _updateItemStates(subscriptionId, requests.Select(item => item.Rollback(false)).ToArray());
            throw;
        }
    }

    private static DownloadTask? FindPreferredMatchingTask(
        IEnumerable<DownloadTask> tasks,
        string preferredTaskId,
        Func<DownloadTask, bool> predicate)
        => tasks.FirstOrDefault(task =>
               string.Equals(task.Id, preferredTaskId, StringComparison.Ordinal)
               && predicate(task))
           ?? tasks.LastOrDefault(predicate);

    private static bool IsActiveDownloadTask(DownloadTask task)
        => task.Status is DownloadStatus.Waiting
            or DownloadStatus.Resolving
            or DownloadStatus.Downloading
            or DownloadStatus.Merging
            or DownloadStatus.Paused
            or DownloadStatus.Scheduled;

    private static VideoInfo? ApplyCurrentTaskSettings(DownloadTask task, CollectionSubscription subscription,
        CollectionSubscriptionItem item, string outputDirectory, int itemCount)
    {
        var itemIndex = item.LocalSequence > 0 ? item.LocalSequence : item.Position;
        var resolvedTitle = item.Title.Trim();
        task.Url = item.Url;
        task.Title = string.IsNullOrWhiteSpace(resolvedTitle)
            ? ""
            : CollectionNamingService.BuildItemTitle(
                resolvedTitle,
                subscription.Title,
                itemIndex,
                itemCount);
        task.Platform = subscription.Platform;
        task.Format = subscription.Format;
        task.Quality = subscription.Quality;
        task.Subtitle = subscription.Subtitle;
        task.OutputDirectory = outputDirectory;
        task.BatchId = subscription.BatchId;
        task.BatchName = subscription.BatchName;
        task.BatchDirectory = outputDirectory;
        task.CollectionTitle = subscription.Title;
        task.CollectionItemIndex = itemIndex;
        task.CollectionItemCount = itemCount;
        task.CollectionSubscriptionId = subscription.Id;
        task.CollectionEntryKey = item.EntryKey;
        task.ScheduledStartTimeUtc = null;
        return resolvedTitle.Length == 0 ? null
            : new VideoInfo { Url = item.Url, Title = task.Title, Platform = subscription.Platform };
    }

    private async Task RunOperationAsync(string failureMessage, Func<Task> operation)
    {
        if (!await _operationGate.WaitAsync(0))
            return;

        IsOperating = true;
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            RequestShowNotification?.Invoke($"{failureMessage}：{ex.Message}", false);
        }
        finally
        {
            IsOperating = false;
            _operationGate.Release();
        }
    }

    private void RefreshSelectionState()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelectedItems));
        OnPropertyChanged(nameof(PendingSummary));
        DownloadSelectedCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsOperatingChanged(bool value)
        => OnPropertyChanged(nameof(IsBusy));

    private void NotifySubscriptionStateChanged()
    {
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(HasSubscriptions));
        OnPropertyChanged(nameof(HasPendingItems));
        OnPropertyChanged(nameof(PendingSummary));
        OnPropertyChanged(nameof(SavedDirectory));
        OnPropertyChanged(nameof(IsSavedDirectoryAvailable));
        PendingCountChanged?.Invoke(PendingCount);
    }

    private static string? SelectDirectory(string currentDirectory)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "重新选择合集下载目录",
            InitialDirectory = Directory.Exists(currentDirectory) ? currentDirectory : ""
        };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public void Dispose()
    {
        _disposed = true;
        _downloadManager.TaskFinished -= OnDownloadTaskFinished;
        foreach (var row in PendingItems)
            row.PropertyChanged -= OnPendingItemPropertyChanged;
        _finished.Clear();
    }
}
