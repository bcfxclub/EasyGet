using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Default provider for URLs not handled by a dedicated transport.</summary>
public interface IMediaDownloadProvider
{
    Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken = default);

    Task DownloadAsync(
        DownloadTask task,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default);
}

internal delegate Task DownloadHandler(
    DownloadTask task, IProgress<DownloadProgress> progress, Action<string> log, CancellationToken token);

internal interface IOutputReservation : IDisposable
{
    string Path { get; }
}
