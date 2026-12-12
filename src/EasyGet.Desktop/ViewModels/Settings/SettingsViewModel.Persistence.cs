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
            if (saveIntent == SettingsSaveIntent.Explicit)
                await SaveCookieDraftAsync(c);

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
        void Apply() => WithoutAutoSave(() => DefaultDownloadPath = path);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            Apply();
        else
            dispatcher.Invoke(Apply);
    }

    private void WithoutAutoSave(Action update)
    {
        var prior = _isInitializing;
        _isInitializing = true;
        try { update(); }
        finally { _isInitializing = prior; }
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

    private void SyncNormalizedSettings(AppConfig c)
        => WithoutAutoSave(() =>
        {
            DefaultDownloadPath = c.DefaultDownloadPath;
            DefaultFormat = c.DefaultFormat;
            DefaultQuality = DownloadOptionValues.DisplayQuality(c.DefaultQuality);
            MaxConcurrentDownloads = c.MaxConcurrentDownloads;
            ConcurrentFragments = c.ConcurrentFragments;
            GlobalDownloadRateLimitKilobytesPerSecond = c.GlobalDownloadRateLimitKilobytesPerSecond;
            AutomaticCollectionRefreshEnabled = c.AutomaticCollectionRefreshEnabled;
            CollectionRefreshIntervalHours = c.CollectionRefreshIntervalHours;
            UseProxy = c.UseProxy;
            ProxyAddress = c.ProxyAddress;
            UseAria2c = c.UseAria2c;
            SmartCookieEnabled = c.SmartCookieEnabled;
            AgentUseLocalSessions = c.AgentUseLocalSessions;
            EnableDouyinSpecialEngine = c.EnableDouyinSpecialEngine;
            DouyinMode = c.DouyinMode;
            DouyinLimit = c.DouyinLimit;
            DouyinFilenameTemplate = c.DouyinFilenameTemplate;
            DouyinFolderTemplate = c.DouyinFolderTemplate;
            DouyinAuthorDirectoryMode = c.DouyinAuthorDirectoryMode;
            DouyinGroupByMode = c.DouyinGroupByMode;
            DouyinStartTime = c.DouyinStartTime;
            DouyinEndTime = c.DouyinEndTime;
            DouyinDownloadPinned = c.DouyinDownloadPinned;
            DouyinDownloadCover = c.DouyinDownloadCover;
            DouyinDownloadAvatar = c.DouyinDownloadAvatar;
            DouyinDownloadMusic = c.DouyinDownloadMusic;
            DouyinDownloadComments = c.DouyinDownloadComments;
            DouyinCommentIncludeReplies = c.DouyinCommentIncludeReplies;
            DouyinMaxComments = c.DouyinMaxComments;
            DouyinCommentPageSize = c.DouyinCommentPageSize;
            DouyinDownloadJson = c.DouyinDownloadJson;
            DouyinEnableDatabase = c.DouyinEnableDatabase;
            DouyinIncrementalDownload = c.DouyinIncrementalDownload;
            DouyinEnableBrowserFallback = c.DouyinEnableBrowserFallback;
            DouyinLiveMaxDurationSeconds = c.DouyinLiveMaxDurationSeconds;
            DouyinLiveChunkSize = c.DouyinLiveChunkSize;
            DouyinLiveIdleTimeoutSeconds = c.DouyinLiveIdleTimeoutSeconds;
            ClipboardMonitoringEnabled = c.ClipboardMonitoringEnabled;
            PreventSleepDuringDownloads = c.PreventSleepDuringDownloads;
            MinimizeToTray = c.MinimizeToTray;
            SystemNotificationsEnabled = c.SystemNotificationsEnabled;
            AutomaticUpdateChecksEnabled = c.AutomaticUpdateChecksEnabled;
            SelectedThemeColor = c.ThemeColor;
            TgApiId = c.TgApiId;
            TgApiHash = c.TgApiHash;
            TgPhoneNumber = c.TgPhoneNumber;
        });
}
