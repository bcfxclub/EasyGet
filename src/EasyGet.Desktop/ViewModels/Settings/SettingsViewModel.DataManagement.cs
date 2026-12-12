namespace EasyGet.ViewModels;

public partial class SettingsViewModel
{
    private readonly SupportBundleService _supportBundleService;
    private readonly UserDataBackupService _userDataBackupService;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManageUserData))]
    private bool _isDataManagementOperating;
    [ObservableProperty] private string _dataManagementStatusMessage = "";

    public bool CanManageUserData => !IsDataManagementOperating;

    partial void OnIsDataManagementOperatingChanged(bool value)
    {
        CreateDataBackupCommand.NotifyCanExecuteChanged();
        RestoreDataBackupCommand.NotifyCanExecuteChanged();
        CreateSupportBundleCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanManageUserData))]
    private async Task CreateDataBackup()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "备份 EasyGet 用户数据",
            Filter = "EasyGet 备份 (*.zip)|*.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            FileName = $"EasyGet-backup-{DateTime.Now:yyyyMMdd-HHmm}.zip"
        };
        if (dialog.ShowDialog() != true)
            return;

        await ManageDataAsync("备份", "正在创建脱敏备份...", async () =>
        {
            var preview = await _userDataBackupService.CreateBackupAsync(dialog.FileName);
            return $"备份完成：{preview.HistoryRecordCount} 条历史记录。";
        });
    }

    [RelayCommand(CanExecute = nameof(CanManageUserData))]
    private async Task RestoreDataBackup()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "恢复 EasyGet 用户数据",
            Filter = "EasyGet 备份 (*.zip)|*.zip",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;

        await ManageDataAsync("恢复", "正在校验并恢复备份...", async () =>
        {
            var validation = await _userDataBackupService.ValidateBackupAsync(dialog.FileName);
            if (!validation.IsValid || validation.Preview is null)
                return "备份校验失败：" + string.Join("；", validation.Errors);
            if (ConfirmFunc?.Invoke(
                $"将恢复 {validation.Preview.HistoryRecordCount} 条历史记录和非敏感设置。\n当前 Cookie、登录会话和 Telegram 凭据不会被覆盖。是否继续？",
                "恢复用户数据") != true)
                return "已取消恢复。";

            await RestoreBackupFileAsync(dialog.FileName);
            return "设置已恢复，请重启 EasyGet 重新载入下载历史。";
        });
    }

    internal async Task RestoreBackupFileAsync(string path, CancellationToken token = default)
    {
        if (!await FlushPendingSaveAsync())
            throw new IOException("无法保存当前设置，已停止恢复。");

        await _userDataBackupService.RestoreWithConfigAsync(path, _configService, token);
        var settings = _configService.Config;
        SyncNormalizedSettings(settings);
        _downloadManager.UpdateConcurrencyLimit(settings.MaxConcurrentDownloads);
        ThemeManager.ApplyTheme(settings.ThemeColor);
        EventDelivery.Raise(SettingsSaved);
    }

    [RelayCommand(CanExecute = nameof(CanManageUserData))]
    private Task CreateSupportBundle()
        => ManageDataAsync("诊断包生成", "正在收集并脱敏诊断信息...", async () =>
        {
            var bundlePath = await _supportBundleService.CreateAsync(
                _appUpdateService.CurrentVersion,
                new Dictionary<string, string>
                {
                    ["runtime"] = _appUpdateService.RuntimeDescription,
                    ["yt-dlp"] = YtDlpVersion,
                    ["ffmpeg"] = FfmpegVersion
                });
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{bundlePath}\"",
                UseShellExecute = true
            });
            return $"诊断包已生成：{bundlePath}";
        });

    private async Task ManageDataAsync(string operation, string progress, Func<Task<string>> work)
    {
        IsDataManagementOperating = true;
        DataManagementStatusMessage = progress;
        try { DataManagementStatusMessage = await work(); }
        catch (Exception ex) { DataManagementStatusMessage = $"{operation}失败：{SensitiveText.Redact(ex.Message)}"; }
        finally { IsDataManagementOperating = false; }
    }
}
