using EasyGet.Models;

namespace EasyGet.Services;

public interface IDouyinSpecialDownloadService
{
    Task DownloadAsync(
        DownloadTask task,
        AppConfig config,
        IProgress<DownloadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default);

    Task<DouyinDiscoveryResult> DiscoverAsync(
        DouyinDiscoveryRequest request,
        AppConfig config,
        Action<string>? logCallback = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Douyin discovery is not supported by this service implementation.");
}

public interface IDouyinSidecarHealthService
{
    Task<DouyinSidecarHealthResult> CheckHealthAsync(CancellationToken ct = default);
}

public sealed record DouyinSidecarHealthResult(
    bool IsAvailable,
    string StatusText,
    IReadOnlyList<string> CheckedModules,
    IReadOnlyList<string> FailedModules,
    string ErrorMessage = "");
