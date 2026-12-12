using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class SettingsViewModel
{
    private readonly TelegramDownloadService _telegramDownloadService;

    [ObservableProperty] private string _tgApiId = "";
    [ObservableProperty] private string _tgApiHash = "";
    [ObservableProperty] private string _tgPhoneNumber = "";
    [ObservableProperty] private string _tgLoginStatusText = "未登录";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTgSendCodeButton))]
    [NotifyPropertyChangedFor(nameof(ShowTgSubmitCodeButton))]
    private bool _showTgCodeInput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTgSubmitCodeButton))]
    private bool _showTgPasswordInput;

    [ObservableProperty] private string _tgVerificationCode = "";
    [ObservableProperty] private string _tgTwoFactorPassword = "";
    [ObservableProperty] private string _tgStatusMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOperateTg))]
    private bool _isTgOperating;

    public bool ShowTgSendCodeButton => !ShowTgCodeInput;
    public bool ShowTgSubmitCodeButton => ShowTgCodeInput && !ShowTgPasswordInput;
    public bool CanOperateTg => !IsTgOperating;

    [RelayCommand]
    private async Task SendTgCode()
    {
        if (string.IsNullOrWhiteSpace(TgApiId) || string.IsNullOrWhiteSpace(TgApiHash) || string.IsNullOrWhiteSpace(TgPhoneNumber))
        {
            TgStatusMessage = "请填写完整的 API ID、API Hash 和手机号";
            return;
        }

        IsTgOperating = true;
        TgStatusMessage = "正在发送验证码...";
        ShowTgCodeInput = false;
        ShowTgPasswordInput = false;

        try
        {
            var result = await _telegramDownloadService.SendCodeAsync(TgPhoneNumber.Trim(), TgApiId.Trim(), TgApiHash.Trim());
            if (result == "verification_code")
            {
                ShowTgCodeInput = true;
                TgStatusMessage = "验证码发送成功，请输入收到的验证码";
            }
            else if (result == "password")
            {
                ShowTgCodeInput = true;
                ShowTgPasswordInput = true;
                TgStatusMessage = "请输入验证码及两步验证密码";
            }
            else if (result == null)
            {
                TgStatusMessage = "登录成功！";
                await RefreshTgStatusAsync();
            }
            else
            {
                TgStatusMessage = $"未知的登录状态响应: {result}";
            }
        }
        catch (Exception ex)
        {
            TgStatusMessage = $"发送验证码失败: {ex.Message}";
        }
        finally
        {
            IsTgOperating = false;
        }
    }

    [RelayCommand]
    private async Task SubmitTgCode()
    {
        if (string.IsNullOrWhiteSpace(TgVerificationCode))
        {
            TgStatusMessage = "请输入验证码";
            return;
        }

        IsTgOperating = true;
        TgStatusMessage = "正在提交验证码...";

        try
        {
            var result = await _telegramDownloadService.SubmitCodeAsync(TgVerificationCode.Trim());
            if (result == "password")
            {
                ShowTgPasswordInput = true;
                TgStatusMessage = "该账号开启了两步验证，请输入两步验证密码";
            }
            else if (result == null)
            {
                TgStatusMessage = "登录绑定成功！";
                ShowTgCodeInput = false;
                ShowTgPasswordInput = false;
                TgVerificationCode = "";
                TgTwoFactorPassword = "";
                await RefreshTgStatusAsync();
            }
            else
            {
                TgStatusMessage = $"登录遇到后续要求: {result}";
            }
        }
        catch (Exception ex)
        {
            TgStatusMessage = $"提交验证码失败: {ex.Message}";
        }
        finally
        {
            IsTgOperating = false;
        }
    }

    [RelayCommand]
    private async Task SubmitTgPassword()
    {
        if (string.IsNullOrWhiteSpace(TgTwoFactorPassword))
        {
            TgStatusMessage = "请输入两步验证密码";
            return;
        }

        IsTgOperating = true;
        TgStatusMessage = "正在提交密码...";

        try
        {
            var result = await _telegramDownloadService.SubmitPasswordAsync(TgTwoFactorPassword.Trim());
            if (result == null)
            {
                TgStatusMessage = "两步验证成功，已完成登录绑定！";
                ShowTgCodeInput = false;
                ShowTgPasswordInput = false;
                TgVerificationCode = "";
                TgTwoFactorPassword = "";
                await RefreshTgStatusAsync();
            }
            else
            {
                TgStatusMessage = $"登录失败，继续提示: {result}";
            }
        }
        catch (Exception ex)
        {
            TgStatusMessage = $"提交密码失败: {ex.Message}";
        }
        finally
        {
            IsTgOperating = false;
        }
    }

    [RelayCommand]
    private async Task ConfirmTgLogOut()
    {
        if (ConfirmFunc?.Invoke(
                "确定要移除本机保存的 Telegram 登录会话吗？",
                "移除 Telegram 会话") != true)
        {
            return;
        }

        await TgLogOut();
    }

    [RelayCommand]
    private async Task TgLogOut()
    {
        IsTgOperating = true;
        TgStatusMessage = "正在退出登录...";
        try
        {
            await _telegramDownloadService.LogOutAsync();
            TgStatusMessage = "已成功注销绑定。";
            ShowTgCodeInput = false;
            ShowTgPasswordInput = false;
            TgVerificationCode = "";
            TgTwoFactorPassword = "";
            await RefreshTgStatusAsync();
        }
        catch (Exception ex)
        {
            TgStatusMessage = $"退出登录失败: {ex.Message}";
        }
        finally
        {
            IsTgOperating = false;
        }
    }

    public async Task RefreshTgStatusAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(TgApiId) || string.IsNullOrWhiteSpace(TgApiHash) || string.IsNullOrWhiteSpace(TgPhoneNumber))
            {
                TgLoginStatusText = "未配置凭证";
                return;
            }

            var result = await _telegramDownloadService.CheckLoginStatusAsync();
            if (result == null)
            {
                TgLoginStatusText = "已登录已绑定";
            }
            else
            {
                TgLoginStatusText = $"未登录 (待输入: {result})";
            }
        }
        catch (Exception ex)
        {
            TgLoginStatusText = "未登录";
            System.Diagnostics.Debug.WriteLine($"[SettingsViewModel] RefreshTgStatusAsync failed: {ex.Message}");
        }
    }
}
