namespace EasyGet.Models;

public sealed record DouyinManifestSummary(
    int ItemCount,
    int UniqueWorkCount,
    int VideoCount,
    int GalleryCount,
    int MusicCount,
    int UnknownCount,
    int FileCount,
    bool IsTruncated,
    IReadOnlyList<DouyinManifestItem> Items,
    string SearchText = "")
{
    public IReadOnlyList<DouyinManifestAuthorSummary> Authors { get; init; } = [];
}

public sealed record DouyinManifestAuthorSummary(
    string AuthorName,
    int WorkCount)
{
    public string WorkCountText => $"{WorkCount} 个作品";
}

public sealed record DouyinManifestItem(
    string AwemeId,
    string MediaType,
    string MediaTypeText,
    string Description,
    string AuthorName,
    string DateText,
    string RecordedAtText,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> FileNames)
{
    public int FileCount => FileNames.Count;

    public string FileCountText => $"{FileCount} 个文件";

    public string TagCountText => $"{Tags.Count} 个标签";

    public string TagsText => string.Join("、 ", Tags);

    public string FileNamesText => string.Join(", ", FileNames);

    public IReadOnlyList<string> FileRoleLabels => FileNames.Select(Role)
        .Where(label => label.Length != 0).Distinct(StringComparer.Ordinal).ToArray();

    public string FileRoleSummaryText => string.Join("、 ", FileRoleLabels);

    private string Role(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        var file = Path.GetFileName(path.Trim().Replace('\\', '/')).ToLowerInvariant();
        var ext = Path.GetExtension(file);
        var stem = file.AsSpan(0, file.Length - ext.Length);
        var image = ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif";
        var video = ext is ".mp4" or ".mov" or ".m4v" or ".webm" or ".flv";
        var audio = Services.MediaFileClassifier.IsAudioExtension(ext);
        if (image && stem.EndsWith("_cover")) return "封面";
        if (audio && stem.EndsWith("_music")) return "音频";
        if (image && stem.EndsWith("_avatar")) return "头像";
        if (ext is ".json" or ".txt" && stem.EndsWith("_comments")) return "评论";
        if (ext == ".json" && stem.EndsWith("_data")) return "数据";
        if (ext == ".json" && stem.EndsWith("_room")) return "直播元数据";
        if (ext is ".txt" or ".json" or ".srt" && stem.EndsWith(".transcript")) return "转写";
        var marker = stem.LastIndexOf("_live_");
        if (video && marker >= 0 && marker + 6 < stem.Length && file[(marker + 6)..^ext.Length].All(char.IsDigit))
            return "实况";
        return MediaType.ToLowerInvariant() switch
        {
            "gallery" when image => "图片",
            "music" when audio => "音乐",
            "video" when video => "视频",
            _ => ""
        };
    }
}
