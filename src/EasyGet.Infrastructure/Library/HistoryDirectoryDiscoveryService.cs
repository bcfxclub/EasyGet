namespace EasyGet.Services;

/// <summary>Discover local folders on a worker. Presentation of the resulting paths requires no I/O.</summary>
public sealed class HistoryDirectoryDiscoveryService
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public Task<IReadOnlyList<string>> DiscoverAsync(string? rootDirectory,
        IReadOnlyCollection<string> knownDirectories, CancellationToken cancellationToken = default)
    {
        var known = knownDirectories.ToArray();
        return Task.Run(() => Discover(rootDirectory ?? "", known, cancellationToken), cancellationToken);
    }

    internal static IReadOnlyList<string> Discover(string rootDirectory,
        IEnumerable<string> knownDirectories, CancellationToken cancellationToken = default)
    {
        var results = new HashSet<string>(DownloadDirectories.Comparer);
        var root = DownloadDirectories.NormalizeOptional(rootDirectory);
        if (Directory.Exists(root))
        {
            try
            {
                foreach (var path in Directory.EnumerateDirectories(root, "*", Options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsLikelyDownloadTarget(path))
                        Add(path);
                }
            }
            catch (Exception ex) when (IsInaccessible(ex))
            {
                // A missing directory must not hide known history targets.
            }
        }

        foreach (var directory in knownDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = DownloadDirectories.NormalizeOptional(directory);
            if (!results.Contains(path) && Directory.Exists(path))
                Add(path);
        }

        return results.OrderBy(path => DescribeDirectory(path, root), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(path => path, DownloadDirectories.Comparer).ToArray();

        void Add(string path)
        {
            var name = Path.GetFileName(path);
            if (PlatformDirectoryPolicy.TryCanonicalizeDirectoryName(name, out var canonical)
                && !name.Equals(canonical, StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(path) is { } parent)
            {
                var target = Path.Combine(parent, canonical);
                if (Directory.Exists(target))
                    path = target;
            }
            if (!DownloadDirectories.Comparer.Equals(root, path))
                results.Add(path);
        }
    }

    private static bool IsInaccessible(Exception ex) => ex is ArgumentException or IOException
        or NotSupportedException or UnauthorizedAccessException;

    private static bool IsLikelyDownloadTarget(string directory)
    {
        try
        {
            return !Directory.EnumerateDirectories(directory, "*", Options).Any()
                || Directory.EnumerateFiles(directory, "*", Options).Any(file =>
                {
                    var extension = Path.GetExtension(file);
                    return MediaFileClassifier.IsPreviewExtension(extension)
                        || MediaFileClassifier.IsFfmpegThumbnailExtension(extension);
                });
        }
        catch (Exception ex) when (IsInaccessible(ex)) { return false; }
    }

    internal static string DescribeDirectory(string directory, string? root)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return "本地文件夹";
        if (string.IsNullOrWhiteSpace(root))
            return directory;
        var relative = Path.GetRelativePath(root, directory);
        if (relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(relative))
            return directory;
        return relative == "." && Path.GetFileName(directory) is { Length: > 0 } leaf ? leaf : relative;
    }
}
