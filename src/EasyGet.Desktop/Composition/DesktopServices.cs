using EasyGet.Services.Cookies;
using EasyGet.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace EasyGet;

/// <summary>Desktop composition root. Registrations are lazy so settings load before queue construction.</summary>
internal static class DesktopServices
{
    internal static IServiceCollection Create()
    {
        var services = new ServiceCollection();
        AddStorage(services);
        AddAuthentication(services);
        AddDownloads(services);
        AddShell(services);
        return services;
    }

    // Resolve aliases lazily, so a host override still supplies the one shared instance.
    private static void AddShared<TService, TImplementation>(IServiceCollection services)
        where TService : class where TImplementation : class, TService
    {
        services.AddSingleton<TImplementation>();
        services.AddSingleton<TService>(sp => sp.GetRequiredService<TImplementation>());
    }

    private static string ConfigRoot(IServiceProvider provider) => provider.GetRequiredService<ConfigService>().ConfigDirectory;

    private static void AddStorage(IServiceCollection services)
    {
        AddShared<IAppSettings, ConfigService>(services);
        AddShared<ISubscriptionScheduleReader, HistoryService>(services);
        services.AddSingleton<ICollectionRefreshStore, HistoryCollectionRefreshStore>();
        services.AddSingleton<ExistingCollectionFolderStore>();
        services.AddSingleton<HistoryDirectoryDiscoveryService>();
        services.AddSingleton<HistoryThumbnailService>();
        services.AddSingleton<TaskQueuePersistenceService>();
        services.AddSingleton<DownloadFileDeletionService>();
        services.AddSingleton(sp => new SupportBundleService(ConfigRoot(sp),
        [
            Path.Combine(AppContext.BaseDirectory, "logs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyGet", "logs")
        ]));
        services.AddSingleton(sp => new UserDataBackupService(UserDataBackupPaths.FromConfigDirectory(ConfigRoot(sp))));
    }

    private static void AddAuthentication(IServiceCollection services)
    {
        services.AddSingleton<IBrowserProfileDiscoveryService, BrowserProfileDiscoveryService>();
        services.AddSingleton<IBrowserCookieLoginDetector, BrowserCookieLoginDetector>();
        services.AddSingleton<IDefaultBrowserLauncher, DefaultBrowserLauncher>();
        services.AddSingleton(sp => new PlatformCookieVault(ConfigRoot(sp)));
        services.AddSingleton<ICookieHealthStore>(sp => new CookieHealthStore(ConfigRoot(sp)));
        services.AddSingleton<IManagedLoginWindowFactory, ManagedLoginWindowFactory>();
        services.AddSingleton<IManagedLoginSessionService>(sp => new ManagedLoginSessionService(
            sp.GetRequiredService<IManagedLoginWindowFactory>(), Path.Combine(ConfigRoot(sp), "sessions")));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<CookieAcquisitionCoordinator>(
            sp, CookieFileLease.DefaultTemporaryDirectory));
    }

    private static void AddDownloads(IServiceCollection services)
    {
        AddShared<IEnvironmentProbe, EnvironmentService>(services);
        services.AddSingleton<DownloadPreflightService>();
        services.AddSingleton<FirstRunReadinessService>();
        services.AddSingleton<FailureRecoveryAdvisor>();
        services.AddSingleton<DownloadDuplicateDetector>();
        services.AddSingleton<IYangshipinDownloadService, YangshipinDownloadService>();
        services.AddSingleton(sp => new XiaohongshuImageDownloadService(
            sp.GetRequiredService<ConfigService>(), UiDispatcher.Invoke));
        AddShared<IMediaDownloadProvider, YtDlpService>(services);
        services.AddSingleton<IDouyinSidecarHealthService, DouyinSpecialDownloadService>();
        services.AddSingleton<M3u8DownloadService>();
        services.AddSingleton<HttpResourceDownloadService>();
        services.AddSingleton<TelegramDownloadService>();
        services.AddSingleton<ICollectionPlaylistClient>(sp => sp.GetRequiredService<YtDlpService>());
        services.AddSingleton<CollectionRefreshService>();
        services.AddSingleton<CollectionRefreshCoordinator>();
        services.AddSingleton<IVideoInfoProvider, YtDlpVideoInfoProvider>();
        services.AddSingleton<DownloadQueue, DownloadManager>();
    }

    private static void AddShell(IServiceCollection services)
    {
        services.AddSingleton<LongRunningSessionService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<IAppUpdateService, AppUpdateService>();
        services.AddSingleton<BackgroundUpdateCoordinator>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<DownloadViewModel>();
        services.AddSingleton<CollectionUpdatesViewModel>();
        services.AddSingleton<BatchDownloadViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainWindow>();
    }
}
