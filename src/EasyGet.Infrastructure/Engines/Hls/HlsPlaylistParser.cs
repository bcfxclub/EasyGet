using System.Globalization;

namespace EasyGet.Services;

/// <summary>解析清单、分片、密钥和字节范围，不触发网络或文件访问。</summary>
internal static class HlsPlaylistParser
{
    /// <summary>
    /// 解析 m3u8 内容获取分片地址
    /// </summary>
    internal static List<string> ParseSegments(string m3u8Content, string m3u8Url)
    {
        var mediaPlaylist = ParseMediaPlaylist(m3u8Content, m3u8Url);
        if (mediaPlaylist.Segments.Any(segment => !string.IsNullOrWhiteSpace(segment.KeyUrl)))
            throw new NotSupportedException("该 m3u8 视频流被加密，当前同步解析入口不执行解密。");

        return mediaPlaylist.Segments
            .Select(segment => segment.Url)
            .ToList();
    }

    internal static M3u8MediaPlaylist ParseMediaPlaylist(string m3u8Content, string m3u8Url)
    {
        var playlist = RequirePlaylist(m3u8Content);
        var baseUri = CreatePlaylistUri(m3u8Url);
        var segments = new List<M3u8SegmentRequest>();
        M3u8SegmentRequest? initializationSegment = null;
        M3u8KeyState? currentKey = null;
        long? previousByteRangeEnd = null;
        string? previousByteRangeUrl = null;
        var nextSequence = 0L;
        var hasVariant = false;
        var hasMediaSegment = false;
        string? pendingByteRangeText = null;
        foreach (var line in EnumeratePlaylistLines(playlist))
        {
            var trimmedLine = line.Span.Trim();
            if (trimmedLine.IsEmpty)
                continue;

            if (trimmedLine.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                hasVariant = true;
                continue;
            }

            if (trimmedLine.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(
                        trimmedLine["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim(),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var parsedSequence)
                    && parsedSequence >= 0)
                {
                    nextSequence = parsedSequence;
                }
                continue;
            }

            if (trimmedLine.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                currentKey = ParseKeyState(trimmedLine["#EXT-X-KEY:".Length..].ToString(), baseUri, nextSequence);
                continue;
            }

            if (trimmedLine.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var attributes = ParseAttributeList(trimmedLine["#EXT-X-MAP:".Length..].ToString());
                var mapUrl = ResolveRequiredUri(attributes, "URI", baseUri, "初始化片段");
                M3u8ByteRange? mapRange = null;
                if (attributes.TryGetValue("BYTERANGE", out var mapRangeText))
                {
                    if (!TryParseByteRange(mapRangeText, 0, out var parsedMapRange))
                        throw new NotSupportedException($"无法解析 M3U8 初始化片段字节范围: {mapRangeText}");
                    mapRange = parsedMapRange;
                }
                var parsedMap = new M3u8SegmentRequest(
                    mapUrl,
                    currentKey?.KeyUrl,
                    currentKey?.InitializationVector,
                    mapRange?.Length,
                    mapRange?.Offset,
                    nextSequence);
                if (initializationSegment is not null
                    && (!string.Equals(initializationSegment.Url, parsedMap.Url, StringComparison.Ordinal)
                        || initializationSegment.RangeLength != parsedMap.RangeLength
                        || initializationSegment.RangeOffset != parsedMap.RangeOffset))
                {
                    throw new NotSupportedException("该 M3U8 包含多个初始化片段，当前无法安全拼接。");
                }

                initializationSegment = parsedMap;
                continue;
            }

            if (trimmedLine.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
            {
                pendingByteRangeText = trimmedLine["#EXT-X-BYTERANGE:".Length..].ToString().Trim();
                continue;
            }

            if (trimmedLine.StartsWith("#", StringComparison.Ordinal))
                continue;

            if (hasVariant && !hasMediaSegment)
            {
                throw new NotSupportedException(
                    "该 m3u8 是主播放列表，包含多个码率的子播放列表。请提供具体媒体播放列表链接后重试。");
            }

            var segmentUrl = new Uri(baseUri, trimmedLine.ToString()).AbsoluteUri;
            M3u8ByteRange? byteRange = null;
            if (pendingByteRangeText is not null)
            {
                var fallbackOffset = string.Equals(previousByteRangeUrl, segmentUrl, StringComparison.Ordinal)
                    ? previousByteRangeEnd
                    : null;
                if (!TryParseByteRange(pendingByteRangeText, fallbackOffset, out var parsedByteRange))
                {
                    throw new NotSupportedException($"无法解析 M3U8 字节范围: {pendingByteRangeText}");
                }

                byteRange = parsedByteRange;
                previousByteRangeEnd = parsedByteRange.Offset + parsedByteRange.Length;
                previousByteRangeUrl = segmentUrl;
                pendingByteRangeText = null;
            }
            else
            {
                previousByteRangeUrl = null;
                previousByteRangeEnd = null;
            }

            segments.Add(new M3u8SegmentRequest(
                segmentUrl,
                currentKey?.KeyUrl,
                currentKey?.InitializationVector ?? HlsSegmentCrypto.CreateInitializationVector(nextSequence),
                byteRange?.Length,
                byteRange?.Offset,
                nextSequence));
            hasMediaSegment = true;
            nextSequence++;
        }

        if (hasVariant)
        {
            throw new NotSupportedException(
                "该 m3u8 是主播放列表，包含多个码率的子播放列表。请提供具体媒体播放列表链接后重试。");
        }

        return new M3u8MediaPlaylist(segments, initializationSegment);
    }

    internal static bool TryParseMasterPlaylist(
        string content,
        string playlistUrl,
        out List<M3u8Variant> variants)
    {
        variants = [];
        var normalized = RequirePlaylist(content);
        var baseUri = CreatePlaylistUri(playlistUrl);
        M3u8VariantBuilder? pending = null;
        foreach (var line in EnumeratePlaylistLines(normalized))
        {
            var trimmed = line.Span.Trim();
            if (trimmed.IsEmpty)
                continue;

            if (trimmed.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                var attributes = ParseAttributeList(trimmed["#EXT-X-STREAM-INF:".Length..].ToString());
                pending = new M3u8VariantBuilder(
                    ParseLongAttribute(attributes, "BANDWIDTH"),
                    ParseResolutionHeight(attributes.GetValueOrDefault("RESOLUTION")));
                continue;
            }

            if (pending is not null && !trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                variants.Add(new M3u8Variant(
                    new Uri(baseUri, trimmed.ToString()).AbsoluteUri,
                    pending.Bandwidth,
                    pending.Height));
                pending = null;
            }
        }

        return variants.Count > 0;
    }

    private static Uri CreatePlaylistUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new NotSupportedException("M3U8 地址必须是有效的 HTTP/HTTPS 链接。");
        }

        return uri;
    }

