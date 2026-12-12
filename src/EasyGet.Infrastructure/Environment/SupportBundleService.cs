using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace EasyGet.Services;

/// <summary>
/// Creates a bounded, redacted support archive without reading application
/// configuration, browser sessions, cookies, or credential stores.
/// </summary>
public sealed class SupportBundleService
{
    private const int MaxLogFiles = 12;
    private const int MaxLogBytesPerFile = 256 * 1024;
    private const int MaxCrashSummaryCharacters = 1200;

    private static readonly Regex UrlUserInfoRegex = new(
        @"(?i)(https?://)[^/\s:@]+:[^/\s@]+@",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UrlQueryRegex = new(
        @"(?i)(?<base>\bhttps?://[^\s\""'<>?#]+)\?[^\s\""'<>#]*(?:#[^\s\""'<>]*)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveLineRegex = new(
        @"(?im)(?<prefix>\b(?:cookie(?:content)?|set-cookie|authorization|proxy-authorization|auth(?:entication)?|password|passwd|secret|token|access[_-]?token|refresh[_-]?token|auth[_-]?token|api[_-]?(?:key|hash)|sessdata|bili_jct)\b\s*[:=]\s*).*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SensitiveArgumentRegex = new(
        @"(?i)(?<prefix>--cookies(?:-from-browser)?(?:=|\s+))(?:(?:\""[^\""\r\n]*\"")|(?:'[^'\r\n]*')|\S+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WindowsUserPathRegex = new(
        @"(?i)\b[A-Z]:[\\/]+Users[\\/]+[^\\/\r\n]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UnixUserPathRegex = new(
        @"(?i)(?:/home|/Users)/[^/\s]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _configDirectory;
    private readonly IReadOnlyList<string> _logSources;
    private readonly string _outputDirectory;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly string _userProfileDirectory;

    public SupportBundleService(
        string configDirectory,
        IEnumerable<string>? logSources = null,
        string? outputDirectory = null,
        Func<DateTimeOffset>? utcNow = null,
        string? userProfileDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
            throw new ArgumentException("A configuration directory is required.", nameof(configDirectory));

        _configDirectory = Path.GetFullPath(configDirectory);
        _logSources = (logSources ?? [])
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Select(Path.GetFullPath)
            .Distinct(GetPathComparer())
            .ToArray();
        _outputDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(outputDirectory)
                ? Path.Combine(_configDirectory, "support-bundles")
                : outputDirectory);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _userProfileDirectory = userProfileDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public async Task<string> CreateAsync(
        string? applicationVersion,
        IReadOnlyDictionary<string, string>? environmentVersions = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_outputDirectory);

        var createdAt = _utcNow();
        var finalPath = GetAvailableBundlePath(createdAt);
        var temporaryPath = finalPath + $".tmp-{Guid.NewGuid():N}";
        try
        {
            await using (var file = StorageFiles.CreateNew(temporaryPath))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var warnings = new List<string>();
                var index = new StringBuilder();
                var crashSummary = new StringBuilder();
                var count = 0;
                foreach (var candidate in DiscoverLogCandidates(warnings))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    LogReadResult read;
                    try
                    {
                        read = await ReadLogTailAsync(candidate.Path, cancellationToken);
                    }
                    catch (Exception ex) when (IsLogAccessError(ex))
                    {
                        warnings.Add($"{candidate.FileName}: skipped ({ex.GetType().Name})");
                        continue;
                    }

                    // Only retain one redacted log at a time, plus the bounded crash excerpts.
                    var content = RedactSensitiveText(read.Content, _userProfileDirectory);
                    var name = $"logs/{++count:D2}-{SanitizeEntryFileName(candidate.FileName)}";
                    WriteTextEntry(archive, name, content);
                    index.AppendLine($"{candidate.FileName} | modifiedUtc={candidate.LastWriteTimeUtc:O} | bytes={candidate.Length} | truncated={read.WasTruncated}");
                    if (candidate.IsCrashLog)
                        AppendCrashSummary(crashSummary, candidate.FileName, content);
                }
                foreach (var warning in warnings)
                    index.AppendLine($"warning | {warning}");
                if (index.Length == 0)
                    index.AppendLine("No readable log files were found.");
                if (crashSummary.Length == 0)
                    crashSummary.AppendLine("No recent crash logs were found.");
                WriteTextEntry(archive, "summary.txt",
                    BuildSummary(applicationVersion, environmentVersions, createdAt, count, warnings.Count));
                WriteTextEntry(archive, "logs/index.txt", index.ToString());
                WriteTextEntry(archive, "crash-summary.txt", crashSummary.ToString());
            }

