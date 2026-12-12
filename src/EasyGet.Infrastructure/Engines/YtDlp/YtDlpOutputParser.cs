using System.Globalization;
using System.Text.RegularExpressions;

namespace EasyGet.Services;

internal readonly record struct DownloadOutputLineHandling(
    DownloadProgress? Progress,
    string? OutputPath,
    bool ShouldLog,
    bool IsFinalPath = false);

/// <summary>Defines and reads yt-dlp progress and output-path records, including legacy console lines.</summary>
internal static partial class YtDlpOutputParser
{
    private const string ProgressPrefix = "easyget-progress:";
    private const string FinalPathPrefix = "easyget-file:";
    internal const string ProgressTemplate = $"download:{ProgressPrefix}%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)d|%(progress.speed)s|%(progress.eta)s|%(progress.status)s";
    internal const string FinalPathTemplate = $"after_move:{FinalPathPrefix}%(filepath)s";

    internal static DownloadOutputLineHandling ClassifyDownloadOutputLine(string line)
    {
        if (line.StartsWith(FinalPathPrefix, StringComparison.Ordinal))
            return new DownloadOutputLineHandling(null, line[FinalPathPrefix.Length..], false, IsFinalPath: true);

        if (IsDownloadProgressTemplateLine(line))
            return new DownloadOutputLineHandling(ParseProgressLine(line), null, false);

        return new DownloadOutputLineHandling(
            ParseProgressLine(line),
            ParseOutputPath(line),
            true);
    }

    private static bool IsDownloadProgressTemplateLine(string line)
        => line.StartsWith(ProgressPrefix, StringComparison.Ordinal)
           || line.StartsWith("download:", StringComparison.OrdinalIgnoreCase);

    private static DownloadProgress? ParseProgressLine(string line)
    {
        if (line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
            return ParseNumericProgress(line);

        var match = UniversalProgressRegex().Match(line);
        if (match.Success)
        {
            var dp = new DownloadProgress { RawLine = line };
            if (double.TryParse(
                    match.Groups[1].Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var percent))
            {
                dp.Percent = percent;
            }

            dp.Speed = ParseSpeed(match.Groups[2].Value);
            dp.Eta = ParseEta(match.Groups[3].Value);
            return dp;
        }

        if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Merging formats", StringComparison.OrdinalIgnoreCase))
        {
            return new DownloadProgress { Percent = 99, RawLine = line };
        }

        return null;
    }

    private static DownloadProgress? ParseNumericProgress(string line)
    {
        var fields = line.AsSpan(ProgressPrefix.Length);
        Span<Range> ranges = stackalloc Range[6];
        if (fields.Split(ranges, '|') != ranges.Length)
            return null;

        var status = fields[ranges[5]];
        var finished = status.SequenceEqual("finished");
        if (!finished && !status.SequenceEqual("downloading"))
            return null;

        var downloaded = ParseByteCount(fields[ranges[0]]);
        var total = ParseByteCount(fields[ranges[1]]);
        if (total == 0)
            total = finished ? downloaded : ParseByteCount(fields[ranges[2]]);

        return new DownloadProgress
        {
            RawLine = line,
            Downloaded = downloaded,
            Total = total,
            Percent = finished ? 100 : total == 0 ? 0 : Math.Min(100, 100d * downloaded / total),
            Speed = ParseMetric(fields[ranges[3]]),
            Eta = ParseMetric(fields[ranges[4]])
        };

        static long ParseByteCount(ReadOnlySpan<char> value)
            => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                ? bytes : 0;

        static double ParseMetric(ReadOnlySpan<char> value)
            => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var metric)
               && double.IsFinite(metric) && metric > 0 ? metric : 0;
    }

    private static double ParseSpeed(string speedStr)
    {
        var speed = speedStr.AsSpan().Trim();
        if (speed.Equals("Unknown B/s", StringComparison.OrdinalIgnoreCase)
            || !speed.EndsWith("/s", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        speed = speed[..^2];
        var unitStart = 0;
        while (unitStart < speed.Length
            && (char.IsDigit(speed[unitStart]) || speed[unitStart] == '.'))
        {
            unitStart++;
        }

        if (unitStart == 0 || unitStart >= speed.Length)
            return 0;

        var valueSpan = speed[..unitStart];
        if (!double.TryParse(
                valueSpan,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value))
        {
            return 0;
        }

        var unit = speed[unitStart..];
        if (unit.Equals("KiB", StringComparison.OrdinalIgnoreCase))
            return value * 1024;

        if (unit.Equals("MiB", StringComparison.OrdinalIgnoreCase))
            return value * 1024 * 1024;

        if (unit.Equals("GiB", StringComparison.OrdinalIgnoreCase))
            return value * 1024 * 1024 * 1024;

        return value;
    }

    private static double ParseEta(string etaStr)
    {
        if (etaStr == "Unknown" || string.IsNullOrWhiteSpace(etaStr))
            return 0;

        var eta = etaStr.AsSpan().Trim();
        Span<int> parts = stackalloc int[3];
        var partCount = 0;

        while (true)
        {
            if (partCount == parts.Length)
                return 0;

            var separator = eta.IndexOf(':');
            var part = separator >= 0 ? eta[..separator] : eta;
            if (!TryParseEtaPart(part, out parts[partCount]))
                return 0;

            partCount++;

            if (separator < 0)
                break;

            eta = eta[(separator + 1)..];
        }

        return partCount switch
        {
            3 => parts[0] * 3600 + parts[1] * 60 + parts[2],
            2 => parts[0] * 60 + parts[1],
            1 => parts[0],
            _ => 0
        };
    }

    private static bool TryParseEtaPart(ReadOnlySpan<char> value, out int result)
        => int.TryParse(
            value,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out result);

    private static string? ParseOutputPath(string line)
    {
        if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase))
        {
            var mergerMatch = MergerOutputRegex().Match(line);
            if (mergerMatch.Success)
                return mergerMatch.Groups[1].Value;
        }

        if (line.Contains("[download]", StringComparison.OrdinalIgnoreCase)
            && line.Contains("Destination:", StringComparison.OrdinalIgnoreCase))
        {
            var idx = line.IndexOf("Destination:", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var path = line[(idx + "Destination:".Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(path) && !TempFilePattern().IsMatch(path))
                    return path;
            }
        }

        if (line.Contains("[download]", StringComparison.OrdinalIgnoreCase)
            && line.Contains("has already been downloaded", StringComparison.OrdinalIgnoreCase))
        {
            var start = line.IndexOf(']') + 1;
            var end = line.IndexOf(" has already been downloaded", StringComparison.OrdinalIgnoreCase);
            if (start > 0 && end > start)
                return line[start..end].Trim();
        }

        return null;
    }

    [GeneratedRegex(@"([\d.]+)%.*?((?:[\d.]+[KMGT]?i?B|Unknown B)/s).*?ETA\s+(\S+)")]
    private static partial Regex UniversalProgressRegex();

    [GeneratedRegex(@"\.f\d+\.[a-zA-Z0-9]+$")]
    private static partial Regex TempFilePattern();

    [GeneratedRegex(@"\[Merger\].*?""(.+?)""")]
    private static partial Regex MergerOutputRegex();
}
