using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>Builds a non-interactive engine graph without opening desktop history or login windows.</summary>
internal sealed class LocalDownloadSession : IUnattendedSession
{
    private readonly EnvironmentService _environment;
    private readonly TelegramDownloadService _telegram;
    private readonly YtDlpService _provider;

    public DownloadDefaults Defaults { get; }
    public IDownloadExecution Execution { get; }
    public bool TelegramConfigured => _telegram.HasConfiguredSession;
    public bool HasAria2c => _environment.GetAria2cPath() != null;

    public static Task<IUnattendedSession> OpenAsync(Func<string, bool> allowCredentials, CancellationToken token)
        => OpenAsync(allowCredentials, token, null);

    public static async Task<IUnattendedSession> OpenAsync(
        Func<string, bool> allowCredentials, CancellationToken token, string? home)
        => new LocalDownloadSession(await ConfigService.ReadSnapshotAsync(token, home), allowCredentials);

    internal LocalDownloadSession(ConfigService config, Func<string, bool> allowCredentials)
    {
        var options = config.Config;
        Defaults = new DownloadDefaults(options.DefaultDownloadPath, options.DefaultFormat,
            options.DefaultQuality, options.DefaultSubtitle, options.MaxConcurrentDownloads,
            options.AgentUseLocalSessions, options.SmartCookieEnabled);

        _environment = new EnvironmentService(config);
        var leaseDirectory = Path.Combine(config.ConfigDirectory, "temp", "cookies");
        CookieFileLease.CleanupStaleFiles(leaseDirectory, DateTime.UtcNow, TimeSpan.FromDays(1));
        var coordinator = new CookieAcquisitionCoordinator(config,
            new PlatformCookieVault(config.ConfigDirectory),
            new BrowserProfileDiscoveryService(),
            new CookieHealthStore(config.ConfigDirectory) { SessionOnly = true },
            new EmptyManagedLoginSessionService(), leaseDirectory)
        {
            AllowCredentials = url => Defaults.AgentUseLocalSessions && allowCredentials(url)
        };
        _provider = new YtDlpService(config, _environment, coordinator) { StopOnAccessFailure = true };
        _telegram = new TelegramDownloadService(config);
        Execution = DownloadPipelineFactory.Create(_provider, config,
            new M3u8DownloadService(config, _environment), _telegram);
    }

    public Task<EnvironmentStatus> CheckToolsAsync(bool installMissing, CancellationToken token)
        => installMissing
            ? _environment.InstallMissingToolsAsync(ct: token)
            : _environment.CheckEnvironmentAsync().WaitAsync(token);

    public Task<PlaylistFetchResult> FetchPlaylistAsync(string url, CancellationToken token)
        => _provider.FetchPlaylistInfoAsync(url, token);

    public void Dispose() => _telegram.Dispose();
}
