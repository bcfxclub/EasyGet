using EasyGet.Models;

namespace EasyGet.Services;

public class PlaylistInfo
{
    /// <summary>
    /// 来源平台为合集分配的稳定 ID。
    /// </summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// yt-dlp 根播放列表元数据中的提取器标识。
    /// </summary>
    public string ExtractorKey { get; set; } = "";

    public string Title { get; set; } = "";
    public string SourceUrl { get; set; } = "";

    /// <summary>
    /// 用于持久化订阅的稳定键。平台 ID 优先，来源 URL 仅作回退。
    /// </summary>
    public string CanonicalKey => PlaylistIdentity.CreateKey(ExtractorKey, Id, SourceUrl);

    /// <summary>
    /// 保留平台原始顺序、标题和章节信息的条目列表。
    /// </summary>
    public List<PlaylistEntryInfo> Entries { get; set; } = [];

    /// <summary>
    /// 兼容旧调用方的扁平 URL 列表；新代码应优先使用 Entries。
    /// </summary>
    public List<string> Urls { get; set; } = [];
}
