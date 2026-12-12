namespace EasyGet.ViewModels;

public partial class BatchDownloadDraft(
    string url,
    string title,
    bool hasProvidedTitle,
    int collectionItemIndex = 0,
    int collectionItemCount = 0,
    string collectionEntryKey = "",
    IReadOnlyList<MediaResourceInfo>? resources = null) : ObservableObject
{
    public string Url { get; } = url;

    public bool HasProvidedTitle { get; } = hasProvidedTitle;

    public int CollectionItemIndex { get; } = collectionItemIndex;

    public int CollectionItemCount { get; } = collectionItemCount;

    public string CollectionEntryKey { get; } = collectionEntryKey;

    public IReadOnlyList<MediaResourceInfo> Resources { get; } = resources ?? [];

    public bool HasResources => Resources.Count > 0;

    internal VideoInfo? ResolvedInfo { get; set; }

    [ObservableProperty]
    private string _title = title;

    partial void OnTitleChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            ResolutionMessage = "";
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResolutionMessage))]
    private string _resolutionMessage = "";

    [ObservableProperty]
    private bool _isResolving;

    public bool HasResolutionMessage => !string.IsNullOrWhiteSpace(ResolutionMessage);
}
