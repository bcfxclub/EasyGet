using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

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

        IsDataManagementOperating = true;
        DataManagementStatusMessage = "正在创建脱敏备份...";
        try
        {
            var preview = await _userDataBackupService.CreateBackupAsync(dialog.FileName);
            DataManagementStatusMessage = $"备份完成：{preview.HistoryRecordCount} 条历史记录。";
        }
        catch (Exception ex)
        {
            DataManagementStatusMessage = $"备份失败：{ex.Message}";
        }
        finally
        {
            IsDataManagementOperating = false;
        }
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

        var validation = await _userDataBackupService.ValidateBackupAsync(dialog.FileName);
        if (!validation.IsValid || validation.Preview is null)
        {
            DataManagementStatusMessage = "备份校验失败：" + string.Join("；", validation.Errors);
            return;
        }

        if (ConfirmFunc?.Invoke(
                $"将恢复 {validation.Preview.HistoryRecordCount} 条历史记录和非敏感设置。\n当前 Cookie、登录会话和 Telegram 凭据不会被覆盖。是否继续？",
                "恢复用户数据") != true)
        {
            return;
        }

        IsDataManagementOperating = true;
        DataManagementStatusMessage = "正在校验并恢复备份...";
        try
        {
            await _userDataBackupService.RestoreBackupAsync(dialog.FileName);
            DataManagementStatusMessage = "恢复完成，请重启 EasyGet 载入数据。";
        }
        catch (Exception ex)
        {
            DataManagementStatusMessage = $"恢复失败：{ex.Message}";
        }
        finally
        {
            IsDataManagementOperating = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageUserData))]
    private async Task CreateSupportBundle()
    {
        IsDataManagementOperating = true;
        DataManagementStatusMessage = "正在收集并脱敏诊断信息...";
        try
        {
            var bundlePath = await _supportBundleService.CreateAsync(
                _appUpdateService.CurrentVersion,
                new Dictionary<string, string>
                {
                    ["runtime"] = _appUpdateService.RuntimeDescription,
                    ["yt-dlp"] = YtDlpVersion,
                    ["ffmpeg"] = FfmpegVersion
                });
            DataManagementStatusMessage = $"诊断包已生成：{bundlePath}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{bundlePath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            DataManagementStatusMessage = $"诊断包生成失败：{ex.Message}";
        }
        finally
        {
            IsDataManagementOperating = false;
        }
    }
}
