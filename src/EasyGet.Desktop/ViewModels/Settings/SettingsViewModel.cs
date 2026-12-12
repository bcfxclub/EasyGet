using System.Collections.Generic;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;
using EasyGet.Services.Cookies;

namespace EasyGet.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SettingsCategoryTitle))]
    [NotifyPropertyChangedFor(nameof(SettingsCategoryDescription))]
    private string _selectedCategory = "常规";

    public string SettingsCategoryTitle => SelectedCategory;
    public string SettingsCategoryDescription => SelectedCategory switch
    {
        "常规" => "外观与基础行为,更改即时生效并自动保存",
        "下载" => "下载目录、媒体参数、合集更新与并发性能",
        "网络" => "代理连接与网络访问策略",
        "账号与 Cookie" => "平台登录状态与 Cookie 获取策略",
        "集成" => "Telegram 账号绑定与外部服务",
        "更新与环境" => "EasyGet、yt-dlp、ffmpeg 与运行环境",
        "数据管理" => "备份、恢复、诊断与清理本地数据",
        _ => "EasyGet 设置"
    };

    private static readonly IReadOnlyDictionary<string, string> DouyinTemplatePreviewValues =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["id"] = "7412345678901234567",
            ["title"] = "今天去爬山啦",
            ["author"] = "示例作者",
            ["author_id"] = "MS4wLjABAAAAexample",
            ["date"] = "2026-04-10",
            ["year"] = "2026",
            ["month"] = "04",
            ["day"] = "10",
            ["time"] = "221530",
            ["hour"] = "22",
            ["minute"] = "15",
            ["second"] = "30",
            ["timestamp"] = "1775830530",
            ["type"] = "video",
            ["mode"] = "post"
        };

    private readonly ConfigService _configService;
    private readonly DownloadQueue _downloadManager;
    private readonly DownloadPerformanceRecommendation _downloadPerformanceRecommendation =
        DownloadPerformanceAdvisor.GetCurrentRecommendation();
    private readonly SettingsSaveCoordinator _settingsSaveCoordinator;
    private bool _isInitializing;

    [ObservableProperty] private string _defaultDownloadPath = "";
    [ObservableProperty] private string _defaultFormat = "mp4";
    [ObservableProperty] private string _defaultQuality = "最高画质";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConcurrentDownloadsRiskLevel))]
    [NotifyPropertyChangedFor(nameof(ConcurrentFragmentsDescriptionText))]
    [NotifyPropertyChangedFor(nameof(PerformanceEvaluationRows))]
    [NotifyPropertyChangedFor(nameof(PerformanceStatusText))]
    [NotifyPropertyChangedFor(nameof(PerformanceRiskLevel))]
    private int _maxConcurrentDownloads = AppConfig.GetDefaultConcurrentDownloadLimit();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConcurrentFragmentsRiskLevel))]
    [NotifyPropertyChangedFor(nameof(ConcurrentFragmentsDescriptionText))]
    [NotifyPropertyChangedFor(nameof(PerformanceEvaluationRows))]
    [NotifyPropertyChangedFor(nameof(PerformanceStatusText))]
    [NotifyPropertyChangedFor(nameof(PerformanceRiskLevel))]
    private int _concurrentFragments = AppConfig.GetDefaultConcurrentFragments();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GlobalDownloadRateLimitDisplayText))]
    [NotifyPropertyChangedFor(nameof(GlobalDownloadRateLimitSliderStep))]
    private int _globalDownloadRateLimitKilobytesPerSecond;
    [ObservableProperty] private bool _automaticCollectionRefreshEnabled = true;
    [ObservableProperty] private int _collectionRefreshIntervalHours = AppConfig.DefaultCollectionRefreshIntervalHours;
    [ObservableProperty] private string _settingsSaveStatusMessage = "";

    [ObservableProperty] private bool _useProxy;
    [ObservableProperty] private string _proxyAddress = "";

    [ObservableProperty] private bool _useAria2c;

    [ObservableProperty] private bool _enableDouyinSpecialEngine;
    [ObservableProperty] private string _douyinMode = "post";
    [ObservableProperty] private int _douyinLimit;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DouyinFilenameTemplatePreviewText))]
    private string _douyinFilenameTemplate = AppConfig.DefaultDouyinTemplate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DouyinFolderTemplatePreviewText))]
    private string _douyinFolderTemplate = AppConfig.DefaultDouyinTemplate;

    [ObservableProperty] private string _douyinAuthorDirectoryMode = "nickname";
    [ObservableProperty] private bool _douyinGroupByMode = true;
    [ObservableProperty] private string _douyinStartTime = "";
    [ObservableProperty] private string _douyinEndTime = "";
    [ObservableProperty] private bool _douyinDownloadPinned;
    [ObservableProperty] private bool _douyinDownloadCover;
    [ObservableProperty] private bool _douyinDownloadAvatar;
    [ObservableProperty] private bool _douyinDownloadMusic;
    [ObservableProperty] private bool _douyinDownloadComments;
    [ObservableProperty] private bool _douyinCommentIncludeReplies;
    [ObservableProperty] private int _douyinMaxComments;
    [ObservableProperty] private int _douyinCommentPageSize = AppConfig.MaxDouyinCommentPageSize;
    [ObservableProperty] private bool _douyinDownloadJson;
    [ObservableProperty] private bool _douyinEnableDatabase;
    [ObservableProperty] private bool _douyinIncrementalDownload;
    [ObservableProperty] private bool _douyinEnableBrowserFallback;
    [ObservableProperty] private int _douyinLiveMaxDurationSeconds;
    [ObservableProperty] private int _douyinLiveChunkSize = AppConfig.DefaultDouyinLiveChunkSize;
    [ObservableProperty] private int _douyinLiveIdleTimeoutSeconds = AppConfig.DefaultDouyinLiveIdleTimeoutSeconds;

    [ObservableProperty] private bool _clipboardMonitoringEnabled = true;
    [ObservableProperty] private bool _preventSleepDuringDownloads = true;
    [ObservableProperty] private bool _minimizeToTray = true;
    [ObservableProperty] private bool _systemNotificationsEnabled = true;
    [ObservableProperty] private bool _automaticUpdateChecksEnabled = true;

    [ObservableProperty] private string _selectedThemeColor = "Indigo";
    public IReadOnlyList<ThemePalette> ThemeOptions => ThemeManager.Palettes;

    public string[] FormatOptions { get; } = ["mp4", "mkv", "webm", "mp3", "m4a"];
    public string[] QualityOptions { get; } = ["最高画质", "2160p", "1080p", "720p", "480p"];
    public int[] CollectionRefreshIntervalOptions { get; } = [6, 12, 24, 72];
    public string[] DouyinModeOptions { get; } =
    [
        "post",
        "like",
        "mix",
        "music",
        "post,like,mix,music",
        "collect",
        "collectmix"
    ];
    public string[] DouyinAuthorDirectoryModeOptions { get; } =
        ["nickname", "sec_uid", "nickname_uid", "user_sec_uid"];
    public string DouyinFilenameTemplatePreviewText => BuildDouyinTemplatePreview(DouyinFilenameTemplate);
    public string DouyinFolderTemplatePreviewText => BuildDouyinTemplatePreview(DouyinFolderTemplate);
    public string DouyinCookieHealthText => DouyinCookieHealthReporter.Describe(CookieContent);

    private DownloadPerformancePresenter Performance
        => new(_downloadPerformanceRecommendation, ConcurrentFragments, MaxConcurrentDownloads);

    public string PerformanceRecommendationText => Performance.PerformanceRecommendationText;
    public string ConcurrentFragmentsRiskLevel => Performance.ConcurrentFragmentsRiskLevel;
    public string ConcurrentDownloadsRiskLevel => Performance.ConcurrentDownloadsRiskLevel;
    public string ConcurrentFragmentsDescriptionText => Performance.ConcurrentFragmentsDescriptionText;
    public string PerformanceRiskLevel => Performance.PerformanceRiskLevel;
    public string PerformanceStatusText => Performance.PerformanceStatusText;
    public IReadOnlyList<PerformanceEvaluationRow> PerformanceEvaluationRows => Performance.PerformanceEvaluationRows;

    public string GlobalDownloadRateLimitDisplayText
        => DownloadRateScale.Display(GlobalDownloadRateLimitKilobytesPerSecond);
    public int GlobalDownloadRateLimitSliderMaximum => DownloadRateScale.MaximumStep;
    public int GlobalDownloadRateLimitSliderStep
    {
        get => DownloadRateScale.NearestStep(GlobalDownloadRateLimitKilobytesPerSecond);
        set => GlobalDownloadRateLimitKilobytesPerSecond = DownloadRateScale.RateAt(value);
    }

    public string DouyinTemplateVariablesText { get; } = string.Join(
        "  ",
        ConfigService.SupportedDouyinTemplateVariableNames.Select(variable => $"{{{variable}}}"));

    public event Action? SettingsSaved;
    public Func<string, string, bool>? ConfirmFunc { get; set; } = ConfirmationDialogService.Show;

    public SettingsViewModel(
        ConfigService configService,
        EnvironmentService envService,
        DownloadQueue downloadManager,
        TelegramDownloadService telegramDownloadService,
        IAppUpdateService? appUpdateService = null,
        IDouyinSidecarHealthService? douyinSidecarHealthService = null,
        IBrowserProfileDiscoveryService? cookieProfiles = null,
        ICookieHealthStore? cookieHealthStore = null,
        IManagedLoginSessionService? managedLogin = null,
        CookieAcquisitionCoordinator? cookieCoordinator = null,
        PlatformCookieVault? cookieVault = null,
        IDefaultBrowserLauncher? defaultBrowserLauncher = null,
        IBrowserCookieLoginDetector? browserLoginDetector = null,
        SupportBundleService? supportBundleService = null,
        UserDataBackupService? userDataBackupService = null)
    {
        _configService = configService;
        _envService = envService;
        _downloadManager = downloadManager;
        _telegramDownloadService = telegramDownloadService;
        _appUpdateService = appUpdateService ?? new AppUpdateService();
        _douyinSidecarHealthService = douyinSidecarHealthService ?? new DouyinSpecialDownloadService();
        _cookieProfiles = cookieProfiles ?? new BrowserProfileDiscoveryService();
        _cookieHealthStore = cookieHealthStore ?? new CookieHealthStore(configService.ConfigDirectory);
        _managedLogin = managedLogin ?? new EmptyManagedLoginSessionService();
        _defaultBrowserLauncher = defaultBrowserLauncher ?? new DefaultBrowserLauncher();
        _browserLoginDetector = browserLoginDetector ?? new BrowserCookieLoginDetector();
        _cookieCoordinator = cookieCoordinator;
        _cookieVault = cookieVault ?? new PlatformCookieVault(configService.ConfigDirectory);
        _supportBundleService = supportBundleService ?? new SupportBundleService(
            configService.ConfigDirectory,
            [Path.Combine(AppContext.BaseDirectory, "logs")]);
        _userDataBackupService = userDataBackupService ?? new UserDataBackupService(
            UserDataBackupPaths.FromConfigDirectory(configService.ConfigDirectory));
        _settingsSaveCoordinator = new SettingsSaveCoordinator(
            PersistSettingsAsync,
            TimeSpan.FromMilliseconds(150));
        _configService.DefaultDownloadPathChanged += OnSharedDefaultDownloadPathChanged;
        AppVersionText = $"v{_appUpdateService.CurrentVersion}";
        AppRuntimeText = _appUpdateService.RuntimeDescription;
    }

    [RelayCommand]
    private void SelectCategory(string? category)
    {
        if (!string.IsNullOrWhiteSpace(category))
            SelectedCategory = category;
    }

    [RelayCommand(CanExecute = nameof(CanApplyRecommendedPerformanceSettings))]
    private void ApplyRecommendedPerformanceSettings()
    {
        ConcurrentFragments = _downloadPerformanceRecommendation.RecommendedFragments;
        MaxConcurrentDownloads = _downloadPerformanceRecommendation.RecommendedConcurrentDownloads;
    }

    private bool CanApplyRecommendedPerformanceSettings()
        => ConcurrentFragments != _downloadPerformanceRecommendation.RecommendedFragments
           || MaxConcurrentDownloads != _downloadPerformanceRecommendation.RecommendedConcurrentDownloads;

    public void Initialize()
    {
        var c = _configService.Config;

        _isInitializing = true;
        try
        {
            DefaultDownloadPath = c.DefaultDownloadPath;
            DefaultFormat = c.DefaultFormat;
            DefaultQuality = c.DefaultQuality switch
            {
                "best" => "最高画质",
                "2160" => "2160p",
                "1080" => "1080p",
                "720" => "720p",
                "480" => "480p",
                _ => "最高画质"
            };
            MaxConcurrentDownloads = c.MaxConcurrentDownloads;
            ConcurrentFragments = c.ConcurrentFragments;
            GlobalDownloadRateLimitKilobytesPerSecond = c.GlobalDownloadRateLimitKilobytesPerSecond;
            AutomaticCollectionRefreshEnabled = c.AutomaticCollectionRefreshEnabled;
            CollectionRefreshIntervalHours = c.CollectionRefreshIntervalHours;
            UseProxy = c.UseProxy;
            ProxyAddress = c.ProxyAddress;
            UseAria2c = c.UseAria2c;
            CookieContent = c.CookieContent;
            SmartCookieEnabled = c.SmartCookieEnabled;
            AgentUseLocalSessions = c.AgentUseLocalSessions;
            LegacyCookiePlatform = c.LegacyCookiePlatform;
            ManualCookieStatusText = string.IsNullOrWhiteSpace(c.CookieContent)
                ? "未配置 Cookie"
                : "待选择平台并加密保存";
            IsManualCookieMessageSuccess = false;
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
            AppVersionText = $"v{_appUpdateService.CurrentVersion}";
            AppRuntimeText = _appUpdateService.RuntimeDescription;
        }
        finally
        {
            _isInitializing = false;
        }

        RefreshEnvironmentStatus();
        _ = RefreshTgStatusAsync();
        _ = RefreshCookieStatus(CancellationToken.None);
    }

    [RelayCommand]
    private async Task BrowseDownloadPath()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择默认下载目录",
            InitialDirectory = DefaultDownloadPath
        };

        if (dialog.ShowDialog() == true)
        {
            DefaultDownloadPath = dialog.FolderName;
            SettingsSaveStatusMessage = "正在保存下载目录...";
            await FlushPendingSaveAsync();
        }
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        if (value == "更新与环境")
            _ = CheckToolUpdatesCoreAsync(force: false);
    }

    internal static string BuildDouyinTemplatePreview(string? template)
    {
        var preview = ConfigService.NormalizeDouyinTemplate(template);
        foreach (var (variable, value) in DouyinTemplatePreviewValues)
        {
            preview = preview.Replace($"{{{variable}}}", value, StringComparison.Ordinal);
        }

        return $"示例：{preview}";
    }
}
