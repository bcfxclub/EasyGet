using EasyGet.Models;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.CollectionSubscriptionSql;

namespace EasyGet.Services;

public partial class HistoryService
{
    private CollectionSubscriptionReader Subscriptions => new(_connection);

    public Task<List<CollectionSubscription>> GetCollectionSubscriptionsAsync()
        => WithConnectionAsync(() => Subscriptions.ReadAllAsync());

    /// <summary>
    /// Reads subscription scheduling metadata without loading item snapshots.
    /// </summary>
    public Task<List<CollectionSubscription>> GetCollectionSubscriptionSchedulesAsync()
        => WithConnectionAsync(() => Subscriptions.ReadSchedulesAsync());

    public Task<CollectionSubscription?> GetCollectionSubscriptionAsync(long subscriptionId)
    {
        if (subscriptionId <= 0)
            return Task.FromResult<CollectionSubscription?>(null);

        return WithConnectionAsync(() => Subscriptions.ReadAsync(subscriptionId));
    }

    public Task<CollectionSubscription?> GetCollectionSubscriptionByCanonicalKeyAsync(string canonicalKey)
    {
        var normalizedKey = CollectionSubscriptionPolicy.RequireText(canonicalKey, nameof(canonicalKey));
        return WithConnectionAsync(() => Subscriptions.ReadByKeyAsync(normalizedKey));
    }

