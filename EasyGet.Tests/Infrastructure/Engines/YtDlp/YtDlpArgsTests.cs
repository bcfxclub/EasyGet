using EasyGet.Services;
using EasyGet.Models;
using Xunit;

namespace EasyGet.Tests;

public class YtDlpArgsTests
{
    [Fact]
    public void RequestsShareSiteAndProxySettingsWithoutReusingOtherAttemptsArguments()
    {
        const string url = "https://www.bilibili.com/video/BV1V5Eu68E5m/";
        const string proxy = "http://127.0.0.1:8080";
        var builder = new YtDlpArgumentBuilder(new AppConfig { UseProxy = true, ProxyAddress = proxy });
        var task = new DownloadTask { Url = url, OutputDirectory = @"C:\Media" };
        var preview = builder.BuildVideoInfoArgs(url, ["--cookies", "preview-only"]);
        var playlist = builder.BuildPlaylistInfoArgs(url, []);
        var download = builder.BuildDownloadArgs(task, ["--cookies", "download-only"],
            ffmpegPath: @"C:\Tools\ffmpeg.exe");

        foreach (var args in new[] { preview, playlist, download })
        {
            Assert.Equal(url, args[^1]);
            AssertOptionValue(args, "--proxy", proxy);
            AssertOptionValue(args, "--referer", "https://www.bilibili.com/");
        }
        AssertOptionValue(preview, "--cookies", "preview-only");
        Assert.DoesNotContain("--cookies", playlist);
        AssertOptionValue(download, "--cookies", "download-only");
        Assert.DoesNotContain("preview-only", download);
        AssertOptionValue(download, "--ffmpeg-location", @"C:\Tools");
    }

    [Fact]
    public void BuildDownloadArgs_NormalizesDouyinShareVideoWithoutChangingTaskIdentity()
    {
        using var root = new TestDirectory();
        var builder = new YtDlpArgumentBuilder(new AppConfig());
        const string original = "https://www.iesdouyin.com/share/video/7621772413184822582/?region=CN";
        var task = new DownloadTask { Url = original, OutputDirectory = root.DirectoryPath };

        var args = builder.BuildDownloadArgs(task, Array.Empty<string>());

        Assert.Equal("https://www.douyin.com/video/7621772413184822582", args[^1]);
        Assert.Equal(original, task.Url);
        Assert.DoesNotContain(original, args);
    }

    [Fact]
    public void AddAria2cArgs_SkipsExternalDownloaderWhenExecutableIsMissing()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddAria2cArgs(args, useAria2c: true, aria2cPath: "");

