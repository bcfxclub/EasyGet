using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace EasyGet.Services;

internal sealed class DownloadOutputPathReservation : IOutputReservation
{
    private static readonly object ReservationLock = new();
    private static readonly HashSet<string> ReservedPaths = new(
        OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

    private string? _reservedPath;
    private readonly Mutex? _marker;

    private DownloadOutputPathReservation(string path, Mutex? marker)
    {
        Path = path;
        _reservedPath = path;
        _marker = marker;
    }

    public string Path { get; }

    internal static DownloadOutputPathReservation Reserve(
        string outputDirectory,
        string requestedFileName,
        bool ytDlpTemplate = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedFileName);

        var fullOutputDirectory = System.IO.Path.GetFullPath(outputDirectory);
        var extension = System.IO.Path.GetExtension(requestedFileName);
        var fileNameWithoutExtension = System.IO.Path.GetFileNameWithoutExtension(
            requestedFileName);
        if (string.IsNullOrWhiteSpace(fileNameWithoutExtension))
            fileNameWithoutExtension = "video";

        lock (ReservationLock)
        {
            for (var suffix = 1; ; suffix++)
            {
                var ending = suffix == 1 ? "" : $" ({suffix})";
                var stem = ytDlpTemplate
                    ? DownloadFileNameBuilder.TruncateResolvedTitle(fileNameWithoutExtension, ending.Length)
                    : fileNameWithoutExtension;
                var candidateFileName = $"{stem}{ending}{extension}";
                var candidatePath = System.IO.Path.Combine(
                    fullOutputDirectory,
                    candidateFileName);
                if (File.Exists(candidatePath)
                    || Directory.Exists(candidatePath)
                    || ReservedPaths.Contains(candidatePath))
                {
                    continue;
                }

                var fullStem = System.IO.Path.Combine(fullOutputDirectory, stem + ending);
                // The desktop and independent agent processes share one Windows session.
                // Use the lifetime of a named handle, without thread-affine mutex ownership.
                Mutex? marker = null;
                if (OperatingSystem.IsWindows())
                {
                    var key = Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(fullStem.ToUpperInvariant())));
                    marker = new Mutex(false, $@"Local\EasyGet.Output.{key}", out var created);
                    if (!created || File.Exists(candidatePath) || Directory.Exists(candidatePath))
                    {
                        marker.Dispose();
                        continue;
                    }
                }

                // yt-dlp may keep the source container, or use a different container
                // for the intermediate file before conversion to an audio format.
                if (ytDlpTemplate && MediaFileClassifier.DownloadExtensions.Any(ext => File.Exists(fullStem + ext)))
                {
                    marker?.Dispose();
                    continue;
                }

                ReservedPaths.Add(candidatePath);
                return new DownloadOutputPathReservation(candidatePath, marker);
            }
        }
    }

    public void Dispose()
    {
        var path = Interlocked.Exchange(ref _reservedPath, null);
        if (path is null)
            return;

        lock (ReservationLock)
        {
            _marker?.Dispose();
            ReservedPaths.Remove(path);
        }
    }
}