    public Task<List<CollectionSubscription>> GetDueCollectionSubscriptionsAsync(DateTimeOffset? asOfUtc = null)
        => WithConnectionAsync(async () =>
        {
            var now = (asOfUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var subscriptions = await Subscriptions.ReadSchedulesAsync();
            return subscriptions
                .Where(subscription => subscription.AutoCheckEnabled
                    && (subscription.NextCheckUtc is null || subscription.NextCheckUtc <= now))
                .ToList();
        });

    public Task<CollectionSubscription> UpsertCollectionSubscriptionAsync(
        CollectionSubscription subscription,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> baselineItems,
        DateTimeOffset? observedAtUtc = null)
        => UpsertCollectionSubscriptionCoreAsync(
            subscription,
            baselineItems,
            [],
            observedAtUtc);

    public Task<CollectionSubscription> UpsertCollectionSubscriptionAsync(
        CollectionSubscription subscription,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> baselineItems,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> initialItemStates,
        DateTimeOffset? observedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(baselineItems);
        ArgumentNullException.ThrowIfNull(initialItemStates);
        return UpsertCollectionSubscriptionCoreAsync(
            subscription,
            baselineItems,
            initialItemStates,
            observedAtUtc);
    }

    private Task<CollectionSubscription> UpsertCollectionSubscriptionCoreAsync(
        CollectionSubscription subscription,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> baselineItems,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> initialItemStates,
        DateTimeOffset? observedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(baselineItems);
        var normalized = CollectionSubscriptionPolicy.NormalizeSettings(subscription);
        var snapshot = CollectionSnapshot.Create(baselineItems);
        var normalizedInitialStates = CollectionSubscriptionPolicy.NormalizeStateUpdates(initialItemStates);
        var observedAt = (observedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        return WithConnectionAsync(async () =>
        {
            using var transaction = _connection.BeginTransaction();
            var insertedId = await InsertCollectionSubscriptionCoreAsync(normalized, observedAt, transaction);
            var existing = insertedId is null
                ? await Subscriptions.ReadByKeyAsync(normalized.CanonicalKey, transaction, includeItems: false)
                    ?? throw new InvalidOperationException("The conflicting collection subscription could not be read.")
                : null;
            var id = insertedId ?? existing!.Id;
            CollectionSubscriptionPolicy.ResolveUpsert(normalized, id, existing);

            await WriteCollectionSubscriptionCoreAsync(
                normalized,
                observedAt,
                observedAt,
                CollectionSubscriptionPolicy.CalculateNextCheckUtc(normalized.AutoCheckEnabled, observedAt, normalized.CheckInterval),
                "",
                transaction);
            var items = new CollectionItemWriter(transaction);
            var storedItems = await Subscriptions.ReadItemsAsync(id, transaction);
            var changes = snapshot.CompareWith(storedItems, isBaseline: existing is null);
            await items.ApplyAsync(id, changes, observedAt);
            var initialStateCount = await items.UpdateStatesAsync(id, normalizedInitialStates, observedAt);
            if (initialStateCount != normalizedInitialStates.Count)
            {
                throw new InvalidOperationException(
                    "One or more initial collection item states did not match the stored baseline.");
            }
            transaction.Commit();

            subscription.Id = id;
            var stored = await Subscriptions.ReadAsync(id)
                ?? throw new InvalidOperationException("The collection subscription could not be read after it was stored.");
            return stored;
        });
    }

    public Task<CollectionSubscriptionRefreshResult> ApplyCollectionSubscriptionSnapshotAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemSnapshot> snapshotItems,
        string? title = null,
        DateTimeOffset? attemptedAtUtc = null)
    {
        if (subscriptionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(subscriptionId));
        ArgumentNullException.ThrowIfNull(snapshotItems);
        var snapshot = CollectionSnapshot.Create(snapshotItems);
        var attemptedAt = (attemptedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        return WithConnectionAsync(async () =>
        {
            using var transaction = _connection.BeginTransaction();
            var subscription = await Subscriptions.ReadAsync(subscriptionId, transaction)
                ?? throw new KeyNotFoundException($"Collection subscription {subscriptionId} does not exist.");
            var changes = snapshot.CompareWith(subscription.Items, isBaseline: false);
            await new CollectionItemWriter(transaction).ApplyAsync(subscriptionId, changes, attemptedAt);

            var refreshedTitle = string.IsNullOrWhiteSpace(title) ? subscription.Title : title.Trim();
            using (var update = _connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE collection_subscriptions
                    SET title = $title,
                        last_attempt_utc = $lastAttemptUtc,
                        last_success_utc = $lastSuccessUtc,
                        next_check_utc = $nextCheckUtc,
                        failure_message = '',
                        updated_at_utc = $updatedAtUtc
                    WHERE id = $id
                    """;
                update.Parameters.AddWithValue("$title", refreshedTitle);
                update.Parameters.AddWithValue("$lastAttemptUtc", FormatCollectionDate(attemptedAt));
                update.Parameters.AddWithValue("$lastSuccessUtc", FormatCollectionDate(attemptedAt));
                update.Parameters.AddWithValue(
                    "$nextCheckUtc",
                    ToCollectionDbValue(CollectionSubscriptionPolicy.CalculateNextCheckUtc(
                        subscription.AutoCheckEnabled,
                        attemptedAt,
                        subscription.CheckInterval)));
                update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDate(attemptedAt));
                update.Parameters.AddWithValue("$id", subscriptionId);
                await update.ExecuteNonQueryAsync();
            }

            transaction.Commit();
            var stored = await Subscriptions.ReadAsync(subscriptionId)
                ?? throw new InvalidOperationException("The refreshed collection subscription could not be read.");
            return new CollectionSubscriptionRefreshResult
            {
                Subscription = stored,
                NewItems = stored.Items.Where(item => changes.NewKeys.Contains(item.EntryKey)).ToList()
            };
        });
    }

    public Task<CollectionSubscription> RecordCollectionSubscriptionRefreshFailureAsync(
        long subscriptionId,
        string failureMessage,
        DateTimeOffset? attemptedAtUtc = null)
    {
        if (subscriptionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(subscriptionId));
        var attemptedAt = (attemptedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var normalizedFailure = (failureMessage ?? "").Trim();

        return WithConnectionAsync(async () =>
        {
            var subscription = await Subscriptions.ReadAsync(subscriptionId, includeItems: false)
                ?? throw new KeyNotFoundException($"Collection subscription {subscriptionId} does not exist.");
            using var update = _connection.CreateCommand();
            update.CommandText = """
                UPDATE collection_subscriptions
                SET last_attempt_utc = $lastAttemptUtc,
                    next_check_utc = $nextCheckUtc,
                    failure_message = $failureMessage,
                    updated_at_utc = $updatedAtUtc
                WHERE id = $id
                """;
            update.Parameters.AddWithValue("$lastAttemptUtc", FormatCollectionDate(attemptedAt));
            update.Parameters.AddWithValue(
                "$nextCheckUtc",
                ToCollectionDbValue(CollectionSubscriptionPolicy.CalculateNextCheckUtc(
                    subscription.AutoCheckEnabled,
                    attemptedAt,
                    subscription.CheckInterval)));
            update.Parameters.AddWithValue("$failureMessage", normalizedFailure);
            update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDate(attemptedAt));
            update.Parameters.AddWithValue("$id", subscriptionId);
            await update.ExecuteNonQueryAsync();
            return await Subscriptions.ReadAsync(subscriptionId)
                ?? throw new InvalidOperationException("The failed collection subscription refresh could not be read.");
        });
    }

    public Task<CollectionSubscription> UpdateCollectionSubscriptionAsync(CollectionSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (subscription.Id <= 0)
            throw new ArgumentOutOfRangeException(nameof(subscription), "A persisted subscription id is required.");
        var normalized = CollectionSubscriptionPolicy.NormalizeSettings(subscription);

        return WithConnectionAsync(async () =>
        {
            var existing = await Subscriptions.ReadAsync(normalized.Id, includeItems: false)
                ?? throw new KeyNotFoundException($"Collection subscription {normalized.Id} does not exist.");
            var collision = await Subscriptions.ReadByKeyAsync(normalized.CanonicalKey, includeItems: false);
            if (collision is not null && collision.Id != normalized.Id)
                throw new InvalidOperationException("Another collection subscription already uses this canonical key.");

            var now = DateTimeOffset.UtcNow;
            var nextCheck = CollectionSubscriptionPolicy.ResolveSettingsChange(normalized, existing, now);
            await WriteCollectionSubscriptionSettingsCoreAsync(normalized, nextCheck, now);
            return await Subscriptions.ReadAsync(normalized.Id)
                ?? throw new InvalidOperationException("The updated collection subscription could not be read.");
        });
    }

    public Task<CollectionSubscription> UpdateCollectionSubscriptionSettingsAsync(CollectionSubscription subscription)
        => UpdateCollectionSubscriptionAsync(subscription);

    public Task<int> UpdateCollectionSubscriptionItemStatesAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> updates,
        DateTimeOffset? changedAtUtc = null)
    {
        if (subscriptionId <= 0)
            throw new ArgumentOutOfRangeException(nameof(subscriptionId));
        ArgumentNullException.ThrowIfNull(updates);
        var normalizedUpdates = CollectionSubscriptionPolicy.NormalizeStateUpdates(updates);
        if (normalizedUpdates.Count == 0)
            return Task.FromResult(0);
        var changedAt = (changedAtUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        return WithConnectionAsync(async () =>
        {
            using var transaction = _connection.BeginTransaction();
            var affected = await new CollectionItemWriter(transaction)
                .UpdateStatesAsync(subscriptionId, normalizedUpdates, changedAt);
            transaction.Commit();
            return affected;
        });
    }

    public Task<int> UpdateCollectionSubscriptionItemStateAsync(
        long subscriptionId,
        string entryKey,
        CollectionSubscriptionItemState state,
        string? taskId = null,
        DateTimeOffset? changedAtUtc = null,
        string? expectedTaskId = null)
        => UpdateCollectionSubscriptionItemStatesAsync(
            subscriptionId,
            [new CollectionSubscriptionItemStateUpdate
            {
                EntryKey = entryKey,
                State = state,
                TaskId = taskId,
                ExpectedTaskId = expectedTaskId
            }],
            changedAtUtc);

    public Task<bool> DeleteCollectionSubscriptionAsync(long subscriptionId)
    {
        if (subscriptionId <= 0)
            return Task.FromResult(false);

        return WithConnectionAsync(async () =>
        {
            using var transaction = _connection.BeginTransaction();
            using (var deleteItems = _connection.CreateCommand())
            {
                deleteItems.Transaction = transaction;
                deleteItems.CommandText = "DELETE FROM collection_subscription_items WHERE subscription_id = $id";
                deleteItems.Parameters.AddWithValue("$id", subscriptionId);
                await deleteItems.ExecuteNonQueryAsync();
            }

            int deleted;
            using (var deleteSubscription = _connection.CreateCommand())
            {
                deleteSubscription.Transaction = transaction;
                deleteSubscription.CommandText = "DELETE FROM collection_subscriptions WHERE id = $id";
                deleteSubscription.Parameters.AddWithValue("$id", subscriptionId);
                deleted = await deleteSubscription.ExecuteNonQueryAsync();
            }

            transaction.Commit();
            return deleted > 0;
        });
    }

    private async Task<long?> InsertCollectionSubscriptionCoreAsync(
        CollectionSubscription subscription,
        DateTimeOffset observedAtUtc,
        SqliteTransaction transaction)
    {
        using var insert = _connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO collection_subscriptions (
                canonical_key, source_url, platform, title, output_directory, format, quality,
                subtitle, batch_id, batch_name, auto_check_enabled, check_interval_minutes,
                created_at_utc, updated_at_utc)
            VALUES (
                $canonicalKey, $sourceUrl, $platform, $title, $outputDirectory, $format, $quality,
                $subtitle, $batchId, $batchName, $autoCheckEnabled, $checkIntervalMinutes,
                $createdAtUtc, $updatedAtUtc)
            ON CONFLICT(canonical_key) DO NOTHING
            RETURNING id
            """;
        AddCollectionSubscriptionSettingsParameters(insert, subscription);
        insert.Parameters.AddWithValue("$createdAtUtc", FormatCollectionDate(observedAtUtc));
        insert.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDate(observedAtUtc));
        var result = await insert.ExecuteScalarAsync();
        return result is long id && id > 0 ? id : null;
    }

    private async Task WriteCollectionSubscriptionCoreAsync(
        CollectionSubscription subscription,
        DateTimeOffset lastAttemptUtc,
        DateTimeOffset lastSuccessUtc,
        DateTimeOffset? nextCheckUtc,
        string failureMessage,
        SqliteTransaction transaction)
    {
        using var update = _connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE collection_subscriptions
            SET canonical_key = $canonicalKey,
                source_url = $sourceUrl,
                platform = $platform,
                title = $title,
                output_directory = $outputDirectory,
                format = $format,
                quality = $quality,
                subtitle = $subtitle,
                batch_id = $batchId,
                batch_name = $batchName,
                auto_check_enabled = $autoCheckEnabled,
                check_interval_minutes = $checkIntervalMinutes,
                last_attempt_utc = $lastAttemptUtc,
                last_success_utc = $lastSuccessUtc,
                next_check_utc = $nextCheckUtc,
                failure_message = $failureMessage,
                updated_at_utc = $updatedAtUtc
            WHERE id = $id
            """;
        AddCollectionSubscriptionSettingsParameters(update, subscription);
        update.Parameters.AddWithValue("$lastAttemptUtc", FormatCollectionDate(lastAttemptUtc));
        update.Parameters.AddWithValue("$lastSuccessUtc", FormatCollectionDate(lastSuccessUtc));
        update.Parameters.AddWithValue("$nextCheckUtc", ToCollectionDbValue(nextCheckUtc));
        update.Parameters.AddWithValue("$failureMessage", failureMessage);
        update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDate(lastAttemptUtc));
        update.Parameters.AddWithValue("$id", subscription.Id);
        await update.ExecuteNonQueryAsync();
    }

    private async Task WriteCollectionSubscriptionSettingsCoreAsync(
        CollectionSubscription subscription,
        DateTimeOffset? nextCheckUtc,
        DateTimeOffset updatedAtUtc)
    {
        using var update = _connection.CreateCommand();
        update.CommandText = """
            UPDATE collection_subscriptions
            SET canonical_key = $canonicalKey,
                source_url = $sourceUrl,
                platform = $platform,
                title = $title,
                output_directory = $outputDirectory,
                format = $format,
                quality = $quality,
                subtitle = $subtitle,
                batch_id = $batchId,
                batch_name = $batchName,
                auto_check_enabled = $autoCheckEnabled,
                check_interval_minutes = $checkIntervalMinutes,
                next_check_utc = $nextCheckUtc,
                updated_at_utc = $updatedAtUtc
            WHERE id = $id
            """;
        AddCollectionSubscriptionSettingsParameters(update, subscription);
        update.Parameters.AddWithValue("$nextCheckUtc", ToCollectionDbValue(nextCheckUtc));
        update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDate(updatedAtUtc));
        update.Parameters.AddWithValue("$id", subscription.Id);
        await update.ExecuteNonQueryAsync();
    }
}
