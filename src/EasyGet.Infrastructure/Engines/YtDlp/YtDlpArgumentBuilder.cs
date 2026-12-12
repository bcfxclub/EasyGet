using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>Builds isolated argument lists from the current settings and a single attempt's credentials.</summary>
internal sealed class YtDlpArgumentBuilder(AppConfig config)
{
    // Immutable option groups can be reused across a batch. Each invocation gets
    // a fresh destination list so site-specific arguments never cross requests.
    private static readonly string[] DownloadOptions =
    [
        "--windows-filenames", "--no-mtime", "--encoding", "utf-8",
        "--newline", "--progress", "--progress-delta", "0.2",
        "--progress-template", YtDlpOutputParser.ProgressTemplate,
        "--print", YtDlpOutputParser.FinalPathTemplate,
        "--no-simulate", "--no-quiet", "--abort-on-unavailable-fragments"
    ];

    private static readonly string[] NetworkOptions =
    [
        "--retries", "20", "--fragment-retries", "30", "--socket-timeout", "30",
        "--retry-sleep", "linear=1:5:1", "--retry-sleep", "fragment:linear=1:5:1"
    ];

    private static readonly string[] BilibiliHeaders =
    [
        "--user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36",
        "--referer", "https://www.bilibili.com/",
        "--add-header", "Origin:https://www.bilibili.com"
    ];

    internal List<string> BuildDownloadArgs(
        DownloadTask task,
        IReadOnlyList<string> cookieArguments,
        string? aria2cPath = null,
        string? downloadUrl = null,
        string? ffmpegPath = null)
    {
        ArgumentNullException.ThrowIfNull(cookieArguments);
        downloadUrl ??= DouyinUrlParser.TryGetCanonicalVideoUrl(task.Url, out var canonical) ? canonical : task.Url;
        var args = new List<string>(64)
        {
            "--ignore-config",
            "--no-playlist",
            "-f",
            string.IsNullOrWhiteSpace(task.SourceFormatSelector)
                ? BuildFormatString(task.Format, task.Quality)
                : task.SourceFormatSelector.Trim()
        };

        if (task.Format is "mp3" or "m4a")
            args.AddRange(["-x", "--audio-format", task.Format, "--audio-quality", "0"]);
        else
            args.AddRange(["--merge-output-format", task.Format]);

        var output = DownloadFileNameBuilder.BuildOutputTemplate(task.OutputDirectory, task.OutputFileNameOverride ?? task.Title);
        args.AddRange(["-o", output]);
        args.AddRange(DownloadOptions);
        AddDownloadThroughputArgs(args);
        AddGlobalDownloadRateLimitArgs(
            args,
            config.GlobalDownloadRateLimitKilobytesPerSecond);
        AddNetworkReliabilityArgs(args);

        var fragments = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            config.ConcurrentFragments,
            config.MaxConcurrentDownloads);
        if (fragments > 1)
            args.AddRange(["--concurrent-fragments", fragments.ToString()]);

        var ffmpegDir = string.IsNullOrWhiteSpace(ffmpegPath) ? null : Path.GetDirectoryName(ffmpegPath);
        if (!string.IsNullOrWhiteSpace(ffmpegDir))
            args.AddRange(["--ffmpeg-location", ffmpegDir]);

        if (task.Subtitle == "auto")
            args.AddRange(["--write-auto-subs", "--sub-lang", "zh-Hans,zh,en"]);
        else if (task.Subtitle == "all")
            args.AddRange(["--write-subs", "--all-subs"]);

        AddAria2cArgs(args, config.UseAria2c, aria2cPath, fragments);

        return CompleteRequest(args, downloadUrl, cookieArguments);
    }

    internal static void AddAria2cArgs(List<string> args, bool useAria2c, string? aria2cPath, int splitCount = 16)
    {
        if (!useAria2c || string.IsNullOrWhiteSpace(aria2cPath))
            return;

        // aria2c rejects -x above 16, even though yt-dlp accepts 32 fragments.
        var resolvedSplitCount = Math.Clamp(splitCount, AppConfig.MinConcurrentFragments, 16);

        args.Add("--external-downloader");
        args.Add(aria2cPath);
        args.Add("--external-downloader");
        args.Add("dash,m3u8:native");
        args.Add("--external-downloader-args");
        args.Add($"aria2c:--min-split-size=1M --max-connection-per-server={resolvedSplitCount} --split={resolvedSplitCount} --connect-timeout=15 --timeout=30 --retry-wait=2 --max-tries=5");
    }

    internal static void AddNetworkReliabilityArgs(List<string> args) => args.AddRange(NetworkOptions);

    internal static void AddDownloadThroughputArgs(List<string> args) => args.AddRange(["--buffer-size", "1M"]);

    internal static void AddGlobalDownloadRateLimitArgs(
        List<string> args,
        int kilobytesPerSecond)
    {
        var normalizedLimit = Math.Clamp(
            kilobytesPerSecond,
            AppConfig.MinGlobalDownloadRateLimitKilobytesPerSecond,
            AppConfig.MaxGlobalDownloadRateLimitKilobytesPerSecond);
        if (normalizedLimit == 0)
            return;

        args.Add("--limit-rate");
        args.Add($"{normalizedLimit}K");
    }

    internal static void AddSiteCompatibilityArgs(List<string> args, string url)
    {
        if (MediaPlatformResolver.Resolve(url).Id == "bilibili")
            args.AddRange(BilibiliHeaders);
    }

    internal List<string> BuildVideoInfoArgs(string url, IReadOnlyList<string> cookieArguments)
    {
        var args = new List<string>
        {
            "--ignore-config",
            "--no-playlist",
            "--dump-json",
            "--no-download",
            "--encoding", "utf-8",
            "--retries", "2",
            "--extractor-retries", "2",
            "--socket-timeout", "15",
            "--retry-sleep", "linear=1:2:1"
        };

        return CompleteRequest(args, url, cookieArguments);
    }

    internal List<string> BuildPlaylistInfoArgs(string url, IReadOnlyList<string> cookieArguments)
    {
        var args = new List<string>
        {
            "--ignore-config",
            "--flat-playlist",
            "--dump-single-json",
            "--no-warnings"
        };

        AddNetworkReliabilityArgs(args);
        return CompleteRequest(args, url, cookieArguments);
    }

    internal static string BuildFormatString(string format, string quality)
    {
        if (format is "mp3" or "m4a")
            return "bestaudio/best";

        var qualityFilter = quality is "2160" or "1080" or "720" or "480" ? $"[height<={quality}]" : "";
        var fallback = $"bv*{qualityFilter}+ba/b{qualityFilter}/b";
        if (format.Equals("mp4", StringComparison.OrdinalIgnoreCase))
        {
            return $"bv*[ext=mp4]{qualityFilter}+ba[ext=m4a]/b[ext=mp4]{qualityFilter}/{fallback}";
        }

        return fallback;
    }

    private List<string> CompleteRequest(List<string> args, string url, IReadOnlyList<string> cookieArguments)
    {
        AddSiteCompatibilityArgs(args, url);
        if (config.UseProxy && !string.IsNullOrWhiteSpace(config.ProxyAddress))
        {
            args.Add("--proxy");
            args.Add(config.ProxyAddress);
        }
        args.AddRange(cookieArguments);
        args.Add(url);
        return args;
    }
}
