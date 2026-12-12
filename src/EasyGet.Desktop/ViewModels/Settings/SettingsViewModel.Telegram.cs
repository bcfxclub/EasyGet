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

    private bool HasTgCredentials => !string.IsNullOrWhiteSpace(TgApiId)
        && !string.IsNullOrWhiteSpace(TgApiHash) && !string.IsNullOrWhiteSpace(TgPhoneNumber);

    [RelayCommand]
    private Task SendTgCode()
    {
        if (!HasTgCredentials)
            return ShowTgError("请填写完整的 API ID、API Hash 和手机号");

        ShowTgCodeInput = ShowTgPasswordInput = false;
        return RunTelegramOperation("发送验证码", "登录成功！",
            () => _telegramDownloadService.SendCodeAsync(TgPhoneNumber.Trim(), TgApiId.Trim(), TgApiHash.Trim()));
    }

    [RelayCommand]
    private Task SubmitTgCode() => string.IsNullOrWhiteSpace(TgVerificationCode)
        ? ShowTgError("请输入验证码")
        : RunTelegramOperation("提交验证码", "登录绑定成功！",
            () => _telegramDownloadService.SubmitCodeAsync(TgVerificationCode.Trim()));

    [RelayCommand]
    private Task SubmitTgPassword() => string.IsNullOrWhiteSpace(TgTwoFactorPassword)
        ? ShowTgError("请输入两步验证密码")
        : RunTelegramOperation("提交密码", "两步验证成功，已完成登录绑定！",
            () => _telegramDownloadService.SubmitPasswordAsync(TgTwoFactorPassword.Trim()));

    [RelayCommand]
    private Task ConfirmTgLogOut()
        => ConfirmFunc?.Invoke("确定要移除本机保存的 Telegram 登录会话吗？", "移除 Telegram 会话") == true
            ? TgLogOut() : Task.CompletedTask;

    [RelayCommand]
    private Task TgLogOut() => RunTelegramOperation("退出登录", "已成功注销绑定。", async () =>
    {
        await _telegramDownloadService.LogOutAsync();
        return null;
    });

    private Task ShowTgError(string message)
    {
        TgStatusMessage = message;
        return Task.CompletedTask;
    }

    private async Task RunTelegramOperation(string action, string success, Func<Task<string?>> execute)
    {
        if (IsTgOperating)
            return;
        IsTgOperating = true;
        TgStatusMessage = $"正在{action}...";
        try
        {
            switch (await execute())
            {
                case null:
                    ShowTgCodeInput = ShowTgPasswordInput = false;
                    TgVerificationCode = TgTwoFactorPassword = "";
                    TgStatusMessage = success;
                    await RefreshTgStatusAsync();
                    break;
                case "verification_code":
                    ShowTgCodeInput = true;
                    ShowTgPasswordInput = false;
                    TgStatusMessage = "验证码发送成功，请输入收到的验证码";
                    break;
                case "password":
                    ShowTgCodeInput = ShowTgPasswordInput = true;
                    TgStatusMessage = "该账号开启了两步验证，请输入两步验证密码";
                    break;
                default:
                    TgStatusMessage = "登录遇到未识别的后续要求，请重新登录。";
                    break;
            }
        }
        catch (Exception ex)
        {
            TgStatusMessage = $"{action}失败: {SensitiveText.Redact(ex.Message)}";
        }
        finally { IsTgOperating = false; }
    }

    public async Task RefreshTgStatusAsync()
    {
        try
        {
            TgLoginStatusText = !HasTgCredentials ? "未配置凭证"
                : await _telegramDownloadService.CheckLoginStatusAsync() is { } next
                    ? $"未登录 (待输入: {next})" : "已登录已绑定";
        }
        catch (Exception ex)
        {
            TgLoginStatusText = "未登录";
            System.Diagnostics.Debug.WriteLine($"[Telegram] Status check failed: {ex.GetType().Name}");
        }
    }
}
