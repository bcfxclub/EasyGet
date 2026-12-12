namespace EasyGet.Services;

/// <summary>The only settings exposed to unattended callers. No tokens, profiles or proxy credentials.</summary>
public sealed record DownloadDefaults(
    string DefaultDownloadPath, string DefaultFormat, string DefaultQuality, string DefaultSubtitle,
    int MaxConcurrentDownloads, bool AgentUseLocalSessions, bool SmartCookieEnabled);

/// <summary>One request's engine lifetime. Hosts supply their own platform integration.</summary>
public interface IUnattendedSession : IDisposable
{
    DownloadDefaults Defaults { get; }
    IDownloadExecution Execution { get; }
    bool TelegramConfigured { get; }
    bool HasAria2c { get; }
    Task<EnvironmentStatus> CheckToolsAsync(bool installMissing, CancellationToken token);
    Task<PlaylistFetchResult> FetchPlaylistAsync(string url, CancellationToken token);
}
