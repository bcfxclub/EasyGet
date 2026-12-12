using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace EasyGet.ViewModels;

/// <summary>
/// 批量下载页 ViewModel
/// </summary>
public partial class BatchDownloadViewModel : ObservableObject
{

    private readonly DownloadQueue _downloadManager;
    private readonly ConfigService _configService;
    private readonly IVideoInfoProvider _videoInfoProvider;
    private readonly DownloadPreflightService _preflightService;
    private readonly HistoryService? _historyService;
    private readonly DownloadDuplicateDetector? _duplicateDetector;
    private readonly DownloadDestinationViewModel _destination;
    private readonly Func<Task<List<DownloadHistory>>>? _loadDownloadHistoryAsync;
    private readonly Func<string?> _readClipboardText;
    private readonly HashSet<BatchDownloadDraft> _untitled = [];
    private List<ParsedBatchInput> _parsedInput = [];
    private CancellationTokenSource? _nameResolutionCts;
    private int _inputRevision;
    private bool _draftsAreExactCollectionImport;
    private string _draftCollectionTitle = "";

    [ObservableProperty] private string _urlsText = "";
    [ObservableProperty] private string _selectedFormat = "mp4";
    [ObservableProperty] private string _selectedQuality = "最高画质";
    [ObservableProperty] private int _linkCount;
    [ObservableProperty] private string _inputSummary = "支持同一行粘贴多个链接";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditBatchDestination))]
    [NotifyPropertyChangedFor(nameof(CanSelectExistingCollectionFolder))]
    [NotifyPropertyChangedFor(nameof(CanEditPendingItems))]
    private bool _isDownloading;

    public string DownloadDirectory
    {
        get => _destination.DownloadDirectory;
        set => _destination.DownloadDirectory = value;
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBatchInputStep))]
    [NotifyPropertyChangedFor(nameof(BatchConfirmationSummary))]
    [NotifyPropertyChangedFor(nameof(CanEditPendingItems))]
    private bool _isNameConfirmationStep;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BatchConfirmationSummary))]
    [NotifyPropertyChangedFor(nameof(CanEditBatchDestination))]
    [NotifyPropertyChangedFor(nameof(CanSelectExistingCollectionFolder))]
    [NotifyPropertyChangedFor(nameof(CanEditPendingItems))]
    private bool _isResolvingNames;
    public ExistingCollectionFolder? SelectedCollectionFolder
    {
        get => _destination.SelectedCollectionFolder;
        set => _destination.SelectedCollectionFolder = value;
    }

    public SnapshotCollection<BatchDownloadDraft> PendingItems { get; } = [];
    public ReadOnlyObservableCollection<ExistingCollectionFolder> ExistingCollectionFolders
        => _destination.ExistingCollectionFolders;
    public bool IsLoadingCollectionFolders => _destination.IsLoadingCollectionFolders;
    public bool IsBatchInputStep => !IsNameConfirmationStep;
    public int MissingTitleCount
    {
        get { lock (_untitled) return _untitled.Count; }
    }
    public bool CanLocateMissingTitle => CanEditPendingItems && MissingTitleCount > 0;
    public string BatchConfirmationSummary => IsResolvingNames
        ? $"正在解析名称 · 已就绪 {PendingItems.Count - MissingTitleCount}/{PendingItems.Count}"
        : MissingTitleCount > 0
            ? $"还有 {MissingTitleCount} 项待填写名称"
            : $"共 {PendingItems.Count} 项，可修改名称后下载";
    public bool CanEditBatchDestination
        => !IsDownloading && !IsResolvingNames && !IsLoadingCollectionFolders;
    public bool CanSelectExistingCollectionFolder
        => _destination.HasFolders && CanEditBatchDestination;
    public bool CanEditPendingItems
        => IsNameConfirmationStep && !IsResolvingNames && !IsDownloading;
    public string ExistingCollectionFolderPlaceholder
        => _destination.ExistingCollectionFolderPlaceholder;

    public string[] FormatOptions { get; } = ["mp4", "mkv", "webm", "mp3 (仅音频)"];
    public string[] QualityOptions { get; } = ["最高画质", "1080p", "720p", "480p"];

    public event Action<string, bool>? RequestShowNotification;
    public Func<string, string, bool>? ConfirmFunc { get; set; } = ConfirmationDialogService.Show;

    internal async Task ImportTextFilesAsync(IEnumerable<string> files)
    {
        var revision = _inputRevision;
        var texts = new List<string>();
        var failed = 0;
        foreach (var file in files.Where(f => string.Equals(Path.GetExtension(f), ".txt", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                texts.Add(await File.ReadAllTextAsync(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                failed++;
            }
        }
        if (failed > 0)
            RequestShowNotification?.Invoke($"有 {failed} 个文本文件无法读取，请检查文件位置和访问权限。", false);
        if (texts.Count == 0)
        {
            if (failed == 0)
                RequestShowNotification?.Invoke("请拖入包含链接的 .txt 文件。", false);
            return;
        }
        if (revision != _inputRevision)
        {
            RequestShowNotification?.Invoke("读取期间链接列表已改变，请重新拖入文件。", false);
            return;
        }
        ImportText(string.Join("\n", texts));
    }

    public void ImportText(string text)
    {
        if (!CanEditPlaylistPreview)
        {
            RequestShowNotification?.Invoke("请先完成当前批次或返回修改，再追加链接。", false);
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            RequestShowNotification?.Invoke("没有可导入的链接文本。", false);
            return;
        }

        var result = BatchInputParser.Merge(UrlsText, text);
        if (result.Changed)
        {
            UrlsText = result.Text;
            ClearPendingCollectionImport();
        }
        RequestShowNotification?.Invoke(result.Summary, result.Changed);
    }

    public BatchDownloadViewModel(
        DownloadQueue downloadManager,
        ConfigService configService,
        YtDlpService ytDlpService,
        DownloadPreflightService? preflightService = null,
        HistoryService? historyService = null,
        DownloadDuplicateDetector? duplicateDetector = null,
        ExistingCollectionFolderStore? collectionFolderStore = null,
        IVideoInfoProvider? videoInfoProvider = null,
        CollectionUpdatesViewModel? collectionUpdatesViewModel = null)
        : this(
            downloadManager,
            configService,
            ytDlpService,
            StartProcess,
            null,
            preflightService,
            historyService,
            duplicateDetector,
            null,
            collectionFolderStore,
            videoInfoProvider,
            collectionUpdatesViewModel: collectionUpdatesViewModel)
    {
    }

    internal BatchDownloadViewModel(
        DownloadQueue downloadManager,
        ConfigService configService,
        YtDlpService ytDlpService,
        Action<ProcessStartInfo> startProcess,
        Func<string?>? readClipboardText = null,
        DownloadPreflightService? preflightService = null,
        HistoryService? historyService = null,
        DownloadDuplicateDetector? duplicateDetector = null,
        Func<string, string?>? selectDirectory = null,
        ExistingCollectionFolderStore? collectionFolderStore = null,
        IVideoInfoProvider? videoInfoProvider = null,
        Func<string, CancellationToken, Task<PlaylistInfo>>? getPlaylistInfoAsync = null,
        Func<Task<List<DownloadHistory>>>? loadDownloadHistoryAsync = null,
        CollectionUpdatesViewModel? collectionUpdatesViewModel = null,
        System.Windows.Threading.Dispatcher? queueDispatcher = null)
    {
        _downloadManager = downloadManager;
        _configService = configService;
        _ytDlpService = ytDlpService;
        _videoInfoProvider = videoInfoProvider ?? new YtDlpVideoInfoProvider(ytDlpService);
        _preflightService = preflightService ?? new DownloadPreflightService();
        _historyService = historyService;
        _duplicateDetector = duplicateDetector;
        _destination = new DownloadDestinationViewModel(configService,
            collectionFolderStore ?? new ExistingCollectionFolderStore(historyService, configService),
            selectDirectory);
        _destination.PropertyChanged += OnDestinationPropertyChanged;
        _destination.NotificationRequested += (message, success) => RequestShowNotification?.Invoke(message, success);
        _getPlaylistInfoAsync = getPlaylistInfoAsync ?? FetchCompletePlaylistInfoAsync;
        _loadDownloadHistoryAsync = loadDownloadHistoryAsync
            ?? (historyService is null ? null : () => historyService.GetAllAsync());
        CollectionUpdatesVM = collectionUpdatesViewModel;
        _startProcess = startProcess;
        _readClipboardText = readClipboardText ?? ReadClipboardText;
        _queueRefresh = new CoalescedUiRefresh(FlushQueueRefresh, queueDispatcher);
        QueueTasks.ObserveItems(OnQueueTaskPropertyChanged, () => RequestQueueRefresh(refreshMembership: true));
        PendingItems.ObserveItems(OnPendingItemPropertyChanged, OnPendingItemsChanged);
        PlaylistEntries.ObserveItems(OnPlaylistEntryPropertyChanged, RefreshPlaylistPreview);
        RefreshQueueState();
    }

    public async Task InitializeAsync()
    {
        await LoadExistingCollectionFoldersAsync(forceRefresh: false);
        if (CollectionUpdatesVM is not null)
            await CollectionUpdatesVM.InitializeAsync();
    }

    public void RefreshRuntimeConfigDisplay() => _destination.RefreshFromConfiguration();

    [RelayCommand(CanExecute = nameof(CanEditDestination))]
    private Task BrowseDirectory() => _destination.BrowseAsync();

    [RelayCommand(CanExecute = nameof(CanClearSelectedCollectionFolder))]
    private void ClearSelectedCollectionFolder() => SelectedCollectionFolder = null;

    private bool CanClearSelectedCollectionFolder()
        => SelectedCollectionFolder is not null && CanEditDestination();

    private bool CanEditDestination() => CanEditBatchDestination;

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
            OnPropertyChanged(nameof(CanEditBatchDestination));
            OnPropertyChanged(nameof(CanSelectExistingCollectionFolder));
        }
        if (e.PropertyName is nameof(DownloadDestinationViewModel.SelectedCollectionFolder)
            or nameof(DownloadDestinationViewModel.IsLoadingCollectionFolders))
            NotifyDestinationCommandsCanExecuteChanged();
        if (e.PropertyName == nameof(DownloadDestinationViewModel.IsLoadingCollectionFolders))
        {
            ResolveBatchNamesCommand.NotifyCanExecuteChanged();
            StartBatchDownloadCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnPendingItemsChanged()
    {
        lock (_untitled)
        {
            _untitled.Clear();
            foreach (var item in PendingItems)
                if (string.IsNullOrWhiteSpace(item.Title))
                    _untitled.Add(item);
        }
        if (IsNameConfirmationStep)
            RefreshNameSummary();
    }

    private void OnPendingItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not BatchDownloadDraft item || e.PropertyName != nameof(BatchDownloadDraft.Title))
            return;
        // Multiple resolver workers can finish together when no UI context is installed.
        bool changed;
        lock (_untitled)
            changed = string.IsNullOrWhiteSpace(item.Title) ? _untitled.Add(item) : _untitled.Remove(item);
        if (changed)
            RefreshNameSummary();
    }

    private void RefreshNameSummary()
    {
        OnPropertyChanged(nameof(BatchConfirmationSummary));
        OnPropertyChanged(nameof(CanLocateMissingTitle));
        StartBatchDownloadCommand.NotifyCanExecuteChanged();
    }

    partial void OnUrlsTextChanged(string value)
    {
        _inputRevision++;
        if (IsNameConfirmationStep)
            ResetNameConfirmation();

        if (!_updatingPlaylistSelection && PlaylistEntries.Count > 0)
            ClearPlaylistPreview();

        if (!_updatingPlaylistSelection)
        {
            _parsedInput = BatchInputParser.Parse(value, out var summary);
            InputSummary = summary;
        }
        LinkCount = _parsedInput.Count;
        ResolveBatchNamesCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsDownloadingChanged(bool value) => RefreshBatchActions();
    partial void OnIsResolvingNamesChanged(bool value) => RefreshBatchActions();
    partial void OnIsNameConfirmationStepChanged(bool value) => RefreshBatchActions();

    private void RefreshBatchActions()
    {
        OnPropertyChanged(nameof(CanLocateMissingTitle));
        OnPropertyChanged(nameof(CanEditPlaylistPreview));
        ResolveBatchNamesCommand.NotifyCanExecuteChanged();
        StartBatchDownloadCommand.NotifyCanExecuteChanged();
        EditBatchInputCommand.NotifyCanExecuteChanged();
        RemovePendingItemCommand.NotifyCanExecuteChanged();
        ImportPlaylistCommand.NotifyCanExecuteChanged();
        NotifyDestinationCommandsCanExecuteChanged();
    }

    private void NotifyDestinationCommandsCanExecuteChanged()
    {
        BrowseDirectoryCommand.NotifyCanExecuteChanged();
        RefreshExistingCollectionFoldersCommand.NotifyCanExecuteChanged();
        ClearSelectedCollectionFolderCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void PasteUrls()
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

        ImportText(text ?? "");
    }

    private static string? ReadClipboardText()
        => Clipboard.ContainsText() ? Clipboard.GetText() : null;

    [RelayCommand(CanExecute = nameof(CanResolveBatchNames))]
    private async Task ResolveBatchNames()
    {
        if (!CanResolveBatchNames())
            return;

        var inputRevision = _inputRevision;
        var parsedItems = _parsedInput;
        var isExactCollectionImport = _collectionByUrl.Count != 0
            && parsedItems.All(item => _collectionByUrl.ContainsKey(item.Url));
        var knownUrls = new HashSet<string>(
            _downloadManager.Tasks.Select(task => task.Url),
            StringComparer.Ordinal);
        var validItems = isExactCollectionImport && TrackCollectionUpdates
            ? parsedItems
            : [.. parsedItems.Where(item => knownUrls.Add(item.Url))];
        if (validItems.Count == 0)
        {
            RequestShowNotification?.Invoke("没有新增任务：这些链接已经在下载队列中", false);
            return;
        }

        ResetNameConfirmation();
        _draftsAreExactCollectionImport = isExactCollectionImport;
        _draftCollectionTitle = isExactCollectionImport ? _pendingCollectionTitle : "";

        PendingItems.ReplaceWith(validItems.Select(item =>
        {
            var entry = isExactCollectionImport ? _collectionByUrl[item.Url] : null;
            return new BatchDownloadDraft(item.Url, item.Title, item.HasProvidedTitle,
                entry?.OriginalIndex ?? 0, entry is null ? 0 : _collectionByUrl.Count,
                entry?.StableKey ?? "", entry?.Resources);
        }));

        IsNameConfirmationStep = true;
        IsResolvingNames = true;
        var cts = new CancellationTokenSource();
        _nameResolutionCts = cts;
        try
        {
            var resolver = new BatchNameResolver(_videoInfoProvider, _draftCollectionTitle);
            await resolver.ResolveAsync(PendingItems.ToArray(), cts.Token);
            if (inputRevision != _inputRevision || !IsNameConfirmationStep)
                return;

            var unresolvedCount = MissingTitleCount;
            if (unresolvedCount > 0)
            {
                RequestShowNotification?.Invoke(
                    $"有 {unresolvedCount} 个名称未能解析，请手动填写后继续",
                    false);
            }
            else if (validItems.Count < parsedItems.Count)
            {
                RequestShowNotification?.Invoke(
                    $"已解析 {validItems.Count} 个名称，并跳过 {parsedItems.Count - validItems.Count} 个队列内重复链接",
                    true);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            RequestShowNotification?.Invoke($"批量名称解析失败：{ex.Message}", false);
        }
        finally
        {
            if (ReferenceEquals(_nameResolutionCts, cts))
            {
                _nameResolutionCts = null;
                IsResolvingNames = false;
            }
            cts.Dispose();
        }
    }

    private bool CanResolveBatchNames()
        => LinkCount > 0
           && IsBatchInputStep
           && !IsDownloading
           && !IsResolvingNames
           && !IsImportingPlaylist
           && !IsLoadingCollectionFolders;

    [RelayCommand(CanExecute = nameof(CanEditBatchInput))]
    private void EditBatchInput()
        => ResetNameConfirmation();

    private bool CanEditBatchInput()
        => IsNameConfirmationStep && !IsDownloading;

    [RelayCommand(CanExecute = nameof(CanRemovePendingItem))]
    private void RemovePendingItem(BatchDownloadDraft? item)
    {
        if (item is null || !CanEditPendingItems)
            return;

        PendingItems.Remove(item);
        if (PendingItems.Count == 0)
            ResetNameConfirmation();
    }

    private bool CanRemovePendingItem(BatchDownloadDraft? item)
        => item is not null && CanEditPendingItems;

    private void ResetNameConfirmation()
    {
        _nameResolutionCts?.Cancel();
        _nameResolutionCts = null;
        PendingItems.Clear();
        _draftsAreExactCollectionImport = false;
        _draftCollectionTitle = "";
        IsResolvingNames = false;
        IsNameConfirmationStep = false;
        StartBatchDownloadCommand.NotifyCanExecuteChanged();
    }
}
