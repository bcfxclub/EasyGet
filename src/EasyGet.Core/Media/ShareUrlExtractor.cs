using System.Text.RegularExpressions;

namespace EasyGet.Services;

internal static partial class ShareUrlExtractor
{
    public static string? Extract(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var urlMatch = UrlRegex().Match(input);
        return urlMatch.Success ? TrimTrailingSharePunctuation(urlMatch.Value) : null;
    }

    // Keep the original URL (including signed query strings) instead of serializing Uri.
    public static IEnumerable<string> EnumerateValidUrls(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            yield break;

        foreach (Match match in UrlRegex().Matches(input))
        {
            var url = TrimTrailingSharePunctuation(match.Value);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (uri.Scheme is "https" or "http" || TelegramLinkParser.Parse(url) is not null))
            {
                yield return url;
            }
        }
    }

    private static string TrimTrailingSharePunctuation(string url)
    {
        return url.TrimEnd(
            ',',
            '.',
            ';',
            ':',
            ')',
            ']',
            '}',
            '>',
            '!',
            '?',
            '"',
            '\'',
            '，',
            '。',
            '、',
            '；',
            '：',
            '）',
            '】',
            '》',
            '！',
            '？',
            '”',
            '’');
    }

    [GeneratedRegex(
        @"(?:https?://|tg://(?:resolve|privatepost|private)(?=[/?#]))(?:(?![,;](?:https?|tg)://)[^\s\u4e00-\u9fff，。；、｜|<>“”])+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();
}
