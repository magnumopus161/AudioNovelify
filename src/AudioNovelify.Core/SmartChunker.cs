namespace AudioNovelify.Core;

public static class SmartChunker
{
    public static IReadOnlyList<ScriptChunk> GroupLines(IEnumerable<ScriptChunk> lines, int maxChars = 500)
    {
        var result = new List<ScriptChunk>();
        ScriptChunk? acc = null;
        foreach (var line in lines)
        {
            if (acc is not null && acc.Speaker == line.Speaker
                && (acc.Text.Length + line.Text.Length) <= maxChars)
            {
                acc = acc with { Text = acc.Text.TrimEnd() + " " + line.Text.TrimStart() };
            }
            else
            {
                if (acc is not null)
                    result.Add(acc);
                acc = line;
            }
        }
        if (acc is not null)
            result.Add(acc);
        return result;
    }
}
