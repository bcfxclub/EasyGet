namespace EasyGet.Services;

/// <summary>Reusable, ordered diagnostic patterns. No params arrays or lowercased copies per message.</summary>
internal readonly record struct TextRule<T>(T Result, string[] Terms)
{
    public bool Matches(string text)
    {
        foreach (var term in Terms)
            if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
