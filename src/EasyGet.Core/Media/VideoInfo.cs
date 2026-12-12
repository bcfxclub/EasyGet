namespace EasyGet.Services;

public class VideoInfo
{
    public string Title { get; set; } = "";
    public string Platform { get; set; } = "";
    public double Duration { get; set; }
    public string Thumbnail { get; set; } = "";
    public long FileSize { get; set; }
    public string Url { get; set; } = "";
    public IReadOnlyList<VideoFormatInfo> AvailableFormats { get; set; } = [];
    public bool IsResource { get; set; }
    public string Extension { get; set; } = "";
    public string MimeType { get; set; } = "";
}
