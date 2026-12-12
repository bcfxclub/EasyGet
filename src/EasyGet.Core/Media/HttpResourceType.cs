namespace EasyGet.Services;

/// <summary>File classification is independent of the HTTP client and transport.</summary>
internal static class HttpResourceType
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "ppt", "pptx", "doc", "docx", "xls", "xlsx", "csv", "txt", "md", "epub",
        "jpg", "jpeg", "png", "gif", "webp", "bmp", "tif", "tiff", "svg",
        "zip", "rar", "7z", "tar", "gz", "bz2",
        "mp3", "m4a", "wav", "flac", "aac", "ogg", "opus"
    };

    private static readonly Dictionary<string, string> MimeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = "pdf",
        ["application/zip"] = "zip",
        ["application/x-rar-compressed"] = "rar",
        ["application/vnd.ms-powerpoint"] = "ppt",
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = "pptx",
        ["application/msword"] = "doc",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = "docx",
        ["application/vnd.ms-excel"] = "xls",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = "xlsx",
        ["image/jpeg"] = "jpg",
        ["image/png"] = "png",
        ["image/gif"] = "gif",
        ["image/webp"] = "webp",
        ["audio/mpeg"] = "mp3",
        ["audio/mp4"] = "m4a",
        ["audio/wav"] = "wav",
        ["audio/ogg"] = "ogg"
    };

    public static bool IsResourceUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsResource(uri);

    internal static bool IsResource(Uri? uri) => uri?.Scheme is "http" or "https"
        && SupportedExtensions.Contains(Path.GetExtension(uri.AbsolutePath).TrimStart('.'));

    public static string ResolveExtension(string? url, string? extensionHint = null, string? mimeType = null)
        => GetExtension(Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null, extensionHint, mimeType);

    internal static string GetExtension(Uri? uri, string? hint, string? mime)
    {
        var normalized = NormalizeExtension(hint);
        if (SupportedExtensions.Contains(normalized))
            return normalized;
        if (IsResource(uri))
            return NormalizeExtension(Path.GetExtension(uri!.AbsolutePath));
        return MimeExtensions.GetValueOrDefault(mime?.Split(';', 2)[0].Trim() ?? "", "bin");
    }

    internal static string NormalizeExtension(string? extension)
        => (extension ?? "").Trim().TrimStart('.').ToLowerInvariant();
}
