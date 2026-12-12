using EasyGet.Models;

namespace EasyGet.Services;

public interface IYangshipinDownloadService
{
    Task<VideoInfo?> GetVideoInfoAsync(
        string url,
        CancellationToken cancellationToken = default);

    Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default);
}

internal sealed record YangshipinMediaCapture(
    string VideoId,
    string PageUrl,
    string VideoUrl,
    string Title,
    string ThumbnailUrl,
    double Duration);

internal interface IYangshipinPageCapture
{
    Task<YangshipinMediaCapture> CaptureAsync(
        YangshipinUrlInfo urlInfo,
        CancellationToken cancellationToken);
}

internal interface IYangshipinDirectDownloader
{
    Task<long> GetContentLengthAsync(
        string mediaUrl,
        string referer,
        CancellationToken cancellationToken);

    Task<long> DownloadAsync(
        string mediaUrl,
        string referer,
        string temporaryPath,
        string outputPath,
        string videoId,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken);
}

internal sealed class YangshipinMediaUnavailableException(string message)
    : InvalidOperationException(message);
