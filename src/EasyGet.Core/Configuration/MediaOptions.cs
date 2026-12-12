namespace EasyGet.Services;

internal static class MediaOptions
{
    internal static IReadOnlyList<string> SupportedFormats { get; } = ["mp4", "mkv", "webm", "mp3", "m4a"];
    internal static IReadOnlyList<string> SupportedQualities { get; } = ["best", "2160", "1080", "720", "480"];
    internal static IReadOnlyList<string> SupportedSubtitles { get; } = ["none", "auto", "all"];
}
