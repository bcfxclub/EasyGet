using System.Diagnostics;

namespace EasyGet.Services;

/// <summary>调度初始化片段和媒体分片，按连接预算并发传输并协调重试、取消和进度。</summary>
internal static class HlsSegmentDownloader
{
    private const int DefaultSegmentConcurrency = 16;

    internal static async Task<(long DownloadedBytes, IReadOnlyList<int> FailedIndices)> DownloadAsync(
        HttpClient httpClient, M3u8MediaPlaylist playlist, HlsWorkingFiles files, int maxParallelSegments,
        IProgress<DownloadProgress>? progress, Action<string>? logCallback, CancellationToken ct)
    {
        var segments = playlist.Segments;
        var totalSegments = segments.Count;
        logCallback?.Invoke($"[m3u8] 共解析出 {totalSegments} 个视频分片。");

        long totalDownloadedBytes = 0;
        long lastReportedBytes = 0;
        long completedSegments = 0;

        if (totalSegments == 0)
        {
            throw new Exception("未解析到任何分片，请检查 m3u8 链接是否正确。");
        }

        Directory.CreateDirectory(files.SegmentDirectory);
        var transfer = new HlsSegmentTransfer(httpClient, logCallback);
        void CountBytes(long bytes) => Interlocked.Add(ref totalDownloadedBytes, bytes);

        if (playlist.InitializationSegment is { } initialization)
        {
            logCallback?.Invoke("[m3u8] 正在下载 fMP4 初始化片段...");
            if (!await transfer.DownloadAsync(initialization, files.InitializationPath, CountBytes, ct))
                throw new IOException("M3U8 初始化片段下载失败，已停止合并。");
        }

        logCallback?.Invoke("[m3u8] 开始多线程下载分片...");
        var stopwatch = Stopwatch.StartNew();
        using var speedReportCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var speedReportTask = RunPeriodicProgressReporterAsync(
            () =>
            {
                var currentBytes = Interlocked.Read(ref totalDownloadedBytes);
                var speed = Math.Max(0, currentBytes - lastReportedBytes);
                lastReportedBytes = currentBytes;

                var currentCompleted = Interlocked.Read(ref completedSegments);
                double eta = 0;
                if (currentCompleted > 0 && currentCompleted < totalSegments)
                {
                    var elapsedSeconds = stopwatch.Elapsed.TotalSeconds;
                    var averageSecondsPerSegment = elapsedSeconds / currentCompleted;
                    eta = averageSecondsPerSegment * (totalSegments - currentCompleted);
                }

                return new DownloadProgress
                {
                    Percent = Math.Min(99.9, (double)currentCompleted / totalSegments * 100),
                    Speed = speed,
                    Eta = eta,
                    Downloaded = currentBytes,
                    Total = 0
                };
            },
            progress,
            TimeSpan.FromSeconds(1),
            speedReportCancellation.Token);

        Task<bool> DownloadSegmentAsync(int index, M3u8SegmentRequest request, CancellationToken token)
            => transfer.DownloadAsync(request, files.SegmentPath(index), CountBytes, token);

        void Completed(int _) => Interlocked.Increment(ref completedSegments);

        IReadOnlyList<int> stillFailed;
        try
        {
            logCallback?.Invoke($"[m3u8] 分片下载并发数: {maxParallelSegments}");
            stillFailed = await DownloadSegmentsWithWorkersAsync(
                segments, maxParallelSegments, DownloadSegmentAsync, Completed, ct);
            if (stillFailed.Count > 0)
            {
                logCallback?.Invoke($"[m3u8] 警告: 有 {stillFailed.Count} 个分片下载失败。开始重试...");
                stillFailed = await DownloadSegmentsWithWorkersAsync(
                    segments, maxParallelSegments, DownloadSegmentAsync, Completed, ct, stillFailed, logCallback);
            }
        }
        finally
        {
            stopwatch.Stop();
            speedReportCancellation.Cancel();
            try
            {
                await speedReportTask;
            }
            catch (OperationCanceledException) when (speedReportCancellation.IsCancellationRequested)
            {
            }
        }

        ct.ThrowIfCancellationRequested();
        return (totalDownloadedBytes, stillFailed);
    }

    internal static async Task RunPeriodicProgressReporterAsync(
        Func<DownloadProgress> createReport,
        IProgress<DownloadProgress>? progress,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(createReport);
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));

        while (true)
        {
            await Task.Delay(interval, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(createReport());
        }
    }

    internal static int ResolveSegmentConcurrency(int configuredFragments)
        => Math.Clamp(
            Math.Max(configuredFragments, DefaultSegmentConcurrency),
            AppConfig.MinConcurrentFragments,
            AppConfig.MaxConcurrentFragments);

    internal static int ResolveSegmentConcurrency(
        int configuredFragments,
        int maxConcurrentDownloads)
        => DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            ResolveSegmentConcurrency(configuredFragments),
            maxConcurrentDownloads);

    internal static async Task<IReadOnlyList<int>> DownloadSegmentsWithWorkersAsync<T>(
        IReadOnlyList<T> segments, int maxParallelSegments,
        Func<int, T, CancellationToken, Task<bool>> downloadSegmentAsync,
        Action<int>? onSegmentCompleted, CancellationToken ct,
        IReadOnlyList<int>? segmentIndices = null, Action<string>? log = null)
    {
        var failed = new List<int>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallelSegments), CancellationToken = ct };
        // Parallel.ForEachAsync cancels sibling requests on a terminal error and
        // drains all workers before the caller can remove temporary files.
        var indices = segmentIndices ?? Enumerable.Range(0, segments.Count);
        await Parallel.ForEachAsync(indices, options, async (index, token) =>
        {
            if (segmentIndices != null)
                log?.Invoke($"[m3u8] 正在重试分片 {index}");
            if (await downloadSegmentAsync(index, segments[index], token))
                onSegmentCompleted?.Invoke(index);
            else
                lock (failed)
                    failed.Add(index);
        });

        failed.Sort();
        return failed;
    }
}
