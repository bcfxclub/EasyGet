using static EasyGet.Services.Cookies.MediaPlatformResolver;

namespace EasyGet.Services;

public enum DownloadDuplicateKind
{
    None,
    HistoryMatch,
    FileMatch
}

public enum DownloadDuplicateSuggestion
{
    ProceedWithDownload,
    ReviewHistory,
    OpenExistingPath
}

public sealed record DownloadDuplicateResult(
    DownloadDuplicateKind Kind,
    DownloadDuplicateSuggestion Suggestion,
    string NormalizedUrl,
    DownloadHistory? MatchedHistory = null,
    string? ExistingPath = null)
{
    public bool IsDuplicate => Kind != DownloadDuplicateKind.None;
}

/// <summary>
/// Detects semantic URL duplicates without depending on a fixed download path.
/// The path probe is injectable so callers can use a real filesystem, a sandbox,
/// or a virtual storage provider.
/// </summary>
public sealed class DownloadDuplicateDetector(Func<string, bool>? pathExists = null)
{
    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "dclid", "msclkid", "mc_cid", "mc_eid", "igshid", "spm",
        "spm_id_from", "share_source", "share_medium", "share_plat", "share_session_id", "ref_src"
    };

    private readonly Func<string, bool> _pathExists = pathExists ?? new Func<string, bool>(
            path => File.Exists(path) || Directory.Exists(path));

    public async Task<DownloadDuplicateResult> DetectAsync(
        string url,
        IHistoryReader historyService,
        IEnumerable<string>? candidateOutputPaths = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(historyService);
        cancellationToken.ThrowIfCancellationRequested();
        var history = await historyService.GetAllAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return Detect(url, history, candidateOutputPaths);
    }

    public DownloadDuplicateResult Detect(
        string url,
        IEnumerable<DownloadHistory> history,
        IEnumerable<string>? candidateOutputPaths = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        var normalizedUrl = NormalizeUrl(url);
        var candidate = FindExistingPath(candidateOutputPaths);
        DownloadHistory? first = null;
        foreach (var item in history)
        {
            if (item is null || TryNormalize(item.Url) != normalizedUrl)
                continue;

            first ??= item;
            var existing = candidate ?? FindExistingPath(item.EnumerateOutputFilePaths().Append(item.BatchDirectory));
            if (existing != null)
                return FileMatch(item, existing);
        }

        if (candidate != null)
            return FileMatch(null, candidate);
        return first == null
            ? new(DownloadDuplicateKind.None, DownloadDuplicateSuggestion.ProceedWithDownload, normalizedUrl)
            : new(DownloadDuplicateKind.HistoryMatch, DownloadDuplicateSuggestion.ReviewHistory, normalizedUrl, first);

        DownloadDuplicateResult FileMatch(DownloadHistory? item, string path)
            => new(DownloadDuplicateKind.FileMatch, DownloadDuplicateSuggestion.OpenExistingPath, normalizedUrl, item, path);
    }

    public static string NormalizeUrl(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return TryNormalize(url) ?? throw new ArgumentException(
            "A valid absolute media URL without embedded credentials is required.", nameof(url));
    }

    private static string? TryNormalize(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0)
            return null;

        if (TelegramLinkParser.ParseMessage(uri, out _) is { } telegram)
        {
            var target = telegram.chatTarget.StartsWith("-100", StringComparison.Ordinal)
                ? "c/" + telegram.chatTarget[4..]
                : telegram.chatTarget.ToLowerInvariant();
            var range = telegram.endId is { } end ? $"-{end}" : "";
            return $"https://t.me/{target}/{telegram.startId}{range}";
        }
        if (uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            return null;

        // Normalize the original URI only once, including YouTube short links.
        var host = uri.IdnHost;
        var path = uri.AbsolutePath.TrimEnd('/');
        var shortLink = host == "youtu.be" && path.Length > 1 && !path.AsSpan(1).Contains('/');
        if (host != uri.Host && uri.HostNameType == UriHostNameType.Dns)
            uri = new UriBuilder(uri) { Host = host }.Uri;
        var prefix = shortLink ? "https://www.youtube.com/watch"
            : uri.GetLeftPart(UriPartial.Authority) + (path.Length == 0 ? "/" : path);

        if (uri.Query.Length == 0 && !shortLink)
            return prefix;
        var parts = ParseQuery(uri.Query, host);
        if (shortLink)
            parts.Add(new QueryPart("v", path[1..]));
        if (parts.Count == 0)
            return prefix;
        if (parts.Count == 1)
            return prefix + "?" + parts[0].Encode();
        var sorted = parts.OrderBy(part => part.Name, StringComparer.Ordinal)
            .ThenBy(part => part.Value, StringComparer.Ordinal);
        return prefix + "?" + string.Join('&', sorted.Select(part => part.Encode()));
    }

    /// <summary>Index only the requested URLs. Stop reading history once all have matched.</summary>
    internal static HashSet<string> FindHistoryDuplicateUrls(
        IEnumerable<string> urls, IEnumerable<DownloadHistory> history)
    {
        ArgumentNullException.ThrowIfNull(urls);
        ArgumentNullException.ThrowIfNull(history);
        var inputs = urls.Select(url => (url, key: NormalizeUrl(url))).ToArray();
        var pending = inputs.Select(item => item.key).ToHashSet(StringComparer.Ordinal);
        if (pending.Count == 0)
            return [];
        foreach (var item in history)
        {
            if (TryNormalize(item?.Url) is { } key && pending.Remove(key) && pending.Count == 0)
                break;
        }
        return inputs.Where(item => !pending.Contains(item.key)).Select(item => item.url)
            .ToHashSet(StringComparer.Ordinal);
    }

    private string? FindExistingPath(IEnumerable<string>? paths)
    {
        if (paths is null)
            return null;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            try
            {
                var fullPath = Path.GetFullPath(path);
                if (_pathExists(fullPath))
                    return fullPath;
            }
            catch (Exception ex) when (ex is ArgumentException
                                       or NotSupportedException
                                       or PathTooLongException)
            {
                // Invalid historical paths must not block a new download.
            }
        }

        return null;
    }

    private static List<QueryPart> ParseQuery(string query, string host)
    {
        var result = new List<QueryPart>();
        foreach (var segment in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = segment.IndexOf('=');
            var name = DecodeQueryComponent(separator < 0 ? segment : segment[..separator]);
            if (!IsTrackingParameter(host, name))
                result.Add(new(name, separator < 0 ? "" : DecodeQueryComponent(segment[(separator + 1)..]), separator >= 0));
        }
        return result;
    }

    private static string DecodeQueryComponent(string value)
        => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static bool IsTrackingParameter(string host, string name)
    {
        if (name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase)
            || TrackingParameters.Contains(name))
        {
            return true;
        }

        if (HostMatches(host, "youtube.com")
            || HostMatches(host, "youtu.be"))
        {
            return name.Equals("si", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("feature", StringComparison.OrdinalIgnoreCase);
        }

        return HostMatches(host, "bilibili.com")
               && name.Equals("vd_source", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct QueryPart(string Name, string Value, bool HasEquals = true)
    {
        public string Encode() => Uri.EscapeDataString(Name) + (HasEquals ? "=" + Uri.EscapeDataString(Value) : "");
    }
}
