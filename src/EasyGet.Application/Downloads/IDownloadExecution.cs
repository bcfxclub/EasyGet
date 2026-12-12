using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>The same execution boundary serves the interactive queue and unattended requests.</summary>
public interface IDownloadExecution
{
    Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken);
    Task DownloadAsync(DownloadTask task, IProgress<DownloadProgress> progress,
        Action<string> log, CancellationToken token);
}
