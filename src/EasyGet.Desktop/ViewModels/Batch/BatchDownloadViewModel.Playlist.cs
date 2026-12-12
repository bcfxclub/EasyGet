using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace EasyGet.ViewModels;

public partial class BatchDownloadViewModel
{
    private readonly YtDlpService _ytDlpService;

    private readonly Func<string, CancellationToken, Task<PlaylistInfo>> _getPlaylistInfoAsync;

    private Dictionary<string, PlaylistEntryInfo> _collectionByUrl = new(StringComparer.Ordinal);

    private string _pendingCollectionTitle = "";
    private PlaylistInfo? _pendingCollectionInfo;

    private bool _updatingPlaylistSelection;

    [ObservableProperty] private bool _isImportingPlaylist;
    [ObservableProperty] private string _playlistUrl = "";
    [ObservableProperty] private bool _trackCollectionUpdates = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBatchDownloadMode))]
    private bool _isCollectionUpdatesMode;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlaylistPreview))]
    private string _playlistTitle = "";

    public SnapshotCollection<PlaylistEntryInfo> PlaylistEntries { get; } = [];
    public SnapshotCollection<PlaylistSectionInfo> PlaylistSections { get; } = [];
    public CollectionUpdatesViewModel? CollectionUpdatesVM { get; }

    public bool HasPlaylistPreview => PlaylistEntries.Count > 0;
    public bool IsBatchDownloadMode => !IsCollectionUpdatesMode;
    public bool HasTrackablePlaylist => _pendingCollectionInfo is not null
                                        && !string.IsNullOrWhiteSpace(_pendingCollectionInfo.SourceUrl)
                                        && !string.IsNullOrWhiteSpace(_pendingCollectionInfo.CanonicalKey);
    public bool CanEditPlaylistPreview => IsBatchInputStep && !IsImportingPlaylist && !IsDownloading;
    public int SelectedPlaylistEntryCount => PlaylistEntries.Count(entry => entry.IsSelected);
    public string PlaylistSelectionSummary => PlaylistEntries.Count == 0
        ? ""
        : $"已选择 {SelectedPlaylistEntryCount}/{PlaylistEntries.Count} 个条目";

    private async Task<PlaylistInfo> FetchCompletePlaylistInfoAsync(
        string url,
        CancellationToken cancellationToken)
    {
        var result = await _ytDlpService.FetchPlaylistInfoAsync(url, cancellationToken);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "未能完整读取合集，请检查链接或登录状态后重试。"
                    : result.ErrorMessage);
        }

        return result.Info;
    }

    public async Task ShowCollectionUpdatesAsync(long? subscriptionId = null)
    {
        IsCollectionUpdatesMode = true;
        if (CollectionUpdatesVM is null)
            return;

        if (subscriptionId is > 0)
            await CollectionUpdatesVM.SelectSubscriptionAsync(subscriptionId.Value);
        else
            await CollectionUpdatesVM.InitializeAsync();
    }

    [RelayCommand]
    private void SetBatchPageMode(string? mode)
    {
        IsCollectionUpdatesMode = string.Equals(
            mode,
            "updates",
            StringComparison.OrdinalIgnoreCase);
        if (IsCollectionUpdatesMode && CollectionUpdatesVM is not null)
            _ = CollectionUpdatesVM.InitializeAsync();
    }

    private void RefreshPlaylistPreview()
    {
        OnPropertyChanged(nameof(HasPlaylistPreview));
        RefreshPlaylistSelection();
    }

    private void OnPlaylistEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlaylistEntryInfo.IsSelected) || _updatingPlaylistSelection)
            return;

        UpdateUrlsFromPlaylistSelection();
        RefreshPlaylistSelection();
    }

    private void RefreshPlaylistSelection()
    {
        RebuildPlaylistSections();
        OnPropertyChanged(nameof(SelectedPlaylistEntryCount));
        OnPropertyChanged(nameof(PlaylistSelectionSummary));
        ResolveBatchNamesCommand.NotifyCanExecuteChanged();
    }

    private static string Section(PlaylistEntryInfo entry)
        => string.IsNullOrWhiteSpace(entry.SectionTitle) ? "未分组" : entry.SectionTitle.Trim();

    private void RebuildPlaylistSections()
        => PlaylistSections.ReplaceWith(PlaylistEntries.GroupBy(Section, StringComparer.Ordinal)
            .Select(group => new PlaylistSectionInfo
            {
                Title = group.Key,
                EntryCount = group.Count(),
                SelectedEntryCount = group.Count(entry => entry.IsSelected)
            }));

    partial void OnPlaylistUrlChanged(string value)
        => ImportPlaylistCommand.NotifyCanExecuteChanged();

    partial void OnIsImportingPlaylistChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditPlaylistPreview));
        ImportPlaylistCommand.NotifyCanExecuteChanged();
        ResolveBatchNamesCommand.NotifyCanExecuteChanged();
        StartBatchDownloadCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanImportPlaylist))]
    private async Task ImportPlaylist()
    {
        if (!CanImportPlaylist())
            return;

        IsImportingPlaylist = true;
        try
        {
            var sourceUrl = PlaylistUrl.Trim();
            var playlist = await _getPlaylistInfoAsync(sourceUrl, CancellationToken.None);
            if (ApplyPlaylistImport(playlist))
                PlaylistUrl = "";
            else
                RequestShowNotification?.Invoke("未能从该链接读取播放列表，请检查链接或登录状态", false);
        }
        catch (Exception ex)
        {
            RequestShowNotification?.Invoke($"播放列表导入失败：{ex.Message}", false);
        }
        finally
        {
            IsImportingPlaylist = false;
        }
    }

    private bool CanImportPlaylist()
        => !string.IsNullOrWhiteSpace(PlaylistUrl)
           && !IsImportingPlaylist
           && IsBatchInputStep
           && !IsResolvingNames
           && !IsDownloading;

    internal bool ApplyPlaylistImport(PlaylistInfo playlist)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        var sourceEntries = playlist.Entries.Count > 0
            ? playlist.Entries
            : [.. playlist.Urls.Select((url, index) => new PlaylistEntryInfo
            {
                Url = url,
                OriginalIndex = index + 1,
                Kind = PlaylistEntryKind.Unknown
            })];
        var entries = sourceEntries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Url))
            .DistinctBy(entry => entry.Url.Trim(), StringComparer.Ordinal)
            .Select((entry, index) => ClonePlaylistEntry(entry, index + 1))
            .ToList();
        if (entries.Count == 0)
            return false;

        if (!IsBatchInputStep || IsResolvingNames || IsDownloading)
            return false;

        _collectionByUrl = entries.ToDictionary(item => item.Url, StringComparer.Ordinal);
        PlaylistEntries.ReplaceWith(entries);
        PlaylistTitle = _pendingCollectionTitle = playlist.Title.Trim();
        _pendingCollectionInfo = ClonePlaylistInfoForTracking(playlist, entries);
        TrackCollectionUpdates = true;
        OnPropertyChanged(nameof(HasTrackablePlaylist));
        UpdateUrlsFromPlaylistSelection();
        RequestShowNotification?.Invoke(
            string.IsNullOrWhiteSpace(playlist.Title)
                ? $"已导入 {entries.Count} 个播放列表条目"
                : $"已导入“{playlist.Title}”的 {entries.Count} 个条目",
            true);
        return true;
    }

    private static PlaylistEntryInfo ClonePlaylistEntry(PlaylistEntryInfo entry, int fallbackIndex)
        => new()
        {
            Id = entry.Id.Trim(),
            IeKey = entry.IeKey.Trim(),
            ExtractorKey = entry.ExtractorKey.Trim(),
            Url = entry.Url.Trim(),
            OriginalTitle = entry.OriginalTitle.Trim(),
            OriginalIndex = entry.OriginalIndex > 0 ? entry.OriginalIndex : fallbackIndex,
            SectionTitle = entry.SectionTitle.Trim(),
            ParentTitle = entry.ParentTitle.Trim(),
            Level = Math.Max(0, entry.Level),
            Kind = entry.Kind,
            Resources = entry.Resources,
            IsSelected = true
        };

    private static PlaylistInfo ClonePlaylistInfoForTracking(
        PlaylistInfo playlist,
        IReadOnlyCollection<PlaylistEntryInfo> entries)
        => new()
        {
            Id = playlist.Id.Trim(),
            ExtractorKey = playlist.ExtractorKey.Trim(),
            Title = playlist.Title.Trim(),
            SourceUrl = playlist.SourceUrl.Trim(),
            Entries = [.. entries],
            Urls = [.. entries.Select(entry => entry.Url.Trim())]
        };

    private void UpdateUrlsFromPlaylistSelection()
    {
        // Structured entries already contain the original title and URL. Do not re-parse
        // display text (a title can itself contain a URL or the title separator).
        _parsedInput = [.. PlaylistEntries.Where(entry => entry.IsSelected).OrderBy(entry => entry.OriginalIndex)
            .Select(entry => new ParsedBatchInput(entry.Url, entry.OriginalTitle,
                !string.IsNullOrWhiteSpace(entry.OriginalTitle)))];
        _updatingPlaylistSelection = true;
        try
        {
            UrlsText = string.Join("\n", _parsedInput.Select(BatchInputParser.Format));
            InputSummary = _parsedInput.Count == 0 ? "请选择合集条目" : "Ctrl+Enter 解析名称";
        }
        finally { _updatingPlaylistSelection = false; }
    }

    [RelayCommand]
    private void SelectAllPlaylistEntries() => SetPlaylistSelection(true);

    [RelayCommand]
    private void ClearPlaylistSelection() => SetPlaylistSelection(false);

    [RelayCommand]
    private void SelectPlaylistSection(string? sectionTitle)
    {
        if (!string.IsNullOrWhiteSpace(sectionTitle))
            SetPlaylistSelection(true, sectionTitle);
    }

    private void SetPlaylistSelection(bool selected, string? section = null)
    {
        if (PlaylistEntries.Count == 0)
            return;
        _updatingPlaylistSelection = true;
        try
        {
            foreach (var entry in PlaylistEntries)
                if (section == null || Section(entry) == section)
                    entry.IsSelected = selected;
        }
        finally { _updatingPlaylistSelection = false; }

        UpdateUrlsFromPlaylistSelection();
        RefreshPlaylistSelection();
    }

    private void ClearPlaylistPreview()
    {
        PlaylistEntries.Clear();
        PlaylistTitle = "";
        ClearPendingCollectionImport();
    }

    private void ClearPendingCollectionImport()
    {
        _pendingCollectionTitle = "";
        _collectionByUrl.Clear();
        _pendingCollectionInfo = null;
        TrackCollectionUpdates = true;
        OnPropertyChanged(nameof(HasTrackablePlaylist));
    }
}
