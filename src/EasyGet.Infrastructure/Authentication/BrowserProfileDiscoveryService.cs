using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace EasyGet.Services.Cookies;

public sealed record BrowserProfile(
    string BrowserId,
    string BrowserName,
    string DisplayName,
    string ProfilePath,
    DateTime LastActivityUtc,
    bool IsDefaultBrowser = false)
{
    public string YtDlpArgument => $"{BrowserId}:{ProfilePath}";

    // A profile is immutable, but a record copy may have a different path. Cache by
    // object identity to avoid recomputing SHA-256 for each sort, match and health write.
    private static readonly ConditionalWeakTable<BrowserProfile, string> StableIds = new();
    public string StableId => StableIds.GetValue(this, static profile =>
    {
        var path = Path.GetFullPath(profile.ProfilePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (OperatingSystem.IsWindows())
            path = path.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{profile.BrowserId}|{path}")));
    });
}

public interface IBrowserProfileDiscoveryService
{
    IReadOnlyList<BrowserProfile> Discover();
}

public sealed class BrowserProfileDiscoveryService : IBrowserProfileDiscoveryService
{
    private static readonly ChromiumBrowserDefinition[] ChromiumBrowsers =
    [
        new("chrome", "Chrome", Path.Combine("Google", "Chrome", "User Data")),
        new("edge", "Edge", Path.Combine("Microsoft", "Edge", "User Data")),
        new("brave", "Brave", Path.Combine("BraveSoftware", "Brave-Browser", "User Data")),
        new("chromium", "Chromium", Path.Combine("Chromium", "User Data")),
        new("vivaldi", "Vivaldi", Path.Combine("Vivaldi", "User Data"))
    ];

    private static readonly OperaBrowserDefinition[] OperaBrowsers =
    [
        new("Opera", "Opera Stable", Path.Combine("Opera Software", "Opera Stable")),
        new("Opera GX", "Opera GX Stable", Path.Combine("Opera Software", "Opera GX Stable"))
    ];

    private readonly string _localAppData;
    private readonly string _roamingAppData;
    private readonly Func<string?> _defaultBrowserProgId;

    public BrowserProfileDiscoveryService()
        : this(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ReadDefaultBrowserProgId)
    {
    }

    internal BrowserProfileDiscoveryService(string localAppData, string roamingAppData)
        : this(localAppData, roamingAppData, ReadDefaultBrowserProgId)
    {
    }

    internal BrowserProfileDiscoveryService(
        string localAppData,
        string roamingAppData,
        Func<string?> defaultBrowserProgId)
    {
        ArgumentNullException.ThrowIfNull(localAppData);
        ArgumentNullException.ThrowIfNull(roamingAppData);
        ArgumentNullException.ThrowIfNull(defaultBrowserProgId);

        _localAppData = localAppData;
        _roamingAppData = roamingAppData;
        _defaultBrowserProgId = defaultBrowserProgId;
    }

    public IReadOnlyList<BrowserProfile> Discover()
    {
        var defaultBrowserId = TryRead(() => MapProgIdToBrowserId(_defaultBrowserProgId()));
        return DiscoverProfiles(defaultBrowserId)
            .OrderByDescending(profile => profile.IsDefaultBrowser)
            .ThenByDescending(profile => profile.LastActivityUtc)
            .ThenBy(profile => profile.BrowserName, StringComparer.Ordinal)
            .ThenBy(profile => profile.DisplayName, StringComparer.Ordinal)
            .ThenBy(profile => profile.ProfilePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private IEnumerable<BrowserProfile> DiscoverProfiles(string? defaultBrowserId)
    {
        foreach (var browser in ChromiumBrowsers)
        {
            foreach (var path in Directories(Path.Combine(_localAppData, browser.RelativeRoot)))
            {
                var name = Path.GetFileName(path);
                if (IsChromiumProfileName(name) && GetCookieActivity(path) is { } timestamp)
                    yield return new(browser.Id, browser.Name, name, path, timestamp, browser.Id == defaultBrowserId);
            }
        }

        foreach (var path in Directories(Path.Combine(_roamingAppData, "Mozilla", "Firefox", "Profiles")))
        {
            if (LastWrite(Path.Combine(path, "cookies.sqlite")) is { } timestamp)
                yield return new("firefox", "Firefox", Path.GetFileName(path), path, timestamp, defaultBrowserId == "firefox");
        }

        foreach (var browser in OperaBrowsers)
        {
            var path = Path.Combine(_roamingAppData, browser.RelativeRoot);
            if (GetCookieActivity(path) is { } timestamp)
                yield return new("opera", browser.Name, browser.DisplayName, path, timestamp, defaultBrowserId == "opera");
        }
    }

    private static bool IsChromiumProfileName(string displayName)
        => string.Equals(displayName, "Default", StringComparison.OrdinalIgnoreCase)
           || (displayName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
               && displayName.Length > "Profile ".Length);

    private static DateTime? GetCookieActivity(string profilePath)
    {
        var network = Latest(Path.Combine(profilePath, "Network", "Cookies"));
        var local = Latest(Path.Combine(profilePath, "Cookies"));
        return Nullable.Compare(network, local) >= 0 ? network : local;

        static DateTime? Latest(string path)
        {
            var timestamp = LastWrite(path);
            if (timestamp == null)
                return null;
            var journal = LastWrite($"{path}-wal");
            return journal > timestamp ? journal : timestamp;
        }
    }

    private static DateTime? LastWrite(string path) => TryRead<DateTime?>(() =>
    {
        var info = new FileInfo(path);
        return info.Exists ? info.LastWriteTimeUtc : null;
    });

    private static string[] Directories(string root)
        => TryRead(() => Directory.Exists(root) ? Directory.GetDirectories(root) : []) ?? [];

    private static T? TryRead<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or SecurityException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    private static string? MapProgIdToBrowserId(string? progId)
    {
        if (string.IsNullOrWhiteSpace(progId))
            return null;

        if (progId.Contains("MSEdge", StringComparison.OrdinalIgnoreCase)) return "edge";
        if (progId.Contains("Brave", StringComparison.OrdinalIgnoreCase)) return "brave";
        if (progId.Contains("Chromium", StringComparison.OrdinalIgnoreCase)) return "chromium";
        if (progId.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "chrome";
        if (progId.Contains("Vivaldi", StringComparison.OrdinalIgnoreCase)) return "vivaldi";
        if (progId.Contains("Firefox", StringComparison.OrdinalIgnoreCase)) return "firefox";
        if (progId.Contains("Opera", StringComparison.OrdinalIgnoreCase)) return "opera";
        return null;
    }

    private static string? ReadDefaultBrowserProgId()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        const string keyPath =
            @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice";
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        return key?.GetValue("ProgId") as string;
    }

    private sealed record ChromiumBrowserDefinition(string Id, string Name, string RelativeRoot);
    private sealed record OperaBrowserDefinition(string Name, string DisplayName, string RelativeRoot);
}
