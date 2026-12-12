using System.Windows;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using EasyGet.Services;
using EasyGet.Services.Cookies;

namespace EasyGet;

/// <summary>
/// 桌面程序的启动、激活与退出。
/// </summary>
public partial class App : System.Windows.Application
{
    private ServiceProvider? _serviceProvider;
    private SingleInstanceService? _singleInstance;
    private MainWindow? _mainWindow;
    private string? _pendingActivationUrl;
    private bool _hasPendingActivation;
    private readonly ExceptionNotificationThrottle _exceptionNotifications =
        new(TimeSpan.FromMinutes(1));

    public static IServiceProvider Services { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // 注册全局异常捕获
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            LogCrash(args.ExceptionObject as Exception, "AppDomain.UnhandledException");

        DispatcherUnhandledException += (s, args) =>
        {
            var source = "DispatcherUnhandledException";
            var showDialog = _exceptionNotifications.ShouldNotify(
                args.Exception,
                source,
                DateTime.UtcNow);
            LogCrash(
                args.Exception,
                source,
                showDialog,
                isFatal: false);
            args.Handled = true; // 防止立即崩溃，尝试优雅退出
        };

        if (!BecomePrimaryOrNotify(e.Args))
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        CookieFileLease.CleanupStaleFiles(
            CookieFileLease.DefaultTemporaryDirectory,
            DateTime.UtcNow,
            TimeSpan.FromDays(1));

        try
        {
            var services = DesktopServices.Create();
            _serviceProvider = services.BuildServiceProvider();
            Services = _serviceProvider;

            var configService = _serviceProvider.GetRequiredService<ConfigService>();
            await configService.LoadAsync();
            ThemeManager.ApplyTheme(configService.Config.ThemeColor);

            var downloadManager = _serviceProvider.GetRequiredService<DownloadQueue>();
            await downloadManager.RestoreAsync();

            var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
            _mainWindow = mainWindow;
            mainWindow.Show();
            ApplyStartupAndPendingActivation(e.Args);
        }
        catch (Exception ex)
        {
            LogCrash(ex, "Startup Error");
            Shutdown();
        }
    }

    private bool BecomePrimaryOrNotify(string[] args)
    {
        var service = new SingleInstanceService();
        if (!service.TryClaimPrimary())
        {
            _ = service.TryNotifyPrimary(args);
            service.Dispose();
            return false;
        }

        _singleInstance = service;
        _ = service.TryStartListening(OnSecondaryInstanceMessage);
        return true;
    }

    private void OnSecondaryInstanceMessage(string? url)
    {
        var dispatcher = Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;

        dispatcher.BeginInvoke(() =>
        {
            if (_mainWindow is null)
            {
                _pendingActivationUrl = url;
                _hasPendingActivation = true;
                return;
            }

            ApplySecondaryInstanceActivation(_mainWindow, url);
        });
    }

    private void ApplyStartupAndPendingActivation(string[] args)
    {
        if (_mainWindow is null)
            return;

        var startupUrl = SingleInstanceService.ExtractUrlFromArguments(args);
        if (startupUrl is not null)
            _mainWindow.AcceptExternalUrl(startupUrl);

        if (!_hasPendingActivation)
            return;

        ApplySecondaryInstanceActivation(_mainWindow, _pendingActivationUrl);
        _hasPendingActivation = false;
        _pendingActivationUrl = null;
    }

    private static void ApplySecondaryInstanceActivation(MainWindow window, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            window.RestoreAndActivate();
        else
            window.AcceptExternalUrl(url);
    }

    private void LogCrash(
        Exception? ex,
        string source,
        bool showDialog = true,
        bool isFatal = true)
    {
        string? logFile = null;
        try
        {
            var logDir = GetLocalAppDataLogsDirectory();
            Directory.CreateDirectory(logDir);
            logFile = Path.Combine(logDir, $"crash_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            var details = showDialog
                ? ex?.ToString() ?? "Unknown Error"
                : $"Duplicate dialog suppressed: {ex?.GetType().FullName}: {ex?.Message}";
            File.AppendAllText(logFile, $"[{DateTime.Now}] {source}:\n{details}\n\n");
        }
        catch (Exception logError)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[EasyGet] Failed to write crash log: {logError.Message}");
        }

        if (!showDialog)
            return;

        var heading = isFatal
            ? "程序发生严重错误："
            : "界面发生异常，EasyGet 已阻止程序退出：";
        var logHint = logFile is null
            ? "错误日志写入失败。"
            : $"错误日志：{logFile}";
        System.Windows.MessageBox.Show(
            $"{heading}\n{ex?.Message ?? "未知错误"}\n{logHint}",
            "EasyGet 错误",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Error);
    }

    private static string GetLocalAppDataLogsDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EasyGet",
            "logs");

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }
}
