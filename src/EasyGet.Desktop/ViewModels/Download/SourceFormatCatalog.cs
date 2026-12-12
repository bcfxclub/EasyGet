using EasyGet.Services;

namespace EasyGet.ViewModels;

public sealed record SourceFormatChoice(string DisplayName, string Selector, long ExpectedBytes = 0);

internal static class SourceFormatCatalog
{
    internal static IReadOnlyList<SourceFormatChoice> Build(
        VideoInfo? videoInfo,
        string outputFormat)
    {
        var audioOnly = outputFormat.StartsWith("mp3", StringComparison.OrdinalIgnoreCase)
                        || outputFormat.StartsWith("m4a", StringComparison.OrdinalIgnoreCase);
        var choices = new List<SourceFormatChoice>
        {
            new(
                audioOnly ? "自动选择最佳音频" : "自动选择（按画质上限）",
                "")
        };
        if (videoInfo?.AvailableFormats is not { Count: > 0 } formats)
            return choices;

        IEnumerable<VideoFormatInfo> candidates;
        if (audioOnly)
        {
            var audioOnlyFormats = formats.Where(format => format.HasAudio && !format.HasVideo).ToArray();
            candidates = audioOnlyFormats.Length > 0
                ? audioOnlyFormats
                : formats.Where(format => format.HasAudio);
        }
        else
        {
            candidates = formats.Where(format => format.HasVideo);
        }

        choices.AddRange(candidates
            .Select(format => new SourceFormatChoice(
                BuildSourceFormatDisplayName(format, audioOnly),
                audioOnly || format.IsCombined
                    ? format.FormatId
                    : $"{format.FormatId}+ba/b",
                format.FileSize))
            .DistinctBy(choice => choice.Selector, StringComparer.Ordinal));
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

        var normalized = codec.ToLowerInvariant();
        if (normalized.StartsWith("avc1", StringComparison.Ordinal)
            || normalized.StartsWith("h264", StringComparison.Ordinal))
            return "H.264";
        if (normalized.StartsWith("hev1", StringComparison.Ordinal)
            || normalized.StartsWith("hvc1", StringComparison.Ordinal)
            || normalized.StartsWith("hevc", StringComparison.Ordinal))
            return "H.265";
        if (normalized.StartsWith("av01", StringComparison.Ordinal))
            return "AV1";
        if (normalized.StartsWith("vp9", StringComparison.Ordinal))
            return "VP9";
        if (normalized.StartsWith("vp8", StringComparison.Ordinal))
            return "VP8";
        if (normalized.StartsWith("mp4a", StringComparison.Ordinal)
            || normalized.StartsWith("aac", StringComparison.Ordinal))
            return "AAC";
        if (normalized.StartsWith("opus", StringComparison.Ordinal))
            return "Opus";
        if (normalized.StartsWith("vorbis", StringComparison.Ordinal))
            return "Vorbis";
        if (normalized.StartsWith("eac3", StringComparison.Ordinal))
            return "E-AC-3";
        if (normalized.StartsWith("ac3", StringComparison.Ordinal))
            return "AC-3";

        var separator = codec.IndexOf('.');
        var shortName = separator > 0 ? codec[..separator] : codec;
        return shortName.Length <= 16 ? shortName : shortName[..16];
    }
}
