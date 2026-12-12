using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Selects download engines and owns fallback behavior and output reservations.</summary>
internal sealed class DownloadExecutionService(
    IMediaDownloadProvider provider,
    DownloadHandler downloadHls,
    DownloadHandler downloadTelegram,
    DownloadHandler downloadResource,
    Func<string, string, IOutputReservation> reserveOutput) : IDownloadExecution
{
    public Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken)
        => provider.GetVideoInfoAsync(url, cancellationToken);

    public async Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress> progress,
        Action<string> log,
        CancellationToken token)
    {
        var engine = DownloadRouteResolver.Resolve(task.Url, task.IsNonVideoResource);

        if (engine == DownloadEngine.M3u8)
        {
            try
            {
                await downloadHls(task, progress, log, token);
                return;
            }
            catch (NotSupportedException ex)
            {
                log($"[m3u8] {ex.Message}");
                log("[m3u8] 尝试自动回退到默认下载器 (yt-dlp)...");
                task.Status = DownloadStatus.Downloading;
                task.ErrorMessage = string.Empty; // 必须清空错误信息，否则 UI 会一直显示红字导致用户误解

                await DownloadWithReservedOutputAsync(task, progress, log, token);
                return;
            }
        }

        if (engine == DownloadEngine.Telegram)
        {
            await downloadTelegram(task, progress, log, token);
            return;
        }

        if (engine == DownloadEngine.Resource)
        {
            await downloadResource(task, progress, log, token);
            return;
        }

        await DownloadWithReservedOutputAsync(task, progress, log, token);
    }

    private async Task DownloadWithReservedOutputAsync(
        DownloadTask task,
        IProgress<DownloadProgress> progress,
        Action<string> log,
        CancellationToken token)
    {
        var requestedFileName =
            $"{DownloadFileNameBuilder.SanitizeResolvedTitle(task.OutputFileNameOverride ?? task.Title)}{ResolveOutputExtension(task.Format)}";
        using var reservation = reserveOutput(task.OutputDirectory, requestedFileName);
        var previous = task.OutputFileNameOverride;
        task.OutputFileNameOverride = System.IO.Path.GetFileNameWithoutExtension(reservation.Path);
        try
        {
            await provider.DownloadAsync(task, progress, log, token);
        }
        finally
        {
            task.OutputFileNameOverride = previous;
        }
    }

    private static string ResolveOutputExtension(string? format)
        => format?.Trim().ToLowerInvariant() switch
        {
            "mp3" => ".mp3",
            "m4a" => ".m4a",
            "mkv" => ".mkv",
            "webm" => ".webm",
            _ => ".mp4"
        };

}
