using System.Text.Json;
using EasyGet.Models;
using EasyGet.Services;
using EasyGet.Services.Agent;
using EasyGet.Services.Cookies;
using Xunit;

namespace EasyGet.Tests;

public sealed class AgentToolsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("easyget-agent-").FullName;
    private const string Video = "https://www.youtube.com/watch?v=demo";
    private const string Secret = "not-for-agent-987";

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"command":"setup","urls":["https://example.org"]}""")]
    [InlineData("""{"command":"inspect","urls":[null]}""")]
    [InlineData("""{"command":"download","urls":["file:///C:/test.mp4"]}""")]
    [InlineData("""{"command":"download","urls":["https://user:pass@example.org/"]}""")]
    [InlineData("""{"command":"download","urls":["https://example.org/"],"cookies":"secret"}""")]
    [InlineData("""{"command":"download","urls":["https://example.org/"],"format":"--exec"}""")]
    [InlineData("""{"command":"download","urls":["https://example.org/"],"outputDirectory":"relative"}""")]
    [InlineData("""{"command":"download","urls":["https://example.org/"],"indices":[1]}""")]
    [InlineData("""{"command":"download","urls":["https://example.org/"],"timeoutSeconds":0}""")]
    [InlineData("""{"command":"download","urls":["https://example.org/"],"playlist":true,"indices":[]}""")]
    public async Task RejectsInvalidRequestsBeforeSideEffects(string json)
        => await Assert.ThrowsAsync<JsonException>(() =>
            AgentHost.ReadRequestAsync(new StringReader(json), default));

    [Fact]
    public async Task StandaloneHostRejectsOversizedUtf8BeforeOpeningSession()
    {
        var json = JsonSerializer.Serialize(new { command = "plan", urls = new[] { Video } });
        // Valid UTF-8 with a byte count above 1 MiB and a character count below the limit.
        var urls = Enumerable.Repeat("https://example.org/" + new string('测', 12000), 30);
        using var input = new StringReader(json.Replace(Video, string.Join("\",\"", urls)));
        await Assert.ThrowsAsync<JsonException>(() => AgentHost.ReadRequestAsync(input, default));
    }

    [Fact]
    public async Task StandaloneHomeReadIsScopedAndCannotEnableSessionsFromBrokenConfig()
    {
        var path = Path.Combine(_root, "config.json");
        await File.WriteAllTextAsync(path, """{"maxConcurrentDownloads":2,"agentUseLocalSessions":false}""");
        var config = await ConfigService.ReadSnapshotAsync(default, _root);
        Assert.Equal(2, config.Config.MaxConcurrentDownloads);
        Assert.False(config.Config.AgentUseLocalSessions);
        Assert.Equal(Path.Combine(_root, "tools"), config.ToolsDirectory);
        await File.WriteAllTextAsync(path, "{");
        var failed = await ConfigService.ReadSnapshotAsync(default, _root);
        Assert.False(failed.Config.AgentUseLocalSessions);
        Assert.Equal("{", await File.ReadAllTextAsync(path));
        await Assert.ThrowsAsync<ArgumentException>(() => ConfigService.ReadSnapshotAsync(default, ".."));
    }

    [Fact]
    public async Task RequestAcceptsUtf8AndDoesNotNeedDesktopInitialization()
    {
        using var reader = new StringReader("""{"command":"plan","urls":["https://example.org/资料.pdf"]}""");
        var request = await AgentHost.ReadRequestAsync(reader, default);
        Assert.Equal("https://example.org/资料.pdf", Assert.Single(request.Urls));
    }

    [Theory]
    [InlineData(400, "invalid_link")]
    [InlineData(401, "authentication_required")]
    [InlineData(403, "authentication_required")]
    [InlineData(404, "unavailable")]
    [InlineData(410, "unavailable")]
    [InlineData(429, "rate_limited")]
    public void HttpFailuresReturnSpecificRecoveryAdviceWithoutDiagnostics(int status, string code)
    {
        var error = AgentError.From(new IOException("https://example.org/cookie?sig=" + Secret,
            new System.Net.Http.HttpRequestException(Secret, null, (System.Net.HttpStatusCode)status)));
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain(Secret, error.Message);
        Assert.NotEqual("retry", error.NextAction);
    }

    [Fact]
    public async Task PlanUsesActualRoutesAndNeverReturnsSignedLinks()
    {
        var request = new AgentRequest("plan")
        {
            Urls = [Video, "https://example.org/a.pdf?signature=" + Secret, "https://example.org/a.m3u8",
                "tg://privatepost?channel=123456&post=42", "https://www.yangshipin.cn/video/home?vid=abcd123",
                "https://example.org/watch", "https://v.douyin.com/demo", Video]
        };
        using var tools = CreateTools(new ConfigService(_root), request,
            new EnvironmentService((_, _) => throw new Exception("Unexpected tool probe")));
        var response = await tools.RunAsync(default);
        Assert.True(response.Ok);
        Assert.Equal(["yt-dlp", "http", "m3u8", "telegram", "yangshipin", "yt-dlp", "yt-dlp"],
            response.Items!.Select(item => item.Engine));
        Assert.Equal(["auto", "anonymous", "anonymous", "telegram_session", "anonymous", "anonymous", "auto"],
            response.Items!.Select(item => item.Access));
        var json = JsonSerializer.Serialize(response, AgentHost.JsonOptions);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("https://", json);
        Assert.DoesNotContain("123456", json);
    }

    [Fact]
    public async Task AuthPolicyIsEvaluatedAfterExpansionAndBeforeDiscovery()
    {
        var request = new AgentRequest("download") { Urls = [Video] };
        var profiles = new FakeProfiles();
        var config = new ConfigService(_root);
        var coordinator = new CookieAcquisitionCoordinator(config, new PlatformCookieVault(_root),
            profiles, new CookieHealthStore(_root) { SessionOnly = true },
            new EmptyManagedLoginSessionService(), _root, new NoLoginDetector())
        {
            AllowCredentials = request.CanUseCredentials
        };
        foreach (var other in new[] { "https://youtube.com.invalid/watch", "https://bilibili.com/video/1",
                     "http://youtube.com/watch", "https://youtube.com:8080/watch", "https://example.org/" })
        {
            var attempt = Assert.Single(await coordinator.BuildAttemptsAsync(other, default));
            Assert.Equal(CookieSourceKind.Anonymous, attempt.Source);
        }
        Assert.Equal(0, profiles.Calls);
        var attempts = await coordinator.BuildAttemptsAsync("https://youtu.be/demo", default);
        Assert.Equal(1, profiles.Calls);
        var browser = Assert.Single(attempts, attempt => attempt.Source == CookieSourceKind.Browser);
        await coordinator.RecordSuccessAsync(browser, default);
        Assert.False(File.Exists(Path.Combine(_root, "cookie-health.json")));
        Assert.False((request with { Anonymous = true }).CanUseCredentials(Video));
        Assert.False((request with { Urls = ["http://youtube.com/watch"] }).CanUseCredentials(Video));
    }

    [Fact]
    public async Task DesktopPrivacySwitchTakesPriorityOverAgentRequests()
    {
        var config = new ConfigService(_root);
        config.Config.AgentUseLocalSessions = false;
        Assert.True(await config.SaveAsync());
        var loaded = new ConfigService(_root);
        await loaded.LoadAsync();
        var request = new AgentRequest("plan") { Urls = [Video, "https://t.me/channel/5"] };
        using var tools = CreateTools(loaded, request);
        var response = await tools.RunAsync(default);
        Assert.True(response.Ok);
        Assert.All(response.Items!, item => Assert.Equal("anonymous", item.Access));
        Assert.True(loaded.Config.SmartCookieEnabled);
    }

    [Fact]
    public async Task AnonymousModeDoesNotAttemptTelegramOrProbeVideoTools()
    {
        using var tools = CreateTools(new ConfigService(_root),
            new AgentRequest("download") { Urls = ["https://t.me/channel/5"], OutputDirectory = _root, Anonymous = true },
            new EnvironmentService((_, _) => throw new Exception("Unexpected tool probe")));
        var response = await tools.RunAsync(default);
        Assert.False(response.Ok);
        Assert.Equal("telegram_login_required", Assert.Single(response.Items!).Error!.Code);
    }

    [Fact]
    public async Task DownloadPreservesIndicesAndSuccessWhenAnotherItemFails()
    {
        var request = new AgentRequest("download")
        {
            Urls = [Video, Video, "https://example.org/error"], OutputDirectory = _root, Format = "mkv",
            Subtitle = "auto", Quality = "720"
        };
        var engine = new FakeEngine();
        using var tools = CreateTools(new ConfigService(_root), request, AvailableTools(), engine);
        var response = await tools.RunAsync(default);
        Assert.False(response.Ok);
        Assert.Collection(response.Items!,
            success =>
            {
                Assert.Equal(1, success.Index);
                Assert.True(success.Ok);
                Assert.Equal(3, success.Bytes);
                Assert.True(File.Exists(Assert.Single(success.Files!)));
            },
            failure =>
            {
                Assert.Equal(3, failure.Index);
                Assert.Equal("rate_limited", failure.Error!.Code);
            });
        Assert.Equal(("mkv", "720", "auto"), (engine.Saved!.Format, engine.Saved.Quality, engine.Saved.Subtitle));
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(response, AgentHost.JsonOptions));
    }

    [Fact]
    public async Task OnlyFormatsFoundDuringInspectionAreAllowed()
    {
        var request = new AgentRequest("download") { Urls = [Video], OutputDirectory = _root, FormatId = "99" };
        var engine = new FakeEngine();
        using var rejected = CreateTools(new ConfigService(_root), request, AvailableTools(), engine);
        Assert.Equal("format_unavailable", Assert.Single((await rejected.RunAsync(default)).Items!).Error!.Code);
        Assert.Null(engine.Saved);
        using var accepted = CreateTools(new ConfigService(_root), request with { FormatId = "137" },
            AvailableTools(), engine);
        Assert.True((await accepted.RunAsync(default)).Ok);
        Assert.Equal("137+ba", engine.Saved!.SourceFormatSelector);
        using var audio = CreateTools(new ConfigService(_root), request with { FormatId = "140" },
            AvailableTools(), engine);
        Assert.True((await audio.RunAsync(default)).Ok);
        Assert.Equal("140", engine.Saved.SourceFormatSelector);
        Assert.Equal("m4a", engine.Saved.Format);
        using var conflict = CreateTools(new ConfigService(_root), request with { FormatId = "140", Format = "mp4" },
            AvailableTools(), engine);
        Assert.Equal("format_unavailable", Assert.Single((await conflict.RunAsync(default)).Items!).Error!.Code);
    }

    [Fact]
    public async Task PlaylistUsesExplicitSelectionAndKeepsSignedUrlsInternal()
    {
        var request = new AgentRequest("playlist") { Urls = [Video] };
        var info = new PlaylistInfo
        {
            Entries = [
                new() { OriginalTitle = "https://example.org/media?sig=" + Secret, Url = Video },
                new() { OriginalTitle = "Two", Url = "https://youtu.be/two?signature=" + Secret,
                    Resources = [new() { Url = "https://example.org/attachment?sig=" + Secret }] }]
        };
        Task<PlaylistFetchResult> Fetch(string url, CancellationToken token)
            => Task.FromResult(PlaylistFetchResult.Success(info));
        var engine = new FakeEngine();
        using var preview = CreateTools(new ConfigService(_root), request, AvailableTools(), engine, Fetch);
        var result = await preview.RunAsync(default);
        Assert.True(result.Ok);
        Assert.Equal(1, result.Items![1].AttachmentCount);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(result, AgentHost.JsonOptions));

        var selected = new AgentRequest("download")
            { Urls = [Video], OutputDirectory = _root, Playlist = true, Indices = [2] };
        using var download = CreateTools(new ConfigService(_root), selected, AvailableTools(), engine, Fetch);
        var item = Assert.Single((await download.RunAsync(default)).Items!);
        Assert.True(item.Ok);
        Assert.Equal(2, item.Index);
        Assert.Contains("Two", Assert.Single(item.Files!));
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(item, AgentHost.JsonOptions));

        using var hidden = CreateTools(new ConfigService(_root), selected with { Indices = [1] },
            AvailableTools(), engine, Fetch);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(await hidden.RunAsync(default), AgentHost.JsonOptions));
        Assert.DoesNotContain(Secret, engine.Saved!.Title);

        using var invalid = CreateTools(new ConfigService(_root), selected with { Indices = [1, 3] },
            AvailableTools(), engine, Fetch);
        Assert.Equal("invalid_request", (await invalid.RunAsync(default)).Error!.Code);
    }

    [Fact]
    public async Task HlsRejectsUnsupportedConversionAndKeepsFallbackFilesVisible()
    {
        var request = new AgentRequest("download")
        {
            Urls = ["https://example.org/media.m3u8"], Format = "mp3", OutputDirectory = _root
        };
        using var tools = CreateTools(new ConfigService(_root), request, AvailableTools());
        var item = Assert.Single((await tools.RunAsync(default)).Items!);
        Assert.Equal("format_unavailable", item.Error!.Code);

        var path = Path.Combine(_root, "stream.ts");
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        var task = new DownloadTask { OutputDirectory = _root, OutputFilePath = path, Format = "ts" };
        var fallback = AgentOutputVerifier.Verify(item, task, null, "mp4");
        Assert.Equal("format_unavailable", fallback.Error!.Code);
        Assert.Equal(path, Assert.Single(fallback.Files!));
        Assert.True(AgentOutputVerifier.Verify(item, task, null).Ok);
    }

    [Fact]
    public void FinishRejectsMissingEmptyPartialAndOutOfScopeFiles()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "output")).FullName;
        var ok = Path.Combine(folder, "file.mp4");
        var empty = Path.Combine(folder, "empty.mp4");
        var other = Path.Combine(_root, "other.mp4");
        File.WriteAllText(ok, "123");
        File.WriteAllText(empty, "");
        File.WriteAllText(other, "other");
        File.WriteAllText(ok + ".part", "partial");
        var task = new DownloadTask
        {
            OutputDirectory = folder, OutputFilePaths = [ok, empty, other, ok + ".part", ok + ".missing"]
        };
        var result = AgentOutputVerifier.Verify(new AgentItem(1, "http", "http", "anonymous"), task, null);
        Assert.Equal("invalid_output", result.Error!.Code);
        Assert.Equal(ok, Assert.Single(result.Files!));
        Assert.Equal(3, result.Bytes);
    }

    [Fact]
    public void VideoNamesAccountForOtherContainersAndInProgressReservations()
    {
        File.WriteAllText(Path.Combine(_root, "clip.webm"), "old");
        using var first = DownloadOutputPathReservation.Reserve(_root, "clip.mp4", ytDlpTemplate: true);
        using var second = DownloadOutputPathReservation.Reserve(_root, "clip.mkv", ytDlpTemplate: true);
        Assert.EndsWith("clip (2).mp4", first.Path);
        Assert.EndsWith("clip (3).mkv", second.Path);
    }

    [Fact]
    public void LongSimilarTitlesKeepTheirSuffixInActualYtDlpTemplates()
    {
        var title = new string('测', 149) + "🌏" + new string('文', 20);
        using var first = DownloadOutputPathReservation.Reserve(_root, title + ".mp4", ytDlpTemplate: true);
        using var second = DownloadOutputPathReservation.Reserve(_root, title + ".mp4", ytDlpTemplate: true);
        Assert.NotEqual(first.Path, second.Path);
        Assert.EndsWith(" (2).mp4", second.Path);
        foreach (var path in new[] { first.Path, second.Path })
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            Assert.DoesNotContain('\uD83C', stem);
            Assert.Equal(stem + ".%(ext)s", DownloadFileNameBuilder.BuildOutputTemplate("", stem));
        }
    }

    private static AgentTools CreateTools(ConfigService config, AgentRequest request,
        EnvironmentService? environment = null, IMediaDownloadProvider? engine = null,
        Func<string, CancellationToken, Task<PlaylistFetchResult>>? fetch = null)
        => new(new TestSession(config, environment, engine, fetch), request);

    private sealed class TestSession(ConfigService config, EnvironmentService? environment,
        IMediaDownloadProvider? engine, Func<string, CancellationToken, Task<PlaylistFetchResult>>? fetch)
        : IUnattendedSession
    {
        private readonly TelegramDownloadService _telegram = new(config);
        public DownloadDefaults Defaults { get; } = new(config.Config.DefaultDownloadPath,
            config.Config.DefaultFormat, config.Config.DefaultQuality, config.Config.DefaultSubtitle,
            config.Config.MaxConcurrentDownloads, config.Config.AgentUseLocalSessions, config.Config.SmartCookieEnabled);
        public IDownloadExecution Execution => DownloadPipelineFactory.Create(
            engine ?? throw new InvalidOperationException("Unexpected media engine"), config, telegram: _telegram);
        public bool TelegramConfigured => false;
        public bool HasAria2c => false;
        public Task<EnvironmentStatus> CheckToolsAsync(bool installMissing, CancellationToken token)
            => environment?.CheckEnvironmentAsync() ?? throw new InvalidOperationException("Unexpected probe");
        public Task<PlaylistFetchResult> FetchPlaylistAsync(string url, CancellationToken token)
            => fetch?.Invoke(url, token) ?? throw new InvalidOperationException("Unexpected playlist request");
        public void Dispose() => _telegram.Dispose();
    }

    private static EnvironmentService AvailableTools()
        => new((tool, _) => Task.FromResult((true, "1.0", tool)));

    private sealed class FakeProfiles : IBrowserProfileDiscoveryService
    {
        public int Calls { get; private set; }
        public IReadOnlyList<BrowserProfile> Discover()
        {
            Calls++;
            return [new BrowserProfile("chrome", "Chrome", "Fake", @"C:\Fake", DateTime.UtcNow)];
        }
    }

    private sealed class NoLoginDetector : IBrowserCookieLoginDetector
    {
        public Task<BrowserCookieLoginDetection> DetectAsync(IReadOnlyList<BrowserProfile> profiles,
            IReadOnlyList<MediaPlatformDefinition> platforms, CancellationToken token)
            => Task.FromResult(BrowserCookieLoginDetection.Empty);
    }

    private sealed class FakeEngine : IMediaDownloadProvider
    {
        public DownloadTask? Saved { get; private set; }

        public Task<VideoInfo?> GetVideoInfoAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromResult<VideoInfo?>(new VideoInfo
            {
                Title = "Demo", Url = url, AvailableFormats =
                    [new VideoFormatInfo("137", "mp4", "vp9", "none", 1920, 1080, 30, 0, 0, 0, ""),
                     new VideoFormatInfo("140", "m4a", "none", "aac", 0, 0, 0, 0, 128, 0, "")]
            });

        public async Task DownloadAsync(DownloadTask task, IProgress<DownloadProgress>? progress = null,
            Action<string>? logCallback = null, CancellationToken cancellationToken = default)
        {
            logCallback?.Invoke(Secret);
            if (task.Url.EndsWith("/error"))
                throw new IOException("HTTP Error 429 " + Secret);
            Saved = task;
            task.OutputFilePath = Path.Combine(task.OutputDirectory, task.OutputFileNameOverride + "." + task.Format);
            await File.WriteAllBytesAsync(task.OutputFilePath, [1, 2, 3], cancellationToken);
            task.Status = DownloadStatus.Completed;
        }
    }
}
