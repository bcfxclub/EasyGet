namespace EasyGet.ViewModels;

public sealed record SourceFormatChoice(string DisplayName, string Selector, long ExpectedBytes = 0);

internal static class SourceFormatCatalog
{
    internal static bool IsAudio(string? format)
        => format?.StartsWith("mp3", StringComparison.OrdinalIgnoreCase) == true
           || format?.StartsWith("m4a", StringComparison.OrdinalIgnoreCase) == true;

    internal static IReadOnlyList<SourceFormatChoice> Build(VideoInfo? videoInfo, string outputFormat)
    {
        var audio = IsAudio(outputFormat);
        var formats = videoInfo?.AvailableFormats ?? [];
        var choices = new List<SourceFormatChoice>(formats.Count + 1)
        {
            new(audio ? "自动选择最佳音频" : "自动选择（按画质上限）", "")
        };
        if (formats.Count == 0)
            return choices;

        var preferAudio = audio && formats.Any(f => f.HasAudio && !f.HasVideo);
        var selectors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var format in formats)
        {
            if (audio ? !format.HasAudio || (preferAudio && format.HasVideo) : !format.HasVideo)
                continue;
            var selector = audio || format.IsCombined ? format.FormatId : $"{format.FormatId}+ba/b";
            if (selectors.Add(selector))
                choices.Add(new(BuildSourceFormatDisplayName(format, audio), selector, format.FileSize));
        }
        return choices;
    }

    private static string BuildSourceFormatDisplayName(VideoFormatInfo format, bool audioOnly)
    {
        var parts = new List<string>();
        if (audioOnly)
        {
            parts.Add(format.AudioBitrateKilobytesPerSecond > 0
                ? $"音频 {format.AudioBitrateKilobytesPerSecond:0.#} kbps"
                : "音频");
            AddIfPresent(parts, NormalizeContainer(format.Extension));
            AddIfPresent(parts, NormalizeCodec(format.AudioCodec));
        }
        else
        {
            var dimensions = format.Height > 0
                ? $"{format.Height}p"
                : format.Width > 0
                    ? $"{format.Width}px"
                    : "视频";
            if (format.FramesPerSecond > 0)
                dimensions += $" {format.FramesPerSecond:0.#}fps";
            parts.Add(dimensions);
            AddIfPresent(parts, NormalizeContainer(format.Extension));
            AddIfPresent(parts, NormalizeCodec(format.VideoCodec));
            parts.Add(format.HasAudio
                ? NormalizeCodec(format.AudioCodec)
                : "自动匹配音频");
        }

        if (!string.IsNullOrWhiteSpace(format.FormatNote)
            && !parts.Any(part => part.Contains(format.FormatNote, StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add(format.FormatNote);
        }
        if (format.FileSize > 0)
            parts.Add(ByteSizeFormatter.FormatClampZero(format.FileSize));
        parts.Add($"ID {format.FormatId}");
        return string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static void AddIfPresent(ICollection<string> parts, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            parts.Add(value);
    }

    private static string NormalizeContainer(string extension)
        => string.IsNullOrWhiteSpace(extension) ? "" : extension.ToUpperInvariant();

    private static string NormalizeCodec(string codec)
    {
        if (string.IsNullOrWhiteSpace(codec) || codec.Equals("none", StringComparison.OrdinalIgnoreCase))
            return "";

        foreach (var (prefix, name) in Codecs)
            if (codec.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return name;

        var separator = codec.IndexOf('.');
        var shortName = separator > 0 ? codec[..separator] : codec;
        return shortName.Length <= 16 ? shortName : shortName[..16];
    }

    private static readonly (string Prefix, string Label)[] Codecs =
    [
        ("avc1", "H.264"), ("h264", "H.264"),
        ("hev1", "H.265"), ("hvc1", "H.265"), ("hevc", "H.265"),
        ("av01", "AV1"), ("vp9", "VP9"), ("vp8", "VP8"),
        ("mp4a", "AAC"), ("aac", "AAC"), ("opus", "Opus"),
        ("vorbis", "Vorbis"), ("eac3", "E-AC-3"), ("ac3", "AC-3")
    ];
}
