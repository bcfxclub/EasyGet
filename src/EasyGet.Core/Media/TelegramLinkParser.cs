using System.Globalization;

namespace EasyGet.Services;

/// <summary>
/// Parses message links without accessing an account. Message IDs in forum links belong
/// to the channel; the preceding topic ID only selects the thread in Telegram's UI.
/// </summary>
internal static class TelegramLinkParser
{
    public static (string chatTarget, int startId, int? endId)? Parse(string? link)
        => Uri.TryCreate(link, UriKind.Absolute, out var uri) ? ParseMessage(uri, out _) : null;

    public static bool IsTelegramMessageLinkWithComment(string? link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
            return false;
        ParseMessage(uri, out var comment);
        return comment;
    }

    internal static (string chatTarget, int startId, int? endId)? ParseMessage(Uri uri, out bool comment)
    {
        comment = false;
        // Do not split arbitrary websites' signed query strings as Telegram parameters.
        var deepLink = uri.Scheme == "tg";
        if (!deepLink && (uri.Scheme is not ("http" or "https")
            || uri.Host is not ("t.me" or "www.t.me" or "telegram.me" or "www.telegram.me")))
            return null;
        if (uri.OriginalString.Contains('\\') || uri.UserInfo.Length != 0 || !uri.IsDefaultPort
            || !TryParseQuery(uri, out var query)
            || (query.TryGetValue("thread", out var thread) && !TryParsePositiveInt(thread, out _)))
            return null;

        string? target;
        string? post;
        if (deepLink)
        {
            if (uri.AbsolutePath is not ("" or "/") || !query.TryGetValue("post", out post))
                return null;
            target = uri.Host switch
            {
                "resolve" => User(query.GetValueOrDefault("domain")),
                "privatepost" or "private" => Channel(query.GetValueOrDefault("channel")),
                _ => null
            };
        }
        else
        {
            // Preserve empty internal segments. Only a single trailing slash is optional.
            var path = uri.AbsolutePath;
            var segments = (path.EndsWith('/') ? path[..^1] : path).Split('/');
            if (segments.Length < 3)
                return null;
            var prefix = segments[1].ToLowerInvariant();
            var nameIndex = prefix is "s" or "c" ? 2 : 1;
            var count = segments.Length - nameIndex;
            if (count is not (2 or 3) || (count == 3 && !TryParsePositiveInt(segments[^2], out _)))
                return null;
            target = prefix == "c" ? Channel(segments[2]) : User(segments[nameIndex]);
            post = segments[^1];
        }

        if (target is null || !TryParseMessageRange(post, out var first, out var last))
            return null;

        // Comments are separate messages in a discussion group. Never download their parent.
        comment = query.ContainsKey("comment");
        return comment ? null : (target, first, last);
    }

    private static string? Channel(string? id)
        => id != null && TryBuildPrivateChatTarget(id, out var target) ? target : null;

    private static string? User(string? name)
        => !string.IsNullOrEmpty(name) && !ReservedPaths.Contains(name)
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? name : null;

    // These paths invoke Telegram actions, even when their argument happens to be numeric.
    private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "c", "s", "joinchat", "addlist", "addstickers", "addemoji", "addtheme", "addstyle",
        "share", "msg", "proxy", "socks", "login", "auth", "confirmphone", "contact",
        "boost", "call", "giftcode", "invoice", "m", "nft", "setlanguage", "web",
        "a", "k", "z", "auction", "bg", "oauth", "newbot"
    };

    private static bool TryBuildPrivateChatTarget(string channel, out string target)
    {
        target = "";
        if (!ContainsOnlyAsciiDigits(channel)
            || !long.TryParse(channel, NumberStyles.None, CultureInfo.InvariantCulture, out var channelId)
            || channelId <= 0)
        {
            return false;
        }

        target = "-100" + channelId.ToString(CultureInfo.InvariantCulture);
        return long.TryParse(target, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
    }

    private static bool TryParseMessageRange(string value, out int startId, out int? endId)
    {
        startId = 0;
        endId = null;
        var separatorIndex = value.IndexOfAny(['-', '_']);
        var startText = separatorIndex >= 0 ? value[..separatorIndex] : value;
        if (!TryParsePositiveInt(startText, out startId))
            return false;
        if (separatorIndex < 0)
            return true;

        if (!TryParsePositiveInt(value[(separatorIndex + 1)..], out var parsedEndId)
            || parsedEndId < startId)
        {
            return false;
        }

        endId = parsedEndId;
        return true;
    }

    private static bool TryParsePositiveInt(string value, out int result)
    {
        result = 0;
        return ContainsOnlyAsciiDigits(value)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result)
            && result > 0;
    }

    private static bool ContainsOnlyAsciiDigits(string value)
        => value.Length != 0 && !value.AsSpan().ContainsAnyExceptInRange('0', '9');

    private static bool TryParseQuery(Uri uri, out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = pair.IndexOf('=');
            var encodedName = separatorIndex >= 0 ? pair[..separatorIndex] : pair;
            var encodedValue = separatorIndex >= 0 ? pair[(separatorIndex + 1)..] : "";
            if (!TryDecodeQueryComponent(encodedName, out var name)
                || !TryDecodeQueryComponent(encodedValue, out var value)
                || !query.TryAdd(name, value))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryDecodeQueryComponent(string value, out string decoded)
    {
        decoded = "";
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
                continue;
            if (index + 2 >= value.Length || !Uri.IsHexDigit(value[index + 1]) || !Uri.IsHexDigit(value[index + 2]))
                return false;
            index += 2;
        }

        decoded = Uri.UnescapeDataString(value.Replace('+', ' '));
        return true;
    }
}
