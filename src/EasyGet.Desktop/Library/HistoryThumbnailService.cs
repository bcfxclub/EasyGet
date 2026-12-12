using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;

namespace EasyGet.Services;

/// <summary>
/// Produces durable local thumbnails for downloaded media so history cards do not
/// depend on remote poster URLs that may expire or reject hotlinking.
/// </summary>
public sealed class HistoryThumbnailService(ConfigService configService, EnvironmentService environmentService)
{
    private const int ThumbnailWidth = 640;
    private const int ThumbnailHeight = 360;
    private static readonly string CacheVersion = $"v2-{ThumbnailWidth}x{ThumbnailHeight}";
    private static readonly string ScaleAndCropFilter =
        $"scale={ThumbnailWidth}:{ThumbnailHeight}:force_original_aspect_ratio=increase," +
        $"crop={ThumbnailWidth}:{ThumbnailHeight}";
    private enum FrameStrategy { Representative, OneSecond, First }
    private static readonly FrameStrategy[] Strategies = Enum.GetValues<FrameStrategy>();
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromSeconds(12);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly EnumerationOptions MediaEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    private readonly SemaphoreSlim _generationGate = new(2, 2);
    // Only active extractions are shared. Every later lookup revalidates the disk cache.
    private readonly SharedRequests<string> _generating = new(PathComparer);

    public async Task<string> ResolveLocalThumbnailAsync(
        IEnumerable<string> availablePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(availablePaths);
        var seenPaths = new HashSet<string>(PathComparer);

        foreach (var availablePath in availablePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mediaCandidates = ResolveMediaCandidates(availablePath, seenPaths, cancellationToken);
            foreach (var mediaPath in mediaCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var thumbnailPath = await ResolveMediaThumbnailAsync(mediaPath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(thumbnailPath))
                    return thumbnailPath;
            }
        }

        return "";
    }

    private async Task<string> ResolveMediaThumbnailAsync(string mediaPath, CancellationToken token)
    {
        if (MediaFileClassifier.IsDirectImageExtension(Path.GetExtension(mediaPath)))
            return IsUsableImage(mediaPath) ? mediaPath : "";

        try
        {
            var cachePath = BuildCachePath(mediaPath);
            if (File.Exists(cachePath) && IsUsableImage(cachePath))
                return cachePath;
            return await _generating.RunAsync(cachePath, async ct =>
            {
                await _generationGate.WaitAsync(ct);
                try
                {
                    if (File.Exists(cachePath) && IsUsableImage(cachePath))
                        return cachePath;
                    var ffmpeg = ResolveFfmpegPath();
                    if (string.IsNullOrEmpty(ffmpeg))
                        return "";
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                    return await GenerateThumbnailAsync(ffmpeg, mediaPath, cachePath, ct) ? cachePath : "";
                }
                finally
                {
                    _generationGate.Release();
                }
            }, token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception or ArgumentException or NotSupportedException)
        {
            Debug.WriteLine($"[HistoryThumbnail] Extraction failed: {ex.Message}");
            return "";
        }
    }

    internal static IReadOnlyList<string> ResolveMediaCandidates(
        string availablePath, ISet<string> seenPaths, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(availablePath))
            return [];

        var videos = new List<string>();
        List<string>? images = null;
        try
        {
            var path = availablePath.Trim();
            if (File.Exists(path))
                AddCandidate(path);
            else if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", MediaEnumerationOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddCandidate(file);
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            // Keep candidates found before a directory entry disappeared or became inaccessible.
        }

        videos.Sort(PathComparer);
        if (images is not null)
        {
            images.Sort(PathComparer);
            videos.AddRange(images);
        }
        return videos;

        void AddCandidate(string file)
        {
            var extension = Path.GetExtension(file);
            var image = MediaFileClassifier.IsDirectImageExtension(extension);
            if (!image && !MediaFileClassifier.IsFfmpegThumbnailExtension(extension))
                return;
            var candidate = Path.GetFullPath(file);
            if (seenPaths.Add(candidate))
                (image ? images ??= [] : videos).Add(candidate);
        }
    }

    private string BuildCachePath(string mediaPath)
    {
        var file = new FileInfo(mediaPath);
        var identity = $"{CacheVersion}|{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        var fileName = $"{Convert.ToHexString(digest).ToLowerInvariant()}.jpg";
        return Path.Combine(configService.ConfigDirectory, "cache", "history-thumbnails", fileName);
    }

    private string? ResolveFfmpegPath()
    {
        var configured = environmentService.Status.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(configured) && (File.Exists(configured) || Path.GetFileName(configured) == configured))
            return configured;

        foreach (var root in new[] { configService.ToolsDirectory, AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "tools") })
        {
            var candidate = Path.Combine(root, "ffmpeg.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return EnvironmentService.FindExecutableOnPath("ffmpeg");
    }

    private static async Task<bool> GenerateThumbnailAsync(
        string ffmpegPath, string mediaPath, string cachePath, CancellationToken cancellationToken)
    {
        // Prefer a representative frame. Short or damaged clips may only decode at a fixed offset or the start.
        foreach (var strategy in Strategies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var temporaryPath = $"{cachePath}.{Guid.NewGuid():N}.tmp.jpg";
            var filter = strategy == FrameStrategy.Representative ? $"thumbnail=48,{ScaleAndCropFilter}" : ScaleAndCropFilter;
            string[] seek = strategy == FrameStrategy.OneSecond ? ["-ss", "1"] : [];
            string[] arguments =
            [
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. seek,
                "-i", mediaPath, "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", filter, "-frames:v", "1", "-q:v", "3", temporaryPath
            ];
            try
            {
                var result = await MediaProcessRunner.RunProcessAsync(ffmpegPath, arguments, ExtractionTimeout, cancellationToken);
                if (result.ExitCode != 0 || !IsUsableImage(temporaryPath))
                {
                    Debug.WriteLine($"[HistoryThumbnail] ffmpeg: {result.StandardError.Trim()}");
                    continue;
                }

                File.Move(temporaryPath, cachePath, overwrite: true);
                return true;
            }
            catch (TimeoutException)
            {
                // The shared process runner already stopped the process and drained its pipes.
            }
            finally
            {
                StorageFiles.TryDeleteFile(temporaryPath);
            }
        }

        return false;
    }

    private static bool IsUsableImage(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0)
                return false;

            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            return decoder.Frames.Count > 0
                   && decoder.Frames[0].PixelWidth > 0
                   && decoder.Frames[0].PixelHeight > 0;
        }
        catch
        {
            // Invalid or partially written images should fall through to another candidate.
            return false;
        }
    }
}