            File.Move(temporaryPath, finalPath);
            return finalPath;
        }
        catch
        {
            StorageFiles.TryDeleteFile(temporaryPath);
            throw;
        }
    }

    public static string RedactSensitiveText(string? text, string? userProfileDirectory = null)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var redacted = RemoveUnsafeControlCharacters(text);
        redacted = UrlUserInfoRegex.Replace(redacted, "$1<redacted>@");
        redacted = UrlQueryRegex.Replace(redacted, "${base}?<redacted>");
        redacted = SensitiveArgumentRegex.Replace(redacted, "${prefix}<redacted>");
        redacted = SensitiveLineRegex.Replace(redacted, "${prefix}<redacted>");

        if (!string.IsNullOrWhiteSpace(userProfileDirectory))
        {
            var normalizedProfile = userProfileDirectory.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            if (normalizedProfile.Length > 0)
            {
                redacted = redacted.Replace(
                    normalizedProfile,
                    "%USERPROFILE%",
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        redacted = WindowsUserPathRegex.Replace(redacted, "%USERPROFILE%");
        redacted = UnixUserPathRegex.Replace(redacted, "~");
        return redacted;
    }

    private static bool IsLogAccessError(Exception error)
        => error is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException;

    private IEnumerable<LogCandidate> DiscoverLogCandidates(ICollection<string> warnings)
    {
        var seen = new HashSet<string>(GetPathComparer());
        var candidates = new List<LogCandidate>();
        var sources = _logSources.Prepend(Path.Combine(_configDirectory, "logs")).Distinct(GetPathComparer());
        foreach (var source in sources)
        {
            try
            {
                var files = Directory.Exists(source) ? Directory.EnumerateFiles(source)
                    : File.Exists(source) ? [source] : [];
                foreach (var path in files)
                {
                    if (!IsAllowedLogFile(path) || !seen.Add(path))
                        continue;
                    var file = new FileInfo(path);
                    try
                    {
                        candidates.Add(new LogCandidate(path, file.Name, file.LastWriteTimeUtc, file.Length,
                            file.Name.Contains("crash", StringComparison.OrdinalIgnoreCase)));
                    }
                    catch (Exception ex) when (IsLogAccessError(ex))
                    {
                        warnings.Add($"{file.Name}: unavailable ({ex.GetType().Name})");
                    }
                }
            }
            catch (Exception ex) when (IsLogAccessError(ex))
            {
                warnings.Add($"{GetSafeSourceName(source)}: unavailable ({ex.GetType().Name})");
            }
        }

        return candidates.OrderByDescending(candidate => candidate.LastWriteTimeUtc)
            .ThenBy(candidate => candidate.FileName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxLogFiles);
    }

    private string BuildSummary(
        string? applicationVersion,
        IReadOnlyDictionary<string, string>? environmentVersions,
        DateTimeOffset createdAt,
        int collectedLogCount,
        int warningCount)
    {
        var builder = new StringBuilder()
            .AppendLine("EasyGet support bundle")
            .Append("CreatedUtc: ").AppendLine(createdAt.ToUniversalTime().ToString("O"))
            .Append("ApplicationVersion: ").AppendLine(RedactSensitiveText(
                string.IsNullOrWhiteSpace(applicationVersion) ? "unknown" : applicationVersion,
                _userProfileDirectory))
            .Append("OS: ").AppendLine(RedactSensitiveText(
                RuntimeInformation.OSDescription,
                _userProfileDirectory))
            .Append("Framework: ").AppendLine(RedactSensitiveText(
                RuntimeInformation.FrameworkDescription,
                _userProfileDirectory))
            .Append("OSArchitecture: ").AppendLine(RuntimeInformation.OSArchitecture.ToString())
            .Append("ProcessArchitecture: ").AppendLine(RuntimeInformation.ProcessArchitecture.ToString())
            .Append("ConfigDirectory: ").AppendLine(RedactSensitiveText(
                _configDirectory,
                _userProfileDirectory))
            .Append("CollectedLogs: ").AppendLine(collectedLogCount.ToString())
            .Append("CollectionWarnings: ").AppendLine(warningCount.ToString())
            .AppendLine()
            .AppendLine("Privacy: configuration files, cookies, browser sessions, credentials, and databases are not collected.")
            .AppendLine("Log content is bounded and redacted before it is written to this archive.");

        if (environmentVersions is { Count: > 0 })
        {
            builder.AppendLine().AppendLine("Components:");
            foreach (var component in environmentVersions.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append("- ")
                    .Append(RedactSensitiveText(component.Key, _userProfileDirectory))
                    .Append(": ")
                    .AppendLine(RedactSensitiveText(component.Value, _userProfileDirectory));
            }
        }

        return builder.ToString();
    }

    private static void AppendCrashSummary(StringBuilder builder, string name, string content)
    {
        using var lines = new StringReader(content);
        var excerpt = new StringBuilder();
        for (var count = 0; count < 8 && lines.ReadLine() is { } line;)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (count++ > 0)
                excerpt.AppendLine();
            excerpt.Append(line.Trim());
            if (excerpt.Length > MaxCrashSummaryCharacters)
            {
                excerpt.Length = MaxCrashSummaryCharacters;
                excerpt.Append("...");
                break;
            }
        }
        builder.Append("## ").AppendLine(name).AppendLine(excerpt.ToString()).AppendLine();
    }

    private static async Task<LogReadResult> ReadLogTailAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = StorageFiles.OpenRead(path, FileShare.ReadWrite | FileShare.Delete);
        var wasTruncated = stream.Length > MaxLogBytesPerFile;
        if (wasTruncated)
            stream.Seek(-MaxLogBytesPerFile, SeekOrigin.End);

        var length = (int)Math.Min(stream.Length, MaxLogBytesPerFile);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        string content;
        try
        {
            var count = length == 0 ? 0 : await stream.ReadAtLeastAsync(buffer.AsMemory(0, length), length,
                throwOnEndOfStream: false, cancellationToken);
            content = Encoding.UTF8.GetString(buffer, 0, count);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        if (wasTruncated)
            content = $"[truncated to the most recent {MaxLogBytesPerFile} bytes]{Environment.NewLine}{content}";
        return new LogReadResult(content, wasTruncated);
    }

    private static void WriteTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private string GetAvailableBundlePath(DateTimeOffset createdAt)
    {
        var baseName = $"EasyGet-support-{createdAt:yyyyMMdd-HHmmss}";
        for (var suffix = 0; suffix < 1000; suffix++)
        {
            var fileName = suffix == 0 ? $"{baseName}.zip" : $"{baseName}-{suffix}.zip";
            var candidate = Path.Combine(_outputDirectory, fileName);
            if (!File.Exists(candidate) && !File.Exists(candidate + ".tmp"))
                return candidate;
        }

        throw new IOException("Unable to allocate a unique support bundle file name.");
    }

    private static bool IsAllowedLogFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".log", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeEntryFileName(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string([.. fileName.Select(character => invalid.Contains(character) ? '_' : character)]);
        return string.IsNullOrWhiteSpace(sanitized) ? "log.txt" : sanitized;
    }

    private static string GetSafeSourceName(string source)
    {
        var trimmed = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : "log source";
    }

    private static string RemoveUnsafeControlCharacters(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            builder.Append(character is '\r' or '\n' or '\t' || !char.IsControl(character)
                ? character
                : '\uFFFD');
        }
        return builder.ToString();
    }

    private static StringComparer GetPathComparer()
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record LogCandidate(
        string Path,
        string FileName,
        DateTime LastWriteTimeUtc,
        long Length,
        bool IsCrashLog);

    private sealed record LogReadResult(string Content, bool WasTruncated);
}
