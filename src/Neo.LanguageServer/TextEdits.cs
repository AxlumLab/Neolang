using System.Text.Json;

namespace Neo.LanguageServer;

internal static class TextEdits
{
    public static string Apply(string text, JsonElement changes)
    {
        foreach (var change in changes.EnumerateArray())
        {
            var replacement = change.GetProperty("text").GetString()
                              ?? throw new FormatException("Expected replacement text");
            if (!change.TryGetProperty("range", out var range))
            {
                text = replacement;
                continue;
            }
            var start = Offset(text, range.GetProperty("start"));
            var end = Offset(text, range.GetProperty("end"));
            if (end < start) throw new FormatException("Reversed edit range");
            text = string.Concat(text.AsSpan(0, start), replacement, text.AsSpan(end));
        }
        return text;
    }

    private static int Offset(string text, JsonElement position)
    {
        var line = position.GetProperty("line").GetInt32();
        var column = position.GetProperty("character").GetInt32();
        if (line < 0 || column < 0) throw new FormatException("Negative edit position");
        int start = 0;
        for (int i = 0; i < line; i++)
        {
            int end = text.AsSpan(start).IndexOfAny('\r', '\n');
            if (end < 0) return text.Length;
            start += end + 1;
            if (text[start - 1] == '\r' && start < text.Length && text[start] == '\n') start++;
        }
        int width = text.AsSpan(start).IndexOfAny('\r', '\n');
        return start + Math.Min(column, width < 0 ? text.Length - start : width);
    }
}