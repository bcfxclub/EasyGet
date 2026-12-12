using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using EasyGet.Services.Cookies;

namespace EasyGet.ViewModels;

public partial class SettingsViewModel
{
    private static readonly TimeSpan BrowserLoginDetectionTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan BrowserLoginDetectionInterval = TimeSpan.FromSeconds(2);

    private readonly IBrowserProfileDiscoveryService _cookieProfiles;
    private readonly ICookieHealthStore _cookieHealthStore;
    private readonly IManagedLoginSessionService _managedLogin;
    private readonly IDefaultBrowserLauncher _defaultBrowserLauncher;
    private readonly IBrowserCookieLoginDetector _browserLoginDetector;
    private readonly CookieAcquisitionCoordinator? _cookieCoordinator;
    private readonly PlatformCookieVault _cookieVault;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _browserLoginCancellations =
        new(StringComparer.Ordinal);

    private int _lastDiscoveredBrowserProfileCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DouyinCookieHealthText))]
    private string _cookieContent = "";

    [ObservableProperty] private bool _smartCookieEnabled = true;
    [ObservableProperty] private bool _agentUseLocalSessions = true;
    [ObservableProperty] private string _legacyCookiePlatform = "";
    [ObservableProperty] private string _manualCookieValidationMessage = "";
    [ObservableProperty] private string _manualCookieStatusText = "未配置 Cookie";
    [ObservableProperty] private bool _isManualCookieMessageSuccess;
    [ObservableProperty] private string _cookieStatusSummary = "尚未检测本机登录状态";
    [ObservableProperty] private bool _isRefreshingCookieStatus;

    public ObservableCollection<CookiePlatformStatusItem> CookiePlatformStatuses { get; } = [];
    public IReadOnlyList<MediaPlatformDefinition> CookiePlatformOptions =>
        MediaPlatformResolver.KnownPlatforms;

    [RelayCommand]
    private async Task RefreshCookieStatus(CancellationToken cancellationToken)
    {
        if (IsRefreshingCookieStatus)
            return;

        IsRefreshingCookieStatus = true;
        try
        {
            var profiles = await Task.Run(_cookieProfiles.Discover, cancellationToken);
            var platforms = MediaPlatformResolver.KnownPlatforms;
            var detection = await _browserLoginDetector.DetectAsync(
                profiles,
                platforms,
                cancellationToken);
            var presenter = new CookiePlatformStatusPresenter(
                _cookieHealthStore.Snapshot(),
                detection,
                profiles.Count);
            _lastDiscoveredBrowserProfileCount = profiles.Count;
            EnsurePlatformRows();
            var verifiedPlatforms = CookiePlatformStatuses.Count(presenter.Apply);
            UpdateCookieStatusSummary(
                profiles.Count,
                detection.AuthenticatedProfiles.Count,
                verifiedPlatforms);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CookieStatusSummary = "登录状态检测已取消";
        }
        catch (Exception)
        {
            CookieStatusSummary = "登录状态检测失败，请稍后重试";
        }
        finally
        {
            IsRefreshingCookieStatus = false;
        }
    }

    private void EnsurePlatformRows()
    {
        var keys = CookiePlatformStatuses.Select(row => row.StorageKey).ToHashSet(StringComparer.Ordinal);
        foreach (var platform in CookiePlatformOptions)
            if (keys.Add(platform.StorageKey))
                CookiePlatformStatuses.Add(new CookiePlatformStatusItem
                {
                    PlatformId = platform.Id,
                    StorageKey = platform.StorageKey,
                    DisplayName = platform.DisplayName
                });
    }

    private static MediaPlatformDefinition? GetPlatform(CookiePlatformStatusItem item)
        => MediaPlatformResolver.KnownPlatforms.FirstOrDefault(platform => platform.StorageKey == item.StorageKey);

    private static void SetSessionStatus(CookiePlatformStatusItem item, bool available, string message)
    {
        item.IsAvailable = item.HasAuthenticatedSession = available;
        item.NeedsLogin = !available;
        item.StatusText = message;
    }

    private void UpdateCookieStatusSummary(
        int profileCount,
        int detectedPlatformCount,
        int verifiedPlatformCount) => CookieStatusSummary = profileCount == 0
            ? $"未发现受支持浏览器配置 · 检测到 {detectedPlatformCount} 个平台登录 · {verifiedPlatformCount} 个平台近期下载验证"
            : $"发现 {profileCount} 个浏览器配置 · 检测到 {detectedPlatformCount} 个平台登录 · {verifiedPlatformCount} 个平台近期下载验证";

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoginPlatform(CookiePlatformStatusItem? item)
    {
        if (item is null || item.IsOperating)
            return;

        var platform = GetPlatform(item);
        if (platform is null)
        {
            item.StatusText = "平台定义不可用，请更新 EasyGet";
            return;
        }

        using var loginCancellation = new CancellationTokenSource();
        if (!_browserLoginCancellations.TryAdd(item.StorageKey, loginCancellation))
            return;

        using var timeoutCancellation = new CancellationTokenSource(BrowserLoginDetectionTimeout);
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            loginCancellation.Token,
            timeoutCancellation.Token);
        var cancellationToken = operationCancellation.Token;
        item.IsOperating = true;
        item.StatusText = "正在打开系统默认浏览器...";
        var browserOpened = false;
        try
        {
            await _defaultBrowserLauncher.OpenAsync(platform.LoginUri, cancellationToken);
            browserOpened = true;
            item.IsAvailable = false;
            item.IsDetected = false;
            item.HasAuthenticatedSession = false;
            item.NeedsLogin = false;
            item.StatusText = "已打开系统默认浏览器 · 请完成登录，EasyGet 正在自动检测（最多 3 分钟）";

            var waitResult = await WaitForBrowserLoginAsync(platform, item, cancellationToken);
            _lastDiscoveredBrowserProfileCount = Math.Max(
                _lastDiscoveredBrowserProfileCount,
                waitResult.DiscoveredProfileCount);
            if (waitResult.Profile is not null)
            {
                item.IsDetected = true;
                item.HasAuthenticatedSession = true;
                item.NeedsLogin = false;
                item.StatusText = $"已检测到 {waitResult.Profile.BrowserName} 登录状态 · 下载时将优先读取此配置";
                UpdateCookieStatusSummary(
                    _lastDiscoveredBrowserProfileCount,
                    CookiePlatformStatuses.Count(status => status.IsDetected),
                    CookiePlatformStatuses.Count(status => status.IsAvailable));
                return;
            }

            item.IsDetected = false;
            item.HasAuthenticatedSession = false;
            item.NeedsLogin = waitResult.AnyReadableProfile;
            item.StatusText = waitResult.AnyUnreadableProfile
                ? "未能读取正在使用的浏览器 Cookie · 请关闭浏览器后重新扫描，或使用兼容登录"
                : waitResult.AnyReadableProfile
                    ? "暂未检测到该平台登录 Cookie · 完成登录后点击上方“重新扫描”"
                    : "未发现可读取的浏览器 Cookie · 可尝试兼容登录";
        }
        catch (OperationCanceledException) when (loginCancellation.IsCancellationRequested)
        {
            item.StatusText = browserOpened
                ? "已停止自动检测 · 浏览器中已完成的登录不受影响"
                : "打开浏览器操作已取消";
        }
        catch (OperationCanceledException) when (timeoutCancellation.IsCancellationRequested)
        {
            item.StatusText = browserOpened
                ? "自动检测已结束 · 请关闭浏览器后重新扫描，或使用兼容登录"
                : "打开系统默认浏览器超时，请重试";
        }
        catch (Exception)
        {
            item.StatusText = browserOpened
                ? "系统浏览器已打开，但自动检测失败 · 完成登录后点击上方“刷新”"
                : "无法打开系统默认浏览器，请检查 Windows 默认应用设置";
        }
        finally
        {
            _browserLoginCancellations.TryRemove(item.StorageKey, out _);
            item.IsOperating = false;
        }
    }

    [RelayCommand]
    private void CancelPlatformLogin(CookiePlatformStatusItem? item)
    {
        if (item is null
            || !_browserLoginCancellations.TryGetValue(item.StorageKey, out var cancellation))
        {
            return;
        }

        item.StatusText = "正在停止自动检测...";
        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The detection completed between the dictionary lookup and cancellation.
        }
    }

    private async Task<BrowserLoginWaitResult> WaitForBrowserLoginAsync(
        MediaPlatformDefinition platform,
        CookiePlatformStatusItem item,
        CancellationToken cancellationToken)
    {
        var deadlineUtc = DateTime.UtcNow + BrowserLoginDetectionTimeout;
        var discoveredProfileCount = 0;
        var anyReadableProfile = false;
        var anyUnreadableProfile = false;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var profiles = await Task.Run(_cookieProfiles.Discover, cancellationToken);
            discoveredProfileCount = Math.Max(discoveredProfileCount, profiles.Count);
            var detection = await _browserLoginDetector.DetectAsync(
                profiles,
                [platform],
                cancellationToken);
            anyReadableProfile |= detection.ReadableProfileCount > 0;
            anyUnreadableProfile |= detection.UnreadableProfileCount > 0;
            if (detection.TryGetProfile(platform.StorageKey, out var profile))
            {
                return new BrowserLoginWaitResult(
                    profile,
                    discoveredProfileCount,
                    anyReadableProfile,
                    anyUnreadableProfile);
            }

            item.StatusText = detection.UnreadableProfileCount > 0
                ? "浏览器 Cookie 正被占用 · 完成登录后请关闭浏览器，EasyGet 将继续检测"
                : "正在等待浏览器登录 · EasyGet 每 2 秒自动检测一次";

            var remaining = deadlineUtc - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            await Task.Delay(
                remaining < BrowserLoginDetectionInterval
                    ? remaining
                    : BrowserLoginDetectionInterval,
                cancellationToken);
        }
        while (DateTime.UtcNow < deadlineUtc);

        return new BrowserLoginWaitResult(
            null,
            discoveredProfileCount,
            anyReadableProfile,
            anyUnreadableProfile);
    }

    private sealed record BrowserLoginWaitResult(
        BrowserProfile? Profile,
        int DiscoveredProfileCount,
        bool AnyReadableProfile,
        bool AnyUnreadableProfile);

    [RelayCommand]
    private async Task CompatibleLoginPlatform(
        CookiePlatformStatusItem? item,
        CancellationToken cancellationToken)
    {
        if (item is null || item.IsOperating)
            return;

        var platform = GetPlatform(item);
        if (platform is null)
        {
            item.StatusText = "平台定义不可用，请更新 EasyGet";
            return;
        }

        item.IsOperating = true;
        item.StatusText = "正在打开 EasyGet 兼容登录窗口...";
        try
        {
            var cookies = await _managedLogin.GetCookiesAsync(platform, cancellationToken);
            var scopedLines = CookieFileSerializer.BuildScopedLines(cookies, platform);
            if (scopedLines.Count <= 3)
            {
                await _cookieHealthStore.RecordFailureAsync(
                    platform.StorageKey,
                    CookieSourceKind.ManagedSession,
                    profile: null,
                    CookieFailureCategory.AuthenticationRequired,
                    cancellationToken);
                SetSessionStatus(item, false, "未完成兼容登录；系统浏览器登录状态不受影响");
                return;
            }

            await _cookieVault.SaveAsync(
                platform.StorageKey,
                string.Join(Environment.NewLine, scopedLines),
                cancellationToken);
            await _cookieHealthStore.RecordSuccessAsync(
                platform.StorageKey,
                CookieSourceKind.ManagedSession,
                profile: null,
                cancellationToken);
            SetSessionStatus(item, true, "兼容登录成功 · Cookie 已加密保存");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            item.StatusText = "兼容登录已取消";
        }
        catch (Exception)
        {
            SetSessionStatus(item, false, "兼容登录失败，请重试或检查 WebView2 运行环境");
        }
        finally
        {
            item.IsOperating = false;
        }
    }

    [RelayCommand]
    private async Task ClearPlatformSession(
        CookiePlatformStatusItem? item,
        CancellationToken cancellationToken)
        => _ = await ClearPlatformSessionCore(item, cancellationToken);

    private async Task<bool> ClearPlatformSessionCore(
        CookiePlatformStatusItem? item,
        CancellationToken cancellationToken)
    {
        if (item is null || item.IsOperating)
            return false;

        var platform = GetPlatform(item);
        if (platform is null)
            return false;

        item.IsOperating = true;
        item.StatusText = "正在清除 EasyGet 登录数据...";
        try
        {
            if (_cookieCoordinator is not null)
            {
                await _cookieCoordinator.ClearPlatformSessionAsync(
                    platform,
                    cancellationToken);
            }
            else
            {
                await _managedLogin.ClearAsync(platform.StorageKey, cancellationToken);
                await _cookieVault.DeleteAsync(platform.StorageKey, cancellationToken);
                await _cookieHealthStore.ClearPlatformAsync(
                    platform.StorageKey,
                    cancellationToken);
            }

            SetSessionStatus(item, false, "EasyGet 登录数据已清除；系统浏览器登录不受影响");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            item.StatusText = "清除操作已取消";
            return false;
        }
        catch (Exception)
        {
            item.StatusText = "清除失败，请关闭相关登录窗口后重试";
            return false;
        }
        finally
        {
            item.IsOperating = false;
        }
    }

    [RelayCommand]
    private async Task ConfirmClearAllManagedSessions()
    {
        if (ConfirmFunc?.Invoke(
                "确定要清除 EasyGet 保存的全部平台登录数据吗？系统浏览器中的登录不会受影响。",
                "清除全部登录数据") != true)
        {
            return;
        }

        await ClearAllManagedSessions(CancellationToken.None);
    }

    [RelayCommand]
    private async Task ClearAllManagedSessions(CancellationToken cancellationToken)
    {
        if (CookiePlatformStatuses.Count == 0)
            EnsurePlatformRows();
        var failureCount = 0;
        foreach (var item in CookiePlatformStatuses.ToArray())
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            if (!await ClearPlatformSessionCore(item, cancellationToken))
                failureCount++;
        }

        CookieStatusSummary = cancellationToken.IsCancellationRequested
            ? "批量清除登录状态已取消"
            : failureCount > 0
                ? $"{failureCount} 个平台清除失败，请逐项重试"
                : "所有平台的 EasyGet 登录数据已清除；系统浏览器不受影响";
    }

    private MediaPlatformDefinition? SelectedCookiePlatform =>
        CookiePlatformOptions.FirstOrDefault(p => p.StorageKey == LegacyCookiePlatform?.Trim());

    private void ResetCookieDraft() => WithoutAutoSave(() => CookieContent = LegacyCookiePlatform = "");

    // Keep a user's edits if the asynchronous vault write finishes after they started a new draft.
    private async Task SaveCookieDraftAsync(AppConfig config)
    {
        var draft = CookieContent;
        var selection = LegacyCookiePlatform;
        var platform = SelectedCookiePlatform;
        if (string.IsNullOrWhiteSpace(draft))
        {
            config.CookieContent = config.LegacyCookiePlatform = "";
            return;
        }
        IsManualCookieMessageSuccess = false;
        if (platform == null && !CookieFileSerializer.HasExplicitDomainRows(draft))
        {
            ManualCookieValidationMessage = "请先选择所属平台，再保存 Header 格式 Cookie。";
            return;
        }

        ManualCookieValidationMessage = "";
        config.CookieContent = draft;
        config.LegacyCookiePlatform = platform?.StorageKey ?? "";
        await _configService.CompleteLegacyCookieMigrationAsync(config.LegacyCookiePlatform, _cookieVault, CancellationToken.None);
        if (CookieContent != draft || LegacyCookiePlatform != selection)
        {
            ManualCookieValidationMessage = "先前的手动 Cookie 已加密保存，当前修改仍待保存。";
            ManualCookieStatusText = string.IsNullOrWhiteSpace(CookieContent) ? "未配置 Cookie" : "待加密保存";
            return;
        }
        ResetCookieDraft();
        ManualCookieValidationMessage = "手动 Cookie 已加密保存并按平台隔离。";
        ManualCookieStatusText = $"已加密保存 · {platform?.DisplayName ?? "已按域名拆分"}";
        IsManualCookieMessageSuccess = true;
    }

    partial void OnCookieContentChanged(string value)
    {
        if (_isInitializing)
            return;

        ManualCookieStatusText = string.IsNullOrWhiteSpace(value)
            ? "未配置 Cookie"
            : "待加密保存";
        IsManualCookieMessageSuccess = false;
    }
    partial void OnSmartCookieEnabledChanged(bool value) => AutoSave();
    partial void OnAgentUseLocalSessionsChanged(bool value) => AutoSave();

    [RelayCommand]
    private async Task ConfirmClearCookie()
    {
        if (ConfirmFunc?.Invoke(
                "确定要清除手动导入并加密保存的 Cookie 吗？",
                "清除手动 Cookie") != true)
        {
            return;
        }

        await ClearCookie(CancellationToken.None);
    }

    [RelayCommand]
    private async Task ClearCookie(CancellationToken cancellationToken)
    {
        var platform = SelectedCookiePlatform;
        if (platform is null && string.IsNullOrWhiteSpace(CookieContent))
        {
            ManualCookieValidationMessage = "请先选择要清除手动 Cookie 的平台。";
            IsManualCookieMessageSuccess = false;
            return;
        }

        if (platform is not null)
            await _cookieVault.DeleteAsync(platform.StorageKey, cancellationToken);
        await _cookieVault.DeleteAsync(
            ConfigService.LegacyUnscopedCookieStorageKey,
            cancellationToken);

        ResetCookieDraft();
        _configService.Config.CookieContent = "";
        _configService.Config.LegacyCookiePlatform = "";
        await _configService.SaveAsync();
        ManualCookieValidationMessage = platform is null
            ? "未保存的手动 Cookie 内容已清空。"
            : $"{platform.DisplayName} 的加密手动 Cookie 已清除。";
        ManualCookieStatusText = "未配置 Cookie";
        IsManualCookieMessageSuccess = true;
    }
}
