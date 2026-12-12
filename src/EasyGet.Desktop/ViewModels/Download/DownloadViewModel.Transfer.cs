using System.ComponentModel;
using System.Diagnostics;

namespace EasyGet.ViewModels;

public partial class DownloadViewModel
{
    private string? ValidateStart()
    {
        if (IsLoadingCollectionFolders)
            return "正在读取已有合集，请稍后再开始下载。";
        if (IsDownloading || IsPreparingDownload)
            return "当前任务正在准备或进行中。如需同时建立多个下载任务，请使用左侧“批量下载”功能。";
        if (string.IsNullOrWhiteSpace(Url))
            return "请输入视频链接";
        if (_inputUrls.Length != 1)
            return "未能从输入中识别出有效链接";
        return PreviewInfo == null ? "请先解析链接，再开始下载。" : null;
    }

    [RelayCommand]
    private async Task StartDownload()
    {
        UrlError = ValidateStart();
        if (UrlError != null || PreviewInfo is not { } preview)
            return;

        DateTimeOffset? scheduledStartUtc = null;
        if (IsScheduledDownloadEnabled)
        {
            if (!TryParseScheduledStart(
                    ScheduledStartText,
                    DateTimeOffset.Now,
                    out var scheduledStart,
                    out var scheduleError))
            {
                ScheduleValidationMessage = scheduleError;
                return;
            }

            scheduledStartUtc = scheduledStart.ToUniversalTime();
        }

        // Snapshot UI choices before any asynchronous validation or duplicate prompt.
        var task = new DownloadTask
        {
            Url = _inputUrls[0],
            Title = string.IsNullOrWhiteSpace(CustomFileName) ? preview.Title : CustomFileName,
            Format = DownloadOptionValues.ParseFormat(SelectedFormat),
            Quality = DownloadOptionValues.ParseQuality(SelectedQuality),
            Subtitle = DownloadOptionValues.ParseSubtitle(SelectedSubtitle),
            SourceFormatSelector = SelectedSourceFormat?.Selector ?? "",
            OutputDirectory = DownloadDirectory,
            ScheduledStartTimeUtc = scheduledStartUtc
        };
        var expected = SelectedSourceFormat is { ExpectedBytes: > 0 } selected ? selected.ExpectedBytes : preview.FileSize;
        var collection = SelectedCollectionFolder;
        await RunPendingAsync(token => PrepareAndEnqueueDownloadAsync(task, preview, expected, collection, token),
            preparing: true);
    }

