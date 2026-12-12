namespace EasyGet.Services;

/// <summary>Shared file ownership for settings, queues, backups and update downloads.</summary>
internal static class StorageFiles
{
    public static FileStream OpenRead(string path, FileShare share = FileShare.Read)
        => new(path, FileMode.Open, FileAccess.Read, share, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static FileStream CreateNew(string path)
        => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static Task SaveAsync(string path, byte[] bytes, CancellationToken token, Action<string>? protect = null)
        => SaveAsync(path, (stream, ct) => stream.WriteAsync(bytes, ct).AsTask(), token, protect, flushToDisk: true);

    /// <summary>Only publish a complete file. Apply any required ACL before renaming it into place.</summary>
    public static async Task SaveAsync(string path, Func<FileStream, CancellationToken, Task> write,
        CancellationToken token, Action<string>? protect = null, bool flushToDisk = false)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new ArgumentException("Missing parent directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await write(output, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                if (flushToDisk)
                    output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            protect?.Invoke(temp);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    public static void TryDeleteFile(string path) => CleanUp(() => File.Delete(path));

    public static void TryDeleteDirectory(string path) => CleanUp(() => Directory.Delete(path, recursive: true));

    private static void CleanUp(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"Temporary file cleanup failed: {ex.Message}");
        }
    }
}
