using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;

namespace EasyGet.ViewModels;

public partial class BatchDownloadViewModel
{
    private readonly Action<ProcessStartInfo> _startProcess;

    internal event Action<DownloadQueueSummary>? SummaryChanged;

    private readonly object _queueStateLock = new();
    private readonly CoalescedUiRefresh _queueRefresh;
    private int _refreshQueueMembership;
    internal DownloadQueueSummary QueueSummary { get; private set; } = new();
    private int _bulkDepth;

    [ObservableProperty] private string _selectedQueueFilter = "全部";

    public ObservableCollection<DownloadTask> QueueTasks => _downloadManager.Tasks;
    public SnapshotCollection<DownloadTask> VisibleQueueTasks { get; } = [];

    public int ActiveDownloadCount => QueueSummary.Downloading;
    public int WaitingTaskCount => QueueSummary.Waiting;
    public int TotalTaskCount => QueueSummary.Total;
    public int CompletedTaskCount => QueueSummary.Completed;
    public int FailedTaskCount => QueueSummary.Failed;
    public int CancelledTaskCount => QueueSummary.Cancelled;
    public int PausedTaskCount => QueueSummary.Paused;
    public int ScheduledTaskCount => QueueSummary.Scheduled;
    public int RunningTaskCount => QueueSummary.Running;
    public int RemainingTaskCount => QueueSummary.Remaining;
    public int FinishedTaskCount => QueueSummary.Finished;
    public bool HasQueueTasks => TotalTaskCount > 0;
    public bool HasVisibleQueueTasks => VisibleQueueTasks.Count > 0;
    public bool CanPauseAll => ActiveDownloadCount > 0;
    public bool CanResumeAll => PausedTaskCount > 0;
    public bool CanStopAll => QueueSummary.CanStop;
    public bool CanClearFinished => FinishedTaskCount > 0;
    public bool CanRetryFailed => FailedTaskCount > 0;

    public double OverallProgress => QueueSummary.OverallProgress;
    public double AggregateSpeed => QueueSummary.AggregateSpeed;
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

    private void RequestQueueRefresh(bool refreshMembership)
    {
        if (Volatile.Read(ref _bulkDepth) != 0)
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
            QueueSummary = DownloadQueueSummary.Capture(QueueTasks);
            SummaryChanged?.Invoke(QueueSummary);
            OnPropertyChanged(nameof(OverallProgress));
            OnPropertyChanged(nameof(OverallProgressText));
            OnPropertyChanged(nameof(AggregateSpeed));
            OnPropertyChanged(nameof(AggregateSpeedText));
        }
    }

    private void RebuildVisibleQueue()
    {
        IReadOnlyList<DownloadTask> visible = SelectedQueueFilter == "全部" ? QueueTasks
            : QueueTasks.Where(task => SelectedQueueFilter switch
            {
                "进行中" => task.Status is DownloadStatus.Resolving or DownloadStatus.Downloading or DownloadStatus.Merging,
                "等待" => task.Status == DownloadStatus.Waiting,
                "计划" => task.Status == DownloadStatus.Scheduled,
                "已暂停" => task.Status == DownloadStatus.Paused,
                "失败" => task.Status == DownloadStatus.Failed,
                "已完成" => task.Status == DownloadStatus.Completed,
                _ => true
            }).ToList();
        if (!VisibleQueueTasks.SequenceEqual(visible))
            VisibleQueueTasks.ReplaceWith(visible);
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
    private void PauseTask(string taskId) => _downloadManager.Pause(taskId);

    [RelayCommand]
    private Task ResumeTask(string taskId) => _downloadManager.ResumeAsync(taskId);

    [RelayCommand]
    private Task CancelTask(string taskId)
    {
        var task = QueueTasks.FirstOrDefault(t => t.Id == taskId);
        if (task?.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled)
            QueueTasks.Remove(task);
        else if (task != null)
            return _downloadManager.CancelAsync(taskId);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task RetryTask(string taskId) => _downloadManager.RetryAsync(taskId);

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
        var path = task.OutputFilePath;
        if (File.Exists(path))
            return new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true };
        var directory = Directory.Exists(path) ? path : task.OutputDirectory;
        return Directory.Exists(directory) ? new ProcessStartInfo(directory) { UseShellExecute = true } : null;
    }

    // Queue commands can overlap while a previous attempt is unwinding.
    private async Task RunBulkAsync(Func<Task> operation)
    {
        Interlocked.Increment(ref _bulkDepth);
        try { await operation(); }
        finally { EndBulk(); }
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

        await RunBulkAsync(() => _downloadManager.CancelAllAsync());
        IsDownloading = false;
        RequestShowNotification?.Invoke("已发送停止请求，已完成任务仍保留在队列中", true);
    }

    [RelayCommand(CanExecute = nameof(CanPauseAll))]
    private void PauseAll()
    {
        Interlocked.Increment(ref _bulkDepth);
        try
        {
            foreach (var task in MatchingTasks(DownloadStatus.Downloading))
                _downloadManager.PauseTask(task);
        }
        finally { EndBulk(); }
    }

    [RelayCommand(CanExecute = nameof(CanResumeAll))]
    private Task ResumeAll() => RunBulkAsync(async () =>
    {
        foreach (var task in MatchingTasks(DownloadStatus.Paused))
            await _downloadManager.RestartAsync(task, retry: false);
    });

    private DownloadTask[] MatchingTasks(DownloadStatus status)
        => [.. QueueTasks.Where(task => task.Status == status)];

    private void EndBulk()
    {
        if (Interlocked.Decrement(ref _bulkDepth) == 0)
            RefreshQueueState();
    }

    [RelayCommand(CanExecute = nameof(CanClearFinished))]
    private void ClearFinished()
    {
        var removed = _downloadManager.ClearFinishedTasks();
        RequestShowNotification?.Invoke($"已从队列清理 {removed} 个已结束任务，下载历史和本地文件不受影响", true);
    }

    [RelayCommand(CanExecute = nameof(CanRetryFailed))]
    private Task RetryFailed() => RunBulkAsync(async () =>
    {
        var failed = MatchingTasks(DownloadStatus.Failed);
        foreach (var task in failed)
            await _downloadManager.RestartAsync(task, retry: true);
        SelectedQueueFilter = "进行中";
        RequestShowNotification?.Invoke($"已重新加入 {failed.Length} 个失败任务", true);
    });

    private static void StartProcess(ProcessStartInfo startInfo) => Process.Start(startInfo);
}
