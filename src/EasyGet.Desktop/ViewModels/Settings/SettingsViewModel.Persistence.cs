using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;
using EasyGet.Services.Cookies;

namespace EasyGet.ViewModels;

public partial class SettingsViewModel
{
    [RelayCommand]
    private Task SaveSettings() => _settingsSaveCoordinator.SaveExplicitAsync();

    private async Task<bool> PersistSettingsAsync(SettingsSaveIntent saveIntent)
    {
        try
        {
            var c = _configService.Config;
            _configService.UpdateDefaultDownloadPath(
                string.IsNullOrWhiteSpace(DefaultDownloadPath)
                    ? c.DefaultDownloadPath
                    : DefaultDownloadPath);
            c.DefaultFormat = DefaultFormat;
            c.DefaultQuality = DownloadOptionValues.ParseQuality(DefaultQuality);
            c.MaxConcurrentDownloads = MaxConcurrentDownloads;
            c.ConcurrentFragments = ConcurrentFragments;
            c.GlobalDownloadRateLimitKilobytesPerSecond = GlobalDownloadRateLimitKilobytesPerSecond;
            c.AutomaticCollectionRefreshEnabled = AutomaticCollectionRefreshEnabled;
            c.CollectionRefreshIntervalHours = CollectionRefreshIntervalHours;
            c.UseProxy = UseProxy;
            c.ProxyAddress = ProxyAddress;
            c.UseAria2c = UseAria2c;
            c.SmartCookieEnabled = SmartCookieEnabled;
            c.AgentUseLocalSessions = AgentUseLocalSessions;

            var manualCookieContent = CookieContent;
            var manualCookiePlatform = LegacyCookiePlatform;
            var selectedCookiePlatform = "";
            var canPersistManualCookie = false;
            if (saveIntent == SettingsSaveIntent.Explicit)
            {
                selectedCookiePlatform = MediaPlatformResolver.KnownPlatforms
                    .FirstOrDefault(platform => string.Equals(
                        platform.StorageKey,
                        manualCookiePlatform?.Trim(),
                        StringComparison.Ordinal))
                    ?.StorageKey ?? "";
                var cookieContentRequiresPlatform = !string.IsNullOrWhiteSpace(manualCookieContent)
                                                    && !CookieFileSerializer.HasExplicitDomainRows(manualCookieContent);
                canPersistManualCookie = !cookieContentRequiresPlatform
                                         || selectedCookiePlatform.Length > 0;
                if (!canPersistManualCookie)
                {
                    ManualCookieValidationMessage = "请先选择所属平台，再保存 Header 格式 Cookie。";
                    IsManualCookieMessageSuccess = false;
                }
                else if (!string.IsNullOrWhiteSpace(manualCookieContent))
                {
                    ManualCookieValidationMessage = "";
                    IsManualCookieMessageSuccess = false;
                }

                if (canPersistManualCookie)
                {
                    c.CookieContent = manualCookieContent;
                    c.LegacyCookiePlatform = string.IsNullOrWhiteSpace(c.CookieContent)
                        ? ""
                        : selectedCookiePlatform;
                }
            }

            c.EnableDouyinSpecialEngine = EnableDouyinSpecialEngine;
            c.DouyinMode = DouyinMode;
            c.DouyinLimit = DouyinLimit;
            c.DouyinFilenameTemplate = DouyinFilenameTemplate;
            c.DouyinFolderTemplate = DouyinFolderTemplate;
            c.DouyinAuthorDirectoryMode = DouyinAuthorDirectoryMode;
            c.DouyinGroupByMode = DouyinGroupByMode;
            c.DouyinStartTime = DouyinStartTime;
            c.DouyinEndTime = DouyinEndTime;
            c.DouyinDownloadPinned = DouyinDownloadPinned;
            c.DouyinDownloadCover = DouyinDownloadCover;
            c.DouyinDownloadAvatar = DouyinDownloadAvatar;
            c.DouyinDownloadMusic = DouyinDownloadMusic;
            c.DouyinDownloadComments = DouyinDownloadComments;
            c.DouyinCommentIncludeReplies = DouyinCommentIncludeReplies;
            c.DouyinMaxComments = DouyinMaxComments;
            c.DouyinCommentPageSize = DouyinCommentPageSize;
            c.DouyinDownloadJson = DouyinDownloadJson;
            c.DouyinEnableDatabase = DouyinEnableDatabase;
            c.DouyinIncrementalDownload = DouyinIncrementalDownload;
            c.DouyinEnableBrowserFallback = DouyinEnableBrowserFallback;
            c.DouyinLiveMaxDurationSeconds = DouyinLiveMaxDurationSeconds;
            c.DouyinLiveChunkSize = DouyinLiveChunkSize;
            c.DouyinLiveIdleTimeoutSeconds = DouyinLiveIdleTimeoutSeconds;
            c.ClipboardMonitoringEnabled = ClipboardMonitoringEnabled;
            c.PreventSleepDuringDownloads = PreventSleepDuringDownloads;
            c.MinimizeToTray = MinimizeToTray;
            c.SystemNotificationsEnabled = SystemNotificationsEnabled;
            c.AutomaticUpdateChecksEnabled = AutomaticUpdateChecksEnabled;
            c.ThemeColor = SelectedThemeColor;
            c.TgApiId = TgApiId;
            c.TgApiHash = TgApiHash;
            c.TgPhoneNumber = TgPhoneNumber;

            ConfigService.NormalizeRuntimeConfig(c);
            SyncNormalizedSettings(c);

            _downloadManager.UpdateConcurrencyLimit(c.MaxConcurrentDownloads);
            if (saveIntent == SettingsSaveIntent.Explicit
                && canPersistManualCookie
                && !string.IsNullOrWhiteSpace(c.CookieContent))
            {
                var savedPlatform = MediaPlatformResolver.KnownPlatforms.FirstOrDefault(platform =>
                    string.Equals(
                        platform.StorageKey,
                        selectedCookiePlatform,
                        StringComparison.Ordinal));
                await _configService.CompleteLegacyCookieMigrationAsync(
                    selectedCookiePlatform,
                    _cookieVault,
                    CancellationToken.None);
                var cookieDraftUnchanged = string.Equals(
                                               CookieContent,
                                               manualCookieContent,
                                               StringComparison.Ordinal)
                                           && string.Equals(
                                               LegacyCookiePlatform,
                                               manualCookiePlatform,
                                               StringComparison.Ordinal);
                if (cookieDraftUnchanged)
                {
                    _isInitializing = true;
                    try
                    {
                        CookieContent = "";
                        LegacyCookiePlatform = "";
                    }
                    finally
                    {
                        _isInitializing = false;
                    }

                    ManualCookieValidationMessage = "手动 Cookie 已加密保存并按平台隔离。";
                    ManualCookieStatusText = savedPlatform is null
                        ? "已加密保存 · 已按域名拆分"
                        : $"已加密保存 · {savedPlatform.DisplayName}";
                    IsManualCookieMessageSuccess = true;
                }
                else
                {
                    ManualCookieValidationMessage = "先前的手动 Cookie 已加密保存，当前修改仍待保存。";
                    ManualCookieStatusText = string.IsNullOrWhiteSpace(CookieContent)
                        ? "未配置 Cookie"
                        : "待加密保存";
                    IsManualCookieMessageSuccess = false;
                }
            }

            if (!await _configService.SaveAsync())
            {
                SettingsSaveStatusMessage = "设置保存失败，请稍后重试";
                return false;
            }

            SettingsSaveStatusMessage = "设置已保存";
            SettingsSaved?.Invoke();
            return true;
        }
        catch (Exception)
        {
            SettingsSaveStatusMessage = "设置保存失败，请检查目录权限后重试";
            return false;
        }
    }

