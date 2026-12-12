using System.Collections.Specialized;
using EasyGet.Models;
using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public sealed class DesktopLibraryTests
{
    [Fact]
    public async Task Refresh_CombinesBatchesByDirectoryAndPublishesOneSnapshot()
    {
        using var root = new TestDirectory();
        var shared = Directory.CreateDirectory(root.Path("shared")).FullName;
        var other = Directory.CreateDirectory(root.Path("other")).FullName;
        var config = new ConfigService(root.Path("settings"));
        config.Config.CollectionDirectories = [other, shared, root.Path("missing")];
        using var history = new HistoryService(root.Path("history.db"));
        for (var index = 0; index < 10; index++)
        {
            await history.AddAsync(new DownloadHistory
            {
                BatchId = $"batch{index}",
                BatchName = $"Name {index}",
                BatchDirectory = shared + (index % 2 == 0 ? Path.DirectorySeparatorChar.ToString() : ""),
                DownloadTime = new DateTime(2025, 1, 1).AddHours(index)
            });
        }

        using var store = new ExistingCollectionFolderStore(history, config);
        var events = new List<string>();
        store.FoldersRefreshing += (_, _) => events.Add("start");
        ((INotifyCollectionChanged)store.Folders).CollectionChanged += (_, e) => events.Add(e.Action.ToString());
        store.FoldersRefreshed += (_, _) => events.Add("end");
        await store.EnsureLoadedAsync();
        await store.EnsureLoadedAsync();

        Assert.Equal(["start", "Reset", "end"], events);
        Assert.Equal([shared, other], store.Folders.Select(folder => folder.Directory));
        var selected = store.FindByDirectory(shared.ToUpperInvariant() + Path.DirectorySeparatorChar);
        Assert.Same(store.Folders[0], selected);
        Assert.Equal("Name 9", selected!.Name);
        Assert.Equal(10, selected.ExistingItemCount);
        Assert.Null(store.FindByDirectory(root.Path("missing")));
    }

    [Fact]
    public void ThumbnailCandidates_AreOrderedByKindThenPathAndDeduplicateOverlappingRoots()
    {
        using var root = new TestDirectory();
        foreach (var name in new[] { "a.jpg", "c.mp4", "b.mp4", "ignored.txt", "nested/d.png" })
            root.Touch(name);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = HistoryThumbnailService.ResolveMediaCandidates(root.DirectoryPath, seen, CancellationToken.None);

        Assert.Equal(["b.mp4", "c.mp4", "a.jpg", "d.png"], paths.Select(path => Path.GetFileName(path)));
        Assert.Empty(HistoryThumbnailService.ResolveMediaCandidates(root.Path("nested"), seen, CancellationToken.None));
        Assert.Empty(HistoryThumbnailService.ResolveMediaCandidates(root.Path("c.mp4"), seen, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() =>
            HistoryThumbnailService.ResolveMediaCandidates(root.DirectoryPath, seen, new CancellationToken(true)));
    }
}
