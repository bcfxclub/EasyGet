namespace EasyGet.Services;

/// <summary>A metadata failure whose diagnostics are safe to display to the user.</summary>
public sealed class VideoInfoFetchException : MediaMetadataException
{
    internal VideoInfoFetchException(string message, IEnumerable<string>? diagnosticLines = null)
        : base(
            SensitiveText.Redact(message),
            (diagnosticLines ?? [])
                .SelectMany(YtDlpMetadataParser.EnumerateProcessLines)
                .TakeLast(24)
                .Select(SensitiveText.Redact)
                .Select(line => line.Length > 1200 ? line[..1200] + "…" : line)
                .ToArray())
    {
    }
}
