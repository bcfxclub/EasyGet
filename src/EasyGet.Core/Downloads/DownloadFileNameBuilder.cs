using System.Text;

namespace EasyGet.Services;

internal static class DownloadFileNameBuilder
{
    private const int MaxResolvedTitleLength = 150;
    private static readonly Encoding DefaultStrictEncoding = CreateStrictEncoding(Encoding.Default);

    private static readonly char[] TrailingTrimChars =
    [
        ' ', '.', '。', '，', ',', '!', '！', '?', '？', ';', '；', ':', '：'
    ];

    internal static string BuildOutputTemplate(string outputDirectory, string? resolvedTitle)
    {
        var fileName = string.IsNullOrWhiteSpace(resolvedTitle)
            ? "%(title).150s.%(ext)s"
            : $"{EscapeYtDlpTemplate(TruncateResolvedTitle(SanitizeResolvedTitle(resolvedTitle)))}.%(ext)s";

        return Path.Combine(EscapeYtDlpTemplate(outputDirectory), fileName);
    }

    internal static string SanitizeResolvedTitle(string? resolvedTitle) => SanitizeResolvedTitle(resolvedTitle, DefaultStrictEncoding);

    internal static string SanitizeResolvedTitle(string? resolvedTitle, Encoding externalToolEncoding)
    {
        if (string.IsNullOrWhiteSpace(resolvedTitle))
            return "video";

        const string forbidden = "<>:\"/\\|?*";
        const string safe = "＜＞：'／＼｜？＊";
        Span<char> buffer = resolvedTitle.Length <= 512
            ? stackalloc char[resolvedTitle.Length] : new char[resolvedTitle.Length];
        var count = 0;
        var utf8 = externalToolEncoding.CodePage == Encoding.UTF8.CodePage;
        foreach (var rune in resolvedTitle.EnumerateRunes())
        {
            if (rune.Value == '\r')
                continue;
            var start = count;
            var index = rune.IsAscii ? forbidden.IndexOf((char)rune.Value) : -1;
            if (index >= 0 || Rune.IsControl(rune))
                buffer[count++] = index >= 0 ? safe[index] : ' ';
            else
                count += rune.EncodeToUtf16(buffer[count..]);

            if (utf8)
                continue;
            // Legacy tool encodings may not represent an entire Unicode scalar.
            try { externalToolEncoding.GetByteCount(buffer[start..count]); }
            catch (EncoderFallbackException) { count = start; }
        }

        var title = ((ReadOnlySpan<char>)buffer[..count]).Trim().TrimEnd(TrailingTrimChars);
        if (title.IsEmpty)
            return "video";
        return title.SequenceEqual(resolvedTitle) ? resolvedTitle : title.ToString();
    }

    private static Encoding CreateStrictEncoding(Encoding encoding)
        => Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static string TruncateResolvedTitle(string title, int suffixLength = 0)
    {
        var limit = MaxResolvedTitleLength - suffixLength;
        if (title.Length <= limit)
            return title;
        if (char.IsHighSurrogate(title[limit - 1]))
            limit--;
        var result = title[..limit].TrimEnd(TrailingTrimChars);
        return string.IsNullOrWhiteSpace(result) ? "video" : result;
    }

    private static string EscapeYtDlpTemplate(string value)
        => value.Replace("%", "%%", StringComparison.Ordinal);
}
