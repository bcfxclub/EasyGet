using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class SettingsViewModel
{
    private readonly EnvironmentService _envService;

    private readonly IDouyinSidecarHealthService _douyinSidecarHealthService;

    private DateTimeOffset? _lastToolUpdateCheckUtc;
    private string? _ytDlpLatestError;
    private string? _ffmpegLatestError;
    private bool _environmentHasBeenChecked;
    private string? _ytDlpDetectionError;
    private string? _ffmpegDetectionError;

    [ObservableProperty] private bool _ytDlpFound;
    [ObservableProperty] private string _ytDlpVersion = "";
    [ObservableProperty] private string _ytDlpLatestVersion = "";
    [ObservableProperty] private string _ytDlpVersionSummary = "";
    [ObservableProperty] private bool _ytDlpUpdateAvailable;
    [ObservableProperty] private bool _ffmpegFound;
    [ObservableProperty] private string _ffmpegVersion = "";
    [ObservableProperty] private string _ffmpegLatestVersion = "";
    [ObservableProperty] private string _ffmpegVersionSummary = "";
    [ObservableProperty] private bool _ffmpegUpdateAvailable;
    [ObservableProperty] private bool _isCheckingEnv;
    [ObservableProperty] private bool _isCheckingToolUpdates;
    [ObservableProperty] private string _douyinSidecarHealthText = "抖音 sidecar 未检测";
    [ObservableProperty] private bool _isDouyinSidecarAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckDouyinSidecarHealth))]
    private bool _isCheckingDouyinSidecar;

    [ObservableProperty] private bool _isUpdatingYtDlp;
    [ObservableProperty] private bool _isUpdatingFfmpeg;
    [ObservableProperty] private string _updateStatusMessage = "";
    [ObservableProperty] private bool _isInstallingTools;
    [ObservableProperty] private string _installStatusStage = "";
    [ObservableProperty] private string _installStatusMessage = "";

    public bool CanCheckEnvironment => !IsCheckingEnv
        && !IsInstallingTools
        && !IsUpdatingYtDlp
        && !IsUpdatingFfmpeg;
    public bool CanInstallMissingTools => CanCheckEnvironment && (!YtDlpFound || !FfmpegFound);
    public bool CanCheckToolUpdates => CanCheckEnvironment;
    public bool CanUpdateYtDlp => CanCheckEnvironment;
    public bool CanUpdateFfmpeg => CanCheckEnvironment;
    public bool CanCheckDouyinSidecarHealth => !IsCheckingDouyinSidecar;

    public void RefreshEnvironmentStatus()
    {
        var status = _envService.Status;
        _environmentHasBeenChecked = status.HasBeenChecked;
        _ytDlpDetectionError = status.YtDlpError;
        _ffmpegDetectionError = status.FfmpegError;
        YtDlpFound = status.YtDlpFound;
        YtDlpVersion = status.YtDlpVersion;
        FfmpegFound = status.FfmpegFound;
        FfmpegVersion = status.FfmpegVersion;
        RefreshToolVersionSummaries();
    }

    [RelayCommand]
    private async Task CheckEnvironment()
    {
        IsCheckingEnv = true;
        try
        {
            await _envService.CheckEnvironmentAsync();
            RefreshEnvironmentStatus();
        }
        finally
        {
            IsCheckingEnv = false;
        }

        UpdateStatusMessage = _envService.Status.IsReady
            ? "本地组件已就绪。"
            : string.Join(Environment.NewLine, new[]
                {
                    _envService.Status.YtDlpError,
                    _envService.Status.FfmpegError
                }.Where(error => !string.IsNullOrWhiteSpace(error)));
    }

    [RelayCommand]
    private Task CheckToolUpdates()
        => CheckToolUpdatesCoreAsync(force: true);

    [RelayCommand]
    private async Task CheckDouyinSidecarHealth()
    {
        IsCheckingDouyinSidecar = true;
        DouyinSidecarHealthText = "正在检测抖音 sidecar...";
        try
        {
            var result = await _douyinSidecarHealthService.CheckHealthAsync();
            IsDouyinSidecarAvailable = result.IsAvailable;
            DouyinSidecarHealthText = result.StatusText;
        }
        catch (Exception ex)
        {
            IsDouyinSidecarAvailable = false;
            DouyinSidecarHealthText = $"抖音 sidecar 异常 · {ex.Message}";
        }
        finally
        {
            IsCheckingDouyinSidecar = false;
        }
    }

    [RelayCommand]
    private async Task InstallMissingTools()
    {
        IsInstallingTools = true;
        InstallStatusMessage = "";
        try
        {
            await _envService.InstallMissingToolsAsync(new Progress<string>(s => InstallStatusMessage = s));
            RefreshEnvironmentStatus();
            RefreshToolUpdateAvailability();
        }
        catch (Exception ex)
        {
            InstallStatusMessage = $"安装失败: {ex.Message}";
        }
        finally
        {
            IsInstallingTools = false;
        }
    }

    [RelayCommand]
    private async Task UpdateYtDlp()
    {
        IsUpdatingYtDlp = true;
        UpdateStatusMessage = "";
        try
        {
            await _envService.UpdateYtDlpAsync(new Progress<string>(s => UpdateStatusMessage = s));
            RefreshEnvironmentStatus();
            RefreshToolUpdateAvailability();
        }
        finally
        {
            IsUpdatingYtDlp = false;
        }
    }

    [RelayCommand]
    private async Task UpdateFfmpeg()
    {
        IsUpdatingFfmpeg = true;
        UpdateStatusMessage = "";
        try
        {
            await _envService.UpdateFfmpegAsync(new Progress<string>(s => UpdateStatusMessage = s));
            RefreshEnvironmentStatus();
            RefreshToolUpdateAvailability();
        }
        finally
        {
            IsUpdatingFfmpeg = false;
        }
    }

    partial void OnYtDlpFoundChanged(bool value) => NotifyEnvironmentActionStateChanged();
    partial void OnFfmpegFoundChanged(bool value) => NotifyEnvironmentActionStateChanged();
    partial void OnIsCheckingEnvChanged(bool value) => NotifyEnvironmentActionStateChanged();
    partial void OnIsCheckingToolUpdatesChanged(bool value) => NotifyEnvironmentActionStateChanged();
    partial void OnIsInstallingToolsChanged(bool value)
    {
        RefreshInstallStatusStage();
        NotifyEnvironmentActionStateChanged();
    }
    partial void OnIsUpdatingYtDlpChanged(bool value) => NotifyEnvironmentActionStateChanged();
    partial void OnIsUpdatingFfmpegChanged(bool value) => NotifyEnvironmentActionStateChanged();
    partial void OnInstallStatusMessageChanged(string value) => RefreshInstallStatusStage();

    private void NotifyEnvironmentActionStateChanged()
    {
        OnPropertyChanged(nameof(CanCheckEnvironment));
        OnPropertyChanged(nameof(CanInstallMissingTools));
        OnPropertyChanged(nameof(CanCheckToolUpdates));
        OnPropertyChanged(nameof(CanUpdateYtDlp));
        OnPropertyChanged(nameof(CanUpdateFfmpeg));
    }

    private void RefreshInstallStatusStage()
    {
        InstallStatusStage = DescribeInstallStatusStage(InstallStatusMessage, IsInstallingTools);
    }

    private async Task CheckToolUpdatesCoreAsync(bool force)
    {
        if (IsCheckingToolUpdates || IsInstallingTools || IsUpdatingYtDlp || IsUpdatingFfmpeg || IsCheckingEnv)
            return;
        if (!force
            && _lastToolUpdateCheckUtc is { } last
            && DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(5))
        {
            return;
        }

        IsCheckingToolUpdates = true;
        try
        {
            var results = await _envService.CheckToolUpdatesAsync(
                new Progress<string>(message => UpdateStatusMessage = message));
            ApplyToolUpdateCheckResults(results);
            _lastToolUpdateCheckUtc = DateTimeOffset.UtcNow;
        }
        catch (Exception ex)
        {
            UpdateStatusMessage = $"检查组件更新失败: {ex.Message}";
        }
        finally
        {
            IsCheckingToolUpdates = false;
        }
    }

    private void ApplyToolUpdateCheckResults(IReadOnlyList<ToolUpdateCheckResult> results)
    {
        RefreshEnvironmentStatus();
        foreach (var result in results)
        {
            if (result.ToolName == "yt-dlp")
            {
                YtDlpLatestVersion = result.LatestVersion ?? "";
                YtDlpUpdateAvailable = result.IsUpdateAvailable;
                _ytDlpLatestError = result.ErrorMessage;
            }
            else if (result.ToolName == "ffmpeg")
            {
                FfmpegLatestVersion = result.LatestVersion ?? "";
                FfmpegUpdateAvailable = result.IsUpdateAvailable;
                _ffmpegLatestError = result.ErrorMessage;
            }
        }

        RefreshToolVersionSummaries();
    }

    private void RefreshToolUpdateAvailability()
    {
        YtDlpUpdateAvailable = EnvironmentService.IsToolUpdateAvailable(
            YtDlpFound ? YtDlpVersion : "",
            YtDlpLatestVersion);
        FfmpegUpdateAvailable = EnvironmentService.IsToolUpdateAvailable(
            FfmpegFound ? FfmpegVersion : "",
            FfmpegLatestVersion);
        RefreshToolVersionSummaries();
    }

    private void RefreshToolVersionSummaries()
    {
        YtDlpVersionSummary = FormatToolVersionSummary(
            YtDlpFound,
            YtDlpVersion,
            YtDlpLatestVersion,
            _ytDlpLatestError, _environmentHasBeenChecked, _ytDlpDetectionError);
        FfmpegVersionSummary = FormatToolVersionSummary(
            FfmpegFound,
            FfmpegVersion,
            FfmpegLatestVersion,
            _ffmpegLatestError, _environmentHasBeenChecked, _ffmpegDetectionError);
    }

    internal static string FormatToolVersionSummary(
        bool found,
        string? currentVersion,
        string? latestVersion,
        string? errorMessage,
        bool hasBeenChecked = true,
        string? detectionError = null)
    {
        if (!hasBeenChecked && !found)
            return "未检测";
        if (!found && !string.IsNullOrWhiteSpace(detectionError))
            return $"已找到文件，但检测失败 · {detectionError}";
        var currentText = found && !string.IsNullOrWhiteSpace(currentVersion)
            ? currentVersion.Trim()
            : "未安装";
        if (!string.IsNullOrWhiteSpace(latestVersion))
        {
            if (!found)
                return $"未安装 · 最新 {latestVersion}";
            return EnvironmentService.IsToolUpdateAvailable(currentVersion, latestVersion)
                ? $"{currentText} · 有新版本 {latestVersion}"
                : $"{currentText} · 已是最新";
        }

        return string.IsNullOrWhiteSpace(errorMessage)
            ? currentText
            : $"{currentText} · 未能获取最新版本";
    }

    internal static string DescribeInstallStatusStage(string message, bool isInstalling)
    {
        if (string.IsNullOrWhiteSpace(message))
            return isInstalling ? "检测中" : "";

        if (message.Contains("失败", StringComparison.OrdinalIgnoreCase)
            || message.Contains("未完成", StringComparison.OrdinalIgnoreCase))
            return "失败";

        if (message.Contains("下载中", StringComparison.OrdinalIgnoreCase))
            return "下载中";

        if (message.Contains("解压", StringComparison.OrdinalIgnoreCase))
            return "解压中";

        if (message.Contains("安装完成", StringComparison.OrdinalIgnoreCase)
            || message.Contains("环境已就绪", StringComparison.OrdinalIgnoreCase))
            return "完成";

        if (message.Contains("正在安装", StringComparison.OrdinalIgnoreCase))
            return "准备安装";

        return isInstalling ? "处理中" : "";
    }
}
