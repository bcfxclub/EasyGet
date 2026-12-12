using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using EasyGet.Models;

namespace EasyGet.Services;

internal sealed partial class ChromiumYangshipinPageCapture : IYangshipinPageCapture
{
    private static readonly SemaphoreSlim BrowserSlots = new(2, 2);
    private static readonly TimeSpan BrowserTimeout = TimeSpan.FromSeconds(35);

    private readonly ConfigService _configService;

    public ChromiumYangshipinPageCapture(ConfigService configService)
    {
        ArgumentNullException.ThrowIfNull(configService);
        _configService = configService;
    }

    public async Task<YangshipinMediaCapture> CaptureAsync(
        YangshipinUrlInfo urlInfo,
        CancellationToken cancellationToken)
    {
        await BrowserSlots.WaitAsync(cancellationToken);
        try
        {
            var browserPath = FindChromiumBrowserPath()
                ?? throw new FileNotFoundException("Chrome or Edge was not found.");
            var profileDirectory = Path.Combine(
                Path.GetTempPath(),
                $"easyget-yangshipin-{Guid.NewGuid():N}");
            Directory.CreateDirectory(profileDirectory);

            try
            {
                var startInfo = CreateBrowserStartInfo(
                    browserPath,
                    profileDirectory,
                    urlInfo.PageUrl,
                    _configService.Config);
                using var process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("无法启动 Chrome/Edge。");
                var standardOutputTask = process.StandardOutput.ReadToEndAsync();
                var standardErrorTask = process.StandardError.ReadToEndAsync();
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
                timeoutSource.CancelAfter(BrowserTimeout);

                try
                {
                    await process.WaitForExitAsync(timeoutSource.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    TryKill(process);
                    await DrainOutputAsync(standardOutputTask, standardErrorTask);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    TryKill(process);
                    await DrainOutputAsync(standardOutputTask, standardErrorTask);
                    throw new TimeoutException("央视频页面解析超时。");
                }

                var dom = await standardOutputTask;
                _ = await standardErrorTask;
                if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(dom))
                    throw new InvalidOperationException("Chrome/Edge 未能加载央视频页面。");

                return ParseDumpedDom(dom, urlInfo);
            }
            finally
            {
                TryDeleteDirectory(profileDirectory);
            }
        }
        finally
        {
            BrowserSlots.Release();
        }
    }

    internal static YangshipinMediaCapture ParseDumpedDom(
        string dom,
        YangshipinUrlInfo urlInfo)
    {
        ArgumentNullException.ThrowIfNull(dom);
        ArgumentNullException.ThrowIfNull(urlInfo);

        var videoUrl = VideoSourceRegex()
            .Matches(dom)
            .Select(match => WebUtility.HtmlDecode(match.Groups["url"].Value))
            .FirstOrDefault(candidate => IsAllowedVideoUrl(candidate, urlInfo.VideoId));
        if (string.IsNullOrWhiteSpace(videoUrl))
        {
            throw new YangshipinMediaUnavailableException(
                "央视频页面未提供可下载的公开 MP4；内容可能需要登录、受地区/会员限制，或使用了受保护媒体。");
        }

        var titleMatch = VideoTitleRegex().Match(dom);
        var title = titleMatch.Success
            ? NormalizeHtmlText(titleMatch.Groups["title"].Value)
            : "";
        var posterMatch = VideoPosterRegex().Match(dom);
        var thumbnailUrl = posterMatch.Success
            ? NormalizeHttpUrl(posterMatch.Groups["url"].Value)
            : "";
        var pageText = NormalizeHtmlText(dom);
        var durationMatch = PreviewDurationRegex().Match(pageText);
        var duration = durationMatch.Success
            ? ParseDuration(durationMatch)
            : 0;

        return new YangshipinMediaCapture(
            urlInfo.VideoId,
            urlInfo.PageUrl,
            videoUrl,
            YangshipinDownloadService.NormalizeTitle(title, urlInfo.VideoId),
            thumbnailUrl,
            duration);
    }

    internal static ProcessStartInfo CreateBrowserStartInfo(
        string browserPath,
        string profileDirectory,
        string pageUrl,
        AppConfig config)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = browserPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        string[] arguments =
        [
            "--headless=new",
            "--disable-gpu",
            "--disable-extensions",
            "--disable-sync",
            "--disable-default-apps",
            "--disable-component-update",
            "--disable-background-networking",
            "--disable-features=MediaRouter",
            "--no-default-browser-check",
            "--no-first-run",
            "--mute-audio",
            "--autoplay-policy=no-user-gesture-required",
            "--virtual-time-budget=15000",
            "--dump-dom",
            $"--user-data-dir={profileDirectory}"
        ];
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        if (config.UseProxy && !string.IsNullOrWhiteSpace(config.ProxyAddress))
            startInfo.ArgumentList.Add($"--proxy-server={config.ProxyAddress.Trim()}");

        startInfo.ArgumentList.Add(pageUrl);
        return startInfo;
    }

    private static double ParseDuration(Match match)
    {
        static int Parse(Group group)
            => group.Success && int.TryParse(group.Value, out var value) ? value : 0;

        return Parse(match.Groups["hours"]) * 3600d
               + Parse(match.Groups["minutes"]) * 60d
               + Parse(match.Groups["seconds"]);
    }

    private static string NormalizeHtmlText(string value)
        => WhitespaceRegex().Replace(
                WebUtility.HtmlDecode(HtmlTagRegex().Replace(value, " ")),
                " ")
            .Trim();

    private static string NormalizeHttpUrl(string value)
    {
        var decoded = WebUtility.HtmlDecode(value).Trim();
        return Uri.TryCreate(decoded, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : "";
    }

    private static bool IsAllowedVideoUrl(string value, string videoId)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.Contains(videoId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return HostMatches(uri.Host, "ysp.cctv.cn")
               || HostMatches(uri.Host, "yangshipin.cn");
    }

    private static bool HostMatches(string host, string domain)
        => host.Equals(domain, StringComparison.OrdinalIgnoreCase)
           || host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);

    private static string? FindChromiumBrowserPath()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates =
        [
            Path.Combine(programFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programFiles, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(programFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task DrainOutputAsync(params Task<string>[] tasks)
    {
        try
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(2)));
        }
        catch
        {
            // Process cleanup is best effort after cancellation or timeout.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Browser processes can briefly retain profile files after exit.
        }
    }

    [GeneratedRegex(
        """<video\b[^>]*\bsrc\s*=\s*["'](?<url>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex VideoSourceRegex();

    [GeneratedRegex(
        """class\s*=\s*["'](?=[^"']*\btitle\b)(?=[^"']*\boverflow-1\b)[^"']*["'][^>]*>(?<title>.*?)</div>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex VideoTitleRegex();

    [GeneratedRegex(
        """<video\b[^>]*\bposter\s*=\s*["'](?<url>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex VideoPosterRegex();

    [GeneratedRegex(
        @"可试看\s*(?:(?<hours>\d+)\s*小时)?\s*(?:(?<minutes>\d+)\s*分钟)?\s*(?:(?<seconds>\d+)\s*秒)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex PreviewDurationRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
