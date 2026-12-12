using System.Diagnostics;

namespace EasyGet.ViewModels;

public partial class HistoryViewModel
{
    public void RefreshStorageStatus()
    {
        var path = _configService.Config.DefaultDownloadPath;
        _ = Task.Run(() =>
        {
            var (label, free) = ReadStorage(path);
            UiDispatcher.Post(() =>
            {
                if (path != _configService.Config.DefaultDownloadPath)
                    return;
                StorageStatusText = label;
                StorageFreePercentage = free;
            });
        });
    }

    private static (string Label, double Free) ReadStorage(string path)
    {
        try
        {
            if (Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root)
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    var free = drive.AvailableFreeSpace;
                    var total = drive.TotalSize;
                    return ($"{drive.Name} {FormatAvailableSpace(free)}", total > 0 ? free * 100d / total : 0);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException
                                   or NotSupportedException or System.Security.SecurityException) { }
        return ("磁盘空间不可用", 0);
    }

    // File and network-share probes must stay off the UI thread.
    private Task OpenAsync(Func<ProcessStartInfo?> resolve) => Task.Run(() =>
    {
        try
        {
            if (resolve() is { } start)
                _startProcess(start);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[History] Could not open item: {ex.GetType().Name}");
        }
    });

    [RelayCommand]
    private Task OpenDirectory(string directory) => OpenAsync(() =>
        Directory.Exists(directory) ? new ProcessStartInfo(directory) { UseShellExecute = true } : null);

    [RelayCommand]
    private Task OpenFolder(string filePath) => OpenAsync(() =>
        Directory.Exists(Path.GetDirectoryName(filePath)) ? CreateOpenFolderStartInfo(filePath) : null);

    [RelayCommand]
    private Task PreviewFile(string filePath) => OpenAsync(() =>
    {
        var target = MediaPreviewFileResolver.Resolve(filePath);
        return File.Exists(target) ? new ProcessStartInfo(target)
        {
            UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(target) ?? ""
        } : null;
    });

    [RelayCommand(CanExecute = nameof(CanOpenSourceUrl))]
    private Task OpenSourceUrl(string url) => OpenAsync(() =>
        CanOpenSourceUrl(url) ? new ProcessStartInfo(url) { UseShellExecute = true } : null);

    private static bool CanOpenSourceUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static void StartProcess(ProcessStartInfo startInfo) => Process.Start(startInfo);

    internal static ProcessStartInfo CreateOpenFolderStartInfo(string filePath)
        => new("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true };

    internal static string FormatAvailableSpace(long bytes)
        => ByteSizeFormatter.FormatClampZero(bytes, " 可用");
}
