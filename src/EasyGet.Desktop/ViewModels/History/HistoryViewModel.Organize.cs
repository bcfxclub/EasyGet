using System.IO;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class HistoryViewModel
{
    private void OnHistoryItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadHistory.IsSelected))
        {
            if (!_suppressSelectionRefresh)
                RefreshSelectionState();
        }
    }

    private void UnsubscribeHistoryItems()
    {
        foreach (var item in HistoryItems)
            item.PropertyChanged -= OnHistoryItemPropertyChanged;
    }

    private IReadOnlyList<DownloadHistory> GetSelectedItems()
        => HistoryItems.Where(item => item.IsSelected).ToList();

    private void RefreshSelectionState()
    {
        SelectedCount = HistoryItems.Count(item => item.IsSelected);
        foreach (var group in BatchFolderCards.Concat(HistoryGroups).Distinct())
            group.NotifySelectionStateChanged();
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectionSummaryText));
        NotifyVisibleSelectionState();
        MoveSelectedToFolderCommand.NotifyCanExecuteChanged();
        RemoveSelectedFromFolderCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }

    private void NotifyVisibleSelectionState()
    {
        OnPropertyChanged(nameof(AreAllVisibleItemsSelected));
        OnPropertyChanged(nameof(SelectAllVisibleActionText));
        OnPropertyChanged(nameof(SelectAllVisibleActionGlyph));
        OnPropertyChanged(nameof(SelectAllVisibleActionDescription));
    }

    [RelayCommand]
    private async Task SetMediaFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            filter = "全部";

        SelectedMediaFilter = filter;
        ClearSelection();
        await LoadHistory();
    }

    [RelayCommand]
    private void ShowAllFolders()
        => SelectedFolderId = null;

    [RelayCommand]
    private void ShowUnfiled()
        => SelectedFolderId = 0;

    [RelayCommand]
    private void SelectFolder(HistoryFolder? folder)
    {
        if (folder is not null)
            SelectedFolderId = SelectedFolderId == folder.Id ? null : folder.Id;
    }

    [RelayCommand]
    private void SelectBatchFolder(DownloadHistoryGroup? group)
    {
        if (group is null || !group.IsBatch)
            return;

        SelectedBatchKey = string.Equals(SelectedBatchKey, group.Key, StringComparison.Ordinal)
            ? null
            : group.Key;
    }

    [RelayCommand]
    private void ReturnToHistoryRoot()
    {
        if (SelectedBatchKey is not null)
            SelectedBatchKey = null;
        if (SelectedFolderId is not null)
            SelectedFolderId = null;
    }

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    private async Task CreateFolder()
    {
        try
        {
            var folder = await _historyService.CreateFolderAsync(NewFolderName);
            NewFolderName = "";
            await LoadHistory();
            SelectedFolderId = folder.Id;
            RequestShowNotification?.Invoke($"已创建整理文件夹“{folder.Name}”", true);
        }
        catch (Exception ex)
        {
            RequestShowNotification?.Invoke(
                ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
                    ? "已存在同名整理文件夹"
                    : ex.Message,
                false);
        }
    }

    [RelayCommand]
    private void BeginRenameFolder(HistoryFolder? folder)
    {
        if (folder is null)
            return;

        foreach (var item in HistoryFolders)
            item.IsRenaming = false;
        folder.EditName = folder.Name;
        folder.IsRenaming = true;
    }

    [RelayCommand]
    private void CancelRenameFolder(HistoryFolder? folder)
    {
        if (folder is not null)
            folder.IsRenaming = false;
    }

    [RelayCommand]
    private async Task SaveRenameFolder(HistoryFolder? folder)
    {
        if (folder is null)
            return;

        try
        {
            await _historyService.RenameFolderAsync(folder.Id, folder.EditName);
            folder.Name = folder.EditName.Trim();
            folder.IsRenaming = false;
            foreach (var item in HistoryItems.Where(item => item.FolderId == folder.Id))
                item.OrganizerFolderName = folder.Name;
            OnPropertyChanged(nameof(SelectedFolderTitle));
            RequestShowNotification?.Invoke("整理文件夹已重命名", true);
        }
        catch (Exception ex)
        {
            RequestShowNotification?.Invoke(
                ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
                    ? "已存在同名整理文件夹"
                    : ex.Message,
                false);
        }
    }

    [RelayCommand]
    private async Task DeleteFolder(HistoryFolder? folder)
    {
        if (folder is null)
            return;

        if (ConfirmFunc != null
            && !ConfirmFunc(
                $"确定删除整理文件夹“{folder.Name}”吗？其中 {folder.ItemCount} 条历史会移回“未整理”，不会删除本地文件。",
                "确认删除整理文件夹"))
        {
            return;
        }

        await _historyService.DeleteFolderAsync(folder.Id);
        if (SelectedFolderId == folder.Id)
            SelectedFolderId = null;
        await LoadHistory();
        RequestShowNotification?.Invoke("整理文件夹已删除，本地文件未受影响", true);
    }

    [RelayCommand]
    private void SelectAllVisible()
        => SetVisibleSelection(true);

    [RelayCommand]
    private void ToggleSelectAllVisible()
        => SetVisibleSelection(!AreAllVisibleItemsSelected);

    private void SetVisibleSelection(bool isSelected)
    {
        _suppressSelectionRefresh = true;
        try
        {
            foreach (var item in GetCurrentLocationItems())
                item.IsSelected = isSelected;
        }
        finally
        {
            _suppressSelectionRefresh = false;
            RefreshSelectionState();
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ClearSelection()
    {
        _suppressSelectionRefresh = true;
        try
        {
            foreach (var item in HistoryItems.Where(item => item.IsSelected))
                item.IsSelected = false;
        }
        finally
        {
            _suppressSelectionRefresh = false;
            RefreshSelectionState();
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveSelectedToFolder))]
    private async Task MoveSelectedToFolder()
    {
        if (BulkTargetFolder is null)
            return;

        var historyIds = GetSelectedItems().Select(item => item.Id).ToList();
        if (BulkTargetFolder.IsOrganizer)
        {
            await MoveItemsToFolderAsync(historyIds, BulkTargetFolder.FolderId);
            return;
        }

        await MoveItemsToDirectoryGroupAsync(historyIds, BulkTargetFolder);
    }

    private bool CanMoveSelectedToFolder()
    {
        if (BulkTargetFolder is null)
            return false;

        return HistoryItems.Any(item => item.IsSelected
            && (BulkTargetFolder.IsOrganizer
                ? item.FolderId != BulkTargetFolder.FolderId
                : item.FolderId > 0
                  || !string.Equals(
                      item.BatchId,
                      BulkTargetFolder.BatchId,
                      StringComparison.Ordinal)
                  || !ExistingCollectionFolderStore.PathsEqual(
                      item.BatchDirectory,
                      BulkTargetFolder.Directory)));
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedFromFolder))]
    private async Task RemoveSelectedFromFolder()
        => await MoveItemsToFolderAsync(
            GetSelectedItems().Select(item => item.Id).ToList(),
            0);

    private bool CanRemoveSelectedFromFolder()
        => HistoryItems.Any(item => item.IsSelected && item.FolderId > 0);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteSelected()
    {
        var selected = GetSelectedItems();
        if (selected.Count == 0)
            return;

        if (ConfirmFunc != null
            && !ConfirmFunc(
                $"确定删除选中的 {selected.Count} 条历史记录吗？不会删除已经下载的本地文件。",
                "确认批量删除历史"))
        {
            return;
        }

        await _historyService.DeleteManyAsync(selected.Select(item => item.Id));
        await LoadHistory();
        RequestShowNotification?.Invoke($"已删除 {selected.Count} 条历史记录，本地文件未受影响", true);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteSelectedFilesAndRecords()
    {
        var selected = GetSelectedItems();
        if (selected.Count == 0)
            return;

        if (ConfirmFunc?.Invoke(
                $"将永久删除选中 {selected.Count} 项的本地文件，并删除对应历史记录。此操作不可恢复。是否继续？",
                "删除本地文件和历史") != true)
        {
            return;
        }

        var allowedRoots = new[] { _configService.Config.DefaultDownloadPath }
            .Concat(selected.Select(item => item.BatchDirectory));
        var result = await Task.Run(() => _fileDeletionService.DeleteFiles(selected, allowedRoots));
        await _historyService.DeleteManyAsync(selected.Select(item => item.Id));
        await LoadHistory();

        var message = $"已删除 {result.DeletedFileCount} 个本地文件和 {selected.Count} 条历史记录";
        if (result.SkippedUnsafePathCount > 0 || result.Errors.Count > 0)
            message += $"；{result.SkippedUnsafePathCount + result.Errors.Count} 个文件因路径或权限问题未删除";
        RequestShowNotification?.Invoke(message, result.Errors.Count == 0);
    }

    [RelayCommand]
    private async Task CleanMissingHistoryRecords()
    {
        var allItems = await _historyService.GetAllAsync();
        var missing = allItems.Where(item =>
            {
                var candidates = LocalHistoryFiles.Enumerate(item).ToArray();
                return candidates.Length > 0
                       && candidates.All(path => !File.Exists(path) && !Directory.Exists(path));
            })
            .ToList();
        if (missing.Count == 0)
        {
            RequestShowNotification?.Invoke("没有发现失效的历史记录。", true);
            return;
        }

        if (ConfirmFunc?.Invoke(
                $"发现 {missing.Count} 条记录对应的本地文件已不存在。是否清理这些记录？",
                "清理失效历史") != true)
        {
            return;
        }

        await _historyService.DeleteManyAsync(missing.Select(item => item.Id));
        await LoadHistory();
        RequestShowNotification?.Invoke($"已清理 {missing.Count} 条失效历史记录。", true);
    }

    public IReadOnlyList<long> PrepareHistoryDrag(long itemId)
    {
        var item = HistoryItems.FirstOrDefault(candidate => candidate.Id == itemId);
        if (item is null)
            return [];

        if (!item.IsSelected)
        {
            ClearSelection();
            item.IsSelected = true;
        }

        return GetSelectedItems().Select(candidate => candidate.Id).ToList();
    }

    public async Task MoveItemsToFolderAsync(IReadOnlyCollection<long> historyIds, long folderId)
    {
        if (historyIds.Count == 0 || folderId < 0)
            return;

        await _historyService.MoveToFolderAsync(historyIds, folderId);
        var destinationName = folderId == 0
            ? "历史首页"
            : HistoryFolders.FirstOrDefault(folder => folder.Id == folderId)?.Name ?? "整理文件夹";
        await LoadHistory();
        if (folderId == 0)
        {
            SelectedBatchKey = null;
            SelectedFolderId = null;
        }
        else
        {
            SelectedFolderId = folderId;
        }
        RequestShowNotification?.Invoke(
            $"已将 {historyIds.Count} 项整理到“{destinationName}”（本地文件未移动）",
            true);
    }

    private async Task MoveItemsToDirectoryGroupAsync(
        IReadOnlyCollection<long> historyIds,
        HistoryMoveTarget target)
    {
        if (historyIds.Count == 0
            || target.IsOrganizer
            || string.IsNullOrWhiteSpace(target.Directory))
        {
            return;
        }

        await _historyService.MoveToDirectoryGroupAsync(
            historyIds,
            target.BatchId,
            target.BatchName,
            target.Directory);
        await LoadHistory();
        SelectedFolderId = null;
        SelectedBatchKey = $"batch:{target.BatchId}";
        RequestShowNotification?.Invoke(
            $"已将 {historyIds.Count} 项归类到“{target.Name}”（本地文件未移动）",
            true);
    }

    public Func<string, string, bool>? ConfirmFunc { get; set; } = ConfirmationDialogService.Show;

    /// <summary>
    /// 清空全部历史
    /// </summary>
    [RelayCommand]
    private async Task ClearAll()
    {
        if (ConfirmFunc != null && !ConfirmFunc("确定要清空全部下载历史记录吗？此操作不可恢复。", "确认清空记录"))
        {
            return;
        }

        await _historyLoadSemaphore.WaitAsync();
        try
        {
            _thumbnails.Cancel();
            await _historyService.ClearAllAsync();
            lock (_historyAddedGate)
            {
                _pendingHistoryAdded.Clear();
                _recentlyCompletedHistoryIds.Clear();
                _historyAddedDrainScheduled = false;
            }

            UnsubscribeHistoryItems();
            HistoryItems.Clear();
            ReturnToHistoryRoot();
            HistoryGroups.Clear();
            HistoryCardRows.Clear();
            BatchFolderCards.Clear();
            TotalHistoryCount = 0;
            VisibleHistoryCount = 0;
            UnfiledHistoryCount = 0;
            foreach (var folder in HistoryFolders)
                folder.ItemCount = 0;
            ClearSelection();
            OnPropertyChanged(nameof(HasVisibleHistory));
            OnPropertyChanged(nameof(HasBatchFolders));
            OnPropertyChanged(nameof(HasWorkspaceFolders));
            OnPropertyChanged(nameof(WorkspaceSummaryText));
            OnPropertyChanged(nameof(HasDisplayedHistoryCards));
            OnPropertyChanged(nameof(ShouldShowFolderOnlyHint));
            NotifyLocationState();
        }
        finally
        {
            _historyLoadSemaphore.Release();
        }
    }

    /// <summary>
    /// 清除筛选和搜索词
    /// </summary>
    [RelayCommand]
    private async Task ClearFilterAndSearch()
    {
        SearchKeyword = "";
        SelectedMediaFilter = "全部";
        SelectedBatchKey = null;
        SelectedFolderId = null;
        await LoadHistory();
    }

    /// <summary>
    /// 删除单条记录
    /// </summary>
    [RelayCommand]
    private async Task DeleteItem(long id)
    {
        await _historyService.DeleteAsync(id);
        await LoadHistory();
    }

    [RelayCommand]
    private void ToggleHistoryGroup(DownloadHistoryGroup? group)
    {
        if (group is not null && group.IsBatch)
            group.IsExpanded = !group.IsExpanded;
    }

    [RelayCommand]
    private void SelectHistoryGroup(DownloadHistoryGroup? group)
    {
        if (group is null)
            return;

        var shouldSelect = group.Items.Any(item => !item.IsSelected);
        _suppressSelectionRefresh = true;
        try
        {
            foreach (var item in group.Items)
                item.IsSelected = shouldSelect;
        }
        finally
        {
            _suppressSelectionRefresh = false;
            RefreshSelectionState();
        }
    }

    [RelayCommand]
    private async Task DeleteBatch(DownloadHistoryGroup? group)
    {
        if (group is null || !group.IsBatch)
            return;

        if (ConfirmFunc != null
            && !ConfirmFunc(
                $"确定删除“{group.Name}”的 {group.ItemCount} 条历史记录吗？不会删除已经下载的文件。",
                "确认删除批次记录"))
        {
            return;
        }

        foreach (var item in group.Items)
            await _historyService.DeleteAsync(item.Id);
        await LoadHistory();
    }
}
