using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EasyGet.Services.Cookies;

namespace EasyGet.Services;

internal sealed record DownloadBatchContext(
    string Id,
    string Name,
    string Directory,
    string CollectionTitle);

/// <summary>
/// 解析合集身份并确保显式选择的合集目录保持为最终目录。
/// </summary>
internal static partial class BatchDownloadOrganizer
{
    internal static DownloadBatchContext ReuseExisting(
        string directory,
        string batchId,
        string batchName,
        string collectionTitle)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Existing collection directory is required.", nameof(directory));
        if (string.IsNullOrWhiteSpace(batchId))
            throw new ArgumentException("Existing collection batch ID is required.", nameof(batchId));

        var fullDirectory = Path.GetFullPath(directory.Trim());
        if (!Directory.Exists(fullDirectory))
            throw new DirectoryNotFoundException($"Existing collection directory was not found: {fullDirectory}");

        var resolvedName = string.IsNullOrWhiteSpace(batchName)
            ? Path.GetFileName(fullDirectory.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar))
            : batchName.Trim();
        if (string.IsNullOrWhiteSpace(resolvedName))
            resolvedName = "已有合集";

        return new DownloadBatchContext(
            batchId.Trim(),
            resolvedName,
            fullDirectory,
            string.IsNullOrWhiteSpace(collectionTitle)
                ? resolvedName
                : collectionTitle.Trim());
    }

    internal static string CreateBatchId(string? collectionSourceUrl, string collectionTitle)
    {
        if (!string.IsNullOrWhiteSpace(collectionSourceUrl))
            return CreateStableId("collection", TryDescribeCollectionUrl(collectionSourceUrl, out var key, out _)
                ? key : collectionSourceUrl.Trim());
        return string.IsNullOrWhiteSpace(collectionTitle)
            ? Guid.NewGuid().ToString("N") : CreateStableId("collection", collectionTitle.Trim());
    }

    internal static string CreateDirectoryGroupId(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Directory is required.", nameof(directory));

        var identity = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(directory.Trim()));
        if (OperatingSystem.IsWindows())
            identity = identity.ToUpperInvariant();
        return CreateStableId("folder", identity);
    }

    internal static string ResolveCommonOutputDirectory(IEnumerable<string?> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        var result = "";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var path in filePaths)
        {
            var directory = ResolveOutputDirectory(path);
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            if (result.Length == 0)
                result = directory;
            else if (!directory.Equals(result, comparison))
                return "";
        }
        return result;
    }

    internal static string ResolveOutputDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return "";

        try
        {
            return Path.GetDirectoryName(filePath) ?? "";
        }
        catch (Exception ex) when (ex is ArgumentException
                                   or NotSupportedException
                                   or PathTooLongException)
        {
            return "";
        }
    }

    private static string CreateStableId(string prefix, string identity)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"{prefix}-{Convert.ToHexString(digest)[..20].ToLowerInvariant()}";
    }

    internal static bool TryDescribeCollectionUrl(string value, out string collectionKey, out string displayName)
    {
        collectionKey = displayName = "";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        if (MediaPlatformResolver.HostMatches(uri.Host, "bilibili.com"))
        {
            var match = BilibiliVideoIdRegex().Match(uri.AbsolutePath);
            if (!match.Success)
                return false;
            var id = match.Groups[1].Value;
            collectionKey = $"bilibili:{id}";
            displayName = $"Bilibili 合集 · {id}";
            return true;
        }
        if (MediaPlatformResolver.FindByHost(uri.Host)?.Id != "youtube")
            return false;

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator < 1 || !Uri.UnescapeDataString(pair[..separator]).Equals("list", StringComparison.OrdinalIgnoreCase))
                continue;
            var id = Uri.UnescapeDataString(pair[(separator + 1)..]).Trim();
            if (id.Length == 0)
                return false;
            collectionKey = $"youtube:{id}";
            displayName = $"YouTube 播放列表 · {id}";
            return true;
        }
        return false;
    }

    [GeneratedRegex(@"/(BV[0-9A-Za-z]+)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BilibiliVideoIdRegex();
}
