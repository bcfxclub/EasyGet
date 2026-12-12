namespace EasyGet.Services;

/// <summary>A media provider failure with sanitized diagnostics safe for the queue and the UI.</summary>
public abstract class MediaMetadataException : Exception
{
    protected MediaMetadataException(string message, IEnumerable<string> diagnosticLines) : base(message)
        => DiagnosticLines = diagnosticLines.ToArray();

    public IReadOnlyList<string> DiagnosticLines { get; }
}
