using System.IO;
using EasyGet.Services;

namespace EasyGet.ViewModels;

internal sealed record ParsedBatchInput(string Url, string Title, bool HasProvidedTitle);
internal sealed record BatchInputMerge(string Text, string Summary, bool Changed);

/// <summary>Shared interpretation of typed, pasted, file and playlist input. URL paths are case-sensitive.</summary>
internal static class BatchInputParser
{
    internal static BatchInputMerge Merge(string current, string text)
    {
        var lines = new List<string>();
        var entries = new Dictionary<string, (int LineIndex, bool HasProvidedTitle)>(StringComparer.Ordinal);
        foreach (var (raw, existing) in ParseInputRows(current))
        {
            if (existing is not null && (!entries.TryGetValue(existing.Url, out var prior)
                || (!prior.HasProvidedTitle && existing.HasProvidedTitle)))
            {
                entries[existing.Url] = (lines.Count, existing.HasProvidedTitle);
            }
            lines.Add(raw);
        }

        int addedCount = 0;
        int ignoredCount = 0;
        int duplicateCount = 0;
        int updatedTitleCount = 0;

        foreach (var (_, item) in ParseInputRows(text))
        {
            if (item is null)
            {
                ignoredCount++;
                continue;
            }

            if (entries.TryGetValue(item.Url, out var existingEntry))
            {
                duplicateCount++;
                if (item.HasProvidedTitle && !existingEntry.HasProvidedTitle)
                {
                    lines[existingEntry.LineIndex] = Format(item);
                    entries[item.Url] = (existingEntry.LineIndex, true);
                    updatedTitleCount++;
                }
                continue;
            }

            entries.Add(item.Url, (lines.Count, item.HasProvidedTitle));
            lines.Add(Format(item));
            addedCount++;
        }

        var details = new List<string> { $"新增 {addedCount} 个链接" };
        if (updatedTitleCount > 0)
            details.Add($"补充 {updatedTitleCount} 个标题");
        if (duplicateCount > 0)
            details.Add($"跳过 {duplicateCount} 个重复链接");
        if (ignoredCount > 0)
            details.Add($"忽略 {ignoredCount} 行无效文本");
        var changed = addedCount > 0 || updatedTitleCount > 0;
        return new BatchInputMerge(changed ? string.Join("\n", lines) : current, string.Join("，", details), changed);
    }

    internal static string Format(ParsedBatchInput item)
        => item.HasProvidedTitle ? $"{item.Title}---{item.Url}" : item.Url;

    internal static List<ParsedBatchInput> Parse(string text, out string summary)
    {
        var rows = ParseInputRows(text).ToList();
        var items = rows.Select(row => row.Item).OfType<ParsedBatchInput>().ToList();
        var distinct = items.GroupBy(item => item.Url, StringComparer.Ordinal)
            .Select(group => group.FirstOrDefault(item => item.HasProvidedTitle) ?? group.First())
            .ToList();
        var hints = new List<string>();
        if (items.Count > distinct.Count)
            hints.Add($"{items.Count - distinct.Count} 个重复");
        if (rows.Count > items.Count)
            hints.Add($"{rows.Count - items.Count} 行无效");
        summary = hints.Count > 0 ? $"将跳过 {string.Join(" · ", hints)}"
            : distinct.Count > 0 ? "Ctrl+Enter 解析名称" : "支持同一行粘贴多个链接";
        return distinct;
    }

    private static IEnumerable<(string Raw, ParsedBatchInput? Item)> ParseInputRows(string text)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var urls = ShareUrlExtractor.EnumerateValidUrls(line).ToArray();
            if (urls.Length == 0)
                yield return (line, null);
            else if (urls.Length == 1)
                yield return (line, ParseTitledLink(line, urls[0]));
            else
                foreach (var url in urls)
                    yield return (url, new ParsedBatchInput(url, "", false));
        }
    }

    private static ParsedBatchInput ParseTitledLink(string trimmed, string extractedUrl)
    {
        var urlIndex = trimmed.IndexOf(extractedUrl, StringComparison.Ordinal);
        if (urlIndex > 0)
        {
            var prefix = trimmed[..urlIndex].TrimEnd();
            if (prefix.EndsWith("---", StringComparison.Ordinal))
            {
                var title = prefix[..^3].Trim();
                if (title.Length > 0)
                    return new ParsedBatchInput(extractedUrl, title, true);
            }
        }

        var pipeIndex = trimmed.IndexOfAny(['|', '｜'], urlIndex + extractedUrl.Length);
        if (pipeIndex >= 0)
        {
            var title = trimmed[(pipeIndex + 1)..].Trim();
            return new ParsedBatchInput(extractedUrl, title, title.Length > 0);
        }

        return new ParsedBatchInput(extractedUrl, "", false);
    }
}
