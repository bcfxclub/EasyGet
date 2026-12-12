using EasyGet.Models;
using EasyGet.Services.Cookies;

namespace EasyGet.Services.Agent;

/// <summary>Request-scoped adapter over the same engines as the WPF download queue.</summary>
internal sealed class AgentTools : IDisposable
{
    private readonly AgentRequest _request;
    private readonly IUnattendedSession _session;
    private readonly DownloadDefaults _config;
    private readonly DownloadPreflightService _preflight = new();
    private EnvironmentStatus _status = new();

    internal AgentTools(IUnattendedSession session, AgentRequest request)
    {
        _session = session;
        _config = session.Defaults;
        _request = _config.AgentUseLocalSessions ? request : request with { Anonymous = true };
    }

    public void Dispose() => _session.Dispose();

    internal async Task<AgentResponse> RunAsync(CancellationToken token)
    {
        if (!_request.IsValid())
            return AgentResponse.Failed(AgentError.Invalid);
        if (_request.Command is "doctor" or "setup")
        {
            var status = await _session.CheckToolsAsync(_request.Command == "setup", token);
            var setupFailed = _request.Command == "setup" && !status.IsReady;
            return new AgentResponse(!setupFailed, setupFailed ? AgentError.MissingTool : null, Tools: new
            {
                ready = status.IsReady, ytDlp = status.YtDlpFound, ffmpeg = status.FfmpegFound,
                aria2c = _session.HasAria2c,
                smartCookie = _config.SmartCookieEnabled,
                agentUseLocalSessions = _config.AgentUseLocalSessions,
                telegramConfigured = _session.TelegramConfigured,
                platforms = MediaPlatformResolver.KnownPlatforms.Select(platform => platform.Id),
                formats = MediaOptions.SupportedFormats,
                qualities = MediaOptions.SupportedQualities,
                subtitles = MediaOptions.SupportedSubtitles,
                parallelism = _config.MaxConcurrentDownloads
            });
        }

        var sources = _request.Urls.Select((url, index) => new Source(index + 1, url.Trim()))
            .DistinctBy(source => source.Url, StringComparer.Ordinal).ToArray();
        var results = sources.Select(Describe).ToArray();
        if (_request.Command == "plan")
            return Summarize(results);

        if (_request.Playlist || _request.Command == "playlist" ||
            results.Any(item => item.Engine == "yt-dlp" || item.Engine == "m3u8" && _request.Command == "download"))
            _status = await _session.CheckToolsAsync(false, token);

        if (_request.Playlist || _request.Command == "playlist")
        {
            if (!_status.YtDlpFound)
                return AgentResponse.Failed(AgentError.MissingTool);
            var playlist = await _session.FetchPlaylistAsync(sources[0].Url, token);
            if (!playlist.IsSuccess)
                return AgentResponse.Failed(AgentError.From(new Exception(playlist.ErrorMessage)));
            if (playlist.Info.Entries.Count == 0)
                return AgentResponse.Failed(new("empty_playlist", "未能取得可用合集条目。", "check_request"));
            var entries = playlist.Info.Entries;
            if (_request.Indices?.Any(index => index > entries.Count) == true)
                return AgentResponse.Failed(AgentError.Invalid);

            sources = [.. ExpandPlaylist(entries)];
            if (_request.Command == "playlist")
                return Summarize([.. sources.Select(source => Describe(source) with
                {
                    Title = SafeTitle(source.Title),
                    AttachmentCount = entries[source.Index - 1].Resources.Count
                })]);
            results = [.. sources.Select(Describe)];
        }

        string? output = null;
        if (_request.Command == "download")
        {
            var directory = _request.OutputDirectory ?? _config.DefaultDownloadPath;
            if (!AgentRequest.IsLocalDirectory(directory))
                return AgentResponse.Failed(StorageError());
            var check = _preflight.Check(directory);
            if (!check.CanProceed)
                return AgentResponse.Failed(StorageError());
            output = check.OutputDirectory;
        }

        // Keep the original indices even if tasks finish out of order or a batch times out.
        var parallelism = Math.Clamp(_config.MaxConcurrentDownloads, 1, AppConfig.MaxConcurrentDownloadLimit);
        await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism }, async (i, _) =>
            {
                var item = results[i];
                if (!item.Ok)
                    return;
                try
                {
                    token.ThrowIfCancellationRequested();
                    results[i] = await ProcessAsync(sources[i], item, output, token);
                }
                catch (Exception ex)
                {
                    results[i] = item with { Error = AgentError.From(ex) };
                }
            });
        return Summarize(results);
    }

    private IEnumerable<Source> ExpandPlaylist(IReadOnlyList<PlaylistEntryInfo> entries)
    {
        var selection = _request.Indices?.ToHashSet();
        for (int i = 0; i < entries.Count; i++)
        {
            if (selection != null && !selection.Contains(i + 1))
                continue;
            var entry = entries[i];
            yield return new Source(i + 1, entry.Url, entry.OriginalTitle);
            if (_request.IncludeAttachments)
                foreach (var attachment in entry.Resources)
                    yield return new Source(i + 1, attachment.Url, attachment.Title, attachment);
        }
    }

    private AgentItem Describe(Source source)
    {
        if (!AgentRequest.IsMediaUrl(source.Url) || TelegramLinkParser.IsTelegramMessageLinkWithComment(source.Url))
            return new AgentItem(source.Index, "unsupported", "unknown", "none") { Error = AgentError.Invalid };
        var route = DownloadRouteResolver.Resolve(source.Url, source.Attachment != null);
        var engine = route switch
        {
            DownloadEngine.Telegram => "telegram",
            DownloadEngine.M3u8 => "m3u8",
            DownloadEngine.Resource => "http",
            _ when YangshipinUrlParser.IsYangshipinVideoUrl(source.Url) => "yangshipin",
            _ => "yt-dlp"
        };
        var platform = engine == "yt-dlp"
            ? MediaPlatformResolver.FindByHost(new Uri(source.Url).Host)?.Id ?? "generic" : engine;
        var access = engine switch
        {
            "telegram" when !_request.Anonymous && !_request.Playlist && _request.Command != "playlist" => "telegram_session",
            "yt-dlp" when _request.CanUseCredentials(source.Url) =>
                _config.SmartCookieEnabled ? "auto" : "scoped_only",
            _ => "anonymous"
        };
        return new AgentItem(source.Index, engine, platform, access);
    }

    private async Task<AgentItem> ProcessAsync(Source source, AgentItem item, string? output, CancellationToken token)
    {
        if (item.Engine == "yt-dlp" && !_status.YtDlpFound)
            return item with { Error = AgentError.MissingTool };
        if (output != null && item.Engine == "yangshipin" && _request.Format is not (null or "mp4"))
            return item with { Error = new("format_unavailable", "央视频仅支持 MP4 输出。", "check_request") };
        if (output != null && item.Engine == "m3u8" && _request.Format is not (null or "mp4"))
            return item with { Error = new("format_unavailable", "HLS 仅支持封装为 MP4 或保留原始流。", "check_request") };
        if (item.Engine == "telegram" && output != null
            && (item.Access != "telegram_session" || !_session.TelegramConfigured))
            return item with { Error = AgentError.TelegramLogin };

        var attachment = source.Attachment;
        var info = DownloadRouteResolver.TryCreateLocalVideoInfo(source.Url, out var local,
            resourceHint: attachment != null, resourceExtensionHint: attachment?.Extension,
            resourceMimeType: attachment?.MimeType)
            ? local : await _session.Execution.GetVideoInfoAsync(source.Url, token);
        if (output == null)
        {
            if (info == null)
                return item with { Error = new("no_metadata", "未能解析预览，仍可尝试直接下载。", "download") };
            return item with
            {
                Title = SafeTitle(info.Title),
                Bytes = info.FileSize,
                DurationSeconds = info.Duration,
                Formats = info.AvailableFormats.Select(format => new
                {
                    id = format.FormatId,
                    extension = format.Extension.Length <= 12 && format.Extension.All(char.IsAsciiLetterOrDigit)
                        ? format.Extension : "",
                    format.Height, format.HasVideo, format.HasAudio
                }).ToArray()
            };
        }

        var title = SafeTitle(string.IsNullOrWhiteSpace(source.Title) ? info?.Title ?? "" : source.Title);
        if (string.IsNullOrWhiteSpace(title))
            title = "video";
        var task = new DownloadTask
        {
            Url = source.Url,
            Title = _request.Playlist ? $"{source.Index:D3}. {title}" : title,
            Platform = item.Platform,
            OutputDirectory = output,
            IsNonVideoResource = info?.IsResource == true,
            ResourceExtension = info?.Extension ?? "",
            ResourceMimeType = info?.MimeType ?? "",
            Format = _request.Format ?? (item.Engine is "yangshipin" or "m3u8" ? "mp4" : _config.DefaultFormat),
            Quality = _request.Quality ?? _config.DefaultQuality,
            Subtitle = _request.Subtitle ?? _config.DefaultSubtitle
        };
        if (_request.FormatId is { } id)
        {
            var format = info?.AvailableFormats.FirstOrDefault(candidate => candidate.FormatId == id);
            if (format == null)
                return item with { Error = new("format_unavailable", "该来源格式不可用，请重新解析。", "inspect") };
            if (_request.Format == null)
                task.Format = format.HasVideo ? "mp4" : "m4a";
            if (format.HasVideo == (task.Format is "mp3" or "m4a"))
                return item with { Error = new("format_unavailable", "源格式与输出类型不匹配。", "inspect") };
            task.SourceFormatSelector = format.HasVideo && !format.HasAudio ? $"{id}+ba" : id;
        }
        if (item.Engine == "yt-dlp" && !_status.FfmpegFound &&
            (task.Format is "mp3" or "m4a" || task.SourceFormatSelector.EndsWith("+ba", StringComparison.Ordinal)))
            return item with { Error = AgentError.MissingTool };
        if (info is { FileSize: > 0 } && !_preflight.CheckSpace(output, info.FileSize).CanProceed)
            return item with { Error = StorageError() };

        try
        {
            await _session.Execution.DownloadAsync(task, NoProgress.Instance, _ => { }, token);
        }
        catch (Exception ex)
        {
            return AgentOutputVerifier.Verify(item, task, AgentError.From(ex));
        }
        return AgentOutputVerifier.Verify(item, task, task.Status == DownloadStatus.Completed ? null
            : token.IsCancellationRequested ? AgentError.Timeout : AgentError.From(new Exception(task.ErrorMessage)), _request.Format);
    }

    private static AgentResponse Summarize(AgentItem[] items)
        => new(items.Length > 0 && items.All(item => item.Ok), Items: items);

    private static AgentError StorageError()
        => new("storage", "目标目录不可写或空间不足。", "choose_output_folder");

    private static string SafeTitle(string title)
        => title.Contains("://", StringComparison.Ordinal) ? "" : SensitiveText.Redact(title);

    private sealed record Source(int Index, string Url, string Title = "", MediaResourceInfo? Attachment = null);
    private sealed class NoProgress : IProgress<DownloadProgress>
    {
        internal static readonly NoProgress Instance = new();
        public void Report(DownloadProgress value) { }
    }
}
