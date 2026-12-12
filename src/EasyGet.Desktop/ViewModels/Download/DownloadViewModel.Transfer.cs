using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class DownloadViewModel
{
    /// <summary>
    /// 开始下载
    /// </summary>
    [RelayCommand]
    private async Task StartDownload()
    {
        if (IsLoadingCollectionFolders)
        {
            UrlError = "正在读取已有合集，请稍后再开始下载。";
            return;
        }

        if (IsDownloading || IsPreparingDownload)
        {
            UrlError = "当前任务正在准备或进行中。如需同时建立多个下载任务，请使用左侧“批量下载”功能。";
            return;
        }

        if (string.IsNullOrWhiteSpace(Url))
        {
            UrlError = "请输入视频链接";
            return;
        }

        var cleanUrl = _inputUrls.Length == 1 ? _inputUrls[0] : null;
        if (string.IsNullOrWhiteSpace(cleanUrl))
        {
            UrlError = "未能从输入中识别出有效链接";
            return;
        }

        var previewInfo = PreviewInfo;
        if (previewInfo is null)
        {
            UrlError = "请先解析链接，再开始下载。";
            return;
        }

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

        var preparation = new DownloadPreparationSnapshot(
            _inputRevision,
            cleanUrl,
            previewInfo,
            CustomFileName,
            SelectedFormat,
            SelectedQuality,
            SelectedSourceFormat?.Selector ?? "",
            SelectedSourceFormat?.ExpectedBytes ?? 0,
            SelectedSubtitle,
            DownloadDirectory,
            SelectedCollectionFolder);
        CancelDownloadPreparation();
        var preparationCts = new CancellationTokenSource();
        _downloadPreparationCts = preparationCts;
        IsPreparingDownload = true;
        try
        {
            await PrepareAndEnqueueDownloadAsync(
                preparation,
                scheduledStartUtc,
                preparationCts.Token);
        }
        catch (OperationCanceledException) when (preparationCts.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_downloadPreparationCts, preparationCts))
            {
                _downloadPreparationCts = null;
                IsPreparingDownload = false;
            }

            preparationCts.Dispose();
        }
    }

    private async Task PrepareAndEnqueueDownloadAsync(
        DownloadPreparationSnapshot preparation,
        DateTimeOffset? scheduledStartUtc,
        CancellationToken cancellationToken)
    {
        var existingCollection = preparation.ExistingCollection;
        var requestedDownloadDirectory = preparation.DownloadDirectory;
        DownloadBatchContext? batch = null;
        if (_historyService is not null && _duplicateDetector is not null)
        {
            var duplicate = await _duplicateDetector.DetectAsync(
                preparation.Url,
                _historyService,
                cancellationToken: cancellationToken);
            if (!IsCurrentPreparation(preparation, cancellationToken))
                return;

            if (duplicate.IsDuplicate)
            {
                var locationHint = string.IsNullOrWhiteSpace(duplicate.ExistingPath)
                    ? "下载历史中已有相同链接。"
                    : $"本地已有文件：{duplicate.ExistingPath}";
                if (ConfirmFunc?.Invoke($"{locationHint}\n是否仍然重新下载？", "重复下载确认") != true)
                    return;
            }
        }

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
                batch = BatchDownloadOrganizer.ReuseExisting(
                    existingCollection.Directory,
                    existingCollection.BatchId,
                    existingCollection.Name,
                    existingCollection.Name);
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

        if (!IsCurrentPreparation(preparation, cancellationToken))
            return;

        var preflight = _preflightService.Check(
            batch?.Directory ?? requestedDownloadDirectory,
            preparation.ExpectedBytes > 0
                ? preparation.ExpectedBytes
                : preparation.PreviewInfo.FileSize);
        if (!preflight.CanProceed)
        {
            UrlError = preflight.BlockingMessage;
            return;
        }

        var outputDirectory = preflight.OutputDirectory;
        foreach (var warning in preflight.Issues.Where(issue =>
                     issue.Severity == DownloadPreflightSeverity.Warning))
        {
            LogLines.Add($"[{DateTime.Now:HH:mm:ss}] 提示: {warning.Message}");
        }

        var task = new DownloadTask
        {
            Url = preparation.Url,
            Title = string.IsNullOrWhiteSpace(preparation.CustomFileName)
                ? preparation.PreviewInfo.Title
                : preparation.CustomFileName,
            Format = DownloadOptionValues.ParseFormat(preparation.Format),
            Quality = DownloadOptionValues.ParseQuality(preparation.Quality),
            SourceFormatSelector = preparation.SourceFormatSelector,
            Subtitle = DownloadOptionValues.ParseSubtitle(preparation.Subtitle),
            OutputDirectory = outputDirectory,
            BatchId = batch?.Id ?? "",
            BatchName = batch?.Name ?? "",
            BatchDirectory = batch?.Directory ?? "",
            CollectionTitle = batch?.CollectionTitle ?? "",
            CollectionItemIndex = 0,
            CollectionItemCount = 0,
            ScheduledStartTimeUtc = scheduledStartUtc
        };

        if (!IsCurrentPreparation(preparation, cancellationToken))
            return;

        IsDownloading = scheduledStartUtc is null;
        PageState = scheduledStartUtc is null
            ? DownloadPageState.Downloading
            : DownloadPageState.Scheduled;

        CurrentTask = task;
        try
        {
            await _downloadManager.EnqueueAsync(task, preparation.PreviewInfo);
        }
        catch (Exception)
        {
            if (CurrentTask == task && IsCurrentPreparation(preparation, cancellationToken))
            {
                DetachCurrentTask();
                PageState = DownloadPageState.Ready;
                UrlError = "启动下载任务失败，请重试。";
            }
        }
    }

    private void OnCurrentTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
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
    private async Task TogglePause()
    {
        var task = CurrentTask;
        if (task?.Status == DownloadStatus.Downloading)
            _downloadManager.Pause(task.Id);
        else if (task?.Status == DownloadStatus.Paused)
        {
            try
            {
                await _downloadManager.ResumeAsync(task.Id);
            }
            catch (Exception)
            {
                RequestShowNotification?.Invoke("恢复下载失败，请在队列中重试。", false);
            }
        }
    }

    [RelayCommand]
    private async Task CancelDownload()
    {
        // Let the manager's status notification decide the result, even if cancel races completion.
        if (CurrentTask is { } task)
            await _downloadManager.CancelAsync(task.Id);
    }

    [RelayCommand]
    private async Task OpenCurrentFolder()
    {
        var task = CurrentTask;
        if (task is null)
            return;

        await Task.Run(() =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(task.OutputFilePath))
                {
                    if (File.Exists(task.OutputFilePath) || Directory.Exists(task.OutputFilePath))
                    {
                        _startProcess(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = $"/select,\"{task.OutputFilePath}\"",
                            UseShellExecute = true
                        });
                        return;
                    }
                }

                if (!string.IsNullOrWhiteSpace(task.OutputDirectory) && Directory.Exists(task.OutputDirectory))
                {
                    _startProcess(new ProcessStartInfo
                    {
                        FileName = task.OutputDirectory,
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
            }
        });
    }

    [RelayCommand]
    private async Task PlayCurrentFile()
    {
        var filePath = CurrentTask?.OutputFilePath;
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        await Task.Run(() =>
        {
            try
            {
                var targetPath = MediaPreviewFileResolver.Resolve(filePath);
                if (File.Exists(targetPath))
                {
                    _startProcess(new ProcessStartInfo
                    {
                        FileName = targetPath,
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(targetPath) ?? ""
                    });
                }
            }
            catch
            {
            }
        });
    }

    [RelayCommand]
    private async Task RetryCurrentDownload()
    {
        var task = CurrentTask;
        if (task is null)
            return;

        IsDownloading = true;
        PageState = DownloadPageState.Downloading;
        await _downloadManager.RetryAsync(task.Id);
    }

    private static void StartProcess(ProcessStartInfo startInfo)
    {
        Process.Start(startInfo);
    }

    private bool IsCurrentPreparation(
        DownloadPreparationSnapshot preparation,
        CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
           && preparation.InputRevision == _inputRevision;

    private void DetachCurrentTask()
    {
        CurrentTask = null;
        IsDownloading = false;
    }

    private void CancelDownloadPreparation()
    {
        var cts = _downloadPreparationCts;
        _downloadPreparationCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        IsPreparingDownload = false;
    }

    private sealed record DownloadPreparationSnapshot(
        int InputRevision,
        string Url,
        VideoInfo PreviewInfo,
        string CustomFileName,
        string Format,
        string Quality,
        string SourceFormatSelector,
        long ExpectedBytes,
        string Subtitle,
        string DownloadDirectory,
        ExistingCollectionFolder? ExistingCollection);
}
