using System.Globalization;
using Microsoft.Data.Sqlite;
using static EasyGet.Services.HistorySqlite;

namespace EasyGet.Services;

/// <summary>Shared projections, parameter bindings and tolerant row mapping for migrations and live queries.</summary>
internal static class CollectionSubscriptionSql
{
    // Keep the ordinals below in sync with these shared SELECT projections.
    public const string CollectionSubscriptionColumns = "id, canonical_key, source_url, platform, title, output_directory, format, quality, subtitle, batch_id, batch_name, auto_check_enabled, check_interval_minutes, last_attempt_utc, last_success_utc, next_check_utc, failure_message, created_at_utc, updated_at_utc";
    public const string CollectionSubscriptionItemColumns = "id, subscription_id, entry_key, entry_id, url, title, position, local_sequence, state, is_present, first_seen_utc, last_seen_utc, state_changed_utc, updated_at_utc, task_id";

    public const string SettingsAssignment = """
        source_url = $sourceUrl, platform = $platform, title = $title,
        output_directory = $outputDirectory, format = $format, quality = $quality,
        subtitle = $subtitle, batch_id = $batchId, batch_name = $batchName,
        auto_check_enabled = $autoCheckEnabled, check_interval_minutes = $checkIntervalMinutes
        """;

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
            ReadNonNegativeInt64(reader, 12),
            1,
            CollectionSubscriptionPolicy.MaximumCheckIntervalMinutes);
        return new CollectionSubscription
        {
            Id = ReadNonNegativeInt64(reader, 0),
            CanonicalKey = ReadString(reader, 1),
            SourceUrl = ReadString(reader, 2),
            Platform = ReadString(reader, 3),
            Title = ReadString(reader, 4),
            OutputDirectory = ReadString(reader, 5),
            Format = ReadString(reader, 6),
            Quality = ReadString(reader, 7),
            Subtitle = ReadString(reader, 8),
            BatchId = ReadString(reader, 9),
            BatchName = ReadString(reader, 10),
            AutoCheckEnabled = ReadNonNegativeInt64(reader, 11) != 0,
            CheckInterval = TimeSpan.FromMinutes(intervalMinutes),
            LastAttemptUtc = ParseCollectionDate(reader, 13),
            LastSuccessUtc = ParseCollectionDate(reader, 14),
            NextCheckUtc = ParseCollectionDate(reader, 15),
            FailureMessage = ReadString(reader, 16),
            CreatedAtUtc = ParseCollectionDate(reader, 17) ?? DateTimeOffset.MinValue,
            UpdatedAtUtc = ParseCollectionDate(reader, 18) ?? DateTimeOffset.MinValue
        };
    }

    public static CollectionSubscriptionItem ReadCollectionSubscriptionItem(SqliteDataReader reader)
        => new()
        {
            Id = ReadNonNegativeInt64(reader, 0),
            SubscriptionId = ReadNonNegativeInt64(reader, 1),
            EntryKey = ReadString(reader, 2),
            EntryId = ReadString(reader, 3),
            Url = ReadString(reader, 4),
            Title = ReadString(reader, 5),
            Position = (int)Math.Min(int.MaxValue, ReadNonNegativeInt64(reader, 6)),
            LocalSequence = (int)Math.Min(int.MaxValue, ReadNonNegativeInt64(reader, 7)),
            State = ParseCollectionItemState(ReadString(reader, 8)),
            IsPresent = ReadNonNegativeInt64(reader, 9) != 0,
            FirstSeenUtc = ParseCollectionDate(reader, 10) ?? DateTimeOffset.MinValue,
            LastSeenUtc = ParseCollectionDate(reader, 11) ?? DateTimeOffset.MinValue,
            StateChangedUtc = ParseCollectionDate(reader, 12) ?? DateTimeOffset.MinValue,
            UpdatedAtUtc = ParseCollectionDate(reader, 13) ?? DateTimeOffset.MinValue,
            TaskId = ReadString(reader, 14)
        };

    public static string FormatCollectionDate(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string FormatCollectionDateOrEmpty(DateTimeOffset value)
        => value == default ? "" : FormatCollectionDate(value);

    public static object ToCollectionDbValue(DateTimeOffset? value)
        => value is null ? DBNull.Value : FormatCollectionDate(value.Value);

    private static DateTimeOffset? ParseCollectionDate(SqliteDataReader reader, int ordinal)
    {
        var value = ReadString(reader, ordinal);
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
