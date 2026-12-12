using EasyGet.Models;

namespace EasyGet.Services;

public partial class DownloadQueue
{
    private bool StartEnqueuedAttempt(
        DownloadTask task,
        DownloadAttempt attempt,
        VideoInfo? resolvedInfo = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            AbandonAttempt(attempt);
            return false;
        }

        try
        {
            if (string.IsNullOrEmpty(task.OutputDirectory))
                task.OutputDirectory = _defaultDownloadPath();

            Tasks.Add(task);

            _activity.Register();
            attempt.MarkRegistered();

            bool metadataResolved;
            try
            {
                // Fail fast before a route starts network work when the target is a file,
                // inaccessible, or otherwise cannot be used as a download directory.
                Directory.CreateDirectory(task.OutputDirectory);
                metadataResolved = PrepareAttemptForPipeline(task, resolvedInfo);
            }
            catch (Exception ex)
            {
                FinishAttempt(attempt, currentTask =>
                {
                    currentTask.Status = DownloadStatus.Failed;
                    currentTask.ErrorMessage = "准备下载任务失败，请检查输出目录后重试";
                });
                System.Diagnostics.Debug.WriteLine(
                    $"[DownloadQueue] Download preparation failed: {ex.Message}");
                return true;
            }

            if (metadataResolved)
            {
                _ = ProcessDownloadAsync(attempt);
                return true;
            }

            LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] 正在解析: {task.Url}");

