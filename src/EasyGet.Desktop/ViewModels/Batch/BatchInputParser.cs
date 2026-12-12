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
        var distinct = new List<ParsedBatchInput>();
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        int invalid = 0, duplicates = 0;
        foreach (var (_, item) in ParseInputRows(text))
        {
            if (item is null)
                invalid++;
            else if (positions.TryGetValue(item.Url, out var index))
            {
                duplicates++;
                if (item.HasProvidedTitle && !distinct[index].HasProvidedTitle)
                    distinct[index] = item;
            }
            else
            {
                positions.Add(item.Url, distinct.Count);
                distinct.Add(item);
            }
        }
        summary = (duplicates, invalid) switch
        {
            (0, 0) => distinct.Count > 0 ? "Ctrl+Enter 解析名称" : "支持同一行粘贴多个链接",
            (0, _) => $"将跳过 {invalid} 行无效",
            (_, 0) => $"将跳过 {duplicates} 个重复",
            _ => $"将跳过 {duplicates} 个重复 · {invalid} 行无效"
        };
        return distinct;
    }

    private static IEnumerable<(string Raw, ParsedBatchInput? Item)> ParseInputRows(string text)
    {
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var offset = 0;
            var first = ShareUrlExtractor.Next(line, ref offset);
            if (first == null)
                yield return (line, null);
            else if (ShareUrlExtractor.Next(line, ref offset) is not { } next)
                yield return (line, ParseTitledLink(line, first));
            else
            {
                yield return (first, new ParsedBatchInput(first, "", false));
                do { yield return (next, new ParsedBatchInput(next, "", false)); }
                while ((next = ShareUrlExtractor.Next(line, ref offset)) != null);
            }
        }
    }

    private static ParsedBatchInput ParseTitledLink(string trimmed, string extractedUrl)
    {
        if (trimmed.Length == extractedUrl.Length)
            return new(extractedUrl, "", false);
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
