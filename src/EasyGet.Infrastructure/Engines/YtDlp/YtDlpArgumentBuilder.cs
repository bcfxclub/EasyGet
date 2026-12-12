using System.IO;
using EasyGet.Models;
using EasyGet.Services.Cookies;

namespace EasyGet.Services;

/// <summary>Builds isolated argument lists from the current settings and a single attempt's credentials.</summary>
internal sealed class YtDlpArgumentBuilder(AppConfig config)
{
    internal List<string> BuildDownloadArgs(
        DownloadTask task,
        IReadOnlyList<string> cookieArguments,
        string? aria2cPath = null,
        string? downloadUrl = null,
        string? ffmpegPath = null)
    {
        ArgumentNullException.ThrowIfNull(cookieArguments);
        downloadUrl ??= DouyinUrlParser.TryGetCanonicalVideoUrl(task.Url, out var canonical) ? canonical : task.Url;
        var args = new List<string>
        {
            "--ignore-config",
            "--no-playlist",
            "-f",
            string.IsNullOrWhiteSpace(task.SourceFormatSelector)
                ? BuildFormatString(task.Format, task.Quality)
                : task.SourceFormatSelector.Trim()
        };

        if (task.Format is "mp3" or "m4a")
        {
            args.Add("-x");
            args.Add("--audio-format");
            args.Add(task.Format);
            args.Add("--audio-quality");
            args.Add("0");
        }
        else
        {
            args.Add("--merge-output-format");
            args.Add(task.Format);
        }

        args.Add("-o");
        args.Add(DownloadFileNameBuilder.BuildOutputTemplate(
            task.OutputDirectory,
            task.OutputFileNameOverride ?? task.Title));

        args.Add("--windows-filenames");
        args.Add("--no-mtime");
        args.Add("--encoding");
        args.Add("utf-8");
        args.Add("--newline");
        // yt-dlp consumes the first "download:" as a selector. Emit our own
        // prefix and raw numbers, independent of terminal formatting and locale.
        args.Add("--progress");
        args.Add("--progress-delta");
        args.Add("0.2");
        args.Add("--progress-template");
        args.Add(YtDlpOutputParser.ProgressTemplate);
        args.Add("--print");
        args.Add(YtDlpOutputParser.FinalPathTemplate);
        args.Add("--no-simulate");
        args.Add("--no-quiet");
        args.Add("--abort-on-unavailable-fragments");

        AddDownloadThroughputArgs(args);
        AddGlobalDownloadRateLimitArgs(
            args,
            config.GlobalDownloadRateLimitKilobytesPerSecond);
        AddNetworkReliabilityArgs(args);

        var fragments = DownloadConcurrencyPolicy.ResolvePerTaskConnections(
            config.ConcurrentFragments,
            config.MaxConcurrentDownloads);
        if (fragments > 1)
        {
            args.Add("--concurrent-fragments");
            args.Add(fragments.ToString());
        }

        var ffmpegDir = string.IsNullOrWhiteSpace(ffmpegPath) ? null : Path.GetDirectoryName(ffmpegPath);
        if (!string.IsNullOrWhiteSpace(ffmpegDir))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegDir);
        }

        switch (task.Subtitle)
        {
            case "auto":
                args.Add("--write-auto-subs");
                args.Add("--sub-lang");
                args.Add("zh-Hans,zh,en");
                break;
            case "all":
                args.Add("--write-subs");
                args.Add("--all-subs");
                break;
        }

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

    internal static void AddNetworkReliabilityArgs(List<string> args)
    {
        args.Add("--retries");
        args.Add("20");
        args.Add("--fragment-retries");
        args.Add("30");
        args.Add("--socket-timeout");
        args.Add("30");
        args.Add("--retry-sleep");
        args.Add("linear=1:5:1");
        args.Add("--retry-sleep");
        args.Add("fragment:linear=1:5:1");
    }

    internal static void AddDownloadThroughputArgs(List<string> args)
    {
        args.Add("--buffer-size");
        args.Add("1M");
    }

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
        if (!IsBilibiliUrl(url))
            return;

        args.Add("--user-agent");
        args.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        args.Add("--referer");
        args.Add("https://www.bilibili.com/");
        args.Add("--add-header");
        args.Add("Origin:https://www.bilibili.com");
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

        var qualityFilter = quality switch
        {
            "2160" => "[height<=2160]",
            "1080" => "[height<=1080]",
            "720" => "[height<=720]",
            "480" => "[height<=480]",
            _ => ""
        };

        var fallback = $"bv*{qualityFilter}+ba/b{qualityFilter}/b";
        if (format.Equals("mp4", StringComparison.OrdinalIgnoreCase))
        {
            return $"bv*[ext=mp4]{qualityFilter}+ba[ext=m4a]/b[ext=mp4]{qualityFilter}/{fallback}";
        }

        return fallback;
    }

    private static bool IsBilibiliUrl(string url)
        => MediaPlatformResolver.Resolve(url).Id == "bilibili";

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
