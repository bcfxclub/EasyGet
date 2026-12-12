namespace EasyGet.Services;

public class DownloadProgress
{
    public double Percent { get; set; }
    public double Speed { get; set; }
    public double Eta { get; set; }
    public long Downloaded { get; set; }
    public long Total { get; set; }
    public string RawLine { get; set; } = "";
}
