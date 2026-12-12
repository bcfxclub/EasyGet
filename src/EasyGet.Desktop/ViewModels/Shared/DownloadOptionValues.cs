namespace EasyGet.ViewModels;

internal static class DownloadOptionValues
{
    internal static string DisplayFormat(string value)
        => value is "mp3" or "m4a" ? $"{value} (仅音频)" : value;

    internal static string DisplayQuality(string value, bool show4K = false) => value switch
    {
        "2160" when show4K => "2160p (4K)",
        "2160" or "1080" or "720" or "480" => $"{value}p",
        _ => "最高画质"
    };

    internal static string DisplaySubtitle(string value) => value switch
    {
        "auto" => "自动字幕",
        "all" => "全部字幕",
        _ => "不下载"
    };

    internal static string ParseFormat(string display) => display switch
    {
        "mp3 (仅音频)" => "mp3",
        "m4a (仅音频)" => "m4a",
        _ => display
    };

    internal static string ParseQuality(string display) => display switch
    {
        "最高画质" => "best",
        "2160p (4K)" or "2160p" => "2160",
        "1080p" => "1080",
        "720p" => "720",
        "480p" => "480",
        _ => "best"
    };

    internal static string ParseSubtitle(string display) => display switch
    {
        "不下载" => "none",
        "自动字幕" => "auto",
        "全部字幕" => "all",
        _ => "none"
    };
}
