using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class SettingsViewModel
{
    private readonly IAppUpdateService _appUpdateService;

    private AppUpdateInfo? _availableAppUpdate;
    private string? _downloadedInstallerPath;

    [ObservableProperty] private string _appVersionText = "";
    [ObservableProperty] private string _appRuntimeText = "";
    [ObservableProperty] private string _latestAppVersion = "";
    [ObservableProperty] private string _appUpdateStatusMessage = "";
    [ObservableProperty] private int _appUpdateProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckAppUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadAppUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallAppUpdate))]
    private bool _isCheckingAppUpdate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckAppUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadAppUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallAppUpdate))]
    private bool _isDownloadingAppUpdate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownloadAppUpdate))]
    private bool _isAppUpdateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownloadAppUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallAppUpdate))]
    private bool _isAppUpdateDownloaded;

    public bool CanCheckAppUpdate => !IsCheckingAppUpdate && !IsDownloadingAppUpdate;
    public bool CanDownloadAppUpdate => CanCheckAppUpdate
        && IsAppUpdateAvailable
        && !IsAppUpdateDownloaded
        && _availableAppUpdate?.InstallerDownloadUrl is not null;
    public bool CanInstallAppUpdate => !IsCheckingAppUpdate
        && !IsDownloadingAppUpdate
        && IsAppUpdateDownloaded
        && !string.IsNullOrWhiteSpace(_downloadedInstallerPath);

    partial void OnIsAppUpdateAvailableChanged(bool value) => NotifyAppUpdateActionStateChanged();
    partial void OnIsAppUpdateDownloadedChanged(bool value) => NotifyAppUpdateActionStateChanged();
    partial void OnIsCheckingAppUpdateChanged(bool value) => NotifyAppUpdateActionStateChanged();
    partial void OnIsDownloadingAppUpdateChanged(bool value) => NotifyAppUpdateActionStateChanged();

    private void NotifyAppUpdateActionStateChanged()
    {
        OnPropertyChanged(nameof(CanCheckAppUpdate));
        OnPropertyChanged(nameof(CanDownloadAppUpdate));
        OnPropertyChanged(nameof(CanInstallAppUpdate));
    }

    [RelayCommand]
    private async Task CheckAppUpdate()
    {
        IsCheckingAppUpdate = true;
        AppUpdateStatusMessage = "正在连接 GitHub 检查更新...";
        AppUpdateProgress = 0;
        IsAppUpdateDownloaded = false;
        _downloadedInstallerPath = null;

        try
        {
            var result = await _appUpdateService.CheckLatestAsync();
            _availableAppUpdate = result;
            LatestAppVersion = result.LatestVersion;
            IsAppUpdateAvailable = result.IsUpdateAvailable && result.InstallerDownloadUrl is not null;

            AppUpdateStatusMessage = IsAppUpdateAvailable
                ? $"发现新版本 v{result.LatestVersion}，可下载更新包。"
                : $"当前已是最新版本 v{result.CurrentVersion}。";
        }
        catch (Exception ex)
        {
            IsAppUpdateAvailable = false;
            LatestAppVersion = "";
            AppUpdateStatusMessage = $"检查更新失败: {ex.Message}";
        }
        finally
        {
            IsCheckingAppUpdate = false;
            NotifyAppUpdateActionStateChanged();
        }
    }

    [RelayCommand]
    private async Task DownloadAppUpdate()
    {
        if (_availableAppUpdate is null || _availableAppUpdate.InstallerDownloadUrl is null)
        {
            AppUpdateStatusMessage = "请先检查更新。";
            return;
        }

        IsDownloadingAppUpdate = true;
        AppUpdateProgress = 0;
        AppUpdateStatusMessage = "正在下载更新包...";

        try
        {
            var progress = new Progress<double>(value =>
            {
                AppUpdateProgress = (int)Math.Clamp(Math.Round(value), 0, 100);
            });
            _downloadedInstallerPath = await _appUpdateService.DownloadInstallerAsync(_availableAppUpdate, progress);
            AppUpdateProgress = 100;
            IsAppUpdateDownloaded = true;
            AppUpdateStatusMessage = $"更新包已下载: {_availableAppUpdate.InstallerFileName}";
        }
        catch (Exception ex)
        {
            IsAppUpdateDownloaded = false;
            _downloadedInstallerPath = null;
            AppUpdateStatusMessage = $"下载更新失败: {ex.Message}";
        }
        finally
        {
            IsDownloadingAppUpdate = false;
            NotifyAppUpdateActionStateChanged();
        }
    }

    [RelayCommand]
    private async Task InstallAppUpdate()
    {
        if (string.IsNullOrWhiteSpace(_downloadedInstallerPath))
        {
            AppUpdateStatusMessage = "请先下载更新包。";
            return;
        }

        AppUpdateStatusMessage = "正在保存设置并准备安装...";
        if (!await FlushPendingSaveAsync() || !await _configService.SaveAsync())
        {
            AppUpdateStatusMessage = "设置保存失败，已取消启动安装程序，请重试。";
            return;
        }

        if (!_appUpdateService.LaunchInstaller(_downloadedInstallerPath))
        {
            AppUpdateStatusMessage = "安装程序启动失败，请重新下载更新包。";
            return;
        }

        AppUpdateStatusMessage = "安装程序已启动，EasyGet 即将退出。";
        System.Windows.Application.Current?.Shutdown();
    }
}
