using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Canonicalizes configured destinations without creating or probing directories.</summary>
internal static class DownloadDirectories
{
    private static readonly StringComparer Comparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static void Normalize(AppConfig config, string defaultDownloadPath)
    {
        config.DefaultDownloadPath = string.IsNullOrWhiteSpace(config.DefaultDownloadPath)
            ? defaultDownloadPath
            : config.DefaultDownloadPath.Trim();

        config.CollectionDirectories = (config.CollectionDirectories ?? [])
            .Select(NormalizeOptional)
            .Where(path => path.Length > 0)
            .Distinct(Comparer)
            .Take(100)
            .ToList();
        config.SelectedCollectionDirectory = NormalizeOptional(
            config.SelectedCollectionDirectory);
        if (config.SelectedCollectionDirectory.Length > 0
            && !config.CollectionDirectories.Contains(config.SelectedCollectionDirectory, Comparer))
        {
            config.CollectionDirectories.Add(config.SelectedCollectionDirectory);
        }
    }

    public static bool AreEqual(string? left, string? right)
        => Comparer.Equals(NormalizeOptional(left), NormalizeOptional(right));

    public static string NormalizeOptional(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException
                                   or NotSupportedException
                                   or PathTooLongException)
        {
            return "";
        }
    }
}
