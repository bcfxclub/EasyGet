using static EasyGet.Services.CollectionSubscriptionSql;
using Policy = EasyGet.Services.CollectionSubscriptionPolicy;

namespace EasyGet.Services;

public partial class HistoryService
{
    public Task<List<CollectionSubscription>> GetCollectionSubscriptionsAsync()
        => WithConnectionAsync(db => new CollectionSubscriptionReader(db).ReadAll());

    /// <summary>Reads subscription scheduling metadata without loading item snapshots.</summary>
    public Task<List<CollectionSubscription>> GetCollectionSubscriptionSchedulesAsync()
        => WithConnectionAsync(db => new CollectionSubscriptionReader(db).ReadSchedules());

    public Task<CollectionSubscription?> GetCollectionSubscriptionAsync(long subscriptionId)
        => subscriptionId <= 0
            ? Task.FromResult<CollectionSubscription?>(null)
            : WithConnectionAsync(db => new CollectionSubscriptionReader(db).Read(subscriptionId));

    public Task<CollectionSubscription?> GetCollectionSubscriptionByCanonicalKeyAsync(string canonicalKey)
    {
        var key = Policy.RequireText(canonicalKey, nameof(canonicalKey));
        return WithConnectionAsync(db => new CollectionSubscriptionReader(db).ReadByKey(key));
    }