            _ = _metadataQueue.SubmitAsync(attempt);
            return true;
        }
        catch
        {
            FinishAttempt(attempt, currentTask =>
            {
                currentTask.Status = DownloadStatus.Failed;
                currentTask.ErrorMessage = "启动下载任务失败，请重试";
            });
            throw;
        }
    }

    private bool PrepareAttemptForPipeline(
        DownloadTask task,
        VideoInfo? resolvedInfo = null)
    {
        if (resolvedInfo is null
            && DownloadRouteResolver.TryCreateLocalVideoInfo(
                task.Url,
                out var localInfo,
                resourceHint: task.IsNonVideoResource,
                resourceExtensionHint: task.ResourceExtension,
                resourceMimeType: task.ResourceMimeType))
        {
            resolvedInfo = localInfo;
        }

        if (resolvedInfo is null)
        {
            task.Status = DownloadStatus.Resolving;
            return false;
        }

        ApplyVideoInfoMetadata(task, resolvedInfo);
        task.Status = DownloadStatus.Waiting;
        return true;
    }

    private void FailMetadataAttempt(DownloadAttempt attempt, string message)
    {
        if (attempt.Token.IsCancellationRequested)
        {
            FinishAttempt(attempt, currentTask => ApplyCancellationStatus(attempt, currentTask));
            return;
        }

        FinishAttempt(attempt, currentTask =>
        {
            currentTask.Status = DownloadStatus.Failed;
            currentTask.ErrorMessage = message;
        });
    }

    private async Task ResolveMetadataAsync(DownloadAttempt attempt)
    {
        var task = attempt.Task;
        try
        {
            var info = await _executionService.GetVideoInfoAsync(
                task.Url,
                attempt.Token);
            if (info != null
                && !TryUpdateCurrentAttempt(
                    attempt,
                    currentTask => ApplyVideoInfoMetadata(currentTask, info)))
            {
                FinishAttempt(attempt);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            FinishAttempt(attempt, currentTask => ApplyCancellationStatus(attempt, currentTask));
            return;
        }
        catch (Exception ex)
        {
            if (attempt.Token.IsCancellationRequested)
            {
                FinishAttempt(
                    attempt,
                    currentTask => ApplyCancellationStatus(attempt, currentTask));
            }
            else
            {
                var message = ex is MediaMetadataException
                    ? $"解析失败: {ex.Message}"
                    : "解析失败，请检查链接、网络或登录状态后重试";
                var isCurrent = FinishAttempt(attempt, currentTask =>
                {
                    currentTask.Status = DownloadStatus.Failed;
                    currentTask.ErrorMessage = message;
                });
                if (isCurrent)
                {
                    LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
                    if (ex is MediaMetadataException metadataFailure)
                    {
                        foreach (var line in metadataFailure.DiagnosticLines)
                            LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {line}");
                    }
                }
            }
            return;
        }
        if (!TryUpdateCurrentAttempt(attempt, currentTask => currentTask.Status = DownloadStatus.Waiting))
        {
            FinishAttempt(attempt);
            return;
        }

        _ = ProcessDownloadAsync(attempt);
    }

    private async Task ProcessDownloadAsync(DownloadAttempt attempt)
    {
        var task = attempt.Task;
        // 等待并发位
        try
        {
            await _downloadGate.WaitAsync(attempt.Token);
        }
        catch (OperationCanceledException)
        {
            var isCurrent = FinishAttempt(
                attempt,
                currentTask => ApplyCancellationStatus(attempt, currentTask));
            if (isCurrent && task.Status == DownloadStatus.Cancelled)
            {
                LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] 已取消: {task.Title}");
            }
            return;
        }
        catch (Exception)
        {
            if (attempt.Token.IsCancellationRequested)
            {
                FinishAttempt(
                    attempt,
                    currentTask => ApplyCancellationStatus(attempt, currentTask));
            }
            else
            {
                FinishAttempt(attempt, currentTask =>
                {
                    currentTask.Status = DownloadStatus.Failed;
                    currentTask.ErrorMessage = "等待下载队列失败，请重试";
                });
            }
            return;
        }

        var cancelled = false;
        var failed = false;
        try
        {
            var progress = new Progress<DownloadProgress>(p =>
            {
                TryUpdateCurrentAttempt(
                    attempt,
                    currentTask => ApplyProgress(currentTask, p));
            });

            await _executionService.DownloadAsync(
                task,
                progress,
                line => LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {line}"),
                attempt.Token);
            if (IsCurrentAttempt(attempt))
                await _historyRecorder.SaveIfCompletedAsync(task);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception)
        {
            if (attempt.Token.IsCancellationRequested)
                cancelled = true;
            else
                failed = true;
        }
        finally
        {
            _downloadGate.Release();
            var isCurrent = FinishAttempt(attempt, currentTask =>
            {
                if (cancelled || attempt.IsCancellationRequested)
                {
                    ApplyCancellationStatus(attempt, currentTask);
                }
                else if (failed)
                {
                    currentTask.Status = DownloadStatus.Failed;
                    currentTask.ErrorMessage = "下载失败，请检查网络、登录状态或输出目录后重试";
                }
            });

            if (isCurrent && cancelled)
            {
                var action = task.Status == DownloadStatus.Cancelled ? "已取消" : "已暂停";
                LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {action}: {task.Title}");
            }
            else if (isCurrent && failed)
            {
                LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] 下载失败，请检查网络、登录状态或输出目录后重试");
            }
        }
    }

    private static void ApplyProgress(DownloadTask task, DownloadProgress progress)
    {
        task.Progress = Math.Clamp(NormalizeFiniteProgressValue(progress.Percent), 0, 100);
        task.Speed = Math.Max(0, NormalizeFiniteProgressValue(progress.Speed));
        task.Eta = Math.Max(0, NormalizeFiniteProgressValue(progress.Eta));
        task.DownloadedSize = Math.Max(0, progress.Downloaded);
    }

    private static double NormalizeFiniteProgressValue(double value)
        => double.IsFinite(value) ? value : 0;

    private void ApplyVideoInfoMetadata(DownloadTask task, VideoInfo info)
    {
        if (string.IsNullOrWhiteSpace(task.Title))
        {
            task.Title = string.IsNullOrWhiteSpace(task.CollectionTitle)
                ? info.Title
                : CollectionNamingService.BuildItemTitle(
                    info.Title,
                    task.CollectionTitle,
                    task.CollectionItemIndex,
                    task.CollectionItemCount);
        }
        task.Platform = info.Platform;
        task.Duration = info.Duration;
        task.ThumbnailUrl = info.Thumbnail;
        task.FileSize = info.FileSize;
        if (info.IsResource)
        {
            task.IsNonVideoResource = true;
            task.ResourceExtension = info.Extension;
            task.ResourceMimeType = info.MimeType;
            if (!string.IsNullOrWhiteSpace(info.Extension))
                task.Format = info.Extension;
        }
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] 标题: {task.Title}");
        LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] 平台: {info.Platform} | 时长: {task.DurationText}");
    }
}
