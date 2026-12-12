using EasyGet.Models;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.CollectionSubscriptionSql;

namespace EasyGet.Services;

/// <summary>All entry writes belong to the transaction opened by the subscription operation.</summary>
internal sealed class CollectionItemWriter(SqliteTransaction transaction)
{
    private SqliteCommand CreateCommand()
    {
        var connection = transaction.Connection ?? throw new InvalidOperationException("Subscription transaction has ended.");
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        return command;
    }

    public async Task ApplyAsync(long subscriptionId, CollectionSnapshot.Changes changes, DateTimeOffset observedAtUtc)
    {
        var timestamp = FormatCollectionDate(observedAtUtc);
        foreach (var observation in changes.Observations)
        {
            var entry = observation.Entry;
            if (observation.ExistingId is { } existingId)
            {
                using var update = CreateCommand();
                update.CommandText = """
                    UPDATE collection_subscription_items
                    SET entry_id = CASE WHEN $entryId = '' THEN entry_id ELSE $entryId END,
                        url = CASE WHEN $url = '' THEN url ELSE $url END,
                        title = CASE WHEN $title = '' THEN title ELSE $title END,
                        position = $position,
                        is_present = 1,
                        last_seen_utc = $lastSeenUtc,
                        updated_at_utc = $updatedAtUtc
                    WHERE id = $id
                    """;
                update.Parameters.AddWithValue("$entryId", entry.EntryId);
                update.Parameters.AddWithValue("$url", entry.Url);
                update.Parameters.AddWithValue("$title", entry.Title);
                update.Parameters.AddWithValue("$position", entry.Position);
                update.Parameters.AddWithValue("$lastSeenUtc", timestamp);
                update.Parameters.AddWithValue("$updatedAtUtc", timestamp);
                update.Parameters.AddWithValue("$id", existingId);
                await update.ExecuteNonQueryAsync();
                continue;
            }

            using var insert = CreateCommand();
            insert.CommandText = """
                INSERT INTO collection_subscription_items (
                    subscription_id, entry_key, entry_id, url, title, position, local_sequence,
                    state, is_present, first_seen_utc, last_seen_utc, state_changed_utc,
                    updated_at_utc, task_id)
                VALUES (
                    $subscriptionId, $entryKey, $entryId, $url, $title, $position, $localSequence,
                    $state, 1, $firstSeenUtc, $lastSeenUtc, $stateChangedUtc,
                    $updatedAtUtc, '')
                """;
            insert.Parameters.AddWithValue("$subscriptionId", subscriptionId);
            insert.Parameters.AddWithValue("$entryKey", entry.EntryKey);
            insert.Parameters.AddWithValue("$entryId", entry.EntryId);
            insert.Parameters.AddWithValue("$url", entry.Url);
            insert.Parameters.AddWithValue("$title", entry.Title);
            insert.Parameters.AddWithValue("$position", entry.Position);
            insert.Parameters.AddWithValue("$localSequence", observation.LocalSequence);
            insert.Parameters.AddWithValue("$state", changes.InitialState.ToString());
            insert.Parameters.AddWithValue("$firstSeenUtc", timestamp);
            insert.Parameters.AddWithValue("$lastSeenUtc", timestamp);
            insert.Parameters.AddWithValue("$stateChangedUtc", timestamp);
            insert.Parameters.AddWithValue("$updatedAtUtc", timestamp);
            await insert.ExecuteNonQueryAsync();
        }

        foreach (var id in changes.MissingIds)
        {
            using var update = CreateCommand();
            update.CommandText = """
                UPDATE collection_subscription_items
                SET is_present = 0, updated_at_utc = $updatedAtUtc
                WHERE id = $id
                """;
            update.Parameters.AddWithValue("$updatedAtUtc", timestamp);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync();
        }
    }

    public async Task<int> UpdateStatesAsync(
        long subscriptionId,
        IReadOnlyCollection<CollectionSubscriptionItemStateUpdate> updates,
        DateTimeOffset changedAtUtc)
    {
        var affected = 0;
        foreach (var stateUpdate in updates)
        {
            using var update = CreateCommand();
            update.CommandText = """
                UPDATE collection_subscription_items
                SET state_changed_utc = CASE WHEN state <> $state THEN $changedAtUtc ELSE state_changed_utc END,
                    state = $state,
                    task_id = CASE WHEN $replaceTaskId = 1 THEN $taskId ELSE task_id END,
                    updated_at_utc = $changedAtUtc
                WHERE subscription_id = $subscriptionId
                  AND entry_key = $entryKey
                  AND ($hasExpectedTaskId = 0 OR task_id = $expectedTaskId)
                """;
            update.Parameters.AddWithValue("$state", stateUpdate.State.ToString());
            update.Parameters.AddWithValue("$replaceTaskId", stateUpdate.TaskId is null ? 0 : 1);
            update.Parameters.AddWithValue("$taskId", stateUpdate.TaskId ?? "");
            update.Parameters.AddWithValue("$hasExpectedTaskId", stateUpdate.ExpectedTaskId is null ? 0 : 1);
            update.Parameters.AddWithValue("$expectedTaskId", stateUpdate.ExpectedTaskId ?? "");
            update.Parameters.AddWithValue("$changedAtUtc", FormatCollectionDate(changedAtUtc));
            update.Parameters.AddWithValue("$subscriptionId", subscriptionId);
            update.Parameters.AddWithValue("$entryKey", stateUpdate.EntryKey);
            affected += await update.ExecuteNonQueryAsync();
        }

        return affected;
    }
}
