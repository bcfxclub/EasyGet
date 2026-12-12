using System.Diagnostics;
using System.Text;
using EasyGet.Models;
using EasyGet.Services;
using EasyGet.Services.Cookies;
using Xunit;

namespace EasyGet.Tests;

public class YtDlpVideoInfoFailureTests
{
    private const string YouTubeUrl = "https://www.youtube.com/watch?v=diagnostic-test";
    private const string ValidMetadata = "{\"title\":\"Test video\",\"extractor_key\":\"Youtube\",\"duration\":42}";

    [Theory]
    [InlineData("ERROR: Sign in to confirm you're not a bot", "不是机器人")]
    [InlineData("ERROR: HTTP Error 429: Too Many Requests", "暂停重试")]
    [InlineData("ERROR: Could not copy Chrome cookie database", "Cookie 无法读取")]
    [InlineData("ERROR: Failed to decrypt with DPAPI", "Cookie 无法读取")]
    [InlineData("WARNING: No supported JavaScript runtime could be found", "JavaScript 运行时")]
    public async Task GetVideoInfoAsync_ReportsYouTubeFailureCause(string stderr, string expected)
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, CompileFakeYtDlp(root, "", stderr, 1));

        var error = await Assert.ThrowsAsync<VideoInfoFetchException>(() => service.GetVideoInfoAsync(YouTubeUrl));

        Assert.Contains(expected, error.Message);
        Assert.Contains("退出码 1", string.Join("\n", error.DiagnosticLines));
        Assert.DoesNotContain("退出码", error.Message);
        Assert.Equal(0, health.SuccessCount);
        Assert.Single(health.Failures);
    }

    [Fact]
    public async Task GetVideoInfoAsync_FailureDiagnosticsRedactPathsCookiesAndProxyCredentials()
    {
        using var root = new TestDirectory();
        var service = CreateService(root, new RecordingCookieHealthStore(), CompileFakeYtDlp(
            root,
            "",
            "WARNING: Proxy http://private-user:private-password@127.0.0.1:7897\n"
            + "ERROR: Cookie: SID=private-cookie; SAPISID=private-auth\n"
            + "ERROR: Failed reading C:/Users/private-user/Secret Profile/Cookies; token=private-token\n"
            + "ERROR: request https://example.test/?access_token=private-access-token&sig=private-signature",
            1));

        var error = await Assert.ThrowsAsync<VideoInfoFetchException>(() => service.GetVideoInfoAsync(YouTubeUrl));

        var diagnostics = error.Message + "\n" + string.Join("\n", error.DiagnosticLines);
        Assert.DoesNotContain("private-", diagnostics);
        Assert.DoesNotContain("Secret Profile", diagnostics);
        Assert.Contains("[已隐藏]", diagnostics);
        Assert.Contains("127.0.0.1:7897", diagnostics);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=example", @"C:\Users\me\Private Profile\Cookies")]
    [InlineData("http://127.0.0.1:7897", "C:/Users/me/PrivateProfile/Cookies")]
    public void RedactPotentialSensitiveText_HidesWindowsPathsAndPreservesUrls(string url, string path)
    {
        var message = SensitiveText.Redact($"ERROR: {url}; cannot read {path}");

        Assert.Contains(url, message);
        Assert.DoesNotContain(path, message);
        Assert.DoesNotContain("Private", message);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("https")]
    [InlineData("socks4")]
    [InlineData("socks4a")]
    [InlineData("socks5")]
    [InlineData("socks5h")]
    public void FailureDiagnosticsRedactSupportedProxySchemes(string scheme)
    {
        var error = new VideoInfoFetchException("代理失败",
            [$"ERROR: proxy {scheme}://private-user:private-password@127.0.0.1:7897"]);

        var line = Assert.Single(error.DiagnosticLines);
        Assert.DoesNotContain("private-user", line);
        Assert.DoesNotContain("private-password", line);
        Assert.Contains($"{scheme}://[已隐藏]@127.0.0.1:7897", line);
    }

    [Fact]
    public void FailureDiagnosticsAreBoundedAndRedactedAgainAtExceptionBoundary()
    {
        var diagnostics = Enumerable.Range(0, 30).Select(index =>
            $"ERROR: item {index}; SID=private-session; " + new string('x', 2000));

        var error = new VideoInfoFetchException("YouTube 解析失败", diagnostics);

        Assert.Equal("YouTube 解析失败", error.Message);
        Assert.Equal(24, error.DiagnosticLines.Count);
        Assert.All(error.DiagnosticLines, line =>
        {
            Assert.DoesNotContain("private-session", line);
            Assert.True(line.Length <= 1201);
        });
        Assert.Contains("item 6", error.DiagnosticLines[0]);
    }

    [Fact]
    public async Task GetVideoInfoAsync_NonzeroExitRejectsPartialMetadataAndDoesNotRecordSuccess()
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, CompileFakeYtDlp(
            root, ValidMetadata, "ERROR: HTTP Error 429: Too Many Requests", 1));

        var error = await Assert.ThrowsAsync<VideoInfoFetchException>(() => service.GetVideoInfoAsync(YouTubeUrl));

        Assert.Contains("429", error.Message);
        Assert.Equal(0, health.SuccessCount);
        Assert.Single(health.Failures);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")] // A JSON object without a video title is not a resolved video.
    [InlineData("{\"title\":")] // A truncated JSON line must not be treated as success.
    public async Task GetVideoInfoAsync_ZeroExitWithoutValidMetadataReportsFailure(string stdout)
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, CompileFakeYtDlp(root, stdout, "", 0));

        var error = await Assert.ThrowsAsync<VideoInfoFetchException>(() => service.GetVideoInfoAsync(YouTubeUrl));

        Assert.Contains("未返回完整、有效的视频信息", error.Message);
        Assert.Equal(0, health.SuccessCount);
        Assert.Single(health.Failures);
    }

    [Fact]
    public async Task GetVideoInfoAsync_ValidMetadataAfterAnonymousChallengeRecordsOnlySuccessfulSource()
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var profile = new BrowserProfile("chrome", "Chrome", "Profile", root.Path("private-profile"), DateTime.UtcNow);
        var executable = CompileFakeYtDlpWithBody(root,
            $$"""
            if (Array.IndexOf(args, "--cookies-from-browser") >= 0)
            {
                Console.WriteLine({{Literal(ValidMetadata)}});
                return 0;
            }
            Console.Error.WriteLine("ERROR: Sign in to confirm you're not a bot");
            return 1;
            """);
        var service = CreateService(root, health, executable, [profile]);

        var info = await service.GetVideoInfoAsync(YouTubeUrl);

        Assert.Equal("Test video", info?.Title);
        Assert.Equal(1, health.SuccessCount);
        Assert.Equal(CookieSourceKind.Browser, health.SuccessfulSources.Single());
        Assert.Equal(CookieSourceKind.Anonymous, health.Failures.Single().Source);
    }

    [Fact]
    public async Task GetVideoInfoAsync_RateLimitedStopsBeforeTryingOtherCookieSources()
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var profiles = new[]
        {
            new BrowserProfile("chrome", "Chrome", "Profile", root.Path("profile-1"), DateTime.UtcNow),
            new BrowserProfile("edge", "Edge", "Profile", root.Path("profile-2"), DateTime.UtcNow)
        };
        var service = CreateService(root, health, CompileFakeYtDlp(
            root, "", "ERROR: HTTP Error 429: Too Many Requests", 1), profiles);

        await Assert.ThrowsAsync<VideoInfoFetchException>(() => service.GetVideoInfoAsync(YouTubeUrl));

        Assert.Single(health.Failures);
        Assert.Equal(CookieFailureCategory.RateLimited, health.Failures.Single().Category);
        Assert.Equal(0, health.SuccessCount);
    }

    [Fact]
    public async Task GetVideoInfoAsync_ReportsCredentialAcquisitionFailureAndRedactsItsPath()
    {
        using var root = new TestDirectory();
        File.WriteAllText(root.Path("cookies"), "prevent-directory-creation");
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, CompileFakeYtDlp(
            root, "", "ERROR: Sign in to confirm you're not a bot", 1), configure: config =>
        {
            config.Config.CookieContent = "SID=test-session";
            config.Config.LegacyCookiePlatform = "youtube";
        });

        var error = await Assert.ThrowsAsync<VideoInfoFetchException>(() => service.GetVideoInfoAsync(YouTubeUrl));

        Assert.Contains("凭据获取失败", string.Join("\n", error.DiagnosticLines));
        Assert.DoesNotContain(root.DirectoryPath, error.Message + string.Join("\n", error.DiagnosticLines), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, health.SuccessCount);
        Assert.Equal(2, health.Failures.Count);
    }

    [Fact]
    public async Task GetVideoInfoAsync_PreCancelledRequestDoesNotAcquireCookiesOrRecordFailure()
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, root.Path("not-started.exe"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetVideoInfoAsync(YouTubeUrl, cancellation.Token));

        Assert.Equal(0, health.SuccessCount);
        Assert.Empty(health.Failures);
    }

    [Fact]
    public async Task GetVideoInfoAsync_CancelledProcessIsNotReportedAsMetadataFailure()
    {
        using var root = new TestDirectory();
        var started = root.Path("started.txt");
        var completed = root.Path("completed.txt");
        var executable = CompileFakeYtDlpWithBody(root,
            $$"""
            System.IO.File.WriteAllText({{Literal(started)}}, "started");
            System.Threading.Thread.Sleep(30000);
            System.IO.File.WriteAllText({{Literal(completed)}}, "completed");
            Console.WriteLine({{Literal(ValidMetadata)}});
            return 0;
            """);
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, executable);
        using var cancellation = new CancellationTokenSource();
        var parsing = service.GetVideoInfoAsync(YouTubeUrl, cancellation.Token);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(started) && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.True(File.Exists(started), "Fake metadata process did not start.");
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parsing);

        Assert.False(File.Exists(completed));
        Assert.Equal(0, health.SuccessCount);
        Assert.Empty(health.Failures);
    }

    [Fact]
    public async Task GetVideoInfoAsync_PlatformFallbackSurvivesMetadataFailure()
    {
        using var root = new TestDirectory();
        var health = new RecordingCookieHealthStore();
        var service = CreateService(root, health, CompileFakeYtDlp(root, "", "ERROR: Unsupported URL", 1));

        var info = await service.GetVideoInfoAsync("https://www.tiktok.com/@creator/video/7524567890123456789");

        Assert.NotNull(info);
        Assert.Equal("TikTok", info.Platform);
        Assert.Equal(0, health.SuccessCount);
    }

    [Fact]
    public async Task UnattendedMetadataStopsOnRateLimitBeforePlatformFallback()
    {
        using var root = new TestDirectory();
        var config = new ConfigService(root.Path("config"));
        config.Config.SmartCookieEnabled = false;
        var environment = new EnvironmentService();
        environment.Status.YtDlpPath = CompileFakeYtDlp(root, "", "ERROR: HTTP Error 429", 1);
        var service = new YtDlpService(config, environment) { StopOnAccessFailure = true };
        var error = await Assert.ThrowsAsync<VideoInfoFetchException>(() =>
            service.GetVideoInfoAsync("https://www.tiktok.com/@creator/video/7524567890123456789"));
        Assert.Equal("HTTP 429", error.Message);
    }

    [Fact]
    public void VideoInfoBaseArgsPreserveWarningsAndBoundMetadataNetworkRetries()
    {
        var args = new YtDlpArgumentBuilder(new AppConfig()).BuildVideoInfoArgs("https://example.test/video", []);

        Assert.DoesNotContain("--no-warnings", args);
        Assert.Equal("utf-8", args[args.IndexOf("--encoding") + 1]);
        Assert.Equal("2", args[args.IndexOf("--extractor-retries") + 1]);
        Assert.Equal("2", args[args.IndexOf("--retries") + 1]);
        Assert.Equal("15", args[args.IndexOf("--socket-timeout") + 1]);
    }

    private static YtDlpService CreateService(
        TestDirectory root,
        ICookieHealthStore health,
        string executable,
        IReadOnlyList<BrowserProfile>? profiles = null,
        Action<ConfigService>? configure = null)
    {
        var config = new ConfigService(root.Path("config"));
        config.Config.SmartCookieEnabled = profiles is { Count: > 0 };
        configure?.Invoke(config);
        var environment = new EnvironmentService();
        environment.Status.YtDlpPath = executable;
        var coordinator = new CookieAcquisitionCoordinator(
            config,
            new PlatformCookieVault(root.Path("config")),
            new TestProfiles(profiles ?? []),
            health,
            new EmptyManagedLoginSessionService(),
            root.Path("cookies"),
            new NoDetectedLogin());
        return new YtDlpService(config, environment, coordinator);
    }

    private static string CompileFakeYtDlp(TestDirectory root, string stdout, string stderr, int exitCode)
        => CompileFakeYtDlpWithBody(root,
            $$"""
            Console.WriteLine({{Literal(stdout)}});
            Console.Error.WriteLine({{Literal(stderr)}});
            return {{exitCode}};
            """);

    private static string CompileFakeYtDlpWithBody(TestDirectory root, string body)
    {
        var source = root.Path($"fake-metadata-{Guid.NewGuid():N}.cs");
        var executable = Path.ChangeExtension(source, ".exe");
        File.WriteAllText(source,
            $$"""
            using System;
            public class FakeYtDlp
            {
                public static int Main(string[] args)
                {
                    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
                    {{body}}
                }
            }
            """, new UTF8Encoding(true));
        var compiler = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
        if (File.Exists(compiler) && RunCompiler(compiler, ["/nologo", $"/out:{executable}", source]))
            return executable;

        var compiled = RunCompiler("powershell", ["-NoProfile", "-Command",
            $"Add-Type -Path '{source.Replace("'", "''", StringComparison.Ordinal)}' "
            + $"-OutputAssembly '{executable.Replace("'", "''", StringComparison.Ordinal)}' -OutputType ConsoleApplication"]);
        Assert.True(compiled && File.Exists(executable), "Could not compile fake metadata process.");
        return executable;
    }

    private static bool RunCompiler(string fileName, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null)
            return false;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15_000))
        {
            process.Kill(entireProcessTree: true);
            return false;
        }
        Task.WaitAll(stdout, stderr);
        return process.ExitCode == 0;
    }

    private static string Literal(string value)
        => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal) + "\"";

    private sealed class TestProfiles(IReadOnlyList<BrowserProfile> profiles) : IBrowserProfileDiscoveryService
    {
        public IReadOnlyList<BrowserProfile> Discover() => profiles;
    }

    private sealed class NoDetectedLogin : IBrowserCookieLoginDetector
    {
        public Task<BrowserCookieLoginDetection> DetectAsync(
            IReadOnlyList<BrowserProfile> profiles,
            IReadOnlyList<MediaPlatformDefinition> platforms,
            CancellationToken cancellationToken)
            => Task.FromResult(BrowserCookieLoginDetection.Empty);
    }

    private sealed class RecordingCookieHealthStore : ICookieHealthStore
    {
        public int SuccessCount { get; private set; }
        public List<CookieSourceKind> SuccessfulSources { get; } = [];
        public List<(CookieSourceKind Source, CookieFailureCategory Category)> Failures { get; } = [];
        public IReadOnlyList<CookieHealthRecord> Snapshot() => [];

        public Task RecordSuccessAsync(string platformId, CookieSourceKind source,
            BrowserProfile? profile, CancellationToken cancellationToken)
        {
            SuccessCount++;
            SuccessfulSources.Add(source);
            return Task.CompletedTask;
        }

        public Task RecordFailureAsync(string platformId, CookieSourceKind source,
            BrowserProfile? profile, CookieFailureCategory category, CancellationToken cancellationToken)
        {
            Failures.Add((source, category));
            return Task.CompletedTask;
        }

        public Task ClearPlatformAsync(string platformId, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
