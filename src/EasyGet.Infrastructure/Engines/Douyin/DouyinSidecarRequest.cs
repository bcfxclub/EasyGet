using EasyGet.Models;

namespace EasyGet.Services;

internal sealed record DouyinSidecarRequest(
    string Url,
    string OutputDirectory,
    string Format,
    string Quality,
    string Title,
    string Cookie = "",
    string Proxy = "",
    string Mode = "post",
    int Limit = 1,
    string StartTime = "",
    string EndTime = "",
    bool DownloadPinned = false,
    bool IncludeCover = false,
    bool IncludeAvatar = false,
    bool IncludeMusic = false,
    bool IncludeComments = false,
    bool CommentIncludeReplies = false,
    int MaxComments = 0,
    int CommentPageSize = AppConfig.MaxDouyinCommentPageSize,
    bool IncludeJson = false,
    bool IncludeDatabase = false,
    bool IncrementalDownload = false,
    bool EnableBrowserFallback = false,
    int LiveMaxDurationSeconds = 0,
    int LiveChunkSize = AppConfig.DefaultDouyinLiveChunkSize,
    int LiveIdleTimeoutSeconds = AppConfig.DefaultDouyinLiveIdleTimeoutSeconds,
    string FilenameTemplate = AppConfig.DefaultDouyinTemplate,
    string FolderTemplate = AppConfig.DefaultDouyinTemplate,
    string AuthorDirectoryMode = "nickname",
    bool GroupByMode = true,
    int ThreadCount = 3)
{
    public static DouyinSidecarRequest FromTask(DownloadTask task, AppConfig? config)
    {
        var proxy = config is { UseProxy: true }
            ? NormalizeText(config.ProxyAddress)
            : "";
        var threadCount = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            config?.ConcurrentFragments ?? 3,
            config?.MaxConcurrentDownloads ?? 3);
        var commentPageSize = Math.Clamp(
            config?.DouyinCommentPageSize ?? AppConfig.MaxDouyinCommentPageSize,
            1,
            AppConfig.MaxDouyinCommentPageSize);
        var liveChunkSize = config?.DouyinLiveChunkSize ?? AppConfig.DefaultDouyinLiveChunkSize;
        if (liveChunkSize <= 0)
            liveChunkSize = AppConfig.DefaultDouyinLiveChunkSize;
        var liveIdleTimeoutSeconds = config?.DouyinLiveIdleTimeoutSeconds ?? AppConfig.DefaultDouyinLiveIdleTimeoutSeconds;
        if (liveIdleTimeoutSeconds <= 0)
            liveIdleTimeoutSeconds = AppConfig.DefaultDouyinLiveIdleTimeoutSeconds;

        return new DouyinSidecarRequest(
            Url: NormalizeText(task.Url),
            OutputDirectory: NormalizeText(task.OutputDirectory),
            Format: NormalizeText(task.Format),
            Quality: NormalizeText(task.Quality),
            Title: NormalizeText(task.Title),
            Cookie: NormalizeText(config?.CookieContent),
            Proxy: proxy,
            Mode: ConfigService.NormalizeDouyinMode(config?.DouyinMode),
            Limit: Math.Max(0, config?.DouyinLimit ?? 1),
            StartTime: NormalizeText(config?.DouyinStartTime),
            EndTime: NormalizeText(config?.DouyinEndTime),
            DownloadPinned: config?.DouyinDownloadPinned ?? false,
            IncludeCover: config?.DouyinDownloadCover ?? false,
            IncludeAvatar: config?.DouyinDownloadAvatar ?? false,
            IncludeMusic: config?.DouyinDownloadMusic ?? false,
            IncludeComments: config?.DouyinDownloadComments ?? false,
            CommentIncludeReplies: config?.DouyinCommentIncludeReplies ?? false,
            MaxComments: Math.Max(0, config?.DouyinMaxComments ?? 0),
            CommentPageSize: commentPageSize,
            IncludeJson: config?.DouyinDownloadJson ?? false,
            IncludeDatabase: config?.DouyinEnableDatabase ?? false,
            IncrementalDownload: config?.DouyinIncrementalDownload ?? false,
            EnableBrowserFallback: config?.DouyinEnableBrowserFallback ?? false,
            LiveMaxDurationSeconds: Math.Max(0, config?.DouyinLiveMaxDurationSeconds ?? 0),
            LiveChunkSize: liveChunkSize,
            LiveIdleTimeoutSeconds: liveIdleTimeoutSeconds,
            FilenameTemplate: ConfigService.NormalizeDouyinTemplate(config?.DouyinFilenameTemplate),
            FolderTemplate: ConfigService.NormalizeDouyinTemplate(config?.DouyinFolderTemplate),
            AuthorDirectoryMode: ConfigService.NormalizeDouyinAuthorDirectoryMode(config?.DouyinAuthorDirectoryMode),
            GroupByMode: config?.DouyinGroupByMode ?? true,
            ThreadCount: threadCount);
    }

    private static string NormalizeText(string? value, string fallback = "")
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? fallback : normalized;
    }
}
