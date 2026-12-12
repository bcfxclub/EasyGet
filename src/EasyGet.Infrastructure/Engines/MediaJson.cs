using System.Text.Json;

namespace EasyGet.Services;

/// <summary>Read optional JSON fields without coercing values from other types.</summary>
internal static class MediaJson
{
    internal static JsonElement Field(this JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var field)
            ? field : default;

    internal static string GetOptionalString(JsonElement parent, string name)
        => parent.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    internal static IEnumerable<JsonElement> Objects(this JsonElement parent, string name)
    {
        var value = parent.Field(name);
        if (value.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var element in value.EnumerateArray())
            if (element.ValueKind == JsonValueKind.Object)
                yield return element;
    }

    internal static List<string> ReadStrings(JsonElement parent, string name, bool trim = false)
    {
        var values = new List<string>();
        var field = parent.Field(name);
        if (field.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in field.EnumerateArray())
                Add(item);
        }
        else
            Add(field);
        return values;

        void Add(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
                values.Add(trim ? text.Trim() : text);
        }
    }
}
