using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyGet.Models;
using EasyGet.Services;

namespace EasyGet.ViewModels;

public partial class BatchDownloadViewModel
{
    private readonly YtDlpService _ytDlpService;

    private readonly Func<string, CancellationToken, Task<PlaylistInfo>> _getPlaylistInfoAsync;

    private readonly HashSet<PlaylistEntryInfo> _trackedPlaylistEntries = [];

    private string _pendingCollectionTitle = "";
    private List<string> _pendingCollectionUrls = [];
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

    public ObservableCollection<PlaylistEntryInfo> PlaylistEntries { get; } = [];
    public ObservableCollection<PlaylistSectionInfo> PlaylistSections { get; } = [];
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

    private void OnPlaylistEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_updatingPlaylistSelection)
            return;
        RefreshPlaylistPreview();
    }

    private void RefreshPlaylistPreview()
    {
        SynchronizePlaylistEntrySubscriptions();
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

    private void SynchronizePlaylistEntrySubscriptions()
    {
        var current = PlaylistEntries.ToHashSet();
        foreach (var entry in _trackedPlaylistEntries
                     .Where(entry => !current.Contains(entry))
                     .ToList())
        {
            entry.PropertyChanged -= OnPlaylistEntryPropertyChanged;
            _trackedPlaylistEntries.Remove(entry);
        }

        foreach (var entry in PlaylistEntries.Where(entry => _trackedPlaylistEntries.Add(entry)))
            entry.PropertyChanged += OnPlaylistEntryPropertyChanged;
    }

    private void RebuildPlaylistSections()
    {
        var sectionStates = PlaylistEntries
            .GroupBy(entry => string.IsNullOrWhiteSpace(entry.SectionTitle)
                ? "未分组"
                : entry.SectionTitle.Trim(), StringComparer.Ordinal)
            .Select(group => new PlaylistSectionInfo
            {
                Title = group.Key,
                EntryCount = group.Count(),
                SelectedEntryCount = group.Count(entry => entry.IsSelected)
            })
            .ToList();

        PlaylistSections.Clear();
        foreach (var section in sectionStates)
            PlaylistSections.Add(section);
    }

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
            : playlist.Urls.Select((url, index) => new PlaylistEntryInfo
            {
                Url = url,
                OriginalIndex = index + 1,
                Kind = PlaylistEntryKind.Unknown
            }).ToList();
        var entries = sourceEntries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Url))
            .GroupBy(entry => entry.Url.Trim(), StringComparer.Ordinal)
            .Select(group => group.First())
            .Select((entry, index) => ClonePlaylistEntry(entry, index + 1))
            .ToList();
        if (entries.Count == 0)
            return false;

        if (!IsBatchInputStep || IsResolvingNames || IsDownloading)
            return false;

        _updatingPlaylistSelection = true;
        try
        {
            foreach (var tracked in _trackedPlaylistEntries)
                tracked.PropertyChanged -= OnPlaylistEntryPropertyChanged;
            _trackedPlaylistEntries.Clear();
            PlaylistEntries.Clear();
            foreach (var entry in entries)
                PlaylistEntries.Add(entry);
        }
        finally
        {
            _updatingPlaylistSelection = false;
        }

        RefreshPlaylistPreview();
        PlaylistTitle = playlist.Title.Trim();
        _pendingCollectionTitle = playlist.Title.Trim();
        _pendingCollectionUrls = entries.Select(entry => entry.Url).ToList();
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
            Entries = entries.Select((entry, index) => ClonePlaylistEntry(entry, index + 1)).ToList(),
            Urls = entries.Select(entry => entry.Url.Trim()).ToList()
        };

    private void UpdateUrlsFromPlaylistSelection()
    {
        if (PlaylistEntries.Count == 0)
            return;

        _updatingPlaylistSelection = true;
        try
        {
            UrlsText = string.Join(
                "\n",
                PlaylistEntries
                    .Where(entry => entry.IsSelected)
                    .OrderBy(entry => entry.OriginalIndex)
                    .Select(entry => BatchInputParser.Format(new ParsedBatchInput(
                        entry.Url,
                        entry.OriginalTitle,
                        !string.IsNullOrWhiteSpace(entry.OriginalTitle)))));
        }
        finally
        {
            _updatingPlaylistSelection = false;
        }
    }

    [RelayCommand]
    private void SelectAllPlaylistEntries() => SetPlaylistSelection(true);

    [RelayCommand]
    private void ClearPlaylistSelection() => SetPlaylistSelection(false);

    private void SetPlaylistSelection(bool selected)
    {
        if (PlaylistEntries.Count == 0)
            return;

        _updatingPlaylistSelection = true;
        try
        {
            foreach (var entry in PlaylistEntries)
                entry.IsSelected = selected;
        }
        finally
        {
            _updatingPlaylistSelection = false;
        }

        UpdateUrlsFromPlaylistSelection();
        RefreshPlaylistSelection();
    }

    [RelayCommand]
    private void SelectPlaylistSection(string? sectionTitle)
    {
        if (string.IsNullOrWhiteSpace(sectionTitle) || PlaylistEntries.Count == 0)
            return;

        _updatingPlaylistSelection = true;
        try
        {
            foreach (var entry in PlaylistEntries)
            {
                var currentTitle = string.IsNullOrWhiteSpace(entry.SectionTitle)
                    ? "未分组"
                    : entry.SectionTitle.Trim();
                if (string.Equals(currentTitle, sectionTitle, StringComparison.Ordinal))
                    entry.IsSelected = true;
            }
        }
        finally
        {
            _updatingPlaylistSelection = false;
        }

        UpdateUrlsFromPlaylistSelection();
        RefreshPlaylistSelection();
    }

    private void ClearPlaylistPreview()
    {
        foreach (var tracked in _trackedPlaylistEntries)
            tracked.PropertyChanged -= OnPlaylistEntryPropertyChanged;
        _trackedPlaylistEntries.Clear();
        PlaylistEntries.Clear();
        PlaylistSections.Clear();
        PlaylistTitle = "";
        ClearPendingCollectionImport();
    }

    private void ClearPendingCollectionImport()
    {
        _pendingCollectionTitle = "";
        _pendingCollectionUrls = [];
        _pendingCollectionInfo = null;
        TrackCollectionUpdates = true;
        OnPropertyChanged(nameof(HasTrackablePlaylist));
    }
}