        Assert.DoesNotContain("--external-downloader", args);
        Assert.DoesNotContain("aria2c", args);
    }

    [Fact]
    public void AddAria2cArgs_UsesResolvedExecutablePathWhenAvailable()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddAria2cArgs(args, useAria2c: true, aria2cPath: @"C:\Tools\aria2c.exe");

        Assert.Contains("--external-downloader", args);
        Assert.Contains(@"C:\Tools\aria2c.exe", args);
        Assert.Contains("--external-downloader-args", args);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 4)]
    [InlineData(16, 16)]
    [InlineData(24, 16)]
    [InlineData(32, 16)]
    public void AddAria2cArgs_RespectsPerServerLimitAndKeepsFragmentRetriesNative(int configured, int expected)
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddAria2cArgs(args, useAria2c: true, aria2cPath: @"C:\Tools\aria2c.exe", splitCount: configured);

        AssertOptionValue(args, "--external-downloader", "dash,m3u8:native");
        var options = args[args.IndexOf("--external-downloader-args") + 1].Split(' ');
        Assert.Contains($"--max-connection-per-server={expected}", options);
        Assert.Contains($"--split={expected}", options);
        Assert.Contains("--retry-wait=2", options);
        Assert.Contains("--max-tries=5", options);
        Assert.Contains("--timeout=30", options);
    }

    [Fact]
    public void BuildDownloadArgs_EmitsMachineReadableProgressAndFinalPathWithoutSimulating()
    {
        using var root = new TestDirectory();
        var config = new ConfigService(root.Path("config"));
        config.Config.UseAria2c = true;
        config.Config.ConcurrentFragments = 24;
        config.Config.MaxConcurrentDownloads = 1;
        var builder = new YtDlpArgumentBuilder(config.Config);
        var task = new DownloadTask { Url = "https://example.test/video", OutputDirectory = root.DirectoryPath };

        var args = builder.BuildDownloadArgs(task, [], @"C:\Tools\aria2c.exe");

        Assert.Contains("--no-simulate", args);
        Assert.Contains("--abort-on-unavailable-fragments", args);
        Assert.Contains("--progress", args);
        AssertOptionValue(args, "--progress-delta", "0.2");
        AssertOptionValue(args, "--concurrent-fragments", "24");
        AssertOptionValue(args, "--print", "after_move:easyget-file:%(filepath)s");
        var progressTemplate = args[args.IndexOf("--progress-template") + 1];
        Assert.StartsWith("download:easyget-progress:", progressTemplate, StringComparison.Ordinal);
        Assert.Contains("%(progress.downloaded_bytes)", progressTemplate, StringComparison.Ordinal);
        Assert.Contains("%(progress.total_bytes_estimate)", progressTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void AddNetworkReliabilityArgs_ConfiguresRetriesTimeoutAndBackoff()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddNetworkReliabilityArgs(args);

        AssertOptionValue(args, "--retries", "20");
        AssertOptionValue(args, "--fragment-retries", "30");
        AssertOptionValue(args, "--socket-timeout", "30");
        AssertOptionValue(args, "--retry-sleep", "linear=1:5:1");
        AssertOptionValue(args, "--retry-sleep", "fragment:linear=1:5:1");
    }

    [Fact]
    public void AddDownloadThroughputArgs_IncreasesInitialDownloadBuffer()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddDownloadThroughputArgs(args);

        AssertOptionValue(args, "--buffer-size", "1M");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AddGlobalDownloadRateLimitArgs_SkipsUnlimitedOrInvalidValues(int rateLimit)
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddGlobalDownloadRateLimitArgs(args, rateLimit);

        Assert.DoesNotContain("--limit-rate", args);
    }

    [Fact]
    public void AddGlobalDownloadRateLimitArgs_UsesYtDlpKilobyteSyntax()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddGlobalDownloadRateLimitArgs(args, 2048);

        AssertOptionValue(args, "--limit-rate", "2048K");
    }

    [Fact]
    public void BuildDownloadArgs_AppliesPersistedGlobalDownloadRateLimit()
    {
        using var root = new TestDirectory();
        var config = new ConfigService(root.Path("config"));
        config.Config.GlobalDownloadRateLimitKilobytesPerSecond = 4096;
        var builder = new YtDlpArgumentBuilder(config.Config);
        var task = new DownloadTask
        {
            Url = "https://example.test/video",
            OutputDirectory = root.DirectoryPath,
            Format = "mp4",
            Quality = "best"
        };

        var args = builder.BuildDownloadArgs(task, Array.Empty<string>());

        AssertOptionValue(args, "--limit-rate", "4096K");
    }

    [Fact]
    public void BuildDownloadArgs_UsesResolvedSourceFormatSelector()
    {
        using var root = new TestDirectory();
        var builder = new YtDlpArgumentBuilder(new AppConfig());
        var task = new DownloadTask
        {
            Url = "https://example.test/video",
            OutputDirectory = root.DirectoryPath,
            Format = "mp4",
            Quality = "best",
            SourceFormatSelector = "137+ba/b"
        };

        var args = builder.BuildDownloadArgs(task, Array.Empty<string>());

        AssertOptionValue(args, "-f", "137+ba/b");
    }

    [Fact]
    public void BuildDownloadArgs_UsesReservedFileNameWithoutChangingDisplayTitle()
    {
        using var root = new TestDirectory();
        var builder = new YtDlpArgumentBuilder(new AppConfig());
        var task = new DownloadTask
        {
            Url = "https://example.test/master.m3u8",
            Title = "共享标题",
            OutputDirectory = root.DirectoryPath,
            Format = "mp4",
            Quality = "best",
            OutputFileNameOverride = "共享标题 (2)"
        };

        var args = builder.BuildDownloadArgs(task, Array.Empty<string>());

        AssertOptionValue(
            args,
            "-o",
            Path.Combine(root.DirectoryPath, "共享标题 (2).%(ext)s"));
        Assert.Equal("共享标题", task.Title);
    }

    [Fact]
    public void BuildFormatString_PrefersMp4AndM4aStreamsForMp4Downloads()
    {
        var format = YtDlpArgumentBuilder.BuildFormatString("mp4", "1080");

        Assert.StartsWith(
            "bv*[ext=mp4][height<=1080]+ba[ext=m4a]/b[ext=mp4][height<=1080]/",
            format,
            StringComparison.Ordinal);
        Assert.Contains("bv*[height<=1080]+ba/b[height<=1080]/b", format, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mkv", "720", "bv*[height<=720]+ba/b[height<=720]/b")]
    [InlineData("webm", "best", "bv*+ba/b/b")]
    [InlineData("mp3", "1080", "bestaudio/best")]
    [InlineData("m4a", "1080", "bestaudio/best")]
    public void BuildFormatString_KeepsExistingSelectionForOtherFormats(string format, string quality, string expected)
    {
        Assert.Equal(expected, YtDlpArgumentBuilder.BuildFormatString(format, quality));
    }

    [Fact]
    public void BuildVideoInfoArgs_UsesBoundedRetriesAndPreservesDiagnostics()
    {
        var args = new YtDlpArgumentBuilder(new AppConfig()).BuildVideoInfoArgs("https://example.test/video", []);

        Assert.Equal("--ignore-config", args[0]);
        Assert.Contains("--dump-json", args);
        Assert.Contains("--no-download", args);
        AssertOptionValue(args, "--retries", "2");
        AssertOptionValue(args, "--socket-timeout", "15");
        AssertOptionValue(args, "--extractor-retries", "2");
        AssertOptionValue(args, "--encoding", "utf-8");
        Assert.DoesNotContain("--no-warnings", args);
        AssertOptionValue(args, "--retry-sleep", "linear=1:2:1");
    }

    [Fact]
    public void BuildPlaylistInfoArgs_AddsNetworkReliabilityOptions()
    {
        var args = new YtDlpArgumentBuilder(new AppConfig()).BuildPlaylistInfoArgs("https://example.test/list", []);

        Assert.Equal("--ignore-config", args[0]);
        Assert.Contains("--flat-playlist", args);
        Assert.Contains("--dump-single-json", args);
        AssertOptionValue(args, "--retries", "20");
        AssertOptionValue(args, "--socket-timeout", "30");
        AssertOptionValue(args, "--retry-sleep", "linear=1:5:1");
    }

    [Fact]
    public void BuildPlaylistInfoArgs_UsesSingleRootJsonForPlaylistTitle()
    {
        var args = new YtDlpArgumentBuilder(new AppConfig()).BuildPlaylistInfoArgs("https://example.test/list", []);

        Assert.Equal("--ignore-config", args[0]);
        Assert.Contains("--flat-playlist", args);
        Assert.Contains("--dump-single-json", args);
        Assert.DoesNotContain("--dump-json", args);
        AssertOptionValue(args, "--retries", "20");
    }

    [Fact]
    public void AddSiteCompatibilityArgs_AddsBilibiliBrowserHeaders()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddSiteCompatibilityArgs(args, "https://www.bilibili.com/video/BV1V5Eu68E5m/");

        AssertOptionValue(args, "--user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        AssertOptionValue(args, "--referer", "https://www.bilibili.com/");
        AssertOptionValue(args, "--add-header", "Origin:https://www.bilibili.com");
    }

    [Fact]
    public void AddSiteCompatibilityArgs_LeavesGenericSitesUnchanged()
    {
        var args = new List<string>();

        YtDlpArgumentBuilder.AddSiteCompatibilityArgs(args, "https://example.com/video");

        Assert.Empty(args);
    }

    [Fact]
    public void BuildDownloadArgs_IgnoresUserYtDlpConfiguration()
    {
        using var root = new TestDirectory();
        var builder = new YtDlpArgumentBuilder(new AppConfig());
        var task = new DownloadTask
        {
            Url = "https://www.tiktok.com/@creator/video/1234567890123456789",
            OutputDirectory = root.DirectoryPath,
            Format = "mp4",
            Quality = "best"
        };

        var args = builder.BuildDownloadArgs(task, Array.Empty<string>());

        Assert.Equal("--ignore-config", args[0]);
        Assert.Equal(1, args.Count(argument => argument == "--ignore-config"));
    }

    private static void AssertOptionValue(List<string> args, string option, string expectedValue)
    {
        var optionIndexes = args
            .Select((value, index) => (value, index))
            .Where(item => item.value == option)
            .Select(item => item.index)
            .ToList();

        Assert.NotEmpty(optionIndexes);
        Assert.Contains(optionIndexes, index => index + 1 < args.Count && args[index + 1] == expectedValue);
    }
}
