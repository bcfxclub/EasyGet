using EasyGet.Models;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.CollectionSubscriptionSql;

namespace EasyGet.Services;

/// <summary>Loads full subscriptions or their schedules on the owner's connection and transaction.</summary>
internal sealed class CollectionSubscriptionReader(SqliteConnection connection)
{
    public async Task<List<CollectionSubscription>> ReadAllAsync(
        SqliteTransaction? transaction = null)
    {
        var subscriptions = await ReadSchedulesAsync(transaction);
        foreach (var subscription in subscriptions)
            subscription.Items = await ReadItemsAsync(subscription.Id, transaction);
        return subscriptions;
    }

    public async Task<List<CollectionSubscription>> ReadSchedulesAsync(
        SqliteTransaction? transaction = null)
    {
        var subscriptions = new List<CollectionSubscription>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"SELECT {CollectionSubscriptionColumns} FROM collection_subscriptions ORDER BY title COLLATE NOCASE, id";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                subscriptions.Add(ReadCollectionSubscription(reader));
        }
        return subscriptions;
    }

    public Task<CollectionSubscription?> ReadAsync(
        long subscriptionId,
        SqliteTransaction? transaction = null,
        bool includeItems = true)
        => ReadOneAsync(
            $"SELECT {CollectionSubscriptionColumns} FROM collection_subscriptions WHERE id = $key LIMIT 1",
            subscriptionId, transaction, includeItems);

    public Task<CollectionSubscription?> ReadByKeyAsync(
        string canonicalKey,
        SqliteTransaction? transaction = null,
        bool includeItems = true)
        => ReadOneAsync(
            $"SELECT {CollectionSubscriptionColumns} FROM collection_subscriptions WHERE canonical_key = $key ORDER BY id LIMIT 1",
            canonicalKey, transaction, includeItems);

    private async Task<CollectionSubscription?> ReadOneAsync(
        string sql, object key, SqliteTransaction? transaction, bool includeItems)
    {
        CollectionSubscription? subscription = null;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$key", key);
            using var reader = await command.ExecuteReaderAsync();
            if (await reader.ReadAsync())
                subscription = ReadCollectionSubscription(reader);
        }

        if (includeItems && subscription is not null)
            subscription.Items = await ReadItemsAsync(subscription.Id, transaction);
        return subscription;
    }

    public async Task<List<CollectionSubscriptionItem>> ReadItemsAsync(
        long subscriptionId,
        SqliteTransaction? transaction = null)
    {
        var items = new List<CollectionSubscriptionItem>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {CollectionSubscriptionItemColumns} FROM collection_subscription_items WHERE subscription_id = $subscriptionId ORDER BY local_sequence, position, id";
        command.Parameters.AddWithValue("$subscriptionId", subscriptionId);
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(ReadCollectionSubscriptionItem(reader));
        return items;
    }
}
