using System.Globalization;
using System.Text.Json;
using static EasyGet.Services.MediaJson;

namespace EasyGet.Services;

/// <summary>Decodes the sidecar JSON-lines protocol independently of task state and process execution.</summary>
internal static class DouyinSidecarMessageParser
{
    internal static bool TryParse(string line, out DouyinSidecarMessage message)
    {
        var rawLine = line.Trim();
        message = new DouyinSidecarMessage
        {
            RawLine = rawLine
        };

        if (!rawLine.StartsWith('{'))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(rawLine);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var eventName = SelectFirstNonEmpty(
                GetOptionalString(root, "event"),
                GetOptionalString(root, "type"),
                GetOptionalString(root, "status"));
            var kind = ParseEventKind(eventName);

            var summary = GetOptionalObject(root, "summary") ?? root;
            var progress = GetOptionalObject(root, "progress") ?? root;
            var details = GetOptionalObject(root, "details") ?? GetOptionalObject(summary, "details");
            var counts = details.HasValue
                ? GetOptionalObject(details.Value, "counts")
                : null;

            if (kind == DouyinSidecarEventKind.Unknown && HasProgressFields(progress))
                kind = DouyinSidecarEventKind.Progress;

            message.Kind = kind;
            message.Message = GetString(summary, root, "message", "detail");
            message.Error = GetString(summary, root, "error", "reason");
            message.Title = GetString(summary, root, "title");
            message.Platform = GetString(summary, root, "platform", "extractor", "extractor_key");
            message.DurationSeconds = GetDouble(summary, root, "duration_seconds", "duration");
            message.ThumbnailUrl = GetString(summary, root, "thumbnail_url", "thumbnail");
            message.FileSizeBytes = GetInt64(summary, root, "file_size_bytes", "file_size", "filesize");
            message.OutputFilePath = GetString(summary, root, "output_file_path", "output_path", "file_path");
            message.OutputFilePaths = GetStringList(details, summary, root, "output_files");
            message.ManifestPath = SelectFirstNonEmpty(
                details.HasValue ? GetOptionalString(details.Value, "manifest_path") : "",
                GetString(summary, root, "manifest_path"));
            message.Percent = GetDouble(progress, root, "percent", "percentage");
            message.SpeedBytesPerSecond = GetDouble(progress, root, "speed_bytes_per_sec", "speed_bytes_per_second", "speed");
            message.EtaSeconds = GetDouble(progress, root, "eta_seconds", "eta");
            message.DownloadedBytes = GetInt64(progress, root, "downloaded_bytes", "downloaded");
            message.TotalBytes = GetInt64(progress, root, "total_bytes", "total");
            message.SuccessCount = GetInt32(counts, summary, root, "success_count", "success", "succeeded");
            message.FailedCount = GetInt32(counts, summary, root, "failed_count", "failed", "failure_count");
            message.SkippedCount = GetInt32(counts, summary, root, "skipped_count", "skipped", "skip_count");
            if (details.HasValue)
            {
                message.IsDiscovery = string.Equals(
                    GetOptionalString(details.Value, "kind"),
                    "discovery",
                    StringComparison.OrdinalIgnoreCase);
                message.DiscoveryType = GetOptionalString(details.Value, "discovery_type");
                message.DiscoveryKeyword = GetOptionalString(details.Value, "keyword");
                message.DiscoveryLimit = GetOptionalInt32(details.Value, "limit");
                message.DiscoverySearchMax = GetOptionalInt32(details.Value, "search_max");
                message.DiscoveryItemCount = GetOptionalInt32(details.Value, "item_count");
                message.DiscoveryItems = GetDiscoveryItems(details.Value);
                message.SelfTestImportsOk = GetOptionalBool(details.Value, "imports_ok");
                message.SelfTestCheckedModules = ReadStrings(details.Value, "checked_modules");
                message.SelfTestFailedModules = ReadStrings(details.Value, "failed_modules");
                message.AuthorSummaries = GetAuthorSummaries(details.Value);
                message.TranscriptFileCount = GetOptionalInt32(details.Value, "transcript_file_count");
                if (GetOptionalObject(details.Value, "database") is { } database)
                {
                    message.DatabaseEnabled = GetOptionalBool(database, "enabled");
                    message.DatabasePath = GetOptionalString(database, "path");
                    message.DatabaseExists = GetOptionalBool(database, "exists");
                }

                if (GetOptionalObject(details.Value, "live_room") is { } liveRoom)
                {
                    message.LiveRoomTitle = GetOptionalString(liveRoom, "title");
                    message.LiveAuthorName = GetOptionalString(liveRoom, "author_name");
                    message.LiveRoomStatus = GetOptionalInt32(liveRoom, "status");
                    message.LiveRoomStatusText = GetOptionalString(liveRoom, "status_text");
                }
            }

            return message.Kind != DouyinSidecarEventKind.Unknown;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DouyinSidecarEventKind ParseEventKind(string value) => value.Trim().ToLowerInvariant() switch
    {
        "progress" or "download_progress" or "downloading" => DouyinSidecarEventKind.Progress,
        "success" or "completed" or "complete" or "done" or "ok" => DouyinSidecarEventKind.Success,
        "failed" or "failure" or "error" => DouyinSidecarEventKind.Failed,
        "cancelled" or "canceled" or "cancel" => DouyinSidecarEventKind.Cancelled,
        "log" or "message" => DouyinSidecarEventKind.Log,
        _ => DouyinSidecarEventKind.Unknown
    };

    private static bool HasProgressFields(JsonElement element)
        => HasProperty(element, "percent")
           || HasProperty(element, "percentage")
           || HasProperty(element, "downloaded_bytes")
           || HasProperty(element, "total_bytes");

    private static bool HasProperty(JsonElement element, string name)
        => element.Field(name).ValueKind != JsonValueKind.Undefined;

    private static JsonElement? GetOptionalObject(JsonElement element, string name)
        => element.Field(name) is { ValueKind: JsonValueKind.Object } value ? value : null;

    private static List<string> GetStringList(JsonElement? primary, JsonElement secondary, JsonElement root, string name)
    {
        if (primary.HasValue && ReadStrings(primary.Value, name) is { Count: > 0 } preferred)
            return preferred;
        return ReadStrings(secondary, name) is { Count: > 0 } values ? values : ReadStrings(root, name);
    }

    private static IReadOnlyList<DouyinDiscoveryItem> GetDiscoveryItems(JsonElement details)
        => details.Objects("items").Select(item => new DouyinDiscoveryItem(
            Word: GetOptionalString(item, "word"),
            HotValue: GetOptionalInt64(item, "hot_value"),
            Position: GetOptionalInt32(item, "position"),
            AwemeId: GetOptionalString(item, "aweme_id"),
            Description: GetOptionalString(item, "desc"),
            AuthorNickname: GetOptionalString(item, "author_nickname"),
            SecUid: GetOptionalString(item, "sec_uid"),
            Url: GetOptionalString(item, "url"))).ToArray();

    private static IReadOnlyList<DouyinManifestAuthorSummary> GetAuthorSummaries(JsonElement details)
        => details.Objects("author_summaries")
            .Select(a => new DouyinManifestAuthorSummary(GetOptionalString(a, "author_name").Trim(),
                GetOptionalInt32(a, "work_count") ?? 0))
            .Where(a => a.AuthorName.Length > 0 && a.WorkCount > 0).ToArray();

    // Search every alias in the nested object before falling back to the root.
    private static T First<T>(JsonElement primary, JsonElement fallback, string[] names,
        Func<JsonElement, string, T> read, T missing)
    {
        foreach (var name in names)
        {
            var value = read(primary, name);
            if (value != null && (value is not string text || !string.IsNullOrWhiteSpace(text)))
                return value;
        }
        return fallback.ValueKind != JsonValueKind.Object || fallback.Equals(primary)
            ? missing : First(fallback, default, names, read, missing);
    }

    private static string GetString(JsonElement primary, JsonElement fallback, params string[] names)
        => First(primary, fallback, names, GetOptionalString, "");

    private static double? GetDouble(JsonElement primary, JsonElement fallback, params string[] names)
        => First<double?>(primary, fallback, names, GetOptionalDouble, null);

    private static long? GetInt64(JsonElement primary, JsonElement fallback, params string[] names)
        => First<long?>(primary, fallback, names, GetOptionalInt64, null);

    private static int? GetInt32(JsonElement? primary, JsonElement secondary, JsonElement root, params string[] names)
        => ToInt32(GetInt64(primary ?? default, secondary, names) ?? GetInt64(root, default, names));

    private static int? GetOptionalInt32(JsonElement element, string name)
        => ToInt32(GetOptionalInt64(element, name));

    private static int? ToInt32(long? value)
        => value is { } n ? (int)Math.Clamp(n, int.MinValue, int.MaxValue) : null;

    private static bool? GetOptionalBool(JsonElement element, string name)
        => element.Field(name) switch
        {
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            { ValueKind: JsonValueKind.String } text when bool.TryParse(text.GetString(), out var value) => value,
            _ => null
        };

    private static double? GetOptionalDouble(JsonElement element, string name)
        => element.Field(name) switch
        {
            { ValueKind: JsonValueKind.Number } n when n.TryGetDouble(out var number) => number,
            { ValueKind: JsonValueKind.String } s when double.TryParse(s.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var number) => number,
            _ => null
        };

    private static long? GetOptionalInt64(JsonElement element, string name)
        => element.Field(name) switch
        {
            { ValueKind: JsonValueKind.Number } n when n.TryGetInt64(out var integer) => integer,
            { ValueKind: JsonValueKind.Number } n when n.TryGetDouble(out var d)
                && d is >= long.MinValue and <= long.MaxValue => (long)d,
            { ValueKind: JsonValueKind.String } s when long.TryParse(s.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var integer) => integer,
            _ => null
        };

    private static string SelectFirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
}
