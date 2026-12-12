using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using EasyGet.Models;

namespace EasyGet.Services;

public sealed class YangshipinDownloadService : IYangshipinDownloadService
{
    private static readonly TimeSpan MetadataCacheLifetime = TimeSpan.FromMinutes(10);

    private readonly IYangshipinPageCapture _pageCapture;
    private readonly IYangshipinDirectDownloader _directDownloader;
    private readonly ConcurrentDictionary<string, CachedMetadata> _metadataCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MetadataRequest> _metadataRequests =
        new(StringComparer.OrdinalIgnoreCase);

    public YangshipinDownloadService(ConfigService configService)
        : this(
            new ChromiumYangshipinPageCapture(configService),
            new YangshipinDirectDownloader(configService))
    {
    }

    internal YangshipinDownloadService(
        IYangshipinPageCapture pageCapture,
        IYangshipinDirectDownloader directDownloader)
    {
        ArgumentNullException.ThrowIfNull(pageCapture);
        ArgumentNullException.ThrowIfNull(directDownloader);
        _pageCapture = pageCapture;
        _directDownloader = directDownloader;
    }

    public async Task<VideoInfo?> GetVideoInfoAsync(
        string url,
        CancellationToken cancellationToken = default)
    {
        if (!YangshipinUrlParser.TryParse(url, out var urlInfo))
            return null;

        if (_metadataCache.TryGetValue(urlInfo.PageUrl, out var cached)
            && DateTimeOffset.UtcNow - cached.CreatedAt <= MetadataCacheLifetime)
        {
            return CloneVideoInfo(cached.Info, url);
        }

        var request = GetMetadataRequest(urlInfo);
        try
        {
            var metadata = await request.Task.WaitAsync(cancellationToken);
            return CloneVideoInfo(metadata.Info, url);
        }
        finally
        {
            var shouldCancel = request.ReleaseWaiterAndShouldCancel();
            if (shouldCancel)
                RemoveMetadataRequest(urlInfo.PageUrl, request, cancel: true);
            else if (request.Task.IsCompleted)
                RemoveMetadataRequest(urlInfo.PageUrl, request);
        }
    }

    private MetadataRequest GetMetadataRequest(YangshipinUrlInfo urlInfo)
    {
        while (true)
        {
            var request = _metadataRequests.GetOrAdd(
                urlInfo.PageUrl,
                _ => new MetadataRequest(
                    cancellationToken => LoadMetadataAsync(urlInfo, cancellationToken)));
            if (request.TryAddWaiter())
                return request;

            RemoveMetadataRequest(urlInfo.PageUrl, request);
        }
    }

    private async Task<CachedMetadata> LoadMetadataAsync(
        YangshipinUrlInfo urlInfo,
        CancellationToken cancellationToken)
    {
        if (_metadataCache.TryGetValue(urlInfo.PageUrl, out var cached)
            && DateTimeOffset.UtcNow - cached.CreatedAt <= MetadataCacheLifetime)
        {
            return cached;
        }

        var capture = await _pageCapture.CaptureAsync(urlInfo, cancellationToken);
        var fileSize = await _directDownloader.GetContentLengthAsync(
            capture.VideoUrl,
            capture.PageUrl,
            cancellationToken);
        var info = new VideoInfo
        {
            Title = NormalizeTitle(capture.Title, capture.VideoId),
            Platform = "央视频",
            Duration = Math.Max(0, capture.Duration),
            Thumbnail = capture.ThumbnailUrl,
            FileSize = Math.Max(0, fileSize),
            Url = urlInfo.PageUrl
        };

        var metadata = new CachedMetadata(info, DateTimeOffset.UtcNow);
        _metadataCache[urlInfo.PageUrl] = metadata;
        return metadata;
    }

    private void RemoveMetadataRequest(
        string pageUrl,
        MetadataRequest expected,
        bool cancel = false)
    {
        if (!_metadataRequests.TryGetValue(pageUrl, out var current)
            || !ReferenceEquals(current, expected))
        {
            return;
        }

        if (((ICollection<KeyValuePair<string, MetadataRequest>>)_metadataRequests)
            .Remove(new KeyValuePair<string, MetadataRequest>(pageUrl, current))
            && cancel)
        {
            current.Cancel();
        }
    }

