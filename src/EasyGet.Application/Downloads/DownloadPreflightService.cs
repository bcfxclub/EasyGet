namespace EasyGet.Services;

public enum DownloadPreflightSeverity
{
    Information,
    Warning,
    Blocking
}

public sealed record DownloadPreflightIssue(
    string Code,
    DownloadPreflightSeverity Severity,
    string Message);

public sealed record DownloadPreflightResult(
    string OutputDirectory,
    long? AvailableBytes,
    long ExpectedBytes,
    IReadOnlyList<DownloadPreflightIssue> Issues)
{
    public bool CanProceed => Issues.All(issue => issue.Severity != DownloadPreflightSeverity.Blocking);

    public string BlockingMessage => string.Join(
        Environment.NewLine,
        Issues.Where(issue => issue.Severity == DownloadPreflightSeverity.Blocking)
            .Select(issue => issue.Message));
}

public sealed class DownloadPreflightService
{
    internal const long LowSpaceWarningBytes = 1024L * 1024 * 1024;
    internal const long MinimumReserveBytes = 512L * 1024 * 1024;

    private readonly Func<string, bool> _directoryExists;
    private readonly Action<string> _createDirectory;
    private readonly Func<string, bool> _canWriteDirectory;
    private readonly Func<string, long?> _getAvailableBytes;

    public DownloadPreflightService()
        : this(
            Directory.Exists,
            path => Directory.CreateDirectory(path),
            CanWriteDirectory,
            GetAvailableBytes)
    {
    }

    internal DownloadPreflightService(
        Func<string, bool> directoryExists,
        Action<string> createDirectory,
        Func<string, bool> canWriteDirectory,
        Func<string, long?> getAvailableBytes)
    {
        _directoryExists = directoryExists;
        _createDirectory = createDirectory;
        _canWriteDirectory = canWriteDirectory;
        _getAvailableBytes = getAvailableBytes;
    }

    public DownloadPreflightResult Check(string? outputDirectory, long expectedBytes = 0)
    {
        var expected = Math.Max(0, expectedBytes);
        var directory = outputDirectory?.Trim() ?? "";
        if (directory.Length == 0)
            return Block("output-directory-missing", "请选择下载目录。");

        try
        {
            directory = Path.GetFullPath(directory);
            if (!_directoryExists(directory))
                _createDirectory(directory);
            if (!_canWriteDirectory(directory))
                return Block("output-directory-readonly", "下载目录不可写，请更换目录或检查权限。");
        }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            return Block("output-directory-invalid", $"下载目录不可用：{ex.Message}");
        }
        return CheckSpace(directory, expected);

        DownloadPreflightResult Block(string code, string message) =>
            new(directory, null, expected, [new(code, DownloadPreflightSeverity.Blocking, message)]);
    }

    // A batch validates directory writability once, then rechecks capacity for each known file size.
    internal DownloadPreflightResult CheckSpace(string directory, long expected)
    {
        long? free = null;
        var issues = new List<DownloadPreflightIssue>();
        try { free = _getAvailableBytes(directory); }
        catch (Exception ex) when (IsPathFailure(ex))
        {
            issues.Add(new("free-space-unknown", DownloadPreflightSeverity.Warning,
                $"无法读取目标磁盘剩余空间：{ex.Message}"));
        }

        if (free is >= 0)
        {
            var reserve = Math.Max(MinimumReserveBytes, expected / 10);
            var required = expected > long.MaxValue - reserve ? long.MaxValue : expected + reserve;
            var available = ByteSizeFormatter.FormatClampZero(free.Value);
            if (expected > 0 && free < required)
                issues.Add(new("insufficient-space", DownloadPreflightSeverity.Blocking,
                    $"目标磁盘空间不足，预计至少需要 {ByteSizeFormatter.FormatClampZero(required)}，当前可用 {available}。"));
            else if (free < LowSpaceWarningBytes)
                issues.Add(new("low-space", DownloadPreflightSeverity.Warning, $"目标磁盘剩余空间较少：{available}。"));
        }
        return new(directory, free, expected, issues);
    }

    private static bool IsPathFailure(Exception ex)
        => ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException;

    private static bool CanWriteDirectory(string directory)
    {
        try
        {
            var path = Path.Combine(directory, $".easyget-write-{Guid.NewGuid():N}.tmp");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1, FileOptions.DeleteOnClose);
            stream.WriteByte(0);
            return true;
        }
        catch (Exception ex) when (IsPathFailure(ex)) { return false; }
    }

    private static long? GetAvailableBytes(string directory)
        => Path.GetPathRoot(directory) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null;
}
