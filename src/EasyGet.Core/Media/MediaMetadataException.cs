namespace EasyGet.Services;

/// <summary>A media provider failure with sanitized diagnostics safe for the queue and the UI.</summary>
public abstract class MediaMetadataException(string message, IEnumerable<string> diagnosticLines) : Exception(message)
{
    public IReadOnlyList<string> DiagnosticLines { get; } = diagnosticLines.ToArray();
}