    private static M3u8KeyState? ParseKeyState(
        string value,
        Uri baseUri,
        long sequence)
    {
        var attributes = ParseAttributeList(value);
        var method = attributes.GetValueOrDefault("METHOD", "NONE");
        if (string.Equals(method, "NONE", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!string.Equals(method, "AES-128", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"该 M3U8 使用 {method} 加密方式，当前仅支持 AES-128。");
        }

        if (attributes.TryGetValue("KEYFORMAT", out var keyFormat)
            && !string.Equals(keyFormat, "identity", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("该 M3U8 使用非 identity 密钥格式，当前无法解密。");
        }

        var keyUrl = ResolveRequiredUri(attributes, "URI", baseUri, "AES-128 密钥");
        byte[]? iv = null;
        if (attributes.TryGetValue("IV", out var ivText))
            iv = ParseInitializationVector(ivText);

        return new M3u8KeyState(keyUrl, iv, sequence);
    }

    private static byte[] ParseInitializationVector(string text)
    {
        var normalized = text.Trim();
        if (normalized.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[2..];
        if (normalized.Length > 32 || normalized.Length == 0)
            throw new NotSupportedException("M3U8 AES-128 IV 长度无效。");

        normalized = normalized.PadLeft(32, '0');
        var iv = new byte[16];
        for (var index = 0; index < iv.Length; index++)
        {
            if (!byte.TryParse(
                    normalized.AsSpan(index * 2, 2),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out iv[index]))
            {
                throw new NotSupportedException("M3U8 AES-128 IV 不是有效的十六进制值。");
            }
        }

        return iv;
    }

    private static Dictionary<string, string> ParseAttributeList(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = 0;
        var inQuotes = false;
        for (var index = 0; index <= value.Length; index++)
        {
            var isEnd = index == value.Length;
            if (!isEnd && value[index] == '"')
                inQuotes = !inQuotes;
            if (!isEnd && (value[index] != ',' || inQuotes))
                continue;

            var item = value[start..index].Trim();
            var equals = item.IndexOf('=');
            if (equals > 0)
            {
                var key = item[..equals].Trim();
                var itemValue = item[(equals + 1)..].Trim();
                if (itemValue.Length >= 2 && itemValue[0] == '"' && itemValue[^1] == '"')
                    itemValue = itemValue[1..^1];
                result[key] = itemValue;
            }

            start = index + 1;
        }

        return result;
    }

    private static string ResolveRequiredUri(
        IReadOnlyDictionary<string, string> attributes,
        string attributeName,
        Uri baseUri,
        string description)
    {
        if (!attributes.TryGetValue(attributeName, out var value)
            || string.IsNullOrWhiteSpace(value))
        {
            throw new NotSupportedException($"M3U8 {description}缺少 URI。");
        }

        return new Uri(baseUri, value.Trim()).AbsoluteUri;
    }

    private static long ParseLongAttribute(
        IReadOnlyDictionary<string, string> attributes,
        string name)
        => attributes.TryGetValue(name, out var value)
           && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? Math.Max(0, result)
            : 0;

    private static int ParseResolutionHeight(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
            return 0;
        var separator = resolution.IndexOf('x');
        return separator >= 0
               && int.TryParse(
                   resolution[(separator + 1)..],
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out var height)
            ? Math.Max(0, height)
            : 0;
    }

    private static bool TryParseByteRange(
        string? value,
        long? fallbackOffset,
        out M3u8ByteRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Trim().Split('@', 2);
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length)
            || length <= 0)
        {
            return false;
        }

        long offset;
        if (parts.Length == 2)
        {
            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out offset)
                || offset < 0)
            {
                return false;
            }
        }
        else if (fallbackOffset is { } previousOffset)
        {
            offset = previousOffset;
        }
        else
        {
            return false;
        }