    private async Task PrepareAndEnqueueDownloadAsync(DownloadTask task, VideoInfo preview, long expectedBytes,
        ExistingCollectionFolder? existingCollection, CancellationToken cancellationToken)
    {
        if (_historyService is not null && _duplicateDetector is not null)
        {
            var duplicate = await _duplicateDetector.DetectAsync(
                task.Url,
                _historyService,
                cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (duplicate.IsDuplicate)
            {
                var locationHint = string.IsNullOrWhiteSpace(duplicate.ExistingPath)
                    ? "下载历史中已有相同链接。"
                    : $"本地已有文件：{duplicate.ExistingPath}";
                if (ConfirmFunc?.Invoke($"{locationHint}\n是否仍然重新下载？", "重复下载确认") != true)
                    return;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (existingCollection is not null)
        {
            if (!Directory.Exists(existingCollection.Directory))
            {
                RequestShowNotification?.Invoke(
                    "所选合集文件夹已不存在，请刷新列表或重新选择。",
                    false);
                await LoadExistingCollectionFoldersAsync(forceRefresh: true);
                return;
            }

            try
            {
                var batch = BatchDownloadOrganizer.ReuseExisting(
                    existingCollection.Directory,
                    existingCollection.BatchId,
                    existingCollection.Name,
                    existingCollection.Name);
                task.OutputDirectory = task.BatchDirectory = batch.Directory;
                task.BatchId = batch.Id;
                task.BatchName = batch.Name;
                task.CollectionTitle = batch.CollectionTitle;
            }
            catch (Exception ex) when (ex is ArgumentException
                                       or NotSupportedException
                                       or PathTooLongException
                                       or DirectoryNotFoundException)
            {
                RequestShowNotification?.Invoke($"无法使用所选合集：{ex.Message}", false);
                await LoadExistingCollectionFoldersAsync(forceRefresh: true);
                return;
            }
        }

        // Directory creation, write checks and free-space probes may be slow.
        var preflight = await Task.Run(() => _preflightService.Check(task.OutputDirectory, expectedBytes), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!preflight.CanProceed)
        {
            UrlError = preflight.BlockingMessage;
            return;
        }

        task.OutputDirectory = preflight.OutputDirectory;
        foreach (var issue in preflight.Issues)
            if (issue.Severity == DownloadPreflightSeverity.Warning)
                AppendLogLine($"[{DateTime.Now:HH:mm:ss}] 提示: {SensitiveText.Redact(issue.Message)}");

        cancellationToken.ThrowIfCancellationRequested();
        IsDownloading = task.ScheduledStartTimeUtc is null;
        PageState = IsDownloading ? DownloadPageState.Downloading : DownloadPageState.Scheduled;
        CurrentTask = task;
        try
        {
            await _downloadManager.EnqueueAsync(task, preview);
        }
        catch (Exception)
        {
            if (CurrentTask == task && !cancellationToken.IsCancellationRequested)
            {
                DetachCurrentTask();
                PageState = DownloadPageState.Ready;
                UrlError = "启动下载任务失败，请重试。";
            }
        }
    }

    private void OnCurrentTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != CurrentTask)
            return;
        if (e.PropertyName is nameof(DownloadTask.DownloadedSize) or nameof(DownloadTask.FileSize))
        {
            _transferRefresh.Request();
            return;
        }
        if (e.PropertyName is not (nameof(DownloadTask.Status) or nameof(DownloadTask.OutputFilePath)
            or nameof(DownloadTask.ErrorMessage)))
            return;

        UiDispatcher.Post(() =>
        {
            if (sender is not DownloadTask task || CurrentTask != task)
                return;
            switch (e.PropertyName)
            {
                case nameof(DownloadTask.Status):
                    var status = task.Status;
                    IsDownloading = status is DownloadStatus.Waiting or DownloadStatus.Resolving
                        or DownloadStatus.Downloading or DownloadStatus.Merging;
                    PageState = status switch
                    {
                        DownloadStatus.Scheduled => DownloadPageState.Scheduled,
                        DownloadStatus.Completed => DownloadPageState.Completed,
                        DownloadStatus.Failed => DownloadPageState.Failed,
                        DownloadStatus.Cancelled => DownloadPageState.Idle,
                        _ => DownloadPageState.Downloading
                    };
                    OnPropertyChanged(nameof(CanTogglePause));
                    OnPropertyChanged(nameof(PauseButtonText));
                    break;
                case nameof(DownloadTask.OutputFilePath):
                    OnPropertyChanged(nameof(CurrentOutputLocationText));
                    break;
                case nameof(DownloadTask.ErrorMessage):
                    OnPropertyChanged(nameof(CurrentErrorMessage));
                    break;
            }
        });
    }

    [RelayCommand]
    private Task TogglePause() => RunTaskCommandAsync(task =>
    {
        if (task.Status == DownloadStatus.Downloading)
            _downloadManager.Pause(task.Id);
        else if (task.Status == DownloadStatus.Paused)
            return _downloadManager.ResumeAsync(task.Id);
        return Task.CompletedTask;
    }, "暂停或恢复下载失败，请在队列中重试。");

    [RelayCommand]
    private Task CancelDownload()
        => RunTaskCommandAsync(task => _downloadManager.CancelAsync(task.Id), "取消下载失败，请在队列中重试。");

    [RelayCommand]
    private Task RetryCurrentDownload()
        => RunTaskCommandAsync(task => _downloadManager.RetryAsync(task.Id), "重试失败，请检查队列状态。");

    // The manager owns status changes. A removed or already completed task can
    // reject a command, so never switch the page to a fictitious running state.
    private async Task RunTaskCommandAsync(Func<DownloadTask, Task> run, string failure)
    {
        if (CurrentTask is not { } task)
            return;
        try
        {
            await run(task);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Download command failed: {ex.GetType().Name}");
            if (CurrentTask == task)
                RequestShowNotification?.Invoke(failure, false);
        }
    }

    [RelayCommand]
    private Task OpenCurrentFolder() => LaunchOutputAsync(play: false);

    [RelayCommand]
    private Task PlayCurrentFile() => LaunchOutputAsync(play: true);

    private async Task LaunchOutputAsync(bool play)
    {
        if (CurrentTask is not { } task)
            return;
        var path = task.OutputFilePath;
        var directory = task.OutputDirectory;
        try
        {
            await Task.Run(() =>
            {
                if (play)
                {
                    var target = MediaPreviewFileResolver.Resolve(path);
                    if (!File.Exists(target))
                        throw new FileNotFoundException();
                    _startProcess(new ProcessStartInfo(target)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(target) ?? ""
                    });
                }
                else if (File.Exists(path) || Directory.Exists(path))
                    _startProcess(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                else if (Directory.Exists(directory))
                    _startProcess(new ProcessStartInfo(directory) { UseShellExecute = true });
                else
                    throw new DirectoryNotFoundException();
            });
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException
                                   or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            RequestShowNotification?.Invoke(play ? "无法打开文件，请检查文件和默认播放器。" : "无法打开下载目录，请检查保存位置。", false);
        }
    }

    private static void StartProcess(ProcessStartInfo startInfo) => Process.Start(startInfo);

    private void DetachCurrentTask()
    {
        CurrentTask = null;
        IsDownloading = false;
    }
}
