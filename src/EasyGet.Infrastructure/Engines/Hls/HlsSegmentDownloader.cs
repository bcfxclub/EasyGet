using System.Diagnostics;
using System.IO;
using System.Net.Http;
using EasyGet.Models;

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

        using var transfers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task<bool> DownloadSegmentAsync(int index, M3u8SegmentRequest request)
        {
            try
            {
                return await transfer.DownloadAsync(request, files.SegmentPath(index), CountBytes, transfers.Token);
            }
            catch
            {
                // 遇到不可恢复的错误时，停止其余请求并等所有写入退出后再清理目录。
                transfers.Cancel();
                throw;
            }
        }

        IReadOnlyList<int> stillFailed = [];
        try
        {
            logCallback?.Invoke($"[m3u8] 分片下载并发数: {maxParallelSegments}");
            var failedIndices = await DownloadSegmentsWithWorkersAsync(
                segments,
                maxParallelSegments,
                DownloadSegmentAsync,
                _ => Interlocked.Increment(ref completedSegments),
                transfers.Token);

            stillFailed = failedIndices;
            if (failedIndices.Count > 0)
            {
                logCallback?.Invoke($"[m3u8] 警告: 有 {failedIndices.Count} 个分片下载失败。开始重试...");
                stillFailed = await RetryFailedSegmentsAsync(
                    failedIndices,
                    segments,
                    maxParallelSegments,
                    DownloadSegmentAsync,
                    _ => Interlocked.Increment(ref completedSegments),
                    logCallback,
                    transfers.Token);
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

    internal static async Task<IReadOnlyList<int>> RetryFailedSegmentsAsync<T>(
        IReadOnlyList<int> failedIndices,
        IReadOnlyList<T> segments,
        int maxParallelSegments,
        Func<int, T, Task<bool>> downloadSegmentAsync,
        Action<int>? onSegmentCompleted,
        Action<string>? logCallback,
        CancellationToken ct)
    {
        if (failedIndices.Count == 0)
            return [];

        return await DownloadSegmentsWithWorkersAsync(
            segments,
            maxParallelSegments,
            async (index, segment) =>
            {
                logCallback?.Invoke($"[m3u8] 正在重试分片 {index}");
                return await downloadSegmentAsync(index, segment);
            },
            onSegmentCompleted,
            ct,
            failedIndices);
    }

    internal static async Task<IReadOnlyList<int>> DownloadSegmentsWithWorkersAsync<T>(
        IReadOnlyList<T> segments,
        int maxParallelSegments,
        Func<int, T, Task<bool>> downloadSegmentAsync,
        Action<int>? onSegmentCompleted,
        CancellationToken ct,
        IReadOnlyList<int>? segmentIndices = null)
    {
        var itemCount = segmentIndices?.Count ?? segments.Count;
        if (itemCount == 0)
            return [];

        var stillFailed = new List<int>();
        var nextItem = -1;
        var workerCount = Math.Min(Math.Max(1, maxParallelSegments), itemCount);
        var workers = new Task[workerCount];

        for (var workerIndex = 0; workerIndex < workers.Length; workerIndex++)
        {
            workers[workerIndex] = RunWorkerAsync();
        }

        await Task.WhenAll(workers);
        stillFailed.Sort();
        return stillFailed;

        async Task RunWorkerAsync()
        {
            while (true)
            {
                var item = Interlocked.Increment(ref nextItem);
                if (item >= itemCount)
                    return;

                ct.ThrowIfCancellationRequested();
                var index = segmentIndices is null ? item : segmentIndices[item];
                var segment = segments[index];
                var success = await downloadSegmentAsync(index, segment);
                if (success)
                {
                    onSegmentCompleted?.Invoke(index);
                }
                else
                {
                    lock (stillFailed)
                    {
                        stillFailed.Add(index);
                    }
                }
            }
        }
    }
}
