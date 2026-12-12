using System.Globalization;
using EasyGet.Models;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.HistorySqlite;

namespace EasyGet.Services;

/// <summary>Shared projections, parameter bindings and tolerant row mapping for migrations and live queries.</summary>
internal static class CollectionSubscriptionSql
{
    public const string CollectionSubscriptionColumns = "id, canonical_key, source_url, platform, title, output_directory, format, quality, subtitle, batch_id, batch_name, auto_check_enabled, check_interval_minutes, last_attempt_utc, last_success_utc, next_check_utc, failure_message, created_at_utc, updated_at_utc";
    public const string CollectionSubscriptionItemColumns = "id, subscription_id, entry_key, entry_id, url, title, position, local_sequence, state, is_present, first_seen_utc, last_seen_utc, state_changed_utc, updated_at_utc, task_id";

    public static void AddCollectionSubscriptionSettingsParameters(
        SqliteCommand command,
        CollectionSubscription subscription)
    {
        command.Parameters.AddWithValue("$canonicalKey", subscription.CanonicalKey);
        command.Parameters.AddWithValue("$sourceUrl", subscription.SourceUrl);
        command.Parameters.AddWithValue("$platform", subscription.Platform);
        command.Parameters.AddWithValue("$title", subscription.Title);
        command.Parameters.AddWithValue("$outputDirectory", subscription.OutputDirectory);
        command.Parameters.AddWithValue("$format", subscription.Format);
        command.Parameters.AddWithValue("$quality", subscription.Quality);
        command.Parameters.AddWithValue("$subtitle", subscription.Subtitle);
        command.Parameters.AddWithValue("$batchId", subscription.BatchId);
        command.Parameters.AddWithValue("$batchName", subscription.BatchName);
        command.Parameters.AddWithValue("$autoCheckEnabled", subscription.AutoCheckEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$checkIntervalMinutes", CollectionSubscriptionPolicy.IntervalMinutes(subscription.CheckInterval));
    }

    public static CollectionSubscription ReadCollectionSubscription(SqliteDataReader reader)
    {
        var intervalMinutes = (int)Math.Clamp(
            ReadNonNegativeInt64(reader, "check_interval_minutes"),
            1,
            CollectionSubscriptionPolicy.MaximumCheckIntervalMinutes);
        return new CollectionSubscription
        {
            Id = ReadNonNegativeInt64(reader, "id"),
            CanonicalKey = ReadString(reader, "canonical_key"),
            SourceUrl = ReadString(reader, "source_url"),
            Platform = ReadString(reader, "platform"),
            Title = ReadString(reader, "title"),
            OutputDirectory = ReadString(reader, "output_directory"),
            Format = ReadString(reader, "format"),
            Quality = ReadString(reader, "quality"),
            Subtitle = ReadString(reader, "subtitle"),
            BatchId = ReadString(reader, "batch_id"),
            BatchName = ReadString(reader, "batch_name"),
            AutoCheckEnabled = ReadNonNegativeInt64(reader, "auto_check_enabled") != 0,
            CheckInterval = TimeSpan.FromMinutes(intervalMinutes),
            LastAttemptUtc = ParseCollectionDate(reader, "last_attempt_utc"),
            LastSuccessUtc = ParseCollectionDate(reader, "last_success_utc"),
            NextCheckUtc = ParseCollectionDate(reader, "next_check_utc"),
            FailureMessage = ReadString(reader, "failure_message"),
            CreatedAtUtc = ParseCollectionDate(reader, "created_at_utc") ?? DateTimeOffset.MinValue,
            UpdatedAtUtc = ParseCollectionDate(reader, "updated_at_utc") ?? DateTimeOffset.MinValue
        };
    }

    public static CollectionSubscriptionItem ReadCollectionSubscriptionItem(SqliteDataReader reader)
        => new()
        {
            Id = ReadNonNegativeInt64(reader, "id"),
            SubscriptionId = ReadNonNegativeInt64(reader, "subscription_id"),
            EntryKey = ReadString(reader, "entry_key"),
            EntryId = ReadString(reader, "entry_id"),
            Url = ReadString(reader, "url"),
            Title = ReadString(reader, "title"),
            Position = (int)Math.Min(int.MaxValue, ReadNonNegativeInt64(reader, "position")),
            LocalSequence = (int)Math.Min(int.MaxValue, ReadNonNegativeInt64(reader, "local_sequence")),
            State = ParseCollectionItemState(ReadString(reader, "state")),
            IsPresent = ReadNonNegativeInt64(reader, "is_present") != 0,
            FirstSeenUtc = ParseCollectionDate(reader, "first_seen_utc") ?? DateTimeOffset.MinValue,
            LastSeenUtc = ParseCollectionDate(reader, "last_seen_utc") ?? DateTimeOffset.MinValue,
            StateChangedUtc = ParseCollectionDate(reader, "state_changed_utc") ?? DateTimeOffset.MinValue,
            UpdatedAtUtc = ParseCollectionDate(reader, "updated_at_utc") ?? DateTimeOffset.MinValue,
            TaskId = ReadString(reader, "task_id")
        };

    public static string FormatCollectionDate(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string FormatCollectionDateOrEmpty(DateTimeOffset value)
        => value == default ? "" : FormatCollectionDate(value);

    public static object ToCollectionDbValue(DateTimeOffset? value)
        => value is null ? DBNull.Value : FormatCollectionDate(value.Value);

    private static DateTimeOffset? ParseCollectionDate(SqliteDataReader reader, string columnName)
    {
        var value = ReadString(reader, columnName);
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static CollectionSubscriptionItemState ParseCollectionItemState(string value)
        => Enum.TryParse<CollectionSubscriptionItemState>(value, true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : CollectionSubscriptionItemState.Known;
}
