using EasyGet.Models;

namespace EasyGet.Services;

internal enum DouyinSidecarEventKind
{
    Unknown,
    Progress,
    Success,
    Failed,
    Cancelled,
    Log
}

internal sealed class DouyinSidecarMessage
{
    public DouyinSidecarEventKind Kind { get; set; }
    public string RawLine { get; set; } = "";
    public string Message { get; set; } = "";
    public string Error { get; set; } = "";
    public string Title { get; set; } = "";
    public string Platform { get; set; } = "";
    public double? DurationSeconds { get; set; }
    public string ThumbnailUrl { get; set; } = "";
    public long? FileSizeBytes { get; set; }
    public string OutputFilePath { get; set; } = "";
    public List<string> OutputFilePaths { get; set; } = [];
    public string ManifestPath { get; set; } = "";
    public double? Percent { get; set; }
    public double? SpeedBytesPerSecond { get; set; }
    public double? EtaSeconds { get; set; }
    public long? DownloadedBytes { get; set; }
    public long? TotalBytes { get; set; }
    public int? SuccessCount { get; set; }
    public int? FailedCount { get; set; }
    public int? SkippedCount { get; set; }
    public int? TranscriptFileCount { get; set; }
    public IReadOnlyList<DouyinManifestAuthorSummary> AuthorSummaries { get; set; } = [];
    public bool? DatabaseEnabled { get; set; }
    public string DatabasePath { get; set; } = "";
    public bool? DatabaseExists { get; set; }
    public string LiveRoomTitle { get; set; } = "";
    public string LiveAuthorName { get; set; } = "";
    public int? LiveRoomStatus { get; set; }
    public string LiveRoomStatusText { get; set; } = "";
    public bool IsDiscovery { get; set; }
    public string DiscoveryType { get; set; } = "";
    public string DiscoveryKeyword { get; set; } = "";
    public int? DiscoveryLimit { get; set; }
    public int? DiscoverySearchMax { get; set; }
    public int? DiscoveryItemCount { get; set; }
    public IReadOnlyList<DouyinDiscoveryItem> DiscoveryItems { get; set; } = [];
    public bool? SelfTestImportsOk { get; set; }
    public IReadOnlyList<string> SelfTestCheckedModules { get; set; } = [];
    public IReadOnlyList<string> SelfTestFailedModules { get; set; } = [];
}
