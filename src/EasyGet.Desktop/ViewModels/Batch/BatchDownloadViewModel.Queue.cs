using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class BatchDownloadViewModel
{
    private readonly Action<ProcessStartInfo> _startProcess;

    private readonly HashSet<DownloadTask> _trackedQueueTasks = [];

    private readonly object _queueStateLock = new();
    private readonly CoalescedUiRefresh _queueRefresh;
    private int _refreshQueueMembership;
    private DownloadQueueSummary _queueSummary = new();
    private volatile bool _suppressQueueRefresh;

    [ObservableProperty] private string _selectedQueueFilter = "全部";

    public ObservableCollection<DownloadTask> QueueTasks => _downloadManager.Tasks;
    public ObservableCollection<DownloadTask> VisibleQueueTasks { get; } = [];

    public int ActiveDownloadCount => _queueSummary.Downloading;
    public int WaitingTaskCount => _queueSummary.Waiting;
    public int TotalTaskCount => _queueSummary.Total;
    public int CompletedTaskCount => _queueSummary.Completed;
    public int FailedTaskCount => _queueSummary.Failed;
    public int CancelledTaskCount => _queueSummary.Cancelled;
    public int PausedTaskCount => _queueSummary.Paused;
    public int ScheduledTaskCount => _queueSummary.Scheduled;
    public int RunningTaskCount => _queueSummary.Running;
    public int RemainingTaskCount => _queueSummary.Remaining;
    public int FinishedTaskCount => _queueSummary.Finished;
    public bool HasQueueTasks => TotalTaskCount > 0;
    public bool HasVisibleQueueTasks => VisibleQueueTasks.Count > 0;
    public bool CanPauseAll => ActiveDownloadCount > 0;
    public bool CanResumeAll => PausedTaskCount > 0;
    public bool CanStopAll => _queueSummary.CanStop;
    public bool CanClearFinished => FinishedTaskCount > 0;
    public bool CanRetryFailed => FailedTaskCount > 0;

    public double OverallProgress => _queueSummary.OverallProgress;
    public double AggregateSpeed => _queueSummary.AggregateSpeed;
    public string AggregateSpeedText => $"{ByteSizeFormatter.FormatClampZero((long)AggregateSpeed)}/s";
    public string OverallProgressText => $"{OverallProgress:F0}%";
    public string QueueSummaryText => TotalTaskCount == 0
        ? "暂无任务"
        : $"已完成 {CompletedTaskCount}/{TotalTaskCount} · 进行中 {RunningTaskCount} · 计划 {ScheduledTaskCount} · 剩余 {RemainingTaskCount} · 失败 {FailedTaskCount}";
    public string EmptyQueueFilterText => SelectedQueueFilter switch
    {
        "进行中" => "当前没有正在处理的任务",
        "等待" => "当前没有等待中的任务",
        "已暂停" => "当前没有暂停的任务",
        "计划" => "当前没有计划任务",
        "失败" => "当前没有失败任务",
        "已完成" => "当前没有已完成任务",
        "全部" => "暂无下载任务",
        _ => "当前筛选下没有任务"
    };

    public string[] QueueFilterOptions { get; } = ["全部", "进行中", "等待", "计划", "已暂停", "失败", "已完成"];

    private void OnQueueTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RequestQueueRefresh(refreshMembership: true);

    private void RequestQueueRefresh(bool refreshMembership)
    {
        if (_suppressQueueRefresh)
            return;

        if (refreshMembership)
            Interlocked.Exchange(ref _refreshQueueMembership, 1);
        _queueRefresh.Request();
    }

    // A progress/speed burst only needs one scan. Membership changes include status
    // transitions, which can move an existing task into or out of the selected filter.
    private void FlushQueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueueMembership, 0) != 0)
        {
            SynchronizeQueueSubscriptions();
            RefreshQueueState();
        }
        else
            RefreshQueueMetrics();
    }

    private void OnQueueTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadTask.Status))
            RequestQueueRefresh(refreshMembership: true);
        else if (e.PropertyName is nameof(DownloadTask.Progress) or nameof(DownloadTask.Speed))
            RequestQueueRefresh(refreshMembership: false);
    }

    private void SynchronizeQueueSubscriptions()
    {
        var current = QueueTasks.ToHashSet();
        foreach (var tracked in _trackedQueueTasks.Where(task => !current.Contains(task)).ToList())
        {
            tracked.PropertyChanged -= OnQueueTaskPropertyChanged;
            _trackedQueueTasks.Remove(tracked);
        }

        foreach (var task in QueueTasks.Where(task => _trackedQueueTasks.Add(task)))
            task.PropertyChanged += OnQueueTaskPropertyChanged;
    }

    private void RefreshQueueState()
    {
        lock (_queueStateLock)
        {
            RebuildVisibleQueue();
            RefreshQueueMetrics();
            foreach (var propertyName in new[]
                     {
                         nameof(ActiveDownloadCount), nameof(WaitingTaskCount), nameof(TotalTaskCount), nameof(CompletedTaskCount),
                         nameof(FailedTaskCount), nameof(CancelledTaskCount), nameof(PausedTaskCount), nameof(ScheduledTaskCount),
                         nameof(RunningTaskCount), nameof(RemainingTaskCount), nameof(FinishedTaskCount),
                         nameof(HasQueueTasks), nameof(HasVisibleQueueTasks),
                         nameof(QueueSummaryText), nameof(EmptyQueueFilterText)
                     })
            {
                OnPropertyChanged(propertyName);
            }

            PauseAllCommand.NotifyCanExecuteChanged();
            ResumeAllCommand.NotifyCanExecuteChanged();
            CancelAllCommand.NotifyCanExecuteChanged();
            ClearFinishedCommand.NotifyCanExecuteChanged();
            RetryFailedCommand.NotifyCanExecuteChanged();
        }
    }

    private void RefreshQueueMetrics()
    {
        lock (_queueStateLock)
        {
            _queueSummary = DownloadQueueSummary.Capture(QueueTasks);
            OnPropertyChanged(nameof(OverallProgress));
            OnPropertyChanged(nameof(OverallProgressText));
            OnPropertyChanged(nameof(AggregateSpeed));
            OnPropertyChanged(nameof(AggregateSpeedText));
        }
    }

    private void RebuildVisibleQueue()
    {
        var visible = QueueTasks.Where(task => SelectedQueueFilter switch
        {
            "进行中" => task.Status is DownloadStatus.Resolving or DownloadStatus.Downloading or DownloadStatus.Merging,
            "等待" => task.Status == DownloadStatus.Waiting,
            "计划" => task.Status == DownloadStatus.Scheduled,
            "已暂停" => task.Status == DownloadStatus.Paused,
            "失败" => task.Status == DownloadStatus.Failed,
            "已完成" => task.Status == DownloadStatus.Completed,
            "全部" => true,
            _ => true
        }).ToList();

        if (VisibleQueueTasks.SequenceEqual(visible))
            return;
        VisibleQueueTasks.Clear();
        foreach (var task in visible)
            VisibleQueueTasks.Add(task);
    }

    private void CompleteBulkQueueUpdate()
    {
        _suppressQueueRefresh = false;
        SynchronizeQueueSubscriptions();
        RefreshQueueState();
    }

    partial void OnSelectedQueueFilterChanged(string value)
        => RefreshQueueState();

    [RelayCommand]
    private void SetQueueFilter(string? filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
            SelectedQueueFilter = filter;
    }

    [RelayCommand]
    private void PauseTask(string taskId)
    {
        _downloadManager.Pause(taskId);
    }

    [RelayCommand]
    private async Task ResumeTask(string taskId)
    {
        await _downloadManager.ResumeAsync(taskId);
    }

    [RelayCommand]
    private async Task CancelTask(string taskId)
    {
        var task = _downloadManager.Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task != null)
        {
            if (task.Status is DownloadStatus.Downloading
                or DownloadStatus.Waiting
                or DownloadStatus.Resolving
                or DownloadStatus.Merging
                or DownloadStatus.Paused
                or DownloadStatus.Scheduled)
            {
                await _downloadManager.CancelAsync(taskId);
            }
            else
            {
                // 如果任务已经结束（完成、失败或取消），点击 X 时将其从列表中移除
                _downloadManager.Tasks.Remove(task);
            }
        }
    }

    [RelayCommand]
    private async Task RetryTask(string taskId)
    {
        await _downloadManager.RetryAsync(taskId);
    }

    [RelayCommand]
    private async Task OpenTaskFolder(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;

        var task = _downloadManager.Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null)
            return;

        await Task.Run(() =>
        {
            try
            {
                var startInfo = CreateOpenTaskFolderStartInfo(task);
                if (startInfo is not null)
                    _startProcess(startInfo);
            }
            catch
            {
            }
        });
    }

    internal static ProcessStartInfo? CreateOpenTaskFolderStartInfo(DownloadTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.OutputFilePath))
        {
            if (File.Exists(task.OutputFilePath))
            {
                return new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{task.OutputFilePath}\"",
                    UseShellExecute = true
                };
            }

            if (Directory.Exists(task.OutputFilePath))
            {
                return new ProcessStartInfo
                {
                    FileName = task.OutputFilePath,
                    UseShellExecute = true
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(task.OutputDirectory) && Directory.Exists(task.OutputDirectory))
        {
            return new ProcessStartInfo
            {
                FileName = task.OutputDirectory,
                UseShellExecute = true
            };
        }

        return null;
    }

    [RelayCommand(CanExecute = nameof(CanStopAll))]
    private async Task CancelAll()
    {
        var unfinishedCount = RemainingTaskCount;
        if (unfinishedCount == 0)
            return;

        if (ConfirmFunc != null
            && !ConfirmFunc($"确定停止 {unfinishedCount} 个未完成任务吗？已完成记录会保留在队列中。", "确认停止未完成任务"))
        {
            return;
        }

        _suppressQueueRefresh = true;
        try
        {
            await _downloadManager.CancelAllAsync();
        }
        finally
        {
            CompleteBulkQueueUpdate();
        }
        IsDownloading = false;
        RequestShowNotification?.Invoke("已发送停止请求，已完成任务仍保留在队列中", true);
    }

    [RelayCommand(CanExecute = nameof(CanPauseAll))]
    private void PauseAll()
    {
        _suppressQueueRefresh = true;
        try
        {
            foreach (var task in _downloadManager.Tasks.ToList())
            {
                if (task.Status == DownloadStatus.Downloading)
                    _downloadManager.Pause(task.Id);
            }
        }
        finally
        {
            CompleteBulkQueueUpdate();
        }
    }

    [RelayCommand(CanExecute = nameof(CanResumeAll))]
    private async Task ResumeAll()
    {
        _suppressQueueRefresh = true;
        try
        {
            foreach (var task in _downloadManager.Tasks
                         .Where(task => task.Status == DownloadStatus.Paused)
                         .ToList())
            {
                await _downloadManager.ResumeAsync(task.Id);
            }
        }
        finally
        {
            CompleteBulkQueueUpdate();
        }
    }

    [RelayCommand(CanExecute = nameof(CanClearFinished))]
    private void ClearFinished()
    {
        var finished = _downloadManager.Tasks
            .Where(task => task.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
            .ToList();
        _suppressQueueRefresh = true;
        try
        {
            foreach (var task in finished)
                _downloadManager.Tasks.Remove(task);
        }
        finally
        {
            CompleteBulkQueueUpdate();
        }

        RequestShowNotification?.Invoke($"已从队列清理 {finished.Count} 个已结束任务，下载历史和本地文件不受影响", true);
    }

    [RelayCommand(CanExecute = nameof(CanRetryFailed))]
    private async Task RetryFailed()
    {
        var failed = _downloadManager.Tasks
            .Where(task => task.Status == DownloadStatus.Failed)
            .ToList();
        _suppressQueueRefresh = true;
        try
        {
            foreach (var task in failed)
                await _downloadManager.RetryAsync(task.Id);
        }
        finally
        {
            CompleteBulkQueueUpdate();
        }

        SelectedQueueFilter = "进行中";
        RequestShowNotification?.Invoke($"已重新加入 {failed.Count} 个失败任务", true);
    }

    private static void StartProcess(ProcessStartInfo startInfo)
    {
        Process.Start(startInfo);
    }
}
