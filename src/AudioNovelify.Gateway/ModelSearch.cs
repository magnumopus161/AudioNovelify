namespace AudioNovelify.Gateway;

/// <summary>Filtering behind the searchable model picker.</summary>
public static class ModelSearch
{
    /// <summary>
    /// Models containing every space-separated term of <paramref name="query"/>. A blank query, a query that
    /// is already one of the models, or one that matches nothing returns the whole list, so the picker can
    /// always be used to switch away from the current value.
    /// </summary>
    public static string[] Filter(IReadOnlyList<string> models, string? query)
    {
        var text = (query ?? string.Empty).Trim();
        if (text.Length == 0 || models.Contains(text, StringComparer.OrdinalIgnoreCase))
            return [.. models];

        var terms = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = models
            .Where(m => terms.All(t => m.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        return matches.Length > 0 ? matches : [.. models];
    }
}
