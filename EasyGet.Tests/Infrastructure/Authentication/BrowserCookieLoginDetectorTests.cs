using Microsoft.Extensions.DependencyInjection;
using EasyGet.Services.Cookies;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EasyGet.Tests;

public sealed class BrowserCookieLoginDetectorTests
{
    private const long ChromeToUnixEpochSeconds = 11_644_473_600;

    [Fact]
    public void App_RegistersBrowserCookieLoginDetector()
    {
        using var provider = DesktopServices.Create().BuildServiceProvider();
        Assert.IsType<BrowserCookieLoginDetector>(provider.GetRequiredService<IBrowserCookieLoginDetector>());
    }

    [Fact]
    public async Task DetectAsync_FindsChromiumAuthenticationCookieFromMetadataOnly()
    {
        using var root = new TestDirectory();
        var profilePath = root.Path("Chrome", "Default");
        var databasePath = Path.Combine(profilePath, "Network", "Cookies");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await CreateChromiumDatabaseAsync(
            databasePath,
            (".youtube.com", "SID", ChromeExpiry(DateTimeOffset.UtcNow.AddHours(1))));
        var profile = new BrowserProfile(
            "chrome",
            "Chrome",
            "Default",
            profilePath,
            DateTime.UtcNow);
        var detector = new BrowserCookieLoginDetector();
        var youtube = Platform("youtube");
        var twitter = Platform("twitter");

        var result = await detector.DetectAsync(
            [profile],
            [youtube, twitter],
            CancellationToken.None);

        Assert.True(result.TryGetProfile(youtube.StorageKey, out var matchedProfile));
        Assert.Equal(profile.StableId, matchedProfile.StableId);
        Assert.False(result.TryGetProfile(twitter.StorageKey, out _));
        Assert.Equal(1, result.ReadableProfileCount);
        Assert.Equal(0, result.UnreadableProfileCount);
    }

    [Fact]
    public async Task DetectAsync_IgnoresExpiredAndWrongDomainCookies()
    {
        using var root = new TestDirectory();
        var profilePath = root.Path("Edge", "Default");
        var databasePath = Path.Combine(profilePath, "Network", "Cookies");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await CreateChromiumDatabaseAsync(
            databasePath,
            (".youtube.com", "SID", ChromeExpiry(DateTimeOffset.UtcNow.AddMinutes(-5))),
            (".example.com", "SID", ChromeExpiry(DateTimeOffset.UtcNow.AddHours(1))));
        var detector = new BrowserCookieLoginDetector();

        var result = await detector.DetectAsync(
            [new BrowserProfile(
                "edge",
                "Edge",
                "Default",
                profilePath,
                DateTime.UtcNow)],
            [Platform("youtube")],
            CancellationToken.None);

        Assert.Empty(result.AuthenticatedProfiles);
        Assert.Equal(1, result.ReadableProfileCount);
    }

