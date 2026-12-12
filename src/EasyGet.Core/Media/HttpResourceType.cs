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
    {
        if (!TryCreateHttpUri(url, out var uri))
            return false;

        var extension = Path.GetExtension(uri.AbsolutePath).TrimStart('.');
        return SupportedExtensions.Contains(extension);
    }

    public static string ResolveExtension(
        string? url,
        string? extensionHint = null,
        string? mimeType = null)
    {
        var normalizedHint = NormalizeExtension(extensionHint);
        if (normalizedHint.Length > 0 && SupportedExtensions.Contains(normalizedHint))
            return normalizedHint;

        if (TryCreateHttpUri(url, out var uri))
        {
            var fromUrl = NormalizeExtension(Path.GetExtension(uri.AbsolutePath));
            if (fromUrl.Length > 0 && SupportedExtensions.Contains(fromUrl))
                return fromUrl;
        }

        var normalizedMimeType = mimeType?.Split(';', 2)[0].Trim() ?? "";
        return MimeExtensions.GetValueOrDefault(normalizedMimeType, "bin");
    }

    internal static string NormalizeExtension(string? extension)
        => (extension ?? "").Trim().TrimStart('.').ToLowerInvariant();

    private static bool TryCreateHttpUri(string? url, out Uri uri)
        => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out uri!)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
