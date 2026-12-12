using EasyGet.Models;
using EasyGet.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EasyGet.Tests;

public sealed class CollectionSubscriptionPolicyTests
{
    [Fact]
    public void Snapshot_ReturningEntriesRetainIdentityAndOnlyPresentOmissionsBecomeMissing()
    {
        var returning = new CollectionSubscriptionItem
        {
            Id = 5, EntryKey = "old", LocalSequence = 2, IsPresent = false,
            State = CollectionSubscriptionItemState.Queued, TaskId = "download"
        };
        var incoming = new CollectionSubscriptionItemSnapshot { EntryKey = " old ", LocalSequence = 100 };
        var snapshot = CollectionSnapshot.Create([
            incoming,
            new() { EntryId = " A " },
            new() { EntryKey = "a", LocalSequence = 30 },
            new() { Url = " https://example.test/entry " }
        ]);
        incoming.EntryKey = "changed by caller";

        var changes = snapshot.CompareWith([
            returning,
            new() { Id = 6, EntryKey = "gone", LocalSequence = 4, IsPresent = true },
            new() { Id = 7, EntryKey = "absent", LocalSequence = 10, IsPresent = false }
        ], isBaseline: false);

        Assert.Equal(5L, changes.Observations[0].ExistingId);
        Assert.Equal([2, 11, 30, 31], changes.Observations.Select(item => item.LocalSequence));
        Assert.Equal([1, 2, 3, 4], changes.Observations.Select(item => item.Entry.Position));
        Assert.Equal([6L], changes.MissingIds);
        Assert.True(changes.NewKeys.SetEquals(["A", "a", "https://example.test/entry"]));
        Assert.Equal(CollectionSubscriptionItemState.New, changes.InitialState);
        Assert.Equal(CollectionSubscriptionItemState.Queued, returning.State);
        Assert.Equal("download", returning.TaskId);
    }

    [Fact]
    public void Snapshot_BaselineIsKnownAndDuplicateFallbackKeysAreRejectedBeforeWriting()
    {
        var snapshot = CollectionSnapshot.Create([new() { EntryId = "item" }]);
        var baseline = snapshot.CompareWith([], isBaseline: true);
        Assert.Equal(CollectionSubscriptionItemState.Known, baseline.InitialState);
        Assert.Empty(baseline.NewKeys);
        Assert.Throws<ArgumentException>(() => CollectionSnapshot.Create([
            new() { EntryId = "item" }, new() { EntryKey = " item " }
        ]));
    }

    [Fact]
    public void StateUpdates_LastRequestWinsWithoutConflatingClearAndPreserve()
    {
        var changes = CollectionSubscriptionPolicy.NormalizeStateUpdates([
            new() { EntryKey = "one", TaskId = "obsolete" },
            new() { EntryKey = " one ", State = CollectionSubscriptionItemState.New, TaskId = " ", ExpectedTaskId = " old " },
            new() { EntryKey = "two", ExpectedTaskId = " " }
        ]);

        Assert.Equal(2, changes.Count);
        Assert.Equal("", changes[0].TaskId);
        Assert.Equal("old", changes[0].ExpectedTaskId);
        Assert.Null(changes[1].TaskId);
        Assert.Equal("", changes[1].ExpectedTaskId);
    }

    [Fact]
    public void Schedule_UsesThePreviousAttemptWhenChangingIntervalsAndRunsImmediatelyWhenReenabled()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(2);
        var existing = new CollectionSubscription
        {
            LastAttemptUtc = now.AddMinutes(-5), NextCheckUtc = now.AddHours(1), CheckInterval = TimeSpan.FromDays(1)
        };
        var requested = new CollectionSubscription { CheckInterval = TimeSpan.FromSeconds(61) };

        Assert.Equal(now.AddMinutes(-3), CollectionSubscriptionPolicy.ResolveSettingsChange(requested, existing, now));
        requested.CheckInterval = existing.CheckInterval;
        Assert.Equal(existing.NextCheckUtc, CollectionSubscriptionPolicy.ResolveSettingsChange(requested, existing, now));
        requested.AutoCheckEnabled = false;
        Assert.Null(CollectionSubscriptionPolicy.ResolveSettingsChange(requested, existing, now));
        existing.AutoCheckEnabled = false;
        requested.AutoCheckEnabled = true;
        Assert.Equal(now, CollectionSubscriptionPolicy.ResolveSettingsChange(requested, existing, now));
    }

    [Fact]
    public async Task Snapshot_RollsBackEntryChangesWhenTheSubscriptionUpdateFails()
    {
        using var root = new TestDirectory();
        var path = root.Path("subscriptions.db");
        using var history = new HistoryService(path);
        var original = await history.UpsertCollectionSubscriptionAsync(
            new CollectionSubscription { CanonicalKey = "source", SourceUrl = "https://example.test/list" },
            [new() { EntryKey = "old", Title = "Original" }], DateTimeOffset.UnixEpoch);

        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            await db.OpenAsync();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_refresh BEFORE UPDATE OF title ON collection_subscriptions
                BEGIN SELECT RAISE(ABORT, 'test refresh failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<SqliteException>(() => history.ApplyCollectionSubscriptionSnapshotAsync(
            original.Id, [new() { EntryKey = "new" }], "Replacement", DateTimeOffset.UnixEpoch.AddDays(1)));

        var restored = await history.GetCollectionSubscriptionAsync(original.Id);
        Assert.NotNull(restored);
        Assert.Equal(original.LastSuccessUtc, restored.LastSuccessUtc);
        var item = Assert.Single(restored.Items);
        Assert.True(item.IsPresent);
        Assert.Equal("old", item.EntryKey);
    }
}
