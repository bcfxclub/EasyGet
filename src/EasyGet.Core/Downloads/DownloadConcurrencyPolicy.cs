using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>
/// 控制多个下载任务共享的连接预算，避免“任务数 × 单任务线程数”无限放大。
/// </summary>
internal static class DownloadConcurrencyPolicy
{
    internal static int ClampFragments(int value)
        => Math.Clamp(value, AppConfig.MinConcurrentFragments, AppConfig.MaxConcurrentFragments);

    internal static int ClampDownloads(int value)
        => Math.Clamp(value, AppConfig.MinConcurrentDownloadLimit, AppConfig.MaxConcurrentDownloadLimit);

    internal static int ResolvePerTaskConnections(int configuredConnections, int maxConcurrentDownloads)
        => maxConcurrentDownloads >= 8 ? Math.Min(ClampFragments(configuredConnections), 4)
            : ClampFragments(configuredConnections);
}
