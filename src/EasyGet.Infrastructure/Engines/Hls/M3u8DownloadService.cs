using System.IO;
using System.Net;
using System.Net.Http;
using EasyGet.Models;

namespace EasyGet.Services;

public class M3u8DownloadService
{
    private readonly ConfigService _configService;
    private readonly EnvironmentService _envService;

    public M3u8DownloadService(ConfigService configService, EnvironmentService envService)
    {
        _configService = configService;
        _envService = envService;
    }

    /// <summary>
    /// 判断是否为 m3u8 / m3n8 链接
    /// </summary>
    public static bool IsM3u8Url(string url) => DownloadRouteResolver.IsM3u8Url(url);

    /// <summary>
    /// 核心下载方法
    /// </summary>
    public async Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        task.Status = DownloadStatus.Downloading;
        logCallback?.Invoke("[m3u8] 开始下载");

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        using var files = new HlsWorkingFiles(task.OutputDirectory, logCallback);

        // 最终输出视频文件
        var finalName = DownloadFileNameBuilder.SanitizeResolvedTitle(
            string.IsNullOrWhiteSpace(task.Title)
                ? $"m3u8_{timestamp}_{files.OperationId[..8]}"
                : task.Title);
        if (!finalName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            finalName += ".mp4";
        }
        using var finalOutputReservation = DownloadOutputPathReservation.Reserve(
            task.OutputDirectory,
            finalName);
        var finalMp4Path = finalOutputReservation.Path;

        // 初始化 HttpClientHandler，支持代理
        var handler = new HttpClientHandler();
        if (_configService.Config.UseProxy && !string.IsNullOrWhiteSpace(_configService.Config.ProxyAddress))
        {
            try
            {
                handler.Proxy = new WebProxy(_configService.Config.ProxyAddress);
                handler.UseProxy = true;
                logCallback?.Invoke("[m3u8] 已启用代理");
            }
            catch (Exception ex) when (ex is UriFormatException or ArgumentException)
            {
                logCallback?.Invoke("[m3u8] 代理配置失败，请检查代理地址。");
            }
        }

        using var httpClient = new HttpClient(handler);
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        httpClient.Timeout = TimeSpan.FromSeconds(30);
        // 仅清单和密钥走缓冲请求，媒体分片始终按流读取。
        httpClient.MaxResponseContentBufferSize = 16 * 1024 * 1024;

        try
        {
            var playlist = await HlsPlaylistLoader.LoadAsync(httpClient, task.Url, logCallback, ct);
            var parallelism = HlsSegmentDownloader.ResolveSegmentConcurrency(
                _configService.Config.ConcurrentFragments, _configService.Config.MaxConcurrentDownloads);
            var transfer = await HlsSegmentDownloader.DownloadAsync(
                httpClient, playlist, files, parallelism, progress, logCallback, ct);

            await HlsSegmentMerger.ConcatenateAsync(files, playlist, transfer.FailedIndices, logCallback, ct);
            logCallback?.Invoke("[m3u8] 拼接完成。正在转换为 MP4...");
            task.Status = DownloadStatus.Merging;
            progress?.Report(new DownloadProgress { Percent = 99.9, Downloaded = transfer.DownloadedBytes });

            var status = _envService.Status;
            var savedPath = await HlsSegmentMerger.SaveAsync(
                files, playlist.Segments[0].Url, finalMp4Path, status.FfmpegFound ? status.FfmpegPath : null,
                logCallback, ct);

            task.OutputFilePath = savedPath;
            task.OutputFilePaths = [savedPath];
            task.Format = Path.GetExtension(savedPath).TrimStart('.').ToLowerInvariant();
            task.FileSize = new FileInfo(savedPath).Length;
            task.Progress = 100;
            task.Status = DownloadStatus.Completed;
            logCallback?.Invoke($"[m3u8] 任务全部结束。已保存至: {savedPath}");
        }
        catch (OperationCanceledException)
        {
            task.MarkCancelledUnlessPaused();
            logCallback?.Invoke("[m3u8] 任务已取消。");
            throw;
        }
        catch (Exception ex)
        {
            task.Status = DownloadStatus.Failed;
            task.ErrorMessage = ex.Message;
            logCallback?.Invoke($"[m3u8] 任务失败: {ex.Message}");
            throw;
        }
    }
}