    [Fact]
    public async Task DetectAsync_FindsFirefoxAuthenticationCookie()
    {
        using var root = new TestDirectory();
        var profilePath = root.Path("Firefox", "work.default-release");
        var databasePath = Path.Combine(profilePath, "cookies.sqlite");
        Directory.CreateDirectory(profilePath);
        await using (var connection = CreateTestConnection(databasePath))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE moz_cookies (host TEXT, name TEXT, expiry INTEGER);
                INSERT INTO moz_cookies (host, name, expiry)
                VALUES ('.x.com', 'auth_token', $expiry);
                """;
            command.Parameters.AddWithValue(
                "$expiry",
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            await command.ExecuteNonQueryAsync();
        }
        var profile = new BrowserProfile(
            "firefox",
            "Firefox",
            "work.default-release",
            profilePath,
            DateTime.UtcNow);
        var detector = new BrowserCookieLoginDetector();
        var twitter = Platform("twitter");

        var result = await detector.DetectAsync(
            [profile],
            [twitter],
            CancellationToken.None);

        Assert.True(result.TryGetProfile(twitter.StorageKey, out _));
        Assert.Equal(1, result.ReadableProfileCount);
    }

    [Fact]
    public async Task DetectAsync_YouTubeRetainsAllLoggedInBrowsersUsingMetadataOnly()
    {
        using var root = new TestDirectory();
        var chromiumPath = root.Path("Chrome", "Default");
        Directory.CreateDirectory(Path.Combine(chromiumPath, "Network"));
        await CreateChromiumDatabaseAsync(
            Path.Combine(chromiumPath, "Network", "Cookies"),
            (".youtube.com", "SID", ChromeExpiry(DateTimeOffset.UtcNow.AddHours(1))));
        var firefoxPath = root.Path("Firefox", "work.default-release");
        Directory.CreateDirectory(firefoxPath);
        await using (var connection = CreateTestConnection(Path.Combine(firefoxPath, "cookies.sqlite")))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            // No Cookie value column exists: the detector must only query login metadata.
            command.CommandText = """
                CREATE TABLE moz_cookies (host TEXT, name TEXT, expiry INTEGER);
                INSERT INTO moz_cookies (host, name, expiry)
                VALUES ('.youtube.com', 'SID', $expiry);
                """;
            command.Parameters.AddWithValue("$expiry", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
            await command.ExecuteNonQueryAsync();
        }
        var chrome = new BrowserProfile("chrome", "Chrome", "Default", chromiumPath, DateTime.UtcNow);
        var firefox = new BrowserProfile("firefox", "Firefox", "work.default-release", firefoxPath, DateTime.UtcNow);

        var result = await new BrowserCookieLoginDetector().DetectAsync(
            [chrome, firefox],
            [Platform("youtube")],
            CancellationToken.None);

        Assert.True(result.TryGetProfile("youtube", out var firstProfile));
        Assert.Equal(chrome, firstProfile);
        Assert.Equal([chrome, firefox], result.GetProfiles("youtube"));
        Assert.Equal(2, result.ReadableProfileCount);
        Assert.Equal(0, result.UnreadableProfileCount);
    }

    [Fact]
    public async Task DetectAsync_OtherPlatformsStopAfterFirstAuthenticatedProfile()
    {
        using var root = new TestDirectory();
        var chromiumPath = root.Path("Chrome", "Default");
        Directory.CreateDirectory(Path.Combine(chromiumPath, "Network"));
        await CreateChromiumDatabaseAsync(
            Path.Combine(chromiumPath, "Network", "Cookies"),
            (".x.com", "auth_token", ChromeExpiry(DateTimeOffset.UtcNow.AddHours(1))));
        var chrome = new BrowserProfile("chrome", "Chrome", "Default", chromiumPath, DateTime.UtcNow);
        var otherProfile = new BrowserProfile(
            "firefox", "Firefox", "default-release", root.Path("Firefox"), DateTime.UtcNow);

        var result = await new BrowserCookieLoginDetector().DetectAsync(
            [chrome, otherProfile],
            [Platform("twitter")],
            CancellationToken.None);

        Assert.Equal([chrome], result.GetProfiles("twitter"));
        Assert.Equal(1, result.ReadableProfileCount);
        Assert.Equal(0, result.UnreadableProfileCount);
    }

    [Fact]
    public void GetProfiles_FallsBackToCompatibleSingleProfileResult()
    {
        var profile = new BrowserProfile(
            "firefox", "Firefox", "default-release", @"C:\Profiles\Firefox", DateTime.UtcNow);
        var result = new BrowserCookieLoginDetection(
            new Dictionary<string, BrowserProfile> { ["youtube"] = profile }, 1, 0);

        Assert.Equal([profile], result.GetProfiles("youtube"));
        Assert.Empty(result.GetProfiles("twitter"));
    }

    [Fact]
    public async Task DetectAsync_RefreshesReadableMissWhenCookieAppearsWithoutActivityChange()
    {
        using var root = new TestDirectory();
        var profilePath = root.Path("Chrome", "Default");
        var databasePath = Path.Combine(profilePath, "Network", "Cookies");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await CreateChromiumDatabaseAsync(databasePath);
        var firstActivity = DateTime.UtcNow.AddMinutes(-1);
        var profile = new BrowserProfile(
            "chrome",
            "Chrome",
            "Default",
            profilePath,
            firstActivity);
        var detector = new BrowserCookieLoginDetector();
        var youtube = Platform("youtube");

        var beforeLogin = await detector.DetectAsync(
            [profile],
            [youtube],
            CancellationToken.None);
        await using (var connection = CreateTestConnection(databasePath))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO cookies (host_key, name, expires_utc)
                VALUES ('.youtube.com', 'SID', $expiry);
                """;
            insert.Parameters.AddWithValue(
                "$expiry",
                ChromeExpiry(DateTimeOffset.UtcNow.AddHours(1)));
            await insert.ExecuteNonQueryAsync();
        }

        var afterLogin = await detector.DetectAsync(
            [profile],
            [youtube],
            CancellationToken.None);

        Assert.Empty(beforeLogin.AuthenticatedProfiles);
        Assert.True(afterLogin.TryGetProfile(youtube.StorageKey, out _));
    }

    [Fact]
    public async Task DetectAsync_TreatsMalformedDatabaseAsUnreadableWithoutThrowing()
    {
        using var root = new TestDirectory();
        var profilePath = root.Path("Chrome", "Default");
        var databasePath = Path.Combine(profilePath, "Network", "Cookies");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await File.WriteAllTextAsync(databasePath, "not a sqlite database");
        var detector = new BrowserCookieLoginDetector();

        var result = await detector.DetectAsync(
            [new BrowserProfile(
                "chrome",
                "Chrome",
                "Default",
                profilePath,
                DateTime.UtcNow)],
            [Platform("youtube")],
            CancellationToken.None);

        Assert.Empty(result.AuthenticatedProfiles);
        Assert.Equal(0, result.ReadableProfileCount);
        Assert.Equal(1, result.UnreadableProfileCount);
    }

    private static MediaPlatformDefinition Platform(string id)
        => MediaPlatformResolver.KnownPlatforms.Single(platform =>
            string.Equals(platform.Id, id, StringComparison.Ordinal));

    private static long ChromeExpiry(DateTimeOffset value)
        => checked((value.ToUnixTimeSeconds() + ChromeToUnixEpochSeconds) * 1_000_000);

    private static async Task CreateChromiumDatabaseAsync(
        string databasePath,
        params (string Host, string Name, long Expiry)[] cookies)
    {
        await using var connection = CreateTestConnection(databasePath);
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText =
                "CREATE TABLE cookies (host_key TEXT, name TEXT, expires_utc INTEGER);";
            await create.ExecuteNonQueryAsync();
        }

        foreach (var cookie in cookies)
        {
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO cookies (host_key, name, expires_utc)
                VALUES ($host, $name, $expiry);
                """;
            insert.Parameters.AddWithValue("$host", cookie.Host);
            insert.Parameters.AddWithValue("$name", cookie.Name);
            insert.Parameters.AddWithValue("$expiry", cookie.Expiry);
            await insert.ExecuteNonQueryAsync();
        }
    }

    private static SqliteConnection CreateTestConnection(string databasePath)
        => new(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
}
