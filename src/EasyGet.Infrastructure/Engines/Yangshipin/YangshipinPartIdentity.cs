using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyGet.Services;

internal static class YangshipinPartIdentity
{
    internal const string MetaSuffix = ".meta.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string GetMetaPath(string temporaryPath)
        => $"{temporaryPath}{MetaSuffix}";

    internal static long PreparePartFile(string temporaryPath, string videoId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        if (!File.Exists(temporaryPath))
        {
            TryDelete(GetMetaPath(temporaryPath));
            return 0;
        }

        if (!TryReadMeta(temporaryPath, out var meta)
            || !string.Equals(meta.VideoId, videoId, StringComparison.Ordinal))
        {
            File.Delete(temporaryPath);
            TryDelete(GetMetaPath(temporaryPath));
            return 0;
        }

        return new FileInfo(temporaryPath).Length;
    }

    internal static void WriteMeta(string temporaryPath, string videoId, long? totalLength = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(videoId);

        var directory = Path.GetDirectoryName(temporaryPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var state = new YangshipinPartMetaState
        {
            VideoId = videoId,
            TotalLength = totalLength is > 0 ? totalLength : null
        };
        File.WriteAllText(GetMetaPath(temporaryPath), JsonSerializer.Serialize(state, JsonOptions));
    }

    internal static bool TryReadMeta(string temporaryPath, out YangshipinPartMetaState meta)
    {
        meta = new YangshipinPartMetaState();
        var metaPath = GetMetaPath(temporaryPath);
        if (!File.Exists(metaPath))
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<YangshipinPartMetaState>(
                File.ReadAllText(metaPath),
                JsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.VideoId))
                return false;

            meta = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void DeleteMeta(string temporaryPath)
        => TryDelete(GetMetaPath(temporaryPath));

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class YangshipinPartMetaState
{
    public string VideoId { get; set; } = "";
    public long? TotalLength { get; set; }
}