        if (offset > long.MaxValue - length)
            return false;
        range = new M3u8ByteRange(length, offset);
        return true;
    }

    private static string RequirePlaylist(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var span = content.AsSpan().TrimStart();
        if (!span.IsEmpty && span[0] == '\uFEFF')
            span = span[1..].TrimStart();
        if (!span.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("不是有效的 M3U8 播放列表");
        if (span.Length == content.Length)
            return content;
        return span.ToString();
    }

    private static IEnumerable<ReadOnlyMemory<char>> EnumeratePlaylistLines(string content)
    {
        var start = 0;
        while (start < content.Length)
        {
            var end = start;
            while (end < content.Length && content[end] is not ('\r' or '\n'))
            {
                end++;
            }

            if (end > start)
            {
                yield return content.AsMemory(start, end - start);
            }

            start = end;
            while (start < content.Length && content[start] is '\r' or '\n')
            {
                start++;
            }
        }
    }
}

internal sealed record M3u8MediaPlaylist(
    IReadOnlyList<M3u8SegmentRequest> Segments,
    M3u8SegmentRequest? InitializationSegment);

internal sealed record M3u8SegmentRequest(
    string Url,
    string? KeyUrl,
    byte[]? InitializationVector,
    long? RangeLength,
    long? RangeOffset,
    long SequenceNumber);

internal sealed record M3u8KeyState(
    string KeyUrl,
    byte[]? InitializationVector,
    long SequenceNumber);

internal readonly record struct M3u8ByteRange(long Length, long Offset);

internal sealed record M3u8Variant(string Url, long Bandwidth, int Height);

internal sealed record M3u8VariantBuilder(long Bandwidth, int Height);