    public Task<List<CollectionSubscription>> GetDueCollectionSubscriptionsAsync(DateTimeOffset? asOfUtc = null)
        => WithConnectionAsync(db =>
        {
            var now = (asOfUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            return new CollectionSubscriptionReader(db).ReadSchedules()
                .Where(s => s.AutoCheckEnabled && (s.NextCheckUtc is null || s.NextCheckUtc <= now))
                .ToList();
        });

    public Task<CollectionSubscription> UpsertCollectionSubscriptionAsync(
        CollectionSubscription subscription,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> baselineItems,
        DateTimeOffset? observedAtUtc = null)
        => UpsertCollectionSubscriptionAsync(subscription, baselineItems, [], observedAtUtc);

    public Task<CollectionSubscription> UpsertCollectionSubscriptionAsync(
        CollectionSubscription subscription,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> baselineItems,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> initialItemStates,
        DateTimeOffset? observedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(baselineItems);
        ArgumentNullException.ThrowIfNull(initialItemStates);
        var normalized = Policy.NormalizeSettings(subscription);
        var snapshot = CollectionSnapshot.Create(baselineItems);
        var states = Policy.NormalizeStateUpdates(initialItemStates);
        var observed = (observedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        return WithConnectionAsync(db =>
        {
            subscription.Id = db.InTransaction(tx =>
            {
                var reader = new CollectionSubscriptionReader(tx);
                var inserted = TryInsert(tx, normalized, observed);
                var existing = inserted is null
                    ? reader.ReadByKey(normalized.CanonicalKey, includeItems: false)
                        ?? throw new InvalidOperationException("The conflicting collection subscription could not be read.")
                    : null;
                var id = inserted ?? existing!.Id;
                Policy.ResolveUpsert(normalized, id, existing);
                SaveSettings(tx, normalized, observed, NextCheck(normalized, observed), observedBaseline: true);

                var writer = new CollectionItemWriter(tx);
                writer.Apply(id, snapshot.CompareWith(reader.ReadIdentities(id), isBaseline: existing is null), observed);
                if (writer.UpdateStates(id, states, observed) != states.Count)
                    throw new InvalidOperationException("One or more initial collection item states did not match the stored baseline.");
                return id;
            });
            return ReadStored(db, subscription.Id);
        });
    }

    public Task<CollectionSubscriptionRefreshResult> ApplyCollectionSubscriptionSnapshotAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> snapshotItems,
        string? title = null,
        DateTimeOffset? attemptedAtUtc = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(subscriptionId);
        ArgumentNullException.ThrowIfNull(snapshotItems);
        var snapshot = CollectionSnapshot.Create(snapshotItems);
        var attempted = (attemptedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        return WithConnectionAsync(db =>
        {
            var newKeys = db.InTransaction(tx =>
            {
                var subscription = ReadMetadata(tx, subscriptionId);
                var identities = new CollectionSubscriptionReader(tx).ReadIdentities(subscriptionId);
                var changes = snapshot.CompareWith(identities, isBaseline: false);
                new CollectionItemWriter(tx).Apply(subscriptionId, changes, attempted);
                RecordAttempt(tx, subscription, attempted, "", string.IsNullOrWhiteSpace(title) ? subscription.Title : title.Trim());
                return changes.NewKeys;
            });

            var stored = ReadStored(db, subscriptionId);
            return new CollectionSubscriptionRefreshResult
            {
                Subscription = stored,
                NewItems = stored.Items.Where(item => newKeys.Contains(item.EntryKey)).ToList()
            };
        });
    }

    public Task<CollectionSubscription> RecordCollectionSubscriptionRefreshFailureAsync(
        long subscriptionId, string failureMessage, DateTimeOffset? attemptedAtUtc = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(subscriptionId);
        var attempted = (attemptedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        return WithConnectionAsync(db =>
        {
            RecordAttempt(db, ReadMetadata(db, subscriptionId), attempted, failureMessage?.Trim() ?? "");
            return ReadStored(db, subscriptionId);
        });
    }

    public Task<CollectionSubscription> UpdateCollectionSubscriptionAsync(CollectionSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (subscription.Id <= 0)
            throw new ArgumentOutOfRangeException(nameof(subscription), "A persisted subscription id is required.");

        var normalized = Policy.NormalizeSettings(subscription);
        return WithConnectionAsync(db =>
        {
            var existing = ReadMetadata(db, normalized.Id);
            if (db.Scalar("SELECT id FROM collection_subscriptions WHERE canonical_key = $key AND id <> $id",
                    ("$key", normalized.CanonicalKey), ("$id", normalized.Id)) is not null)
                throw new InvalidOperationException("Another collection subscription already uses this canonical key.");

            var now = DateTimeOffset.UtcNow;
            SaveSettings(db, normalized, now, Policy.ResolveSettingsChange(normalized, existing, now));
            return ReadStored(db, normalized.Id);
        });
    }

    public Task<CollectionSubscription> UpdateCollectionSubscriptionSettingsAsync(CollectionSubscription subscription)
        => UpdateCollectionSubscriptionAsync(subscription);

    public Task<int> UpdateCollectionSubscriptionItemStatesAsync(
        long subscriptionId, IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> updates,
        DateTimeOffset? changedAtUtc = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(subscriptionId);
        ArgumentNullException.ThrowIfNull(updates);
        var normalized = Policy.NormalizeStateUpdates(updates);
        if (normalized.Count == 0)
            return Task.FromResult(0);
        var changedAt = (changedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        return WithConnectionAsync(db => db.InTransaction(tx =>
            new CollectionItemWriter(tx).UpdateStates(subscriptionId, normalized, changedAt)));
    }

    public Task<int> UpdateCollectionSubscriptionItemStateAsync(
        long subscriptionId, string entryKey, CollectionSubscriptionItemState state,
        string? taskId = null, DateTimeOffset? changedAtUtc = null, string? expectedTaskId = null)
        => UpdateCollectionSubscriptionItemStatesAsync(subscriptionId,
            [new CollectionSubscriptionItemStateUpdate
            {
                EntryKey = entryKey,
                State = state,
                TaskId = taskId,
                ExpectedTaskId = expectedTaskId
            }], changedAtUtc);

    public Task<bool> DeleteCollectionSubscriptionAsync(long subscriptionId)
    {
        if (subscriptionId <= 0)
            return Task.FromResult(false);
        return WithConnectionAsync(db => db.InTransaction(tx =>
        {
            tx.Execute("DELETE FROM collection_subscription_items WHERE subscription_id = $id", ("$id", subscriptionId));
            return tx.Execute("DELETE FROM collection_subscriptions WHERE id = $id", ("$id", subscriptionId)) > 0;
        }));
    }

    private static CollectionSubscription ReadMetadata(HistoryDatabase db, long id)
        => new CollectionSubscriptionReader(db).Read(id, includeItems: false)
            ?? throw new KeyNotFoundException($"Collection subscription {id} does not exist.");

    private static CollectionSubscription ReadStored(HistoryDatabase db, long id)
        => new CollectionSubscriptionReader(db).Read(id)
            ?? throw new InvalidOperationException("The collection subscription could not be read after it was stored.");

    private static DateTimeOffset? NextCheck(CollectionSubscription subscription, DateTimeOffset time)
        => Policy.CalculateNextCheckUtc(subscription.AutoCheckEnabled, time, subscription.CheckInterval);

    private static long? TryInsert(HistoryDatabase db, CollectionSubscription subscription, DateTimeOffset observedAtUtc)
    {
        using var insert = db.Command("""
            INSERT INTO collection_subscriptions (
                canonical_key, source_url, platform, title, output_directory, format, quality,
                subtitle, batch_id, batch_name, auto_check_enabled, check_interval_minutes,
                created_at_utc, updated_at_utc)
            VALUES (
                $canonicalKey, $sourceUrl, $platform, $title, $outputDirectory, $format, $quality,
                $subtitle, $batchId, $batchName, $autoCheckEnabled, $checkIntervalMinutes,
                $time, $time)
            ON CONFLICT(canonical_key) DO NOTHING RETURNING id
            """, ("$time", FormatCollectionDate(observedAtUtc)));
        AddCollectionSubscriptionSettingsParameters(insert, subscription);
        return insert.ExecuteScalar() is long id && id > 0 ? id : null;
    }

    private static void SaveSettings(HistoryDatabase db, CollectionSubscription subscription, DateTimeOffset now,
        DateTimeOffset? nextCheck, bool observedBaseline = false)
    {
        var refresh = observedBaseline ? "last_attempt_utc = $now, last_success_utc = $now, failure_message = ''," : "";
        using var update = db.Command($"""
            UPDATE collection_subscriptions SET canonical_key = $canonicalKey, {SettingsAssignment},
                {refresh} next_check_utc = $next, updated_at_utc = $now
            WHERE id = $id
            """, ("$now", FormatCollectionDate(now)), ("$next", ToCollectionDbValue(nextCheck)), ("$id", subscription.Id));
        AddCollectionSubscriptionSettingsParameters(update, subscription);
        update.ExecuteNonQuery();
    }

    private static void RecordAttempt(HistoryDatabase db, CollectionSubscription subscription,
        DateTimeOffset attempted, string failure, string? refreshedTitle = null)
    {
        // A failed refresh must not touch the last successful snapshot or title.
        var success = refreshedTitle is not null ? "title = $title, last_success_utc = $time," : "";
        using var command = db.Command($"""
            UPDATE collection_subscriptions SET {success}
                last_attempt_utc = $time, updated_at_utc = $time, next_check_utc = $next, failure_message = $failure
            WHERE id = $id
            """, ("$time", FormatCollectionDate(attempted)), ("$next", ToCollectionDbValue(NextCheck(subscription, attempted))),
            ("$failure", failure), ("$id", subscription.Id));
        if (refreshedTitle is not null)
            command.Parameters.AddWithValue("$title", refreshedTitle);
        command.ExecuteNonQuery();
    }
}
