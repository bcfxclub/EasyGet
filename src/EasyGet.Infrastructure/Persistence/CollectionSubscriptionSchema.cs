using System.Globalization;
using EasyGet.Models;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.HistorySqlite;
using static EasyGet.Services.CollectionSubscriptionSql;

namespace EasyGet.Services;

/// <summary>Installs and repairs the subscription schema in one startup transaction.</summary>
internal sealed class CollectionSubscriptionSchema(SqliteConnection connection)
{
    public void Initialize()
    {
        using var transaction = connection.BeginTransaction();
        using (var subscriptions = connection.CreateCommand())
        {
            subscriptions.Transaction = transaction;
            subscriptions.CommandText = """
                CREATE TABLE IF NOT EXISTS collection_subscriptions (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    canonical_key TEXT NOT NULL DEFAULT '',
                    source_url TEXT NOT NULL DEFAULT '',
                    platform TEXT NOT NULL DEFAULT '',
                    title TEXT NOT NULL DEFAULT '',
                    output_directory TEXT NOT NULL DEFAULT '',
                    format TEXT NOT NULL DEFAULT 'mp4',
                    quality TEXT NOT NULL DEFAULT 'best',
                    subtitle TEXT NOT NULL DEFAULT 'none',
                    batch_id TEXT NOT NULL DEFAULT '',
                    batch_name TEXT NOT NULL DEFAULT '',
                    auto_check_enabled INTEGER NOT NULL DEFAULT 1,
                    check_interval_minutes INTEGER NOT NULL DEFAULT 1440,
                    last_attempt_utc TEXT,
                    last_success_utc TEXT,
                    next_check_utc TEXT,
                    failure_message TEXT NOT NULL DEFAULT '',
                    created_at_utc TEXT NOT NULL DEFAULT '',
                    updated_at_utc TEXT NOT NULL DEFAULT ''
                )
                """;
            subscriptions.ExecuteNonQuery();
        }

        using (var items = connection.CreateCommand())
        {
            items.Transaction = transaction;
            items.CommandText = """
                CREATE TABLE IF NOT EXISTS collection_subscription_items (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    subscription_id INTEGER NOT NULL DEFAULT 0,
                    entry_key TEXT NOT NULL DEFAULT '',
                    entry_id TEXT NOT NULL DEFAULT '',
                    url TEXT NOT NULL DEFAULT '',
                    title TEXT NOT NULL DEFAULT '',
                    position INTEGER NOT NULL DEFAULT 0,
                    local_sequence INTEGER NOT NULL DEFAULT 0,
                    state TEXT NOT NULL DEFAULT 'Known',
                    is_present INTEGER NOT NULL DEFAULT 1,
                    first_seen_utc TEXT NOT NULL DEFAULT '',
                    last_seen_utc TEXT NOT NULL DEFAULT '',
                    state_changed_utc TEXT NOT NULL DEFAULT '',
                    updated_at_utc TEXT NOT NULL DEFAULT '',
                    task_id TEXT NOT NULL DEFAULT ''
                )
                """;
            items.ExecuteNonQuery();
        }

        EnsureCollectionSubscriptionColumns(transaction);
        if (RequiresCollectionKeyMigration(transaction))
        {
            using (var dropLegacyIndexes = connection.CreateCommand())
            {
                dropLegacyIndexes.Transaction = transaction;
                dropLegacyIndexes.CommandText = """
                    DROP INDEX IF EXISTS idx_collection_subscriptions_canonical_key;
                    DROP INDEX IF EXISTS idx_collection_subscription_items_key;
                    """;
                dropLegacyIndexes.ExecuteNonQuery();
            }

            NormalizeLegacyCollectionKeys(transaction);
            MergeDuplicateCollectionSubscriptions(transaction);
            MergeDuplicateCollectionItems(transaction);

            using var uniqueIndexes = connection.CreateCommand();
            uniqueIndexes.Transaction = transaction;
            uniqueIndexes.CommandText = """
                CREATE UNIQUE INDEX idx_collection_subscriptions_canonical_key
                ON collection_subscriptions (canonical_key);
                CREATE UNIQUE INDEX idx_collection_subscription_items_key
                ON collection_subscription_items (subscription_id, entry_key);
                """;
            uniqueIndexes.ExecuteNonQuery();
        }

        using var indexes = connection.CreateCommand();
        indexes.Transaction = transaction;
        indexes.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_collection_subscriptions_due
            ON collection_subscriptions (auto_check_enabled, next_check_utc);
            CREATE INDEX IF NOT EXISTS idx_collection_subscription_items_pending
            ON collection_subscription_items (subscription_id, is_present, state);
            """;
        indexes.ExecuteNonQuery();
        transaction.Commit();
    }

    private bool RequiresCollectionKeyMigration(SqliteTransaction transaction)
    {
        if (!HasCollectionKeyIndex(transaction, "collection_subscriptions",
                "idx_collection_subscriptions_canonical_key", ["canonical_key"])
            || !HasCollectionKeyIndex(transaction, "collection_subscription_items",
                "idx_collection_subscription_items_key", ["subscription_id", "entry_key"]))
        {
            return true;
        }

        // Valid unique indexes already guarantee there are no duplicate normalized
        // keys. Only legacy blank or untrimmed keys still require the merge pass.
        using var invalidKeys = connection.CreateCommand();
        invalidKeys.Transaction = transaction;
        invalidKeys.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM collection_subscriptions
                WHERE canonical_key IS NULL OR TRIM(canonical_key) = ''
                   OR canonical_key <> TRIM(canonical_key)
            ) OR EXISTS (
                SELECT 1 FROM collection_subscription_items
                WHERE entry_key IS NULL OR TRIM(entry_key) = ''
                   OR entry_key <> TRIM(entry_key)
            )
            """;
        return Convert.ToInt64(invalidKeys.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    private bool HasCollectionKeyIndex(
        SqliteTransaction transaction,
        string tableName,
        string indexName,
        IReadOnlyList<string> expectedColumns)
    {
        using (var index = connection.CreateCommand())
        {
            index.Transaction = transaction;
            index.CommandText = """
                SELECT 1 FROM pragma_index_list($tableName)
                WHERE name = $indexName AND "unique" = 1 AND partial = 0
                """;
            index.Parameters.AddWithValue("$tableName", tableName);
            index.Parameters.AddWithValue("$indexName", indexName);
            if (index.ExecuteScalar() is null)
                return false;
        }

        using var columns = connection.CreateCommand();
        columns.Transaction = transaction;
        columns.CommandText = """
            SELECT name, coll FROM pragma_index_xinfo($indexName)
            WHERE key = 1 ORDER BY seqno
            """;
        columns.Parameters.AddWithValue("$indexName", indexName);
        using var reader = columns.ExecuteReader();
        foreach (var expectedColumn in expectedColumns)
        {
            if (!reader.Read()
                || !string.Equals(ReadString(reader, 0), expectedColumn, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ReadString(reader, 1), "BINARY", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return !reader.Read();
    }

    private void EnsureCollectionSubscriptionColumns(SqliteTransaction transaction)
    {
        EnsureTableColumns(connection, "collection_subscriptions", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["canonical_key"] = "TEXT NOT NULL DEFAULT ''",
            ["source_url"] = "TEXT NOT NULL DEFAULT ''",
            ["platform"] = "TEXT NOT NULL DEFAULT ''",
            ["title"] = "TEXT NOT NULL DEFAULT ''",
            ["output_directory"] = "TEXT NOT NULL DEFAULT ''",
            ["format"] = "TEXT NOT NULL DEFAULT 'mp4'",
            ["quality"] = "TEXT NOT NULL DEFAULT 'best'",
            ["subtitle"] = "TEXT NOT NULL DEFAULT 'none'",
            ["batch_id"] = "TEXT NOT NULL DEFAULT ''",
            ["batch_name"] = "TEXT NOT NULL DEFAULT ''",
            ["auto_check_enabled"] = "INTEGER NOT NULL DEFAULT 1",
            ["check_interval_minutes"] = "INTEGER NOT NULL DEFAULT 1440",
            ["last_attempt_utc"] = "TEXT",
            ["last_success_utc"] = "TEXT",
            ["next_check_utc"] = "TEXT",
            ["failure_message"] = "TEXT NOT NULL DEFAULT ''",
            ["created_at_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["updated_at_utc"] = "TEXT NOT NULL DEFAULT ''"
        }, transaction);

        EnsureTableColumns(connection, "collection_subscription_items", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["subscription_id"] = "INTEGER NOT NULL DEFAULT 0",
            ["entry_key"] = "TEXT NOT NULL DEFAULT ''",
            ["entry_id"] = "TEXT NOT NULL DEFAULT ''",
            ["url"] = "TEXT NOT NULL DEFAULT ''",
            ["title"] = "TEXT NOT NULL DEFAULT ''",
            ["position"] = "INTEGER NOT NULL DEFAULT 0",
            ["local_sequence"] = "INTEGER NOT NULL DEFAULT 0",
            ["state"] = "TEXT NOT NULL DEFAULT 'Known'",
            ["is_present"] = "INTEGER NOT NULL DEFAULT 1",
            ["first_seen_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["last_seen_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["state_changed_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["updated_at_utc"] = "TEXT NOT NULL DEFAULT ''",
            ["task_id"] = "TEXT NOT NULL DEFAULT ''"
        }, transaction);
    }

    private void NormalizeLegacyCollectionKeys(SqliteTransaction transaction)
    {
        using var normalize = connection.CreateCommand();
        normalize.Transaction = transaction;
        normalize.CommandText = """
            UPDATE collection_subscriptions
            SET canonical_key = CASE
                WHEN TRIM(COALESCE(canonical_key, '')) = '' THEN 'legacy:subscription:' || id
                ELSE TRIM(canonical_key)
            END;
            UPDATE collection_subscription_items
            SET entry_key = CASE
                WHEN TRIM(COALESCE(entry_key, '')) = '' THEN 'legacy:item:' || id
                ELSE TRIM(entry_key)
            END;
            """;
        normalize.ExecuteNonQuery();
    }

    private void MergeDuplicateCollectionSubscriptions(SqliteTransaction transaction)
    {
        var duplicateKeys = new List<string>();
        using (var duplicates = connection.CreateCommand())
        {
            duplicates.Transaction = transaction;
            duplicates.CommandText = """
                SELECT canonical_key
                FROM collection_subscriptions
                GROUP BY canonical_key
                HAVING COUNT(*) > 1
                """;
            using var reader = duplicates.ExecuteReader();
            while (reader.Read())
                duplicateKeys.Add(ReadString(reader, 0));
        }

        foreach (var canonicalKey in duplicateKeys)
        {
            var rows = new List<CollectionSubscription>();
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = $"SELECT {CollectionSubscriptionColumns} FROM collection_subscriptions WHERE canonical_key = $canonicalKey";
                read.Parameters.AddWithValue("$canonicalKey", canonicalKey);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                    rows.Add(ReadCollectionSubscription(reader));
            }

            var ordered = rows
                .OrderByDescending(row => row.UpdatedAtUtc)
                .ThenByDescending(row => row.LastSuccessUtc)
                .ThenByDescending(row => row.Id)
                .ToList();
            var keeper = ordered[0];
            keeper.SourceUrl = FirstNonEmptyCollectionValue(ordered, row => row.SourceUrl);
            keeper.Platform = FirstNonEmptyCollectionValue(ordered, row => row.Platform);
            keeper.Title = FirstNonEmptyCollectionValue(ordered, row => row.Title);
            keeper.OutputDirectory = FirstNonEmptyCollectionValue(ordered, row => row.OutputDirectory);
            keeper.Format = FirstNonEmptyCollectionValue(ordered, row => row.Format, "mp4");
            keeper.Quality = FirstNonEmptyCollectionValue(ordered, row => row.Quality, "best");
            keeper.Subtitle = FirstNonEmptyCollectionValue(ordered, row => row.Subtitle, "none");
            keeper.BatchId = FirstNonEmptyCollectionValue(ordered, row => row.BatchId);
            keeper.BatchName = FirstNonEmptyCollectionValue(ordered, row => row.BatchName);
            keeper.LastAttemptUtc = ordered.Max(row => row.LastAttemptUtc);
            keeper.LastSuccessUtc = ordered.Max(row => row.LastSuccessUtc);
            keeper.NextCheckUtc = ordered.Max(row => row.NextCheckUtc);
            keeper.FailureMessage = ordered
                .OrderByDescending(row => row.LastAttemptUtc)
                .Select(row => row.FailureMessage)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
            keeper.CreatedAtUtc = MinNonDefaultCollectionDate(ordered.Select(row => row.CreatedAtUtc));
            keeper.UpdatedAtUtc = ordered.Max(row => row.UpdatedAtUtc);

            foreach (var duplicate in rows.Where(row => row.Id != keeper.Id))
            {
                using (var moveItems = connection.CreateCommand())
                {
                    moveItems.Transaction = transaction;
                    moveItems.CommandText = "UPDATE collection_subscription_items SET subscription_id = $keeperId WHERE subscription_id = $duplicateId";
                    moveItems.Parameters.AddWithValue("$keeperId", keeper.Id);
                    moveItems.Parameters.AddWithValue("$duplicateId", duplicate.Id);
                    moveItems.ExecuteNonQuery();
                }

                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM collection_subscriptions WHERE id = $id";
                delete.Parameters.AddWithValue("$id", duplicate.Id);
                delete.ExecuteNonQuery();
            }

            WriteMergedCollectionSubscription(keeper, transaction);
        }
    }

    private void WriteMergedCollectionSubscription(
        CollectionSubscription subscription,
        SqliteTransaction transaction)
    {
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE collection_subscriptions
            SET source_url = $sourceUrl,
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
                created_at_utc = $createdAtUtc,
                updated_at_utc = $updatedAtUtc
            WHERE id = $id
            """;
        AddCollectionSubscriptionSettingsParameters(update, subscription);
        update.Parameters.AddWithValue("$lastAttemptUtc", ToCollectionDbValue(subscription.LastAttemptUtc));
        update.Parameters.AddWithValue("$lastSuccessUtc", ToCollectionDbValue(subscription.LastSuccessUtc));
        update.Parameters.AddWithValue("$nextCheckUtc", ToCollectionDbValue(subscription.NextCheckUtc));
        update.Parameters.AddWithValue("$failureMessage", subscription.FailureMessage);
        update.Parameters.AddWithValue("$createdAtUtc", FormatCollectionDateOrEmpty(subscription.CreatedAtUtc));
        update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDateOrEmpty(subscription.UpdatedAtUtc));
        update.Parameters.AddWithValue("$id", subscription.Id);
        update.ExecuteNonQuery();
    }

    private void MergeDuplicateCollectionItems(SqliteTransaction transaction)
    {
        var duplicateKeys = new List<(long SubscriptionId, string EntryKey)>();
        using (var duplicates = connection.CreateCommand())
        {
            duplicates.Transaction = transaction;
            duplicates.CommandText = """
                SELECT subscription_id, entry_key
                FROM collection_subscription_items
                GROUP BY subscription_id, entry_key
                HAVING COUNT(*) > 1
                """;
            using var reader = duplicates.ExecuteReader();
            while (reader.Read())
            {
                duplicateKeys.Add((
                    ReadNonNegativeInt64(reader, 0),
                    ReadString(reader, 1)));
            }
        }

        foreach (var duplicateKey in duplicateKeys)
        {
            var rows = new List<CollectionSubscriptionItem>();
            using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = $"SELECT {CollectionSubscriptionItemColumns} FROM collection_subscription_items WHERE subscription_id = $subscriptionId AND entry_key = $entryKey";
                read.Parameters.AddWithValue("$subscriptionId", duplicateKey.SubscriptionId);
                read.Parameters.AddWithValue("$entryKey", duplicateKey.EntryKey);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                    rows.Add(ReadCollectionSubscriptionItem(reader));
            }

            var stateWinner = rows
                .OrderByDescending(row => GetCollectionItemMigrationStatePriority(row.State))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(row.TaskId))
                .ThenByDescending(row => row.StateChangedUtc)
                .ThenByDescending(row => row.Id)
                .First();
            var metadataRows = rows
                .OrderByDescending(row => row.UpdatedAtUtc)
                .ThenByDescending(row => row.Id)
                .ToList();
            var metadataWinner = metadataRows[0];
            var merged = new CollectionSubscriptionItem
            {
                Id = stateWinner.Id,
                SubscriptionId = duplicateKey.SubscriptionId,
                EntryKey = duplicateKey.EntryKey,
                EntryId = FirstNonEmptyCollectionValue(metadataRows, row => row.EntryId),
                Url = FirstNonEmptyCollectionValue(metadataRows, row => row.Url),
                Title = FirstNonEmptyCollectionValue(metadataRows, row => row.Title),
                Position = metadataWinner.Position,
                LocalSequence = rows.Where(row => row.LocalSequence > 0)
                    .Select(row => row.LocalSequence)
                    .DefaultIfEmpty(metadataWinner.LocalSequence)
                    .Min(),
                State = stateWinner.State,
                IsPresent = rows.Any(row => row.IsPresent),
                FirstSeenUtc = MinNonDefaultCollectionDate(rows.Select(row => row.FirstSeenUtc)),
                LastSeenUtc = rows.Max(row => row.LastSeenUtc),
                StateChangedUtc = stateWinner.StateChangedUtc,
                UpdatedAtUtc = rows.Max(row => row.UpdatedAtUtc),
                TaskId = stateWinner.TaskId
            };

            WriteMergedCollectionItem(merged, transaction);
            foreach (var duplicate in rows.Where(row => row.Id != merged.Id))
            {
                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM collection_subscription_items WHERE id = $id";
                delete.Parameters.AddWithValue("$id", duplicate.Id);
                delete.ExecuteNonQuery();
            }
        }
    }

    private void WriteMergedCollectionItem(
        CollectionSubscriptionItem item,
        SqliteTransaction transaction)
    {
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE collection_subscription_items
            SET subscription_id = $subscriptionId,
                entry_key = $entryKey,
                entry_id = $entryId,
                url = $url,
                title = $title,
                position = $position,
                local_sequence = $localSequence,
                state = $state,
                is_present = $isPresent,
                first_seen_utc = $firstSeenUtc,
                last_seen_utc = $lastSeenUtc,
                state_changed_utc = $stateChangedUtc,
                updated_at_utc = $updatedAtUtc,
                task_id = $taskId
            WHERE id = $id
            """;
        update.Parameters.AddWithValue("$subscriptionId", item.SubscriptionId);
        update.Parameters.AddWithValue("$entryKey", item.EntryKey);
        update.Parameters.AddWithValue("$entryId", item.EntryId);
        update.Parameters.AddWithValue("$url", item.Url);
        update.Parameters.AddWithValue("$title", item.Title);
        update.Parameters.AddWithValue("$position", item.Position);
        update.Parameters.AddWithValue("$localSequence", item.LocalSequence);
        update.Parameters.AddWithValue("$state", item.State.ToString());
        update.Parameters.AddWithValue("$isPresent", item.IsPresent ? 1 : 0);
        update.Parameters.AddWithValue("$firstSeenUtc", FormatCollectionDateOrEmpty(item.FirstSeenUtc));
        update.Parameters.AddWithValue("$lastSeenUtc", FormatCollectionDateOrEmpty(item.LastSeenUtc));
        update.Parameters.AddWithValue("$stateChangedUtc", FormatCollectionDateOrEmpty(item.StateChangedUtc));
        update.Parameters.AddWithValue("$updatedAtUtc", FormatCollectionDateOrEmpty(item.UpdatedAtUtc));
        update.Parameters.AddWithValue("$taskId", item.TaskId);
        update.Parameters.AddWithValue("$id", item.Id);
        update.ExecuteNonQuery();
    }

    private static string FirstNonEmptyCollectionValue<T>(
        IEnumerable<T> values,
        Func<T, string> selector,
        string fallback = "")
        => values.Select(selector).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim()
           ?? fallback;

    private static DateTimeOffset MinNonDefaultCollectionDate(IEnumerable<DateTimeOffset> values)
        => values.Where(value => value != default).DefaultIfEmpty(DateTimeOffset.MinValue).Min();

    private static int GetCollectionItemMigrationStatePriority(CollectionSubscriptionItemState state)
        => state switch
        {
            CollectionSubscriptionItemState.Downloaded => 6,
            CollectionSubscriptionItemState.Queued => 5,
            CollectionSubscriptionItemState.Failed => 4,
            CollectionSubscriptionItemState.New => 3,
            CollectionSubscriptionItemState.Ignored => 2,
            _ => 1
        };
}
