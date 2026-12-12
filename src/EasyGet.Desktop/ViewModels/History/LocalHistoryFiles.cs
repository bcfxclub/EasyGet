using EasyGet.Models;

namespace EasyGet.ViewModels;

internal static class LocalHistoryFiles
{
    internal static IEnumerable<string> Enumerate(DownloadHistory item)
    {
        if (!string.IsNullOrWhiteSpace(item.FilePath))
            yield return item.FilePath;
        foreach (var path in item.AttachmentFilePaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
                yield return path;
        }
    }
}
