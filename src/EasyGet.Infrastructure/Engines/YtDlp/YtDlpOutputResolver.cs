using System.IO;
using EasyGet.Models;

namespace EasyGet.Services;

/// <summary>Checks that the completed file belongs to the task and its output directory.</summary>
internal static class YtDlpOutputResolver
{
    internal static string? ResolveOutputFile(string? capturedPath, DownloadTask task, bool finalPathReported)
    {
        if (string.IsNullOrWhiteSpace(task.OutputDirectory))
            return null;

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(task.OutputDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var expectedTitle = task.OutputFileNameOverride ?? task.Title;
        var stem = string.IsNullOrWhiteSpace(expectedTitle)
            ? null
            : Path.GetFileNameWithoutExtension(DownloadFileNameBuilder.BuildOutputTemplate("", expectedTitle))
                .Replace("%%", "%", StringComparison.Ordinal);

        // The after_move path identifies the real file after merging or extracting
        // audio. Never attribute a different task's recent file to this download.
        if (!string.IsNullOrWhiteSpace(capturedPath))
        {
            var path = Path.GetFullPath(capturedPath);
            var extension = Path.GetExtension(path);
            var allowed = task.Format switch
            {
                "mp3" => extension.Equals(".mp3", comparison),
                "m4a" => extension.Equals(".m4a", comparison),
                _ => MediaFileClassifier.IsFfmpegThumbnailExtension(extension)
                    && !extension.Equals(".webp", comparison)
                    && !extension.Equals(".m3u8", comparison)
            };
            if (allowed
                && string.Equals(Path.GetDirectoryName(path), directory, comparison)
                && (stem is null || Path.GetFileNameWithoutExtension(path).Equals(stem, comparison))
                && File.Exists(path))
            {
                return path;
            }
        }

        // For older wrappers without an after_move marker, consider only the
        // explicitly reserved output. A directory timestamp is not evidence.
        if (finalPathReported || stem is null || string.IsNullOrWhiteSpace(task.OutputFileNameOverride))
            return null;

        string[] extensions = task.Format switch
        {
            "mp3" => [".mp3"],
            "m4a" => [".m4a"],
            "webm" => [".webm"],
            "mkv" => [".mkv", ".mp4", ".webm"],
            _ => [".mp4", ".mkv", ".webm"]
        };
        foreach (var extension in extensions)
        {
            var path = Path.Combine(directory, stem + extension);
            if (File.Exists(path))
                return path;
        }

        return null;
    }
}
