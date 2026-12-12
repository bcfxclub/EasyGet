namespace EasyGet.ViewModels;

internal static class DownloadOptionValues
{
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
