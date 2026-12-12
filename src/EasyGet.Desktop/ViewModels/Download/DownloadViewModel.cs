using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

/// <summary>
/// 单视频下载页 ViewModel
/// </summary>
public partial class DownloadViewModel : ObservableObject
{
    private const int MaxLogLines = 200;

    private readonly DownloadQueue _downloadManager;
    private readonly ConfigService _configService;
    private readonly IVideoInfoProvider _videoInfoProvider;
    private readonly DownloadPreflightService _preflightService;
    private readonly HistoryService? _historyService;
    private readonly DownloadDuplicateDetector? _duplicateDetector;
    private readonly DownloadDestinationViewModel _destination;
    private readonly Action<ProcessStartInfo> _startProcess;
    private readonly Func<string?> _readClipboardText;
    private readonly CoalescedUiRefresh _logRefresh;
    private readonly CoalescedUiRefresh _transferRefresh;
    private readonly object _pendingLogGate = new();
    private readonly Queue<string> _pendingLogLines = new();
    private bool _isFlushingLogs;
    private CancellationTokenSource? _parseCts;
    private CancellationTokenSource? _downloadPreparationCts;
    private int _parseRequestId;
    private int _inputRevision;
    private string[] _inputUrls = [];

    // 输入
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanParse))]
    [NotifyPropertyChangedFor(nameof(ParseButtonText))]
    [NotifyPropertyChangedFor(nameof(IdleHeading))]
    [NotifyPropertyChangedFor(nameof(IdleHint))]
    private string _url = "";
    [ObservableProperty] private string _selectedFormat = "mp4";
    [ObservableProperty] private string _selectedQuality = "best";
    [ObservableProperty] private string _selectedSubtitle = "none";
    [ObservableProperty] private SourceFormatChoice? _selectedSourceFormat;
    public string DownloadDirectory
    {
        get => _destination.DownloadDirectory;
        set => _destination.DownloadDirectory = value;
    }
    public ExistingCollectionFolder? SelectedCollectionFolder
    {
        get => _destination.SelectedCollectionFolder;
        set => _destination.SelectedCollectionFolder = value;
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditDownloadDestination))]
    [NotifyPropertyChangedFor(nameof(CanSelectExistingCollectionFolder))]
    [NotifyPropertyChangedFor(nameof(StartDownloadButtonText))]
    private bool _isPreparingDownload;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartDownloadButtonText))]
    private bool _isScheduledDownloadEnabled;
    [ObservableProperty] private string _scheduledStartText = CreateDefaultScheduledStartText();
    [ObservableProperty] private string _scheduleValidationMessage = "";
    [ObservableProperty] private string _proxyStatusText = "未启用";
    [ObservableProperty] private string _concurrentFragmentsText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(IsParsing))]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(IsParseActionVisible))]
    [NotifyPropertyChangedFor(nameof(IsDownloadActive))]
    [NotifyPropertyChangedFor(nameof(IsScheduled))]
    [NotifyPropertyChangedFor(nameof(IsCompleted))]
    [NotifyPropertyChangedFor(nameof(IsTaskFailed))]
    [NotifyPropertyChangedFor(nameof(IsProgressCardVisible))]
    [NotifyPropertyChangedFor(nameof(CanParse))]
    [NotifyPropertyChangedFor(nameof(ParseButtonText))]
    private DownloadPageState _pageState = DownloadPageState.Idle;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewTitle))]
    [NotifyPropertyChangedFor(nameof(PreviewPlatform))]
    [NotifyPropertyChangedFor(nameof(PreviewThumbnailUrl))]
    [NotifyPropertyChangedFor(nameof(PreviewDurationText))]
    [NotifyPropertyChangedFor(nameof(PreviewFileSizeText))]
    private VideoInfo? _previewInfo;
    [ObservableProperty] private string _customFileName = "";
    [ObservableProperty] private string _parseErrorMessage = "";
    [ObservableProperty] private string? _urlError;
    [ObservableProperty] private bool _isLogExpanded; // Default is false (collapsed)

    [ObservableProperty] private string _clipboardPromptUrl = "";
    private string _lastClipboardPromptUrl = "";

    public event Action<string>? ClipboardLinkDetected;
    public event Action<string>? BatchImportRequested;
    public Func<string, string, bool>? ConfirmFunc { get; set; } = ConfirmationDialogService.Show;

    // 当前任务状态
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProgressCardVisible))]
    [NotifyPropertyChangedFor(nameof(CurrentOutputLocationText))]
    [NotifyPropertyChangedFor(nameof(CurrentErrorMessage))]
    [NotifyPropertyChangedFor(nameof(CurrentTransferText))]
    [NotifyPropertyChangedFor(nameof(CanTogglePause))]
    [NotifyPropertyChangedFor(nameof(PauseButtonText))]
    [NotifyPropertyChangedFor(nameof(IsCompleted))]
    [NotifyPropertyChangedFor(nameof(IsTaskFailed))]
    private DownloadTask? _currentTask;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditDownloadDestination))]
    [NotifyPropertyChangedFor(nameof(CanSelectExistingCollectionFolder))]
    private bool _isDownloading;

    // 日志
    public ObservableCollection<string> LogLines { get; } = [];
    public ObservableCollection<SourceFormatChoice> SourceFormatOptions { get; } = [];
    public ReadOnlyObservableCollection<ExistingCollectionFolder> ExistingCollectionFolders
        => _destination.ExistingCollectionFolders;
    public string LogText => string.Join(Environment.NewLine, LogLines);

    // 选项列表
    public string[] FormatOptions { get; } = ["mp4", "mkv", "webm", "mp3 (仅音频)", "m4a (仅音频)"];
    public string[] QualityOptions { get; } = ["最高画质", "2160p (4K)", "1080p", "720p", "480p"];
    public string[] SubtitleOptions { get; } = ["不下载", "自动字幕", "全部字幕"];

    public bool IsIdle => PageState == DownloadPageState.Idle;
    public bool IsParsing => PageState == DownloadPageState.Parsing;
    public bool IsReady => PageState == DownloadPageState.Ready;
    public bool IsFailed => PageState == DownloadPageState.Failed;
    public bool IsParseActionVisible => PageState is DownloadPageState.Idle or DownloadPageState.Parsing or DownloadPageState.Failed;
    public bool IsDownloadActive => PageState == DownloadPageState.Downloading;
    public bool IsScheduled => PageState == DownloadPageState.Scheduled;
    public bool IsCompleted => CurrentTask is not null && PageState == DownloadPageState.Completed;
    public bool IsTaskFailed => CurrentTask is not null && PageState == DownloadPageState.Failed;
    public bool CanParse => !IsParsing && _inputUrls.Length > 0
        && (_inputUrls.Length > 1 || !(IsDownloadActive || IsScheduled) || CurrentTask?.Url != _inputUrls[0]);
    public string ParseButtonText => _inputUrls.Length > 1 ? "转到批量"
        : IsParsing ? "解析中…" : IsReady || IsFailed ? "重新解析" : "解析链接";
    public string IdleHeading => _inputUrls.Length switch
    {
        0 => "等待链接",
        1 => "已识别链接",
        _ => "已识别多个链接"
    };
    public string IdleHint => _inputUrls.Length switch
    {
        0 => "粘贴分享文本或媒体直链。多个链接会自动转到批量队列，确认后再下载。",
        1 => "按 Enter 解析媒体信息，再按一次开始下载。",
        _ => "按 Enter 导入批量列表，确认名称后再下载。"
    };
    public bool CanTogglePause => CurrentTask?.Status is DownloadStatus.Downloading or DownloadStatus.Paused;
    public string PauseButtonText => CurrentTask?.Status == DownloadStatus.Paused ? "继续" : "暂停";
    public string CurrentTransferText
    {
        get
        {
            if (CurrentTask is not { } task)
                return "";
            var downloaded = ByteSizeFormatter.FormatClampZero(task.DownloadedSize);
            return task.FileSize > 0 && task.FileSize >= task.DownloadedSize
                ? $"已下载 {downloaded} / 约 {task.FileSizeText}"
                : $"已下载 {downloaded}";
        }
    }
    public bool IsProgressCardVisible => CurrentTask is not null
        && PageState is DownloadPageState.Scheduled or DownloadPageState.Downloading
            or DownloadPageState.Completed or DownloadPageState.Failed;
    public string PreviewTitle => PreviewInfo?.Title ?? "";
    public string PreviewPlatform => PreviewInfo?.Platform ?? "";
    public string PreviewThumbnailUrl => PreviewInfo?.Thumbnail ?? "";
    public string PreviewDurationText => FormatDuration(PreviewInfo?.Duration ?? 0);
    public string PreviewFileSizeText => ByteSizeFormatter.FormatOrUnknown(PreviewInfo?.FileSize ?? 0);
    public string CurrentOutputLocationText => string.IsNullOrWhiteSpace(CurrentTask?.OutputFilePath)
        ? CurrentTask?.OutputDirectory ?? ""
        : CurrentTask.OutputFilePath;
    public string CurrentErrorMessage => CurrentTask?.ErrorMessage ?? "";
    public bool HasResolvedSourceFormats => SourceFormatOptions.Count > 1;
    public bool UsesAutomaticSourceFormat => string.IsNullOrWhiteSpace(SelectedSourceFormat?.Selector);
    public string StartDownloadButtonText => IsPreparingDownload ? "准备中…" : IsScheduledDownloadEnabled ? "加入计划" : "开始下载";
    public bool IsLoadingCollectionFolders => _destination.IsLoadingCollectionFolders;
    public bool CanEditDownloadDestination
        => !IsDownloading && !IsPreparingDownload && !IsLoadingCollectionFolders;
    public bool CanSelectExistingCollectionFolder
        => _destination.HasFolders && CanEditDownloadDestination;
    public string ExistingCollectionFolderPlaceholder
        => _destination.ExistingCollectionFolderPlaceholder;

    public event Action<string, bool>? RequestShowNotification;

    public DownloadViewModel(
        DownloadQueue downloadManager,
        ConfigService configService,
        IVideoInfoProvider videoInfoProvider,
        DownloadPreflightService? preflightService = null,
        HistoryService? historyService = null,
        DownloadDuplicateDetector? duplicateDetector = null,
        ExistingCollectionFolderStore? collectionFolderStore = null)
        : this(
            downloadManager,
            configService,
            videoInfoProvider,
            StartProcess,
            null,
            preflightService,
            historyService,
            duplicateDetector,
            collectionFolderStore)
    {
    }

    internal DownloadViewModel(
        DownloadQueue downloadManager,
        ConfigService configService,
        IVideoInfoProvider videoInfoProvider,
        Action<ProcessStartInfo> startProcess,
        Func<string?>? readClipboardText = null,
        DownloadPreflightService? preflightService = null,
        HistoryService? historyService = null,
        DownloadDuplicateDetector? duplicateDetector = null,
        ExistingCollectionFolderStore? collectionFolderStore = null,
        Func<string, string?>? selectDirectory = null,
        System.Windows.Threading.Dispatcher? logDispatcher = null)
    {
        _downloadManager = downloadManager;
        _configService = configService;
        _videoInfoProvider = videoInfoProvider;
        _preflightService = preflightService ?? new DownloadPreflightService();
        _historyService = historyService;
        _duplicateDetector = duplicateDetector;
        _destination = new DownloadDestinationViewModel(configService,
            collectionFolderStore ?? new ExistingCollectionFolderStore(historyService, configService),
            selectDirectory);
        _destination.PropertyChanged += OnDestinationPropertyChanged;
        _destination.NotificationRequested += (message, success) => RequestShowNotification?.Invoke(message, success);
        _startProcess = startProcess;
        _readClipboardText = readClipboardText ?? ReadClipboardText;
        _logRefresh = new CoalescedUiRefresh(FlushLogLines, logDispatcher);
        _transferRefresh = new CoalescedUiRefresh(() => OnPropertyChanged(nameof(CurrentTransferText)));
        LogLines.CollectionChanged += (_, _) =>
        {
            if (!_isFlushingLogs)
                OnPropertyChanged(nameof(LogText));
        };
        RebuildSourceFormatOptions();

        // 转发下载管理器的日志
        _downloadManager.LogReceived += AppendLogLine;
    }

    internal void AppendLogLine(string line)
    {
        lock (_pendingLogGate)
        {
            _pendingLogLines.Enqueue(line);
            while (_pendingLogLines.Count > MaxLogLines)
                _pendingLogLines.Dequeue();
        }
        _logRefresh.Request();
    }

    private void FlushLogLines()
    {
        string[] lines;
        lock (_pendingLogGate)
        {
            lines = _pendingLogLines.ToArray();
            _pendingLogLines.Clear();
        }
        if (lines.Length == 0)
            return;

        _isFlushingLogs = true;
        try
        {
            foreach (var line in lines)
                LogLines.Add(line);
            while (LogLines.Count > MaxLogLines)
                LogLines.RemoveAt(0);
        }
        finally
        {
            _isFlushingLogs = false;
            OnPropertyChanged(nameof(LogText));
        }
    }

    partial void OnUrlChanged(string value)
    {
        _inputUrls = ShareUrlExtractor.EnumerateValidUrls(value).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        CancelParse();
        CancelDownloadPreparation();
        _inputRevision++;
        PreviewInfo = null;
        CustomFileName = "";
        ParseErrorMessage = "";
        UrlError = _inputUrls.Length == 0 && !string.IsNullOrWhiteSpace(value)
            ? "未识别到有效链接，请粘贴网页地址、媒体直链或 Telegram 消息链接。"
            : null;
        if (!ShouldRetainCurrentTaskOnUrlChange())
        {
            DetachCurrentTask();
            PageState = DownloadPageState.Idle;
        }
        ParseCommand.NotifyCanExecuteChanged();
    }

    private bool ShouldRetainCurrentTaskOnUrlChange()
    {
        if (CurrentTask is null)
            return false;

        if (CurrentTask.Status is DownloadStatus.Scheduled
            or DownloadStatus.Resolving
            or DownloadStatus.Downloading
            or DownloadStatus.Paused
            or DownloadStatus.Merging)
        {
            return true;
        }

        // 刚入队时 Status 可能仍是 Waiting，但页面已进入下载/计划态。
        return PageState is DownloadPageState.Scheduled or DownloadPageState.Downloading
            && CurrentTask.Status == DownloadStatus.Waiting;
    }

    partial void OnPageStateChanged(DownloadPageState value)
        => ParseCommand.NotifyCanExecuteChanged();

    partial void OnPreviewInfoChanged(VideoInfo? value)
        => RebuildSourceFormatOptions();

    partial void OnSelectedFormatChanged(string value)
        => RebuildSourceFormatOptions();

    partial void OnIsScheduledDownloadEnabledChanged(bool value)
        => ScheduleValidationMessage = "";

    partial void OnScheduledStartTextChanged(string value)
        => ScheduleValidationMessage = "";

    partial void OnSelectedSourceFormatChanged(SourceFormatChoice? value)
        => OnPropertyChanged(nameof(UsesAutomaticSourceFormat));

    partial void OnIsDownloadingChanged(bool value)
        => NotifyDestinationCommandsCanExecuteChanged();

    partial void OnIsPreparingDownloadChanged(bool value)
        => NotifyDestinationCommandsCanExecuteChanged();

    partial void OnCurrentTaskChanged(DownloadTask? oldValue, DownloadTask? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnCurrentTaskPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnCurrentTaskPropertyChanged;
        else
            IsDownloading = false;
        OnPropertyChanged(nameof(CanParse));
        ParseCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// 初始化默认值
    /// </summary>
    public void Initialize()
    {
        var config = _configService.Config;
        SelectedFormat = config.DefaultFormat;
        SelectedQuality = config.DefaultQuality switch
        {
            "best" => "最高画质",
            "2160" => "2160p (4K)",
            "1080" => "1080p",
            "720" => "720p",
            "480" => "480p",
            _ => "最高画质"
        };
        SelectedSubtitle = config.DefaultSubtitle switch
        {
            "none" => "不下载",
            "auto" => "自动字幕",
            "all" => "全部字幕",
            _ => "不下载"
        };
        RefreshRuntimeConfigDisplay();
    }

    public void RefreshRuntimeConfigDisplay()
    {
        var config = _configService.Config;
        _destination.RefreshFromConfiguration();
        ProxyStatusText = DescribeProxyStatus(config);
        ConcurrentFragmentsText = DescribeConcurrentFragments(config);
    }

    public Task InitializeExistingCollectionFoldersAsync()
        => LoadExistingCollectionFoldersAsync(forceRefresh: false);

    /// <summary>
    /// 从剪贴板粘贴 URL
    /// </summary>
    [RelayCommand]
    private void PasteUrl()
    {
        string? text;
        try
        {
            text = _readClipboardText();
        }
        catch (COMException)
        {
            RequestShowNotification?.Invoke("剪贴板正被占用，请稍后再试。", false);
            return;
        }

        if (TryImportMultipleLinks(text))
            return;
        if (ShareUrlExtractor.EnumerateValidUrls(text).FirstOrDefault() is { } url)
            Url = url;
        else
            RequestShowNotification?.Invoke("剪贴板中没有可识别的链接。", false);
    }

    internal bool TryImportMultipleLinks(string? text)
    {
        if (text is null || !ShareUrlExtractor.EnumerateValidUrls(text).Distinct(StringComparer.Ordinal).Skip(1).Any())
            return false;

        BatchImportRequested?.Invoke(text);
        return true;
    }

    private static string? ReadClipboardText()
        => Clipboard.ContainsText() ? Clipboard.GetText() : null;

    /// <summary>
    /// 浏览选择下载目录
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditDestination))]
    private Task BrowseDirectory() => _destination.BrowseAsync();

    [RelayCommand(CanExecute = nameof(CanClearSelectedCollectionFolder))]
    private void ClearSelectedCollectionFolder() => SelectedCollectionFolder = null;

    private bool CanClearSelectedCollectionFolder()
        => SelectedCollectionFolder is not null && CanEditDestination();

    private bool CanEditDestination() => CanEditDownloadDestination;

    [RelayCommand(CanExecute = nameof(CanEditDestination))]
    private Task RefreshExistingCollectionFolders()
        => LoadExistingCollectionFoldersAsync(forceRefresh: true);

    private Task LoadExistingCollectionFoldersAsync(bool forceRefresh)
        => _destination.LoadAsync(forceRefresh);

    private void OnDestinationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DownloadDestinationViewModel.HasFolders))
            OnPropertyChanged(e.PropertyName);
        if (e.PropertyName is nameof(DownloadDestinationViewModel.IsLoadingCollectionFolders)
            or nameof(DownloadDestinationViewModel.HasFolders))
        {
            OnPropertyChanged(nameof(CanEditDownloadDestination));
            OnPropertyChanged(nameof(CanSelectExistingCollectionFolder));
        }
        if (e.PropertyName is nameof(DownloadDestinationViewModel.SelectedCollectionFolder)
            or nameof(DownloadDestinationViewModel.IsLoadingCollectionFolders))
            NotifyDestinationCommandsCanExecuteChanged();

    }
    private void NotifyDestinationCommandsCanExecuteChanged()
    {
        BrowseDirectoryCommand.NotifyCanExecuteChanged();
        RefreshExistingCollectionFoldersCommand.NotifyCanExecuteChanged();
        ClearSelectedCollectionFolderCommand.NotifyCanExecuteChanged();
    }
    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanParse))]
    private async Task Parse()
    {
        if (IsParsing)
            return;

        if (_inputUrls.Length > 1)
        {
            BatchImportRequested?.Invoke(Url);
            return;
        }
        var cleanUrl = _inputUrls.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(cleanUrl))
        {
            UrlError = "未能从输入中识别出有效链接";
            return;
        }

        CancelParse();
        CancelDownloadPreparation();
        _inputRevision++;
        var requestId = ++_parseRequestId;
        using var cts = new CancellationTokenSource();
        _parseCts = cts;
        PreviewInfo = null;
        CustomFileName = "";
        ParseErrorMessage = "";
        DetachCurrentTask();
        PageState = DownloadPageState.Parsing;

        try
        {
            var info = await _videoInfoProvider.GetVideoInfoAsync(cleanUrl, cts.Token);
            if (cts.IsCancellationRequested || requestId != _parseRequestId)
                return;

            if (info is null)
            {
                ShowParseError("解析失败，请检查链接或稍后重试。");
                return;
            }

            if (string.IsNullOrWhiteSpace(info.Url))
                info.Url = cleanUrl;

            PreviewInfo = info;
            CustomFileName = PreviewInfo.Title;
            PageState = DownloadPageState.Ready;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && requestId == _parseRequestId)
                ShowParseError($"解析失败: {ex.Message}", (ex as VideoInfoFetchException)?.DiagnosticLines);
        }
        finally
        {
            if (_parseCts == cts)
                _parseCts = null;
        }
    }

    /// <summary>
    /// 复制日志到剪贴板
    /// </summary>
    [RelayCommand]
    private void CopyLog()
    {
        var text = GetLogTextForCopy();
        if (text.Length > 0)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, true);
            }
            catch
            {
                // 剪贴板被占用时静默忽略
            }
        }
    }

    internal string GetLogTextForCopy()
    {
        FlushLogLines();
        return LogText;
    }

    /// <summary>
    /// 清空日志
    /// </summary>
    [RelayCommand]
    private void ClearLog()
    {
        lock (_pendingLogGate)
            _pendingLogLines.Clear();
        LogLines.Clear();
    }

    [RelayCommand]
    private void CancelParse()
    {
        _parseRequestId++;
        _parseCts?.Cancel();
        _parseCts?.Dispose();
        _parseCts = null;
        if (PageState == DownloadPageState.Parsing)
        {
            PageState = DownloadPageState.Idle;
        }
        CustomFileName = "";
    }

    private void ShowParseError(string message, IReadOnlyList<string>? diagnosticLines = null)
    {
        message = SensitiveText.Redact(message);
        PreviewInfo = null;
        ParseErrorMessage = message;
        PageState = DownloadPageState.Failed;
        foreach (var line in YtDlpMetadataParser.EnumerateProcessLines(message).Concat(diagnosticLines ?? []))
            AppendLogLine($"[{DateTime.Now:HH:mm:ss}] {SensitiveText.Redact(line)}");
    }

    internal static bool TryParseScheduledStart(
        string text,
        DateTimeOffset now,
        out DateTimeOffset scheduledStart,
        out string error)
        => DownloadSchedule.TryParse(text, now, TimeZoneInfo.Local, out scheduledStart, out error);

    private static string CreateDefaultScheduledStartText()
        => DateTime.Now.AddMinutes(30).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    internal static IReadOnlyList<SourceFormatChoice> BuildSourceFormatChoices(
        VideoInfo? videoInfo,
        string outputFormat)
        => SourceFormatCatalog.Build(videoInfo, outputFormat);

    private void RebuildSourceFormatOptions()
    {
        var previousSelector = SelectedSourceFormat?.Selector;
        var choices = BuildSourceFormatChoices(PreviewInfo, SelectedFormat);
        SourceFormatOptions.Clear();
        foreach (var choice in choices)
            SourceFormatOptions.Add(choice);

        SelectedSourceFormat = SourceFormatOptions.FirstOrDefault(choice =>
                                   string.Equals(choice.Selector, previousSelector, StringComparison.Ordinal))
                               ?? SourceFormatOptions.FirstOrDefault();
        OnPropertyChanged(nameof(HasResolvedSourceFormats));
    }

    internal static string DescribeProxyStatus(AppConfig config)
    {
        if (!config.UseProxy)
            return "未启用";

        if (string.IsNullOrWhiteSpace(config.ProxyAddress))
            return "已启用，地址未配置";
        return Uri.TryCreate(config.ProxyAddress, UriKind.Absolute, out var proxy)
               && !string.IsNullOrWhiteSpace(proxy.Host)
            ? proxy.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : "已启用";
    }

    internal static string DescribeConcurrentFragments(AppConfig config)
    {
        var effective = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            config.ConcurrentFragments,
            config.MaxConcurrentDownloads);
        return effective == config.ConcurrentFragments
            ? $"{effective} 分片"
            : $"{effective} 分片（智能限流）";
    }

    private static string FormatDuration(double seconds)
    {
        if (seconds <= 0)
            return "时长未知";

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Hours > 0 ? $"{ts:hh\\:mm\\:ss}" : $"{ts:mm\\:ss}";
    }

    /// <summary>
    /// 从粘贴文本中提取第一个 http/https URL（支持抖音分享文本等）
    /// </summary>
    internal static string? ExtractUrl(string input)
        => ShareUrlExtractor.Extract(input);

    [RelayCommand]
    private async Task RunPrimaryAction()
    {
        if (IsReady)
        {
            await StartDownloadCommand.ExecuteAsync(null);
            return;
        }

        if (ParseCommand.CanExecute(null))
            await ParseCommand.ExecuteAsync(null);
    }

    public static bool IsValidClipboardUrl(string text, string currentUrl, string lastPromptedUrl)
        => GetNewClipboardLinks(text, currentUrl, lastPromptedUrl) is not null;

    private static string? GetNewClipboardLinks(string text, string currentUrl, string lastPromptedUrl)
    {
        // Keep only detected links. Clipboard prompts must never retain surrounding text.
        var links = string.Join('\n', ShareUrlExtractor.EnumerateValidUrls(text).Distinct(StringComparer.Ordinal));
        return links.Length == 0 || links == currentUrl?.Trim() || links == lastPromptedUrl?.Trim()
            ? null : links;
    }

    public void CheckClipboardAndPrompt(string clipboardText)
    {
        if (GetNewClipboardLinks(clipboardText, Url, _lastClipboardPromptUrl) is { } extracted)
        {
            ClipboardPromptUrl = extracted;
            _lastClipboardPromptUrl = extracted;
            ClipboardLinkDetected?.Invoke(extracted);
        }
    }
}
