namespace EasyGet.Services;

/// <summary>Builds a non-interactive engine graph without opening desktop history or login windows.</summary>
internal sealed class LocalDownloadSession : IUnattendedSession
{
    private readonly EnvironmentService _environment;
    private readonly TelegramDownloadService _telegram;
    private readonly Lazy<YtDlpService> _provider;
    private readonly Lazy<IDownloadExecution> _execution;

    public DownloadDefaults Defaults { get; }
    public IDownloadExecution Execution => _execution.Value;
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
        _telegram = new TelegramDownloadService(config);
        // Plan, doctor and local previews need no provider graph or cookie health file.
        _provider = new(() => new YtDlpService(config, _environment,
            YtDlpService.CreateDefaultCookieCoordinator(config,
                url => Defaults.AgentUseLocalSessions && allowCredentials(url))) { StopOnAccessFailure = true });
        _execution = new(() => DownloadPipelineFactory.Create(_provider.Value, config,
            new M3u8DownloadService(config, _environment), _telegram));
    }

    public Task<EnvironmentStatus> CheckToolsAsync(bool installMissing, CancellationToken token)
        => installMissing
            ? _environment.InstallMissingToolsAsync(ct: token)
            : _environment.CheckEnvironmentAsync().WaitAsync(token);

    public Task<PlaylistFetchResult> FetchPlaylistAsync(string url, CancellationToken token)
        => _provider.Value.FetchPlaylistInfoAsync(url, token);

    public void Dispose() => _telegram.Dispose();
}
