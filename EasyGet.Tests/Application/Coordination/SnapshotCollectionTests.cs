using System.Collections.Specialized;
using EasyGet.Models;
using EasyGet.Services;
using Xunit;

namespace EasyGet.Tests;

public class SnapshotCollectionTests
{
    [Fact]
    public void ReplacingLargeListsRaisesOneResetAndDetachesOldItems()
    {
        var previous = new DownloadTask();
        var collection = new SnapshotCollection<DownloadTask> { previous, previous };
        var updates = 0;
        var changes = 0;
        var release = collection.ObserveItems((_, _) => updates++, () => changes++);
        previous.Title = "before";
        var count = updates;
        Assert.True(count > 0);
        collection.RemoveAt(0);
        previous.Title = "still here";
        Assert.Equal(count * 2, updates);

        var resets = 0;
        collection.CollectionChanged += (_, args) =>
        {
            Assert.Equal(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.Equal(5000, collection.Count);
            resets++;
        };
        collection.ReplaceWith(Enumerable.Range(0, 5000).Select(i => new DownloadTask { Title = i.ToString() }));
        Assert.Equal(1, resets);
        Assert.Equal(2, changes);
        previous.Title = "removed";
        Assert.Equal(count * 2, updates);
        collection[0].Title = "current";
        Assert.Equal(count * 3, updates);
        release();
        collection[0].Title = "detached";
        Assert.Equal(count * 3, updates);
    }

    [Fact]
    public void ReplacingFromOwnProjectionPreservesFilteredItemsAndOrder()
    {
        var items = new SnapshotCollection<int> { 1, 2, 3, 4 };
        items.ReplaceWith(new System.Collections.ObjectModel.ReadOnlyObservableCollection<int>(items));
        Assert.Equal([1, 2, 3, 4], items);
        items.ReplaceWith(items.Where(i => i % 2 == 0));
        Assert.Equal([2, 4], items);
    }
}