    partial void OnDefaultDownloadPathChanged(string value) => AutoSave();

    private void OnSharedDefaultDownloadPathChanged(string path)
    {
        void Apply()
        {
            var wasInitializing = _isInitializing;
            _isInitializing = true;
            try
            {
                DefaultDownloadPath = path;
            }
            finally
            {
                _isInitializing = wasInitializing;
            }
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            Apply();
        else
            dispatcher.Invoke(Apply);
    }

    partial void OnDefaultFormatChanged(string value) => AutoSave();
    partial void OnDefaultQualityChanged(string value) => AutoSave();
    partial void OnMaxConcurrentDownloadsChanged(int value)
    {
        ApplyRecommendedPerformanceSettingsCommand.NotifyCanExecuteChanged();
        AutoSave();
    }

    partial void OnConcurrentFragmentsChanged(int value)
    {
        ApplyRecommendedPerformanceSettingsCommand.NotifyCanExecuteChanged();
        AutoSave();
    }
    partial void OnGlobalDownloadRateLimitKilobytesPerSecondChanged(int value) => AutoSave();
    partial void OnAutomaticCollectionRefreshEnabledChanged(bool value) => AutoSave();
    partial void OnCollectionRefreshIntervalHoursChanged(int value) => AutoSave();
    partial void OnUseProxyChanged(bool value) => AutoSave();
    partial void OnProxyAddressChanged(string value) => AutoSave();
    partial void OnUseAria2cChanged(bool value) => AutoSave();

    partial void OnEnableDouyinSpecialEngineChanged(bool value) => AutoSave();
    partial void OnDouyinModeChanged(string value) => AutoSave();
    partial void OnDouyinLimitChanged(int value) => AutoSave();
    partial void OnDouyinFilenameTemplateChanged(string value) => AutoSave();
    partial void OnDouyinFolderTemplateChanged(string value) => AutoSave();
    partial void OnDouyinAuthorDirectoryModeChanged(string value) => AutoSave();
    partial void OnDouyinGroupByModeChanged(bool value) => AutoSave();
    partial void OnDouyinStartTimeChanged(string value) => AutoSave();
    partial void OnDouyinEndTimeChanged(string value) => AutoSave();
    partial void OnDouyinDownloadPinnedChanged(bool value) => AutoSave();
    partial void OnDouyinDownloadCoverChanged(bool value) => AutoSave();
    partial void OnDouyinDownloadAvatarChanged(bool value) => AutoSave();
    partial void OnDouyinDownloadMusicChanged(bool value) => AutoSave();
    partial void OnDouyinDownloadCommentsChanged(bool value) => AutoSave();
    partial void OnDouyinCommentIncludeRepliesChanged(bool value) => AutoSave();
    partial void OnDouyinMaxCommentsChanged(int value) => AutoSave();
    partial void OnDouyinCommentPageSizeChanged(int value) => AutoSave();
    partial void OnDouyinDownloadJsonChanged(bool value) => AutoSave();
    partial void OnDouyinEnableDatabaseChanged(bool value) => AutoSave();
    partial void OnDouyinIncrementalDownloadChanged(bool value) => AutoSave();
    partial void OnDouyinEnableBrowserFallbackChanged(bool value) => AutoSave();
    partial void OnDouyinLiveMaxDurationSecondsChanged(int value) => AutoSave();
    partial void OnDouyinLiveChunkSizeChanged(int value) => AutoSave();
    partial void OnDouyinLiveIdleTimeoutSecondsChanged(int value) => AutoSave();
    partial void OnClipboardMonitoringEnabledChanged(bool value) => AutoSave();
    partial void OnPreventSleepDuringDownloadsChanged(bool value) => AutoSave();
    partial void OnMinimizeToTrayChanged(bool value) => AutoSave();
    partial void OnSystemNotificationsEnabledChanged(bool value) => AutoSave();
    partial void OnAutomaticUpdateChecksEnabledChanged(bool value) => AutoSave();
    partial void OnTgApiIdChanged(string value) => AutoSave();
    partial void OnTgApiHashChanged(string value) => AutoSave();
    partial void OnTgPhoneNumberChanged(string value) => AutoSave();
    partial void OnSelectedThemeColorChanged(string value)
    {
        if (_isInitializing)
            return;

        ThemeManager.ApplyTheme(value);
        AutoSave();
    }

    private void AutoSave()
    {
        if (!_isInitializing)
            _settingsSaveCoordinator.RequestAutoSave();
    }

    public Task<bool> FlushPendingSaveAsync() => _settingsSaveCoordinator.FlushAsync();

    private void SyncNormalizedSettings(AppConfig config)
    {
        var wasInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            // Observable setters already ignore unchanged values. Suppress automatic
            // persistence once while applying all normalized settings.
            MaxConcurrentDownloads = config.MaxConcurrentDownloads;
            ConcurrentFragments = config.ConcurrentFragments;
            GlobalDownloadRateLimitKilobytesPerSecond = config.GlobalDownloadRateLimitKilobytesPerSecond;
            CollectionRefreshIntervalHours = config.CollectionRefreshIntervalHours;
            DouyinMode = config.DouyinMode;
            DouyinLimit = config.DouyinLimit;
            DouyinFilenameTemplate = config.DouyinFilenameTemplate;
            DouyinFolderTemplate = config.DouyinFolderTemplate;
            DouyinAuthorDirectoryMode = config.DouyinAuthorDirectoryMode;
            DouyinGroupByMode = config.DouyinGroupByMode;
            DouyinMaxComments = config.DouyinMaxComments;
            DouyinCommentPageSize = config.DouyinCommentPageSize;
            DouyinLiveMaxDurationSeconds = config.DouyinLiveMaxDurationSeconds;
            DouyinLiveChunkSize = config.DouyinLiveChunkSize;
            DouyinLiveIdleTimeoutSeconds = config.DouyinLiveIdleTimeoutSeconds;
            DouyinStartTime = config.DouyinStartTime;
            DouyinEndTime = config.DouyinEndTime;
        }
        finally
        {
            _isInitializing = wasInitializing;
        }
    }
}
