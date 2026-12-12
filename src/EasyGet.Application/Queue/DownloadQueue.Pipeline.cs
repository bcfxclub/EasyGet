namespace EasyGet.Services;

public partial class DownloadQueue
{
    private bool StartEnqueuedAttempt(
        DownloadTask task,
        DownloadAttempt attempt,
        VideoInfo? resolvedInfo = null,
        bool reuseMetadata = false)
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
                metadataResolved = reuseMetadata || PrepareAttemptForPipeline(task, resolvedInfo);
            }
            catch (Exception ex)
            {
                FailAttempt(attempt, "准备下载任务失败，请检查输出目录后重试");
                System.Diagnostics.Debug.WriteLine(
                    $"[DownloadQueue] Download preparation failed: {ex.Message}");
                return true;
            }

            if (metadataResolved)
            {
                _ = ProcessDownloadAsync(attempt);
                return true;
            }

            Log($"正在解析: {task.Url}");

            _ = _metadataQueue.SubmitAsync(attempt);
            return true;
        }
        catch
        {
            FailAttempt(attempt, "启动下载任务失败，请重试");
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

    private void FailMetadataAttempt(DownloadAttempt attempt, string message) => FailAttempt(attempt, message);

    private bool FailAttempt(DownloadAttempt attempt, string message, bool cancelled = false)
        => FinishAttempt(attempt, task =>
        {
            if (cancelled || attempt.IsCancellationRequested || attempt.Token.IsCancellationRequested)
                ApplyCancellationStatus(attempt, task);
            else
            {
                task.Status = DownloadStatus.Failed;
                task.ErrorMessage = message;
            }
        });

    private async Task ResolveMetadataAsync(DownloadAttempt attempt)
    {
        try
        {
            var info = await _executionService.GetVideoInfoAsync(attempt.Task.Url, attempt.Token);
            if (info != null && !TryUpdateCurrentAttempt(attempt, task => ApplyVideoInfoMetadata(task, info)))
            {
                FinishAttempt(attempt);
                return;
            }
        }
        catch (Exception ex)
        {
            var failure = ex as MediaMetadataException;
            var message = failure == null ? "解析失败，请检查链接、网络或登录状态后重试" : $"解析失败: {ex.Message}";
            if (FailAttempt(attempt, message, ex is OperationCanceledException)
                && attempt.Task.Status == DownloadStatus.Failed)
            {
                Log(message);
                if (failure != null)
                    foreach (var line in failure.DiagnosticLines)
                        Log(line);
            }
            return;
        }

        if (TryUpdateCurrentAttempt(attempt, task => task.Status = DownloadStatus.Waiting))
            _ = ProcessDownloadAsync(attempt);
        else
            FinishAttempt(attempt);
    }

    private async Task ProcessDownloadAsync(DownloadAttempt attempt)
    {
        var task = attempt.Task;
        var acquired = false;
        string? failure = null;
        var cancelled = false;
        try
        {
            await _downloadGate.WaitAsync(attempt.Token);
            acquired = true;
            var progress = new AttemptProgress(this, attempt);
            await _executionService.DownloadAsync(task, progress, Log, attempt.Token);
            if (IsCurrentAttempt(attempt))
                await _historyRecorder.SaveIfCompletedAsync(task);
        }
        catch (Exception ex)
        {
            cancelled = ex is OperationCanceledException || attempt.Token.IsCancellationRequested;
            failure = acquired ? "下载失败，请检查网络、登录状态或输出目录后重试" : "等待下载队列失败，请重试";
        }
        finally
        {
            if (acquired)
                _downloadGate.Release();
            if (failure == null)
                FinishAttempt(attempt, current =>
                {
                    if (attempt.IsCancellationRequested)
                        ApplyCancellationStatus(attempt, current);
                });
            else if (FailAttempt(attempt, failure, cancelled))
                Log(task.Status == DownloadStatus.Failed ? failure : $"{task.StatusText}: {task.Title}");
        }
    }

    // One dispatcher post per pending update. Guards reject stale callbacks from replaced attempts.
    private sealed class AttemptProgress(DownloadQueue owner, DownloadAttempt attempt) : IProgress<DownloadProgress>
    {
        private DownloadProgress? _latest;

        public void Report(DownloadProgress value)
        {
            if (Interlocked.Exchange(ref _latest, value) == null)
                owner._dispatcher.Post(Flush);
        }

        private void Flush()
        {
            if (Interlocked.Exchange(ref _latest, null) is { } value)
                owner.TryUpdateCurrentAttempt(attempt, task =>
                {
                    // A final report may arrive after the engine has completed, while history is saving.
                    if (task.Status == DownloadStatus.Downloading)
                        ApplyProgress(task, value);
                });
        }
    }

    private void Log(string message) => LogReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");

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
        Log($"标题: {task.Title}");
        Log($"平台: {info.Platform} | 时长: {task.DurationText}");
    }
}