    public async Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);

        if (!YangshipinUrlParser.TryParse(task.Url, out var urlInfo))
            throw new ArgumentException("不是受支持的央视频页面链接。", nameof(task));

        if (!string.Equals(task.Format, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = "央视频当前仅支持 MP4 输出，请将格式改为 mp4 后重试。";
            logCallback?.Invoke("[央视频] 当前仅支持 MP4 输出。");
            return;
        }

        if (!string.IsNullOrWhiteSpace(task.Quality)
            && !task.Quality.Equals("best", StringComparison.OrdinalIgnoreCase))
        {
            logCallback?.Invoke("[央视频] 当前使用网页提供的默认最高画质，已忽略固定画质选项。");
            task.Quality = "best";
        }

        task.Status = DownloadStatus.Downloading;
        task.Platform = "央视频";
        logCallback?.Invoke("[央视频] 正在获取当前有效的播放地址...");

        try
        {
            var outputPath = ResolveOutputPath(task, urlInfo.VideoId);
            var temporaryPath = $"{outputPath}.part";
            task.OutputFilePath = outputPath;
            YangshipinPartIdentity.PreparePartFile(temporaryPath, urlInfo.VideoId);
            YangshipinPartIdentity.WriteMeta(temporaryPath, urlInfo.VideoId);

            long downloadedSize = 0;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var capture = await _pageCapture.CaptureAsync(urlInfo, cancellationToken);
                ApplyCaptureMetadata(task, capture);

                try
                {
                    downloadedSize = await _directDownloader.DownloadAsync(
                        capture.VideoUrl,
                        capture.PageUrl,
                        temporaryPath,
                        outputPath,
                        urlInfo.VideoId,
                        progress,
                        cancellationToken);
                    break;
                }
                catch (HttpRequestException ex) when (
                    attempt == 0
                    && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    logCallback?.Invoke("[央视频] 临时播放地址已失效，正在刷新后续传...");
                }
            }

            if (!File.Exists(outputPath) || downloadedSize <= 0)
                throw new IOException("央视频文件下载完成后未生成有效输出。");

            YangshipinPartIdentity.DeleteMeta(temporaryPath);
            task.FileSize = new FileInfo(outputPath).Length;
            task.DownloadedSize = task.FileSize;
            task.Progress = 100;
            task.Status = DownloadStatus.Completed;
            task.ErrorMessage = "";
            progress?.Report(new DownloadProgress
            {
                Percent = 100,
                Downloaded = task.FileSize,
                Total = task.FileSize,
                RawLine = "[央视频] 下载完成"
            });
            logCallback?.Invoke($"[央视频] 下载完成: {outputPath}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = BuildFriendlyErrorMessage(ex);
            logCallback?.Invoke($"[央视频] {task.ErrorMessage}");
        }
    }

    private static void ApplyCaptureMetadata(
        DownloadTask task,
        YangshipinMediaCapture capture)
    {
        var title = NormalizeTitle(capture.Title, capture.VideoId);
        if (!string.IsNullOrWhiteSpace(title))
            task.Title = title;
        if (capture.Duration > 0)
            task.Duration = capture.Duration;
        if (!string.IsNullOrWhiteSpace(capture.ThumbnailUrl))
            task.ThumbnailUrl = capture.ThumbnailUrl;
    }

    private static string ResolveOutputPath(DownloadTask task, string videoId)
    {
        Directory.CreateDirectory(task.OutputDirectory);
        if (IsReusableOutputPath(task.OutputDirectory, task.OutputFilePath))
            return Path.GetFullPath(task.OutputFilePath);

        var title = NormalizeTitle(task.OutputFileNameOverride ?? task.Title, videoId);
        var stem = DownloadFileNameBuilder.SanitizeResolvedTitle(title);
        var candidate = Path.Combine(task.OutputDirectory, $"{stem}.mp4");
        if (!File.Exists(candidate))
            return Path.GetFullPath(candidate);

        for (var index = 1; index < 10_000; index++)
        {
            candidate = Path.Combine(task.OutputDirectory, $"{stem} ({index}).mp4");
            if (!File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return Path.GetFullPath(Path.Combine(
            task.OutputDirectory,
            $"{stem} ({Guid.NewGuid():N}).mp4"));
    }

    private static bool IsReusableOutputPath(string outputDirectory, string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory)
            || string.IsNullOrWhiteSpace(outputPath)
            || File.Exists(outputPath)
            || !Path.GetExtension(outputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var expectedDirectory = Path.GetFullPath(outputDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var actualDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath))?
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(
                expectedDirectory,
                actualDirectory,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static string NormalizeTitle(string? title, string videoId)
    {
        var normalized = Regex.Replace(
                (title ?? "").Replace('\r', ' ').Replace('\n', ' '),
                @"\s+",
                " ")
            .Trim();
        return string.IsNullOrWhiteSpace(normalized)
            ? $"央视频_{videoId}"
            : normalized;
    }

    private static VideoInfo CloneVideoInfo(VideoInfo info, string url)
        => new()
        {
            Title = info.Title,
            Platform = info.Platform,
            Duration = info.Duration,
            Thumbnail = info.Thumbnail,
            FileSize = info.FileSize,
            Url = url
        };

    private static string BuildFriendlyErrorMessage(Exception exception)
        => exception switch
        {
            YangshipinMediaUnavailableException => exception.Message,
            FileNotFoundException => "未找到 Chrome 或 Edge，无法解析央视频页面。",
            TimeoutException => "央视频页面解析超时，请检查网络后重试。",
            HttpRequestException => "央视频媒体请求失败，请稍后重试。",
            IOException => "央视频下载中断，已保留临时文件，可直接重试续传。",
            _ => "央视频解析或下载失败，请稍后重试。"
        };

    private sealed record CachedMetadata(VideoInfo Info, DateTimeOffset CreatedAt);

    private sealed class MetadataRequest
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Lazy<Task<CachedMetadata>> _task;
        private int _waiterCount;
        private bool _acceptingWaiters = true;

        public MetadataRequest(
            Func<CancellationToken, Task<CachedMetadata>> requestFactory)
        {
            ArgumentNullException.ThrowIfNull(requestFactory);
            _task = new Lazy<Task<CachedMetadata>>(
                () => requestFactory(_cancellation.Token),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Task<CachedMetadata> Task => _task.Value;

        public bool TryAddWaiter()
        {
            lock (_gate)
            {
                if (!_acceptingWaiters)
                    return false;

                _waiterCount++;
                return true;
            }
        }

        public bool ReleaseWaiterAndShouldCancel()
        {
            lock (_gate)
            {
                if (_waiterCount <= 0)
                    throw new InvalidOperationException("央视频元数据等待者计数不平衡。");

                _waiterCount--;
                if (_waiterCount != 0
                    || !_task.IsValueCreated
                    || _task.Value.IsCompleted)
                {
                    return false;
                }

                _acceptingWaiters = false;
                return true;
            }
        }

        public void Cancel()
        {
            try
            {
                _cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
