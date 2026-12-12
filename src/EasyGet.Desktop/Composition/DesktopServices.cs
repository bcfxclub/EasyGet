using System.IO;
using EasyGet.Services;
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

    private static void AddStorage(IServiceCollection services)
    {
        services.AddSingleton<ConfigService>();
        services.AddSingleton<IAppSettings>(sp => sp.GetRequiredService<ConfigService>());
        services.AddSingleton<HistoryService>();
        services.AddSingleton<ISubscriptionScheduleReader>(sp => sp.GetRequiredService<HistoryService>());
        services.AddSingleton<ICollectionRefreshStore, HistoryCollectionRefreshStore>();
        services.AddSingleton<ExistingCollectionFolderStore>();
        services.AddSingleton<HistoryDirectoryDiscoveryService>();
        services.AddSingleton<HistoryThumbnailService>();
        services.AddSingleton<TaskQueuePersistenceService>();
        services.AddSingleton<DownloadFileDeletionService>();
        services.AddSingleton<SupportBundleService>(provider =>
        {
            var configDirectory = provider.GetRequiredService<ConfigService>().ConfigDirectory;
            return new SupportBundleService(
                configDirectory,
                [
                    Path.Combine(configDirectory, "logs"),
                    Path.Combine(AppContext.BaseDirectory, "logs"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyGet", "logs")
                ]);
        });
        services.AddSingleton<UserDataBackupService>(provider =>
            new UserDataBackupService(UserDataBackupPaths.FromConfigDirectory(
                provider.GetRequiredService<ConfigService>().ConfigDirectory)));
    }

    private static void AddAuthentication(IServiceCollection services)
    {
        services.AddSingleton<IBrowserProfileDiscoveryService, BrowserProfileDiscoveryService>();
        services.AddSingleton<IBrowserCookieLoginDetector, BrowserCookieLoginDetector>();
        services.AddSingleton<IDefaultBrowserLauncher, DefaultBrowserLauncher>();
        services.AddSingleton<PlatformCookieVault>(provider =>
            new PlatformCookieVault(
                provider.GetRequiredService<ConfigService>().ConfigDirectory));
        services.AddSingleton<ICookieHealthStore>(provider =>
            new CookieHealthStore(
                provider.GetRequiredService<ConfigService>().ConfigDirectory));
        services.AddSingleton<IManagedLoginWindowFactory, ManagedLoginWindowFactory>();
        services.AddSingleton<IManagedLoginSessionService>(provider =>
            new ManagedLoginSessionService(
                provider.GetRequiredService<IManagedLoginWindowFactory>(),
                Path.Combine(
                    provider.GetRequiredService<ConfigService>().ConfigDirectory,
                    "sessions")));
        services.AddSingleton<CookieAcquisitionCoordinator>(provider =>
            new CookieAcquisitionCoordinator(
                provider.GetRequiredService<ConfigService>(),
                provider.GetRequiredService<PlatformCookieVault>(),
                provider.GetRequiredService<IBrowserProfileDiscoveryService>(),
                provider.GetRequiredService<ICookieHealthStore>(),
                provider.GetRequiredService<IManagedLoginSessionService>(),
                CookieFileLease.DefaultTemporaryDirectory,
                provider.GetRequiredService<IBrowserCookieLoginDetector>()));
    }

    private static void AddDownloads(IServiceCollection services)
    {
        services.AddSingleton<EnvironmentService>();
        services.AddSingleton<IEnvironmentProbe>(sp => sp.GetRequiredService<EnvironmentService>());
        services.AddSingleton<DownloadPreflightService>();
        services.AddSingleton<FirstRunReadinessService>();
        services.AddSingleton<FailureRecoveryAdvisor>();
        services.AddSingleton<DownloadDuplicateDetector>();
        services.AddSingleton<IYangshipinDownloadService, YangshipinDownloadService>();
        services.AddSingleton(sp => new XiaohongshuImageDownloadService(
            sp.GetRequiredService<ConfigService>(), UpdateOnUiThread));
        services.AddSingleton<YtDlpService>();
        services.AddSingleton<IDouyinSidecarHealthService, DouyinSpecialDownloadService>();
        services.AddSingleton<IMediaDownloadProvider>(sp => sp.GetRequiredService<YtDlpService>());
        services.AddSingleton<M3u8DownloadService>();
        services.AddSingleton<HttpResourceDownloadService>();
        services.AddSingleton<TelegramDownloadService>();
        services.AddSingleton<ICollectionPlaylistClient>(sp => sp.GetRequiredService<YtDlpService>());
        services.AddSingleton<CollectionRefreshService>();
        services.AddSingleton<CollectionRefreshCoordinator>();
        services.AddSingleton<IVideoInfoProvider, YtDlpVideoInfoProvider>();
        services.AddSingleton<DownloadQueue, DownloadManager>();
    }

    private static void UpdateOnUiThread(Action update)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            update();
        else
            dispatcher.Invoke(update);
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
