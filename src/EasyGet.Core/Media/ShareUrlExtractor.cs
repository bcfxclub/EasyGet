using System.Text.RegularExpressions;

namespace EasyGet.Services;

internal static partial class ShareUrlExtractor
{
    public static string? Extract(string input) => EnumerateValidUrls(input).FirstOrDefault();

    // Keep the original URL (including signed query strings) instead of serializing Uri.
    public static IEnumerable<string> EnumerateValidUrls(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            yield break;
        var offset = 0;
        while (Next(input, ref offset) is { } url)
            yield return url;
    }

    // ValueMatch is stack-only. The common one-link case needs neither a Match nor a result array.
    internal static string? Next(string input, ref int offset)
    {
        if (offset >= input.Length)
            return null;
        foreach (var match in UrlRegex().EnumerateMatches(input, offset))
        {
            offset = match.Index + match.Length;
            var url = input.Substring(match.Index, match.Length).TrimEnd(TrailingPunctuation);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme is "https" or "http" || TelegramLinkParser.ParseMessage(uri, out _) != null))
                return url;
        }
        offset = input.Length;
        return null;
    }

    private static readonly char[] TrailingPunctuation = ",.;:)]}>!?\"'，。、；：）】》！？”’".ToCharArray();

    [GeneratedRegex(
        @"(?:https?://|tg://(?:resolve|privatepost|private)(?=[/?#]))(?:(?![,;](?:https?|tg)://)[^\s\u4e00-\u9fff，。；、｜|<>“”])+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();
}
